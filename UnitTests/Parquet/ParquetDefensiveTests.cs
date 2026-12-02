using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Parquet;
using Parquet.Data;
using Parquet.Schema;

using PCAxis.Paxiom;
using PCAxis.Serializers;

namespace UnitTests.Parquet
{
    /// <summary>
    /// Defensive tests for the Parquet serializer: output-file safety, error
    /// signalling, immutability of the input model, async parity and row-group
    /// chunking.
    /// </summary>
    [TestClass]
    public class ParquetDefensiveTests
    {
        [TestMethod, Description("Serializing to a path that holds a longer file must truncate it, not leave stale trailing bytes.")]
        public async Task SerializeToPath_TruncatesExistingLongerFile()
        {
            string path = Path.Combine(Path.GetTempPath(), $"parquet_truncate_{Guid.NewGuid():N}.parquet");
            try
            {
                PXModel big = CreateModelWithoutContentVariable(4, 4);
                PXModel small = CreateModelWithoutContentVariable(2, 2);
                var serializer = new ParquetSerializer();

                serializer.Serialize(big, path);
                long sizeAfterBig = new FileInfo(path).Length;
                Assert.IsTrue(sizeAfterBig > 0, "First serialization should have produced a file.");

                serializer.Serialize(small, path);
                long sizeAfterSmall = new FileInfo(path).Length;

                Assert.IsTrue(sizeAfterSmall < sizeAfterBig,
                    "Rewriting a shorter table over an existing file must truncate it " +
                    $"(big={sizeAfterBig} bytes, small={sizeAfterSmall} bytes).");

                // The truncated file must still be a fully valid Parquet file.
                var (schema, columns) = await ReadParquetFileAsync(path);
                Assert.HasCount(2, columns[0], "Row count after rewrite.");
                Assert.HasCount(3, schema.GetDataFields(), "Column count after rewrite.");
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        [TestMethod, Description("If the data matrix is smaller than the metadata implies, the serializer must throw instead of silently emitting zeros.")]
        public void Serialize_DataSmallerThanMetadata_ThrowsInvalidOperationException()
        {
            // 3 stub values imply 3 rows, but the data matrix only holds 2 elements.
            PXModel model = CreateModelWithoutContentVariable(3, 2);

            var serializer = new ParquetSerializer();
            using var stream = new MemoryStream();

            Assert.ThrowsExactly<InvalidOperationException>(() => serializer.Serialize(model, stream));
        }

        [TestMethod, Description("Serializing must not modify the caller's model, e.g. by injecting a synthetic content variable.")]
        public void Serialize_DoesNotMutateInputModel()
        {
            PXModel model = CreateModelWithoutContentVariable(2, 2);
            int variableCountBefore = model.Meta.Variables.Count;
            string[] namesBefore = model.Meta.Variables.Select(v => v.Name).ToArray();

            var serializer = new ParquetSerializer();
            using var stream = new MemoryStream();
            serializer.Serialize(model, stream);

            Assert.IsNull(model.Meta.ContentVariable, "Serializer must not set ContentVariable on the input model.");
            Assert.AreEqual(variableCountBefore, model.Meta.Variables.Count, "Variable count changed on the input model.");
            CollectionAssert.AreEqual(namesBefore, model.Meta.Variables.Select(v => v.Name).ToArray(), "Variables changed on the input model.");
            Assert.IsFalse(model.Meta.Variables.Any(v => v.IsContentVariable), "Serializer must not mark an input variable as content.");
        }

        [TestMethod, Description("SerializeAsync must produce the same table as the synchronous Serialize.")]
        public async Task SerializeAsync_ProducesSameTableAsSyncSerialize()
        {
            PXModel model = CreateModelWithoutContentVariable(3, 3);

            var syncStream = new MemoryStream();
            new ParquetSerializer().Serialize(model, syncStream);

            var asyncStream = new MemoryStream();
            await new ParquetSerializer().SerializeAsync(model, asyncStream);

            var (syncSchema, syncColumns) = await ReadParquetFileAsync(syncStream);
            var (asyncSchema, asyncColumns) = await ReadParquetFileAsync(asyncStream);

            string[] syncFields = syncSchema.GetDataFields().Select(f => $"{f.Name}:{f.ClrType.Name}").ToArray();
            string[] asyncFields = asyncSchema.GetDataFields().Select(f => $"{f.Name}:{f.ClrType.Name}").ToArray();
            CollectionAssert.AreEqual(syncFields, asyncFields, "Schema mismatch between sync and async output.");

            Assert.HasCount(syncColumns.Count, asyncColumns, "Column count mismatch.");
            for (int i = 0; i < syncColumns.Count; i++)
            {
                CollectionAssert.AreEqual(syncColumns[i], asyncColumns[i], $"Column {i} values differ between sync and async output.");
            }
        }

        [TestMethod, Description("Tables larger than the row-group chunk size must be split into several Parquet row groups without losing data.")]
        public async Task Serialize_LargeTable_SplitsIntoRowGroupsAndKeepsAllData()
        {
            int originalChunkSize = ParquetSerializer.RowsPerRowGroup;
            try
            {
                ParquetSerializer.RowsPerRowGroup = 3;
                PXModel model = CreateModelWithoutContentVariable(7, 7);

                using var stream = new MemoryStream();
                new ParquetSerializer().Serialize(model, stream);
                stream.Position = 0;

                using ParquetReader reader = await ParquetReader.CreateAsync(stream);
                Assert.AreEqual(3, reader.RowGroupCount, "7 rows with a chunk size of 3 should yield 3 row groups.");

                var groupSizes = new List<long>();
                for (int i = 0; i < reader.RowGroupCount; i++)
                {
                    using ParquetRowGroupReader rowGroup = reader.OpenRowGroupReader(i);
                    groupSizes.Add(rowGroup.RowCount);
                }
                CollectionAssert.AreEqual(new long[] { 3, 3, 1 }, groupSizes, "Row group sizes.");

                // All data must survive the split: stub codes r0..r6 in row order.
                DataField regionField = reader.Schema.GetDataFields().First(f => f.Name == "REGION");
                var codes = new List<string>();
                for (int i = 0; i < reader.RowGroupCount; i++)
                {
                    using ParquetRowGroupReader rowGroup = reader.OpenRowGroupReader(i);
                    DataColumn column = await rowGroup.ReadColumnAsync(regionField);
                    codes.AddRange(column.Data.Cast<string>());
                }
                CollectionAssert.AreEqual(new[] { "r0", "r1", "r2", "r3", "r4", "r5", "r6" }, codes, "Stub codes across row groups.");
            }
            finally
            {
                ParquetSerializer.RowsPerRowGroup = originalChunkSize;
            }
        }

        [TestMethod, Description("A generated column name that collides with another column (e.g. a content variable code that matches a stub variable name) must fail fast with a clear error.")]
        public void Serialize_DuplicateColumnName_ThrowsClearError()
        {
            var meta = new PXMeta();

            // Content variable FOLKMEASURE (code FOLK) -> columns "FOLK_2023", "FOLK_2024".
            var content = new Variable("FOLKMEASURE", "FOLK", PlacementType.Heading, 0)
            {
                IsContentVariable = true
            };
            foreach (string code in new[] { "2023", "2024" })
            {
                var value = new Value(code);
                PaxiomUtil.SetCode(value, code);
                content.Values.Add(value);
            }
            meta.AddVariable(content);
            meta.ContentVariable = content;

            // Stub variable whose name collides with the first generated content column.
            var stub = new Variable("FOLK_2023", PlacementType.Stub);
            for (int i = 0; i < 2; i++)
            {
                string code = $"s{i}";
                var value = new Value(code);
                PaxiomUtil.SetCode(value, code);
                stub.Values.Add(value);
            }
            meta.AddVariable(stub);

            var model = new PXModel(meta, new PXData());
            model.Data.SetMatrixSize(2, 2);

            var serializer = new ParquetSerializer();
            using var stream = new MemoryStream();

            InvalidOperationException ex = Assert.ThrowsExactly<InvalidOperationException>(
                () => serializer.Serialize(model, stream));
            Assert.Contains("FOLK_2023", ex.Message, "Error message must name the offending column.");
        }

        [TestMethod, Description("Two time variables would both emit a 'timestamp' column; that collision must fail fast with a clear error.")]
        public void Serialize_TwoTimeVariables_ThrowsClearError()
        {
            var meta = new PXMeta();

            foreach (string name in new[] { "AAR", "MAANED" })
            {
                var timeVariable = new Variable(name, PlacementType.Stub) { IsTime = true };
                foreach (string code in new[] { "2023", "2024" })
                {
                    var value = new Value(code);
                    PaxiomUtil.SetCode(value, code);
                    timeVariable.Values.Add(value);
                }
                meta.AddVariable(timeVariable);
            }

            var model = new PXModel(meta, new PXData());
            model.Data.SetMatrixSize(4, 1);

            var serializer = new ParquetSerializer();
            using var stream = new MemoryStream();

            InvalidOperationException ex = Assert.ThrowsExactly<InvalidOperationException>(
                () => serializer.Serialize(model, stream));
            Assert.Contains("timestamp", ex.Message, "Error message must name the offending column.");
        }

        /// <summary>
        /// Builds a minimal PXModel with a single stub variable and no content
        /// variable. Data cells are left at their default value (0.0), which is
        /// not a data symbol, so the value columns receive plain doubles.
        /// </summary>
        private static PXModel CreateModelWithoutContentVariable(int stubValueCount, int matrixRows)
        {
            var meta = new PXMeta();

            var region = new Variable("REGION", PlacementType.Stub);
            for (int i = 0; i < stubValueCount; i++)
            {
                string code = $"r{i}";
                var value = new Value(code);
                PaxiomUtil.SetCode(value, code);
                region.Values.Add(value);
            }
            meta.AddVariable(region);

            var model = new PXModel(meta, new PXData());
            model.Data.SetMatrixSize(matrixRows, 1);
            return model;
        }

        private static async Task<(ParquetSchema Schema, List<object[]> Columns)> ReadParquetFileAsync(string path)
        {
            using Stream fs = File.OpenRead(path);
            return await ReadParquetFileAsync(fs);
        }

        private static async Task<(ParquetSchema Schema, List<object[]> Columns)> ReadParquetFileAsync(Stream stream)
        {
            using ParquetReader reader = await ParquetReader.CreateAsync(stream);
            DataField[] dataFields = reader.Schema.GetDataFields();

            int totalRowCount = 0;
            for (int i = 0; i < reader.RowGroupCount; i++)
            {
                using ParquetRowGroupReader rowGroupReader = reader.OpenRowGroupReader(i);
                totalRowCount += (int)rowGroupReader.RowCount;
            }

            var columns = new List<object[]>(dataFields.Length);
            for (int fieldIndex = 0; fieldIndex < dataFields.Length; fieldIndex++)
            {
                columns.Add(new object[totalRowCount]);
            }

            int rowOffset = 0;
            for (int i = 0; i < reader.RowGroupCount; i++)
            {
                using ParquetRowGroupReader rowGroupReader = reader.OpenRowGroupReader(i);
                int rowCount = (int)rowGroupReader.RowCount;

                for (int columnIndex = 0; columnIndex < dataFields.Length; columnIndex++)
                {
                    DataColumn columnData = await rowGroupReader.ReadColumnAsync(dataFields[columnIndex]);
                    for (int rowIndex = 0; rowIndex < rowCount; rowIndex++)
                    {
                        columns[columnIndex][rowOffset + rowIndex] = columnData.Data.GetValue(rowIndex);
                    }
                }

                rowOffset += rowCount;
            }

            return (reader.Schema, columns);
        }
    }
}
