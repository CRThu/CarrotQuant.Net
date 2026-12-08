using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using CarrotBacktesting.NET.Abstraction.Data;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace CarrotBacktesting.NET.Data
{
    /// <summary>
    /// Parquet 格式的纵向序列市场数据源实现（流式无常驻文件池）。
    /// 继承自 <see cref="TimeseriesSourceBase"/>：构造期流式扫描索引后立即释放文件句柄与内存；
    /// 读取期按时间区间与标的范围精确打开命中的物理文件，内存峰值恒定为单文件单 RowGroup 级别。
    /// </summary>
    public class ParquetTimeseriesSource : TimeseriesSourceBase
    {
        private readonly List<ParquetFileIndex> _fileIndices = new();
        private readonly IReadOnlySet<string> _requiredFields;

        /// <summary>
        /// 核心构造函数，接收不可变表元数据、统一调度器及非空必填字段清单。
        /// </summary>
        public ParquetTimeseriesSource(
            TableMetadata metadata,
            IStorageResolver resolver,
            MarketTime? startDate = null,
            MarketTime? endDate = null,
            string? timeZone = null,
            IReadOnlySet<string>? requiredFields = null)
            : base(metadata, resolver, startDate, endDate, timeZone)
        {
            _requiredFields = DefaultDataColumns.ResolveRequiredFields(
                requiredFields,
                DefaultDataColumns.DefaultRequiredTimeseriesFields);

            var symbolSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dateSet = new HashSet<MarketTime>();

            var parquetFiles = _resolver.ResolvePhysicalFiles(_metadata, null, _startDate, _endDate);
            foreach (var file in parquetFiles)
            {
                if (!File.Exists(file)) continue;

                var fileIdx = BuildFileIndex(file, _sourceTimeZone, _requiredFields, _metadata.TableId, symbolSet, dateSet);
                _fileIndices.Add(fileIdx);
            }

            _symbols = symbolSet.OrderBy(s => s).ToList();
            _tradeDates = dateSet.OrderBy(d => d).ToList();
        }

        /// <inheritdoc />
        public override void ReadFieldRange<T>(string fieldName, int startRow, int rowCount, Span<T> destinationRowMajor)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (startRow < 0 || rowCount < 0 || startRow + rowCount > _tradeDates.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(startRow), "Requested row range is out of TradeDates boundaries.");
            }
            int width = _symbols.Count;
            if (destinationRowMajor.Length != rowCount * width)
            {
                throw new ArgumentException($"Destination length ({destinationRowMajor.Length}) must equal rowCount * width ({rowCount * width}).");
            }
            if (rowCount == 0 || width == 0) return;

            destinationRowMajor.Fill(MarketDataAligner.GetNaNValue<T>());

            MarketTime minDate = _tradeDates[startRow];
            MarketTime maxDate = _tradeDates[startRow + rowCount - 1];

            foreach (var fileIdx in _fileIndices)
            {
                if (fileIdx.RowCount == 0 || fileIdx.MaxDate < minDate || fileIdx.MinDate > maxDate)
                {
                    continue;
                }

                using var fs = File.OpenRead(fileIdx.FilePath);
                var reader = ParquetReaderExtensions.OpenParquetReaderSync(fs);
                try
                {
                    var symField = reader.Schema.FindDataFieldIgnoreCase(DefaultDataColumns.SymbolCandidates)
                        ?? throw new InvalidOperationException($"Required symbol column not found in {fileIdx.FilePath}");
                    var dtField = reader.Schema.FindDataFieldIgnoreCase(DefaultDataColumns.TimeCandidates)
                        ?? throw new InvalidOperationException($"Required datetime column not found in {fileIdx.FilePath}");
                    var targetField = reader.Schema.GetDataFields()
                        .FirstOrDefault(f => f.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"Field '{fieldName}' not found in the Parquet schema.");

                    for (int g = 0; g < reader.RowGroupCount; g++)
                    {
                        using var groupReader = reader.OpenRowGroupReader(g);
                        int groupRows = (int)groupReader.RowCount;
                        var symData = (ReadOnlyMemory<char>[])ReadColumnFromGroup(groupReader, symField, _requiredFields);
                        var dtData = groupReader.ReadTimeColumn(dtField, groupRows, _sourceTimeZone, _requiredFields);
                        Array valData = ReadColumnFromGroup(groupReader, targetField, _requiredFields);

                        int lastSymCol = -1;
                        ReadOnlyMemory<char> lastSymMem = ReadOnlyMemory<char>.Empty;

                        for (int r = 0; r < groupRows; r++)
                        {
                            MarketTime dt = dtData[r];
                            if (dt < minDate || dt > maxDate) continue;

                            int globalRow = GetDateIndex(dt);
                            if (globalRow < startRow || globalRow >= startRow + rowCount) continue;

                            var symMem = symData[r];
                            int colIdx;
                            if (lastSymCol >= 0 && symMem.Span.SequenceEqual(lastSymMem.Span))
                            {
                                colIdx = lastSymCol;
                            }
                            else
                            {
                                colIdx = GetSymbolIndex(symMem.ToString());
                                lastSymCol = colIdx;
                                lastSymMem = symMem;
                            }

                            if (colIdx >= 0)
                            {
                                destinationRowMajor[(globalRow - startRow) * width + colIdx] = ConvertArrayValue<T>(valData, r);
                            }
                        }
                    }
                }
                finally
                {
                    reader.DisposeSync();
                }
            }
        }

        /// <inheritdoc />
        protected override int ReadRawSeriesFromFile<T>(
            string symbol,
            string fieldName,
            MarketTime minDate,
            MarketTime maxDate,
            ref MarketTime[] rawDates,
            ref T[] rawValues)
        {
            int count = 0;

            foreach (var fileIdx in _fileIndices)
            {
                if (fileIdx.RowCount == 0 || fileIdx.MaxDate < minDate || fileIdx.MinDate > maxDate)
                {
                    continue;
                }

                if (!fileIdx.StockRanges.TryGetValue(symbol, out var range))
                {
                    continue; // 无个股数据或停牌
                }

                int rangeStart = range.StartRow;
                int rangeEnd = range.StartRow + range.RowCount;

                using var fs = File.OpenRead(fileIdx.FilePath);
                var reader = ParquetReaderExtensions.OpenParquetReaderSync(fs);
                try
                {
                    var dtField = reader.Schema.FindDataFieldIgnoreCase(DefaultDataColumns.TimeCandidates)
                        ?? throw new InvalidOperationException($"Required datetime column not found in {fileIdx.FilePath}");
                    var targetField = reader.Schema.GetDataFields()
                        .FirstOrDefault(f => f.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"Field '{fieldName}' not found in the Parquet schema.");

                    int groupBaseRow = 0;
                    for (int g = 0; g < reader.RowGroupCount; g++)
                    {
                        using var groupReader = reader.OpenRowGroupReader(g);
                        int groupRows = (int)groupReader.RowCount;
                        int groupEnd = groupBaseRow + groupRows;

                        if (groupEnd <= rangeStart)
                        {
                            groupBaseRow = groupEnd;
                            continue;
                        }
                        if (groupBaseRow >= rangeEnd)
                        {
                            break;
                        }

                        var dtData = groupReader.ReadTimeColumn(dtField, groupRows, _sourceTimeZone, _requiredFields);
                        Array valData = ReadColumnFromGroup(groupReader, targetField, _requiredFields);

                        int localStart = Math.Max(0, rangeStart - groupBaseRow);
                        int localEnd = Math.Min(groupRows, rangeEnd - groupBaseRow);

                        for (int r = localStart; r < localEnd; r++)
                        {
                            EnsureCapacity(ref rawDates, ref rawValues, count);
                            rawDates[count] = dtData[r];
                            rawValues[count] = ConvertArrayValue<T>(valData, r);
                            count++;
                        }

                        groupBaseRow = groupEnd;
                    }
                }
                finally
                {
                    reader.DisposeSync();
                }
            }

            return count;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _fileIndices.Clear();
            }
            base.Dispose(disposing);
        }

        #region Streaming Index Builder & Low-Level Helpers

        private static ParquetFileIndex BuildFileIndex(
            string filePath,
            TimeZoneInfo? sourceTimeZone,
            IReadOnlySet<string> requiredFields,
            string? tableId,
            HashSet<string> globalSymbols,
            HashSet<MarketTime> globalDates)
        {
            var stockRanges = new Dictionary<string, (int StartRow, int RowCount)>(StringComparer.OrdinalIgnoreCase);
            MarketTime minDate = MarketTime.MaxValue;
            MarketTime maxDate = MarketTime.MinValue;
            int totalRows = 0;

            using var fs = File.OpenRead(filePath);
            var reader = ParquetReaderExtensions.OpenParquetReaderSync(fs);
            try
            {
                var symField = reader.Schema.FindDataFieldIgnoreCase(DefaultDataColumns.SymbolCandidates)
                    ?? throw new InvalidOperationException($"Required symbol column not found in {filePath}");
                var dtField = reader.Schema.FindDataFieldIgnoreCase(DefaultDataColumns.TimeCandidates)
                    ?? throw new InvalidOperationException($"Required datetime column not found in {filePath}");

                var symPool = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var symLookup = symPool.GetAlternateLookup<ReadOnlySpan<char>>();

                string? currentSym = null;
                ReadOnlyMemory<char> currentSymMem = ReadOnlyMemory<char>.Empty;
                int currentBlockStart = 0;
                int currentRow = 0;

                for (int i = 0; i < reader.RowGroupCount; i++)
                {
                    using var groupReader = reader.OpenRowGroupReader(i);
                    int groupRows = (int)groupReader.RowCount;

                    var symData = ReadColumnFromGroup(groupReader, symField, requiredFields);
                    if (symData is ReadOnlyMemory<char>[] romArr)
                    {
                        for (int r = 0; r < romArr.Length; r++)
                        {
                            var m = romArr[r];
                            if (currentSym != null && m.Span.SequenceEqual(currentSymMem.Span))
                            {
                                // 连续相同标的，延续当前块计数
                            }
                            else
                            {
                                if (currentSym != null)
                                {
                                    stockRanges[currentSym] = (currentBlockStart, currentRow - currentBlockStart);
                                }

                                if (symLookup.Contains(m.Span))
                                {
                                    string symName = m.ToString();
                                    string tableInfo = !string.IsNullOrEmpty(tableId) ? $"'{tableId}' " : "";
                                    throw new InvalidDataException(
                                        $"Parquet 时序数据表 {tableInfo}(文件: '{filePath}') 检测到标的 '{symName}' 存在非连续交错存储 (Interleaved)。" +
                                        $"时序引擎底层二维矩阵 ChunkMatrix2D 契约要求物理数据必须按标的聚集聚簇存储 (Clustered by Symbol)。" +
                                        $"请在上游 ETL 脚本中补充执行: df.sort_values(['symbol', 'datetime']).to_parquet(...)");
                                }

                                currentSym = m.ToString();
                                symLookup.Add(currentSym);
                                globalSymbols.Add(currentSym);
                                currentSymMem = m;
                                currentBlockStart = currentRow;
                            }
                            currentRow++;
                        }
                    }
                    else
                    {
                        throw new InvalidDataException($"Required symbol column '{symField.Name}' in '{filePath}' has unexpected CLR type '{symData.GetType().Name}'.");
                    }

                    MarketTime[] dtData = groupReader.ReadTimeColumn(dtField, groupRows, sourceTimeZone, requiredFields);
                    for (int r = 0; r < dtData.Length; r++)
                    {
                        MarketTime dt = dtData[r];
                        globalDates.Add(dt);
                        if (dt < minDate) minDate = dt;
                        if (dt > maxDate) maxDate = dt;
                    }
                }

                if (currentSym != null && currentRow > currentBlockStart)
                {
                    stockRanges[currentSym] = (currentBlockStart, currentRow - currentBlockStart);
                }

                totalRows = currentRow;
            }
            finally
            {
                reader.DisposeSync();
            }

            return new ParquetFileIndex(filePath, totalRows, minDate, maxDate, stockRanges);
        }

        private static Array ReadColumnFromGroup(ParquetRowGroupReader groupReader, DataField dataField, IReadOnlySet<string>? requiredFields = null)
        {
            int rowCount = (int)groupReader.RowCount;
            Type readType = dataField.ClrType;
            Array buffer = Array.CreateInstance(readType, rowCount);
            bool isAllowedNull = DefaultDataColumns.IsNullAllowed(dataField.Name, requiredFields);

            if (readType == typeof(ReadOnlyMemory<char>))
            {
                int[] defLevels = new int[rowCount];
                var memBuf = (ReadOnlyMemory<char>[])buffer;
                if (!dataField.IsNullable)
                {
                    groupReader.ReadRawSync(dataField, memBuf, defLevels);
                }
                else
                {
                    var packed = new ReadOnlyMemory<char>[rowCount];
                    groupReader.ReadRawSync(dataField, packed, defLevels);
                    int valIdx = 0;
                    int nullCount = 0;
                    List<int>? badIndices = null;
                    for (int i = 0; i < rowCount; i++)
                    {
                        if (defLevels[i] > 0)
                        {
                            memBuf[i] = packed[valIdx++];
                        }
                        else
                        {
                            nullCount++;
                            if (badIndices == null) badIndices = new List<int>(5);
                            if (badIndices.Count < 5) badIndices.Add(i);
                            memBuf[i] = ReadOnlyMemory<char>.Empty;
                        }
                    }

                    if (nullCount > 0 && !isAllowedNull)
                    {
                        ThrowNullException(dataField.Name, nullCount, rowCount, badIndices!);
                    }
                }
            }
            else
            {
                int[] defLevels = new int[rowCount];
                if (readType == typeof(double)) ReadColumnRawTyped<double>(groupReader, dataField, (double[])buffer, defLevels, double.NaN, isAllowedNull);
                else if (readType == typeof(float)) ReadColumnRawTyped<float>(groupReader, dataField, (float[])buffer, defLevels, float.NaN, isAllowedNull);
                else if (readType == typeof(long)) ReadColumnRawTyped<long>(groupReader, dataField, (long[])buffer, defLevels, MarketDataAligner.GetNaNValue<long>(), isAllowedNull);
                else if (readType == typeof(int)) ReadColumnRawTyped<int>(groupReader, dataField, (int[])buffer, defLevels, MarketDataAligner.GetNaNValue<int>(), isAllowedNull);
                else if (readType == typeof(bool)) ReadColumnRawTyped<bool>(groupReader, dataField, (bool[])buffer, defLevels, false, isAllowedNull);
                else if (readType == typeof(DateTime))
                {
                    var dtBuf = (DateTime[])buffer;
                    if (!dataField.IsNullable)
                    {
                        groupReader.ReadRawSync(dataField, dtBuf, defLevels);
                    }
                    else
                    {
                        var packed = new DateTime[rowCount];
                        groupReader.ReadRawSync(dataField, packed, defLevels);
                        int valIdx = 0;
                        int nullCount = 0;
                        List<int>? badIndices = null;
                        for (int i = 0; i < rowCount; i++)
                        {
                            if (defLevels[i] > 0) dtBuf[i] = packed[valIdx++];
                            else
                            {
                                nullCount++;
                                if (badIndices == null) badIndices = new List<int>(5);
                                if (badIndices.Count < 5) badIndices.Add(i);
                                dtBuf[i] = DateTime.MinValue;
                            }
                        }
                        if (nullCount > 0 && !isAllowedNull) ThrowNullException(dataField.Name, nullCount, rowCount, badIndices!);
                    }
                }
                else if (readType == typeof(DateTimeOffset))
                {
                    var dtoBuf = (DateTimeOffset[])buffer;
                    if (!dataField.IsNullable)
                    {
                        groupReader.ReadRawSync(dataField, dtoBuf, defLevels);
                    }
                    else
                    {
                        var packed = new DateTimeOffset[rowCount];
                        groupReader.ReadRawSync(dataField, packed, defLevels);
                        int valIdx = 0;
                        int nullCount = 0;
                        List<int>? badIndices = null;
                        for (int i = 0; i < rowCount; i++)
                        {
                            if (defLevels[i] > 0) dtoBuf[i] = packed[valIdx++];
                            else
                            {
                                nullCount++;
                                if (badIndices == null) badIndices = new List<int>(5);
                                if (badIndices.Count < 5) badIndices.Add(i);
                                dtoBuf[i] = DateTimeOffset.MinValue;
                            }
                        }
                        if (nullCount > 0 && !isAllowedNull) ThrowNullException(dataField.Name, nullCount, rowCount, badIndices!);
                    }
                }
                else
                {
                    throw new NotSupportedException($"Type {readType} is not supported by the optimized Parquet loader.");
                }
            }

            return buffer;
        }

        private static void ReadColumnRawTyped<T>(
            ParquetRowGroupReader groupReader,
            DataField field,
            T[] buffer,
            int[] defLevels,
            T defaultValue,
            bool isAllowedNull)
            where T : unmanaged
        {
            if (!field.IsNullable)
            {
                groupReader.ReadRawSync(field, buffer, defLevels);
                return;
            }

            T[] packed = ArrayPool<T>.Shared.Rent(buffer.Length);
            try
            {
                groupReader.ReadRawSync(field, packed, defLevels);
                int valIdx = 0;
                int nullCount = 0;
                List<int>? badIndices = null;
                for (int i = 0; i < buffer.Length; i++)
                {
                    if (defLevels[i] > 0)
                    {
                        buffer[i] = packed[valIdx++];
                    }
                    else
                    {
                        nullCount++;
                        if (badIndices == null) badIndices = new List<int>(5);
                        if (badIndices.Count < 5) badIndices.Add(i);
                        buffer[i] = defaultValue;
                    }
                }

                if (nullCount > 0 && !isAllowedNull)
                {
                    ThrowNullException(field.Name, nullCount, buffer.Length, badIndices!);
                }
            }
            finally
            {
                ArrayPool<T>.Shared.Return(packed);
            }
        }

        private static void ThrowNullException(string fieldName, int nullCount, int rowCount, List<int> badIndices)
        {
            throw DefaultDataColumns.CreateRequiredNullException(fieldName, nullCount, rowCount, badIndices);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static T ConvertArrayValue<T>(Array arr, int index) where T : unmanaged
        {
            if (arr is T[] directArr)
            {
                return directArr[index];
            }

            if (arr is double[] dArr)
            {
                double d = dArr[index];
                if (typeof(T) == typeof(double)) return Unsafe.As<double, T>(ref d);
                if (typeof(T) == typeof(float)) { float f = (float)d; return Unsafe.As<float, T>(ref f); }
                if (typeof(T) == typeof(long)) { long l = (long)d; return Unsafe.As<long, T>(ref l); }
                if (typeof(T) == typeof(int)) { int i = (int)d; return Unsafe.As<int, T>(ref i); }
            }
            else if (arr is float[] fArr)
            {
                float f = fArr[index];
                if (typeof(T) == typeof(float)) return Unsafe.As<float, T>(ref f);
                if (typeof(T) == typeof(double)) { double d = f; return Unsafe.As<double, T>(ref d); }
                if (typeof(T) == typeof(long)) { long l = (long)f; return Unsafe.As<long, T>(ref l); }
                if (typeof(T) == typeof(int)) { int i = (int)f; return Unsafe.As<int, T>(ref i); }
            }
            else if (arr is long[] lArr)
            {
                long l = lArr[index];
                if (typeof(T) == typeof(long)) return Unsafe.As<long, T>(ref l);
                if (typeof(T) == typeof(double)) { double d = l; return Unsafe.As<double, T>(ref d); }
                if (typeof(T) == typeof(float)) { float f = l; return Unsafe.As<float, T>(ref f); }
                if (typeof(T) == typeof(int)) { int i = (int)l; return Unsafe.As<int, T>(ref i); }
            }
            else if (arr is int[] iArr)
            {
                int i = iArr[index];
                if (typeof(T) == typeof(int)) return Unsafe.As<int, T>(ref i);
                if (typeof(T) == typeof(double)) { double d = i; return Unsafe.As<double, T>(ref d); }
                if (typeof(T) == typeof(float)) { float f = i; return Unsafe.As<float, T>(ref f); }
                if (typeof(T) == typeof(long)) { long l = i; return Unsafe.As<long, T>(ref l); }
            }

            return default;
        }

        private sealed class ParquetFileIndex
        {
            public string FilePath { get; }
            public int RowCount { get; }
            public MarketTime MinDate { get; }
            public MarketTime MaxDate { get; }
            public Dictionary<string, (int StartRow, int RowCount)> StockRanges { get; }

            public ParquetFileIndex(
                string filePath,
                int rowCount,
                MarketTime minDate,
                MarketTime maxDate,
                Dictionary<string, (int StartRow, int RowCount)> stockRanges)
            {
                FilePath = filePath;
                RowCount = rowCount;
                MinDate = minDate;
                MaxDate = maxDate;
                StockRanges = stockRanges;
            }
        }

        #endregion
    }
}
