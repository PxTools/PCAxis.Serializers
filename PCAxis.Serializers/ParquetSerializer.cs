using System;
using System.IO;
using System.Threading.Tasks;

using Parquet;
using Parquet.Data;
using Parquet.Schema;

using PCAxis.Paxiom;
using PCAxis.Serializers.Parquet;

namespace PCAxis.Serializers
{
    /// <summary>
    /// A basic Parquet serializer, using the columnar API of Parquet.Net.
    /// </summary>
    public class ParquetSerializer : IPXModelStreamSerializer
    {
        /// <summary>
        /// Maximum number of rows written per Parquet row group. Large tables are
        /// split into several row groups so readers can process them in parallel
        /// and the serializer only needs to buffer one chunk of rows at a time.
        /// Internal so tests can exercise the chunking with a small value.
        /// Instance state: the setting must never be shared across serializer
        /// instances (tests run classes in parallel).
        /// </summary>
        internal int RowsPerRowGroup { get; set; } = 100_000;

        /// <summary>
        /// Serializes the PXModel to a Parquet file at the specified path.
        /// An existing file at the path is truncated and fully replaced.
        /// </summary>
        /// <param name="model">The model to be serialized.</param>
        /// <param name="path">The path to the output Parquet file.</param>
        public void Serialize(PXModel model, string path)
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                Serialize(model, stream);
            }
        }

        /// <summary>
        /// Serializes the PXModel to the provided stream as a Parquet file.
        /// </summary>
        /// <param name="model">The model to be serialized.</param>
        /// <param name="stream">The stream to write the Parquet file.</param>
        public void Serialize(PXModel model, Stream stream)
        {
            SerializeAsync(model, stream).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Asynchronously serializes the PXModel to the provided stream as a Parquet file.
        /// The table is written as one or more row groups, holding at most
        /// <see cref="RowsPerRowGroup"/> rows each.
        /// </summary>
        /// <param name="model">The model to be serialized.</param>
        /// <param name="stream">The stream to write the Parquet file.</param>
        /// <returns>A Task representing the asynchronous operation.</returns>
        public async Task SerializeAsync(PXModel model, Stream stream)
        {
            var builder = new ParquetBuilder(model);

            using (var writer = await ParquetWriter.CreateAsync(builder.Schema, stream))
            {
                if (builder.RowCount == 0)
                {
                    // Degenerate table: write a single empty row group so the
                    // schema is still discoverable by readers.
                    await WriteRowGroupAsync(writer, builder.PopulateColumns(0, 0));
                    return;
                }

                for (int startRowIndex = 0; startRowIndex < builder.RowCount; startRowIndex += RowsPerRowGroup)
                {
                    int rowsInGroup = Math.Min(RowsPerRowGroup, builder.RowCount - startRowIndex);
                    DataColumn[] columns = builder.PopulateColumns(startRowIndex, rowsInGroup);
                    await WriteRowGroupAsync(writer, columns);
                }
            }
        }

        /// <summary>
        /// Writes a set of columns to the stream as a single Parquet row group.
        /// </summary>
        /// <param name="writer">The Parquet writer to write to.</param>
        /// <param name="columns">The columns of the row group.</param>
        private static async Task WriteRowGroupAsync(ParquetWriter writer, DataColumn[] columns)
        {
            using (var rowGroupWriter = writer.CreateRowGroup())
            {
                foreach (var column in columns)
                {
                    await rowGroupWriter.WriteColumnAsync(column);
                }
            }
        }
    }
}
