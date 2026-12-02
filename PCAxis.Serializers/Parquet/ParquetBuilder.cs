using System;
using System.Collections.Generic;
using System.Linq;

using Parquet.Data;
using Parquet.Schema;

using PCAxis.Paxiom;
using PCAxis.Paxiom.Operations;

namespace PCAxis.Serializers.Parquet
{
    public class ParquetBuilder
    {
        private readonly PXModel model;
        private readonly Dictionary<string, DateTime> parseCache = new Dictionary<string, DateTime>();
        private readonly Dictionary<double, string> dataSymbolMap;

        // All variables of the pivoted model, plus a locally synthesized content
        // variable when the model has none. The synthesized variable is never
        // added to the caller's PXMeta.
        private readonly Variable[] variables;

        private readonly double[] data;
        private readonly int[] variableValueCounts;
        private readonly bool[] isContentMulti;
        private readonly int rowCount;
        private readonly ParquetSchema schema;
        private readonly DataField[] dataFields;
        private readonly Dictionary<string, int> fieldIndexMap;


        /// <summary>
        /// Constructs a new instance of the ParquetBuilder class with the specified PXModel.
        /// </summary>
        /// <param name="model">The PXModel to be used for constructing the Parquet table.</param>
        public ParquetBuilder(PXModel model)
        {
            this.model = ParquetBuilder.RearrangeValues(model);
            this.dataSymbolMap = BuildDataSymbolMap(model.Meta);
            this.variables = ParquetBuilder.CreateVariableList(this.model);
            this.variableValueCounts = this.variables.Select(v => v.Values.Count).ToArray();
            this.isContentMulti = this.variables
                .Select(v => v.IsContentVariable && v.Values.Count > 1)
                .ToArray();
            this.rowCount = ParquetBuilder.ComputeRowCount(this.variableValueCounts, this.isContentMulti);
            this.data = ParquetBuilder.ReadData(this.model);
            this.schema = this.CreateSchema();
            this.dataFields = this.schema.GetDataFields();
            this.fieldIndexMap = this.dataFields.Select((field, idx) => new { field.Name, idx })
                                                .ToDictionary(x => x.Name, x => x.idx);
        }


        /// <summary>
        /// Gets the Parquet schema derived from the PXModel metadata.
        /// </summary>
        public ParquetSchema Schema => this.schema;


        /// <summary>
        /// Gets the total number of rows in the table.
        /// </summary>
        public int RowCount => this.rowCount;


        /// <summary>
        /// Builds a mapping between PX constants representing data symbols and their corresponding string representations in the PXMeta.
        /// </summary>
        /// <param name="meta">The PXMeta object containing metadata.</param>
        /// <returns>A dictionary where keys are PX constants for data symbols and values are their string representations.</returns>
        private static Dictionary<double, string> BuildDataSymbolMap(PXMeta meta)
        {
            return new Dictionary<double, string>
        {
            { PXConstant.DATASYMBOL_1, string.IsNullOrEmpty(meta.DataSymbol1) ? PXConstant.DATASYMBOL_1_STRING : meta.DataSymbol1 },
            { PXConstant.DATASYMBOL_2, string.IsNullOrEmpty(meta.DataSymbol2) ? PXConstant.DATASYMBOL_2_STRING : meta.DataSymbol2 },
            { PXConstant.DATASYMBOL_3, string.IsNullOrEmpty(meta.DataSymbol3) ? PXConstant.DATASYMBOL_3_STRING : meta.DataSymbol3 },
            { PXConstant.DATASYMBOL_4, string.IsNullOrEmpty(meta.DataSymbol4) ? PXConstant.DATASYMBOL_4_STRING : meta.DataSymbol4 },
            { PXConstant.DATASYMBOL_5, string.IsNullOrEmpty(meta.DataSymbol5) ? PXConstant.DATASYMBOL_5_STRING : meta.DataSymbol5 },
            { PXConstant.DATASYMBOL_6, string.IsNullOrEmpty(meta.DataSymbol6) ? PXConstant.DATASYMBOL_6_STRING : meta.DataSymbol6 },
            { PXConstant.DATASYMBOL_7, string.IsNullOrEmpty(meta.DataSymbolSum) ? PXConstant.DATASYMBOL_7_STRING : meta.DataSymbolSum },
            { PXConstant.DATASYMBOL_NIL, string.IsNullOrEmpty(meta.DataSymbolNIL) ? PXConstant.DATASYMBOL_NIL_STRING : meta.DataSymbolNIL }
         };
        }


        /// <summary>
        /// Populates all Parquet columns based on the PXModel data and metadata.
        /// </summary>
        /// <returns>The populated Parquet data columns.</returns>
        public DataColumn[] PopulateColumns()
        {
            return this.PopulateColumns(0, this.rowCount);
        }


        /// <summary>
        /// Populates the Parquet columns for a window of rows. Called once per
        /// row group by the serializer so large tables never need to be fully
        /// buffered in memory.
        /// </summary>
        /// <param name="startRowIndex">The index of the first row to populate.</param>
        /// <param name="rowCount">The number of rows to populate.</param>
        /// <returns>The populated Parquet data columns for the requested rows.</returns>
        public DataColumn[] PopulateColumns(int startRowIndex, int rowCount)
        {
            if (startRowIndex < 0 || startRowIndex > this.rowCount)
            {
                throw new ArgumentOutOfRangeException(nameof(startRowIndex),
                    $"Start row index {startRowIndex} is outside the table (0..{this.rowCount}).");
            }

            if (rowCount < 0 || startRowIndex + rowCount > this.rowCount)
            {
                throw new ArgumentOutOfRangeException(nameof(rowCount),
                    $"Row window [{startRowIndex}, {startRowIndex + rowCount}) is outside the table (0..{this.rowCount}).");
            }

            // Build each row once and write values directly into their column buffers.
            var columnBuffers = new object[this.dataFields.Length][];
            for (int columnIndex = 0; columnIndex < this.dataFields.Length; columnIndex++)
            {
                columnBuffers[columnIndex] = new object[rowCount];
            }

            for (int row = 0; row < rowCount; row++)
            {
                int[] index = this.ComputeRowIndex(startRowIndex + row);
                object[] rowValues = this.PopulateRow(index, this.dataFields.Length);
                for (int columnIndex = 0; columnIndex < this.dataFields.Length; columnIndex++)
                {
                    columnBuffers[columnIndex][row] = rowValues[columnIndex];
                }
            }

            var columns = new DataColumn[this.dataFields.Length];

            // Convert object buffers to field-typed arrays required by DataColumn.
            for (int columnIndex = 0; columnIndex < this.dataFields.Length; columnIndex++)
            {
                Array typedValues = ConvertToTypedArray(this.dataFields[columnIndex], columnBuffers[columnIndex]);
                columns[columnIndex] = new DataColumn(this.dataFields[columnIndex], typedValues);
            }

            return columns;
        }

        private static Array ConvertToTypedArray(DataField field, object[] values)
        {
            // DataColumn expects an Array with the exact CLR element type of the field.
            Type clrType = field.ClrType;

            if (clrType == typeof(double))
            {
                var result = new double[values.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    result[i] = values[i] == null ? default : Convert.ToDouble(values[i]);
                }

                return result;
            }

            if (clrType == typeof(string))
            {
                var result = new string[values.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    result[i] = values[i] as string;
                }

                return result;
            }

            if (clrType == typeof(DateTime))
            {
                var result = new DateTime[values.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    result[i] = values[i] == null ? default : (DateTime)values[i];
                }

                return result;
            }

            throw new NotSupportedException($"Unsupported Parquet field type '{clrType}'.");
        }


        /// <summary>
        /// Creates the Parquet schema based on the PXModel metadata.
        /// </summary>
        /// <returns>The Parquet schema.</returns>
        private ParquetSchema CreateSchema()
        {
            var dataFields = new List<DataField>();
            var usedColumnNames = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < this.variables.Length; i++)
            {
                var variable = this.variables[i];
                int before = dataFields.Count;

                if (variable.IsContentVariable && variable.Values.Count > 1)
                {
                    AddContentVariableFields(dataFields, variable);
                }
                else
                {
                    AddNonContentVariableFields(dataFields, variable);
                }

                // Fail fast on empty or colliding generated column names (e.g. a
                // content variable code that matches another variable's name, or
                // two time variables both emitting a "timestamp" column) instead
                // of producing an invalid schema.
                for (int k = before; k < dataFields.Count; k++)
                {
                    string columnName = dataFields[k].Name;
                    if (string.IsNullOrWhiteSpace(columnName) || !usedColumnNames.Add(columnName))
                    {
                        throw new InvalidOperationException(
                            $"Generated Parquet column name '{columnName}' for variable '{variable.Name}' " +
                            "is empty or duplicates an existing column. Variable names and codes must be unique and non-empty.");
                    }
                }
            }

            return new ParquetSchema(dataFields.Cast<Field>());
        }


        /// <summary>
        /// If the variable is a Content variable AND there is more than one value, create two columns (times number of Contents). The _symbol column is used to
        /// show data symbols, like ".." or similar.
        /// </summary>
        /// <param name="dataFields"></param>
        /// <param name="variable"></param>
        private static void AddContentVariableFields(List<DataField> dataFields, Variable variable)
        {
            foreach (var value in variable.Values)
            {
                string columnName = $"{variable.Code}_{value.Code}";
                dataFields.Add(new DataField(columnName, typeof(double)));
                dataFields.Add(new DataField($"{columnName}_symbol", typeof(string))); // Add corresponding symbol column
            }
        }


        /// <summary>
        /// Make columns for all other variables. If there is a single Content, add a symbol column. If the variable is a time variable
        /// add another column, which represents the DateTime object of the time variable.
        /// </summary>
        /// <param name="dataFields"></param>
        /// <param name="variable"></param>
        private static void AddNonContentVariableFields(List<DataField> dataFields, Variable variable)
        {
            if (variable.IsContentVariable)
            {
                dataFields.Add(new DataField("value", typeof(double)));
                dataFields.Add(new DataField("value_symbol", typeof(string))); // Add corresponding symbol column
            }
            else
            {
                if (variable.IsTime)
                {
                    // Add both the original time-value column and the timestamp column for time variables
                    dataFields.Add(new DataField(variable.Name, typeof(string))); // Original time-value
                    dataFields.Add(new DataField("timestamp", typeof(DateTime))); // Parsed timestamp
                }
                else
                {
                    dataFields.Add(new DataField(variable.Name, typeof(string))); // Non-time variable
                }
            }
        }



        /// <summary>
        /// Populates a single row in the Parquet table based on the specified index and data.
        /// </summary>
        /// <param name="index">The index representing the position of the row in the PXModel data.</param>
        /// <param name="fieldCount">The number of fields in the row schema.</param>
        /// <returns>The populated Parquet row.</returns>
        private object[] PopulateRow(int[] index, int fieldCount)
        {
            var row = new object[fieldCount];

            for (int i = 0; i < this.variables.Length; i++)
            {
                var variable = this.variables[i];

                if (variable.IsContentVariable && variable.Values.Count > 0)
                {
                    PopulateContentVariableRow(index, row, variable, i);
                }
                else
                {
                    PopulateNonContentVariableRow(index, row, variable, i);
                }
            }

            return row;
        }
        /// <summary>
        /// Populates the row when there is only one Content
        /// </summary>
        /// <param name="index"></param>
        /// <param name="row"></param>
        /// <param name="variable"></param>
        /// <param name="varPos">The position of the variable in the variable list.</param>
        private void PopulateContentVariableRow(int[] index, object[] row, Variable variable, int varPos)
        {
            for (int j = 0; j < variable.Values.Count; j++)
            {
                string columnName;
                string symbolColumnName;

                if (variable.Values.Count > 1)
                {
                    var value = variable.Values[j];
                    columnName = $"{variable.Code}_{value.Code}";
                    symbolColumnName = $"{columnName}_symbol";
                }
                else
                {
                    columnName = "value";
                    symbolColumnName = "value_symbol"; // if there is only one Content
                }

                int columnIndex = this.fieldIndexMap[columnName];
                int symbolColumnIndex = this.fieldIndexMap[symbolColumnName]; // Get index of the symbol column

                // Compute the exact data index for this content value by cloning the
                // multi-dimensional index, setting the content variable coordinate to j,
                // and converting to the linear data index. This avoids assumptions about
                // dimension ordering or stride between content values.
                int[] indexForValue = (int[])index.Clone();
                indexForValue[varPos] = j;
                int dataIndexForValue = GetDataIndex(indexForValue, this.variableValueCounts);

                if (dataIndexForValue < 0 || dataIndexForValue >= this.data.Length)
                {
                    throw new InvalidOperationException(
                        $"Data index {dataIndexForValue} for content value '{variable.Values[j].Code}' of variable '{variable.Name}' " +
                        $"is outside the data matrix (size {this.data.Length}). The model data does not match its metadata.");
                }

                if (this.dataSymbolMap.ContainsKey(this.data[dataIndexForValue]))
                {
                    row[symbolColumnIndex] = this.dataSymbolMap[this.data[dataIndexForValue]]; // Set the symbol value
                    row[columnIndex] = double.NaN; // Replace the value with double.NaN
                }
                else
                {
                    row[columnIndex] = this.data[dataIndexForValue];
                    row[symbolColumnIndex] = null; // No symbol
                }
            }
        }


        /// <summary>
        /// Populates the row for all other variabletypes
        /// </summary>
        /// <param name="index"></param>
        /// <param name="row"></param>
        /// <param name="variable"></param>
        /// <param name="varPos">The position of the variable in the variable list.</param>
        private void PopulateNonContentVariableRow(int[] index, object[] row, Variable variable, int varPos)
        {
            var value = variable.Values[index[varPos]].Code;

            if (variable.IsTime)
            {
                // We can't look at TimeValue because in Paxiom TimeValue is wrong
                // when the codes and values are not sorted ascending
                if (variable.Values.IsCodesFictional)
                {
                    value = variable.Values[index[varPos]].Value;
                }
                row[this.fieldIndexMap[variable.Name]] = value;
                row[this.fieldIndexMap["timestamp"]] = ParseTimeScale(value, variable.TimeScale);
            }
            else
            {
                row[this.fieldIndexMap[variable.Name]] = value;
            }
        }


        /// <summary>
        /// Parses a string representation of a time scale value and returns the start date of the time scale interval.
        /// </summary>
        /// <param name="value">A string representing the time scale value to parse.</param>
        /// <param name="timeScaleType">The type of time scale (Annual, Halfyear, Quarterly, Monthly, Weekly).</param>
        /// <returns>A DateTime object representing the start date of the time scale interval.</returns>
        /// <exception cref="ArgumentException">Thrown if an invalid TimeScaleType or value is provided.</exception>
        private DateTime ParseTimeScale(string value, TimeScaleType timeScaleType)
        {
            // Cache per time scale as well, so the same value string under two
            // different time scales can never collide in the cache.
            string cacheKey = timeScaleType + "|" + value;

            // Check cache first
            if (parseCache.TryGetValue(cacheKey, out DateTime cachedDate))
            {
                return cachedDate;
            }

            DateTime parsedDate;
            switch (timeScaleType)
            {
                case TimeScaleType.Annual:
                    parsedDate = ParseAnnual(value);
                    break;
                case TimeScaleType.Halfyear:
                    parsedDate = ParseHalfyear(value);
                    break;
                case TimeScaleType.Quartely:
                    parsedDate = ParseQuarterly(value);
                    break;
                case TimeScaleType.Monthly:
                    parsedDate = ParseMonthly(value);
                    break;
                case TimeScaleType.Weekly:
                    parsedDate = ParseWeekly(value);
                    break;
                default:
                    throw new ArgumentException("Invalid TimeScaleType or value.");
            }

            parseCache[cacheKey] = parsedDate;
            return parsedDate;
        }


        /// <summary>
        /// Parses the value from the dataset and returns a DateTime object representing Annual
        /// </summary>
        /// <param name="value"></param>
        /// <returns>A DateTime object</returns>
        /// <exception cref="ArgumentException"></exception>
        private static DateTime ParseAnnual(string value)
        {
            if (int.TryParse(value, out int year))
            {
                return new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            }
            throw new ArgumentException("Invalid value for Annual TimeScaleType.");
        }


        /// <summary>
        /// Parses the value from the dataset and returns a DateTime object representing HalfYear
        /// </summary>
        /// <param name="value"></param>
        /// <returns>A DateTime object</returns>
        /// <exception cref="ArgumentException"></exception>
        private static DateTime ParseHalfyear(string value)
        {
            value = new string(value.Where(c => char.IsDigit(c)).ToArray());
            if (int.TryParse(value.Substring(0, 4), out int halfYearYear) && int.TryParse(value.Substring(4), out int halfYear))
            {
                int monthHalfyear = halfYear == 1 ? 1 : 7;
                return new DateTime(halfYearYear, monthHalfyear, 1, 0, 0, 0, DateTimeKind.Utc);
            }
            throw new ArgumentException("Invalid value for Halfyear TimeScaleType.");
        }


        /// <summary>
        /// Parses the value from the dataset and returns a DateTime object representing Quarterly
        /// </summary>
        /// <param name="value"></param>
        /// <returns>A DateTime object</returns>
        /// <exception cref="ArgumentException"></exception>
        private static DateTime ParseQuarterly(string value)
        {
            value = new string(value.Where(c => char.IsDigit(c)).ToArray());
            if (int.TryParse(value.Substring(0, 4), out int quarterYear) && int.TryParse(value.Substring(4), out int quarter))
            {
                int monthQuarter = (quarter - 1) * 3 + 1;
                return new DateTime(quarterYear, monthQuarter, 1, 0, 0, 0, DateTimeKind.Utc);
            }
            throw new ArgumentException("Invalid value for Quarterly TimeScaleType.");
        }

        /// <summary>
        /// Parses the value from the dataset and returns a DateTime object representing Monthly
        /// </summary>
        /// <param name="value"></param>
        /// <returns>A DateTime object</returns>
        /// <exception cref="ArgumentException"></exception>
        private static DateTime ParseMonthly(string value)
        {
            value = new string(value.Where(c => char.IsDigit(c)).ToArray());
            if (int.TryParse(value.Substring(0, 4), out int monthYear) && int.TryParse(value.Substring(4, 2), out int month))
            {
                return new DateTime(monthYear, month, 1, 0, 0, 0, DateTimeKind.Utc);
            }
            throw new ArgumentException("Invalid value for Monthly TimeScaleType.");
        }

        /// <summary>
        /// Parses the value from the dataset and returns a DateTime object representing Weekly
        /// </summary>
        /// <param name="value"></param>
        /// <returns>A DateTime object</returns>
        /// <exception cref="ArgumentException"></exception>
        private static DateTime ParseWeekly(string value)
        {
            value = new string(value.Where(c => char.IsDigit(c)).ToArray());
            if (int.TryParse(value.Substring(0, 4), out int weekYear) && int.TryParse(value.Substring(4), out int week))
            {
                DateTime jan1 = new DateTime(weekYear, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                DateTime firstThursday = jan1.AddDays((DayOfWeek.Thursday + 7 - jan1.DayOfWeek) % 7);
                DateTime firstWeekStart = firstThursday.AddDays(-(int)firstThursday.DayOfWeek + (int)DayOfWeek.Monday);
                return firstWeekStart.AddDays((week - 1) * 7);
            }
            throw new ArgumentException("Invalid value for Weekly TimeScaleType.");
        }


        /// <summary>
        /// Returns the point in the matrix based on which coordinate is supplied. This is based on standard row-major order algorithm.
        /// https://en.wikipedia.org/wiki/Row-_and_column-major_order
        /// </summary>
        /// <param name="index"></param>
        /// <param name="variableValueCounts"></param>
        /// <returns>Returns the position in the data matrix</returns>
        static int GetDataIndex(int[] index, int[] variableValueCounts)
        {
            int dataIndex = 0;
            int multiplier = 1;

            for (int i = index.Length - 1; i >= 0; i--)
            {
                if (i < variableValueCounts.Length - 1) // Ensure multiplier equals product of dimensions to the right
                {
                    multiplier *= variableValueCounts[i + 1];
                }

                dataIndex += index[i] * multiplier;
            }

            return dataIndex;
        }


        /// <summary>
        /// Rearranges the values in the PXModel based on the variable descriptions.
        /// The method does not modify the model passed in; the pivot operation
        /// returns a copy when reordering is needed.
        /// </summary>
        /// <param name="model">The PXModel to be rearranged.</param>
        /// <returns>The rearranged PXModel.</returns>
        private static PXModel RearrangeValues(PXModel model)
        {
            var pivotDescriptions = model.Meta.Variables
                .Where(col => !col.IsContentVariable)
                .Select(contentCol => new PivotDescription(contentCol.Name, PlacementType.Stub))
                .ToList();

            if (model.Meta.ContentVariable != null)
            {
                pivotDescriptions.Add(new PivotDescription(model.Meta.ContentVariable.Name, PlacementType.Heading));
            }
            // When the model has no content variable, every variable is pivoted to
            // the stub. The synthetic single-value content column is then created
            // locally by CreateVariableList, without touching the caller's metadata.

            return new Pivot().Execute(model, pivotDescriptions.ToArray());
        }


        /// <summary>
        /// Returns all variables of the (pivoted) model. When the model has no
        /// content variable, a synthetic single-value content variable named
        /// "value" is appended so the table still gets its value/value_symbol
        /// columns. The caller's model metadata is never modified.
        /// </summary>
        /// <param name="model">The pivoted PXModel.</param>
        /// <returns>The variables to build the table from.</returns>
        private static Variable[] CreateVariableList(PXModel model)
        {
            var variables = new List<Variable>(model.Meta.Variables);

            if (model.Meta.ContentVariable == null)
            {
                // There is no explicit content in a lot of PX Files. Let's fake one
                // locally instead of modifying the caller's metadata.
                var virtualContent = new Variable("value", PlacementType.Heading)
                {
                    IsContentVariable = true,
                    Elimination = false
                };

                var virtualContentValue = new Value();
                // Instead of using ContentsCode/ContentsValue. "value" is simpler.
                virtualContentValue.Value = model.Meta.Contents;
                virtualContent.Values.Add(virtualContentValue);

                variables.Add(virtualContent);
            }

            return variables.ToArray();
        }


        /// <summary>
        /// Reads the flattened data matrix of the model.
        /// </summary>
        /// <param name="model">The pivoted PXModel.</param>
        /// <returns>An array containing all data elements in row-major order.</returns>
        private static double[] ReadData(PXModel model)
        {
            int matrixSize = model.Data.MatrixColumnCount * model.Data.MatrixRowCount;
            double[] data = new double[matrixSize];

            for (int m = 0; m < matrixSize; m++)
            {
                data[m] = model.Data.ReadElement(m);
            }

            return data;
        }


        /// <summary>
        /// Computes the total number of output rows. Multi-valued content
        /// variables count as one dimension (one row per combination of the
        /// other variables), since each of their values becomes its own column.
        /// </summary>
        /// <param name="variableValueCounts">An array of integers representing the counts of values for each variable.</param>
        /// <param name="isContentMulti">A mask indicating which variables are multi-valued content variables.</param>
        /// <returns>The total number of rows.</returns>
        private static int ComputeRowCount(int[] variableValueCounts, bool[] isContentMulti)
        {
            int totalDataPoints = 1;

            for (int i = variableValueCounts.Length - 1; i >= 0; i--)
            {
                int effectiveCount = (isContentMulti != null && i < isContentMulti.Length && isContentMulti[i])
                    ? 1
                    : variableValueCounts[i];
                totalDataPoints *= effectiveCount;
            }

            return totalDataPoints;
        }


        /// <summary>
        /// Computes the multi-dimensional variable index for a linear row number.
        /// </summary>
        /// <param name="linearIndex">The linear row number.</param>
        /// <returns>An index array with one coordinate per variable.</returns>
        private int[] ComputeRowIndex(int linearIndex)
        {
            int[] indices = new int[this.variables.Length];

            int tempIndex = linearIndex;
            for (int variableIndex = 0; variableIndex < this.variables.Length; variableIndex++)
            {
                // For multi-valued content variables the effective count is 1, so
                // this yields 0; each of their values is emitted as its own column.
                int effectiveCount = this.isContentMulti[variableIndex] ? 1 : this.variableValueCounts[variableIndex];
                indices[variableIndex] = tempIndex % effectiveCount;
                tempIndex /= effectiveCount;
            }

            return indices;
        }
    }
}
