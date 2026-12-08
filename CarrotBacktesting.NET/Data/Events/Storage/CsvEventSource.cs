using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CarrotBacktesting.NET.Abstraction.Data;
using Sylvan.Data.Csv;

namespace CarrotBacktesting.NET.Data
{
    /// <summary>
    /// CSV 格式事件数据源驱动。
    /// 基于 Sylvan.Data.Csv 流式读取数据并构建 IEventTable 实例，实例不持久持有调度器。
    /// </summary>
    public class CsvEventSource : IEventSource
    {
        /// <summary>
        /// 基于元数据与统一调度器加载事件表。
        /// </summary>
        public IEventTable LoadTable(
            TableMetadata metadata,
            IStorageResolver resolver,
            MarketTime? startDate = null,
            MarketTime? endDate = null,
            IReadOnlySet<string>? requiredFields = null)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(resolver);

            var fieldNames = metadata.FieldNames;
            var valueColumns = fieldNames.Where(f => !EntityMapper.ReservedEventKeys.Contains(f)).ToList();
            var ordinals = valueColumns.Select((f, idx) => (f, idx))
                .ToDictionary(x => x.f, x => x.idx, StringComparer.OrdinalIgnoreCase);

            IReadOnlySet<string> effectiveRequiredFields = DefaultDataColumns.ResolveRequiredFields(
                requiredFields,
                DefaultDataColumns.DefaultRequiredEventFields);
            var allowNullFlags = valueColumns
                .Select(c => DefaultDataColumns.IsNullAllowed(c, effectiveRequiredFields))
                .ToArray();

            var files = resolver.ResolvePhysicalFiles(metadata, null, startDate, endDate);
            var data = new Dictionary<MarketTime, Dictionary<string, List<DataRow>>>();
            var globalEvents = new Dictionary<MarketTime, List<DataRow>>();

            foreach (var filePath in files)
            {
                if (!File.Exists(filePath)) continue;

                using var reader = CsvDataReader.Create(filePath);
                int symIdx = reader.FindColumn(DefaultDataColumns.SymbolCandidates);
                // 分别定位 datetime/date 列与 timestamp 列，确保双列共存且 timestamp 局部缺失时可安全回退至 datetime/date
                int dtIdx = reader.FindColumn(DefaultDataColumns.DateTime, DefaultDataColumns.Date);
                int tsIdx = reader.FindColumn(DefaultDataColumns.Timestamp);
                var valueColIndices = valueColumns.Select(v => reader.FindColumn(v)).ToArray();

                bool symbolRequired = symIdx >= 0 && !DefaultDataColumns.IsNullAllowed(DefaultDataColumns.Symbol, effectiveRequiredFields);
                bool timeRequired = (tsIdx >= 0 || dtIdx >= 0) &&
                    (!DefaultDataColumns.IsNullAllowed(DefaultDataColumns.Timestamp, effectiveRequiredFields) ||
                     !DefaultDataColumns.IsNullAllowed(DefaultDataColumns.DateTime, effectiveRequiredFields) ||
                     !DefaultDataColumns.IsNullAllowed(DefaultDataColumns.Date, effectiveRequiredFields));
                int rowIdx = 0;
                while (reader.Read())
                {
                    bool symIsNull = symIdx < 0 || reader.IsDBNull(symIdx) || reader.GetFieldSpan(symIdx).IsWhiteSpace();
                    if (symIsNull && symbolRequired)
                    {
                        throw DefaultDataColumns.CreateRequiredCsvNullException(filePath, DefaultDataColumns.Symbol, rowIdx);
                    }
                    string symbol = !symIsNull ? reader.GetString(symIdx) : "";

                    MarketTime date = reader.ParseTime(dtIdx, tsIdx);
                    if (date == MarketTime.MinValue && timeRequired)
                    {
                        throw DefaultDataColumns.CreateRequiredCsvNullException(filePath, tsIdx >= 0 ? DefaultDataColumns.Timestamp : DefaultDataColumns.DateTime, rowIdx);
                    }

                    var values = new string[valueColumns.Count];
                    for (int i = 0; i < valueColumns.Count; i++)
                    {
                        int colIdx = valueColIndices[i];
                        bool isNull = colIdx < 0 || reader.IsDBNull(colIdx) || reader.GetFieldSpan(colIdx).IsWhiteSpace();
                        if (isNull && !allowNullFlags[i] && colIdx >= 0)
                        {
                            throw DefaultDataColumns.CreateRequiredCsvNullException(filePath, valueColumns[i], rowIdx);
                        }
                        values[i] = !isNull ? reader.GetString(colIdx) : "";
                    }
                    rowIdx++;

                    var row = new DataRow(symbol, date, values, ordinals);

                    if (string.IsNullOrEmpty(symbol))
                    {
                        if (!globalEvents.TryGetValue(date, out var gList))
                        {
                            gList = new List<DataRow>();
                            globalEvents[date] = gList;
                        }
                        gList.Add(row);
                    }
                    else
                    {
                        if (!data.TryGetValue(date, out var dayDict))
                        {
                            dayDict = new Dictionary<string, List<DataRow>>(StringComparer.OrdinalIgnoreCase);
                            data[date] = dayDict;
                        }

                        if (!dayDict.TryGetValue(symbol, out var symList))
                        {
                            symList = new List<DataRow>();
                            dayDict[symbol] = symList;
                        }
                        symList.Add(row);
                    }
                }
            }

            return new EventTable(metadata.TableId, valueColumns, data, globalEvents.Count > 0 ? globalEvents : null);
        }

        /// <inheritdoc />
        public IEventTable LoadTable(
            IStorageResolver resolver,
            string tableId,
            MarketTime? startDate = null,
            MarketTime? endDate = null,
            IReadOnlySet<string>? requiredFields = null)
        {
            ArgumentNullException.ThrowIfNull(resolver);
            ArgumentException.ThrowIfNullOrWhiteSpace(tableId);

            var metadata = resolver.GetMetadata(tableId);
            return LoadTable(metadata, resolver, startDate, endDate, requiredFields);
        }
    }
}
