using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CarrotBacktesting.NET.Abstraction.Data;
using Parquet.Schema;
using Sylvan.Data.Csv;

namespace CarrotBacktesting.NET.Data
{
    /// <summary>
    /// 静态维表数据源工厂。
    /// 根据存储格式（CSV/Parquet）加载物理数据并构建 IFieldTable 实例。
    /// </summary>
    public static class FieldSourceFactory
    {
        /// <summary>
        /// 基于不可变元数据与统一调度器构建静态维表。
        /// </summary>
        public static IFieldTable Create(
            TableMetadata metadata,
            IStorageResolver resolver,
            string? keyColumn = null,
            IReadOnlySet<string>? requiredFields = null)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(resolver);

            var files = resolver.ResolvePhysicalFiles(metadata);
            var fieldNames = metadata.FieldNames;
            string effectiveKeyCol = ResolveKeyColumn(fieldNames, keyColumn);

            IReadOnlySet<string> effectiveRequiredFields = DefaultDataColumns.ResolveRequiredFields(
                requiredFields,
                DefaultDataColumns.DefaultRequiredFieldTableFields);

            var data = new Dictionary<string, List<DataRow>>(StringComparer.OrdinalIgnoreCase);
            var ordinals = fieldNames.Select((f, idx) => (f, idx))
                .ToDictionary(x => x.f, x => x.idx, StringComparer.OrdinalIgnoreCase);

            if (metadata.Format == StorageFormat.Csv)
            {
                LoadCsv(files, effectiveKeyCol, fieldNames, ordinals, data, effectiveRequiredFields);
            }
            else if (metadata.Format == StorageFormat.Parquet)
            {
                LoadParquet(files, effectiveKeyCol, fieldNames, ordinals, data, effectiveRequiredFields);
            }
            else
            {
                throw new NotSupportedException($"Unsupported field table storage format: '{metadata.Format}' for table '{metadata.TableId}'.");
            }

            return new FieldTable(metadata.TableId, fieldNames, data);
        }

        /// <summary>
        /// 基于存储调度门面加载并构建静态维表（工厂层自动解构依赖）。
        /// </summary>
        public static IFieldTable Create(
            IStorageResolver resolver,
            string tableId,
            string? keyColumn = null,
            IReadOnlySet<string>? requiredFields = null)
        {
            ArgumentNullException.ThrowIfNull(resolver);
            ArgumentException.ThrowIfNullOrWhiteSpace(tableId);

            var metadata = resolver.GetMetadata(tableId);
            return Create(metadata, resolver, keyColumn, requiredFields);
        }

        /// <summary>
        /// 基于单个数据挂载目录快速构建静态维表。
        /// </summary>
        public static IFieldTable Create(
            string mount,
            string tableId,
            string? keyColumn = null,
            IReadOnlySet<string>? requiredFields = null)
        {
            return Create(new StorageResolver(mount), tableId, keyColumn, requiredFields);
        }

        /// <summary>
        /// 基于多数据挂载目录快速构建静态维表。
        /// </summary>
        public static IFieldTable Create(
            IEnumerable<string> mounts,
            string tableId,
            string? keyColumn = null,
            IReadOnlySet<string>? requiredFields = null)
        {
            return Create(new StorageResolver(mounts), tableId, keyColumn, requiredFields);
        }

        private static string ResolveKeyColumn(IReadOnlyList<string> fields, string? specified)
        {
            if (!string.IsNullOrWhiteSpace(specified))
            {
                var match = fields.FirstOrDefault(f => f.Equals(specified, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
                throw new KeyNotFoundException($"Specified key column '{specified}' not found in table schema.");
            }

            var symbolCol = fields.FirstOrDefault(f => DefaultDataColumns.SymbolCandidates.Any(c => c.Equals(f, StringComparison.OrdinalIgnoreCase)));
            return symbolCol ?? (fields.Count > 0 ? fields[0] : "key");
        }

        private static void LoadCsv(
            IReadOnlyList<string> files,
            string keyCol,
            IReadOnlyList<string> fieldNames,
            Dictionary<string, int> ordinals,
            Dictionary<string, List<DataRow>> data,
            IReadOnlySet<string> requiredFields)
        {
            var allowNullFlags = fieldNames
                .Select(f => DefaultDataColumns.IsNullAllowed(f, requiredFields))
                .ToArray();

            foreach (var filePath in files)
            {
                if (!File.Exists(filePath)) continue;

                using var reader = CsvDataReader.Create(filePath);
                var colMap = reader.GetOrdinalMap();
                if (!colMap.TryGetValue(keyCol, out int keyIdx))
                {
                    throw new InvalidOperationException(
                        $"Key column '{keyCol}' not found in CSV file '{filePath}'. Available columns: [{string.Join(", ", colMap.Keys)}]");
                }

                var colIndices = fieldNames.Select(f => colMap.TryGetValue(f, out int idx) ? idx : -1).ToArray();

                bool keyRequired = !DefaultDataColumns.IsNullAllowed(keyCol, requiredFields);
                int rowIdx = 0;
                while (reader.Read())
                {
                    bool keyIsNull = reader.IsDBNull(keyIdx) || reader.GetFieldSpan(keyIdx).IsWhiteSpace();
                    if (keyIsNull)
                    {
                        if (keyRequired)
                        {
                            throw DefaultDataColumns.CreateRequiredCsvNullException(filePath, keyCol, rowIdx);
                        }
                        rowIdx++;
                        continue;
                    }
                    string key = reader.GetString(keyIdx);

                    var values = new string[fieldNames.Count];
                    for (int i = 0; i < fieldNames.Count; i++)
                    {
                        int cIdx = colIndices[i];
                        bool isNull = cIdx < 0 || reader.IsDBNull(cIdx) || reader.GetFieldSpan(cIdx).IsWhiteSpace();
                        if (isNull && !allowNullFlags[i] && cIdx >= 0)
                        {
                            throw DefaultDataColumns.CreateRequiredCsvNullException(filePath, fieldNames[i], rowIdx);
                        }
                        values[i] = !isNull ? reader.GetString(cIdx) : "";
                    }
                    rowIdx++;

                    var row = new DataRow(key, values, ordinals);

                    if (!data.TryGetValue(key, out var list))
                    {
                        list = new List<DataRow>();
                        data[key] = list;
                    }
                    list.Add(row);
                }
            }
        }

        private static void LoadParquet(
            IReadOnlyList<string> files,
            string keyCol,
            IReadOnlyList<string> fieldNames,
            Dictionary<string, int> ordinals,
            Dictionary<string, List<DataRow>> data,
            IReadOnlySet<string>? requiredFields = null)
        {
            foreach (var filePath in files)
            {
                if (!File.Exists(filePath)) continue;

                using var fs = File.OpenRead(filePath);
                var reader = ParquetReaderExtensions.OpenParquetReaderSync(fs);
                try
                {
                    var dataFields = reader.Schema.GetDataFields();
                    var keyField = reader.Schema.FindDataFieldIgnoreCase(keyCol);
                    if (keyField == null)
                    {
                        throw new InvalidOperationException(
                            $"Key column '{keyCol}' not found in Parquet schema of '{filePath}'.");
                    }

                    var valueFields = fieldNames.Select(name =>
                        dataFields.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ).ToArray();

                    for (int g = 0; g < reader.RowGroupCount; g++)
                    {
                        using var groupReader = reader.OpenRowGroupReader(g);
                        int rowCount = (int)groupReader.RowCount;
                        string[] keys = groupReader.ReadStringColumn(keyField, rowCount, requiredFields);

                        string?[]?[] valueArrays = new string?[fieldNames.Count][];
                        for (int v = 0; v < fieldNames.Count; v++)
                        {
                            var vf = valueFields[v];
                            valueArrays[v] = vf != null ? groupReader.ReadStringColumn(vf, rowCount, requiredFields) : null;
                        }

                        for (int r = 0; r < rowCount; r++)
                        {
                            string key = keys[r] ?? "";
                            if (string.IsNullOrWhiteSpace(key)) continue;

                            var values = new string[fieldNames.Count];
                            for (int v = 0; v < fieldNames.Count; v++)
                            {
                                var colArr = valueArrays[v];
                                values[v] = (colArr != null && r < colArr.Length) ? (colArr[r] ?? "") : "";
                            }

                            var row = new DataRow(key, values, ordinals);

                            if (!data.TryGetValue(key, out var list))
                            {
                                list = new List<DataRow>();
                                data[key] = list;
                            }
                            list.Add(row);
                        }
                    }
                }
                finally
                {
                    reader.DisposeSync();
                }
            }
        }
    }
}
