using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using CarrotBacktesting.NET.Abstraction.Data;

namespace CarrotBacktesting.NET.Data
{
    /// <summary>
    /// 数据区物理存储调度与元数据注册中心单一内核实现。
    /// 支持单根目录及多挂载点（Mounts）逻辑表跨区寻址、metadata.json table_id 匹配、
    /// 以及 Flat / Hive（year / month / day）多级分区目录拓扑剪枝。
    /// </summary>
    public class StorageResolver : IStorageResolver
    {
        private const string MetadataFileName = "metadata.json";
        private static readonly Regex YearRegex = new(@"^year=(\d{4})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex MonthRegex = new(@"^(?:month=)?(\d{1,2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DayRegex = new(@"^(?:day=)?(\d{1,2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly IReadOnlyList<string> _mounts;
        private readonly ConcurrentDictionary<string, string> _tableDirMap;
        private readonly ConcurrentDictionary<string, TableMetadata> _metadataCache;
        private readonly ConcurrentDictionary<string, TablePartitionTopology> _topologyCache;

        /// <inheritdoc />
        public IReadOnlyList<string> Mounts => _mounts;

        /// <summary>
        /// 挂载点构造函数（支持传入一个或多个按优先级排序的数据区根目录）。
        /// </summary>
        /// <param name="mounts">按优先级排序的挂载根目录数组</param>
        public StorageResolver(params string[] mounts)
            : this((IEnumerable<string>)mounts)
        {
        }

        /// <summary>
        /// 多挂载点构造函数，按挂载顺序建立逻辑 table_id 到物理目录的索引映射（先命中先得）。
        /// </summary>
        /// <param name="mounts">按优先级排序的挂载根目录集合</param>
        public StorageResolver(IEnumerable<string> mounts)
        {
            ArgumentNullException.ThrowIfNull(mounts);
            var normalized = mounts
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (normalized.Count == 0)
            {
                throw new ArgumentException("At least one valid storage mount directory must be provided.", nameof(mounts));
            }

            _mounts = normalized;
            _tableDirMap = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _metadataCache = new ConcurrentDictionary<string, TableMetadata>(StringComparer.OrdinalIgnoreCase);
            _topologyCache = new ConcurrentDictionary<string, TablePartitionTopology>(StringComparer.OrdinalIgnoreCase);

            IndexMounts();
        }

        /// <inheritdoc />
        public bool HasTable(string tableId)
        {
            if (string.IsNullOrWhiteSpace(tableId)) return false;
            if (_metadataCache.ContainsKey(tableId)) return true;

            string? tableDir = TryResolveTableDir(tableId);
            if (tableDir == null || !Directory.Exists(tableDir)) return false;

            string metadataPath = Path.Combine(tableDir, MetadataFileName);
            if (File.Exists(metadataPath)) return true;

            return Directory.EnumerateFileSystemEntries(tableDir).Any();
        }

        /// <inheritdoc />
        public TableMetadata GetMetadata(string tableId)
        {
            if (string.IsNullOrWhiteSpace(tableId))
            {
                throw new ArgumentException("Table ID cannot be null or empty.", nameof(tableId));
            }
            return _metadataCache.GetOrAdd(tableId, LoadTableMetadata);
        }

        /// <inheritdoc />
        public IReadOnlyList<string> ResolvePhysicalFiles(string tableId, string? symbol = null, MarketTime? startDate = null, MarketTime? endDate = null)
        {
            var metadata = GetMetadata(tableId);
            return ResolvePhysicalFiles(metadata, symbol, startDate, endDate);
        }

        /// <inheritdoc />
        public IReadOnlyList<string> ResolvePhysicalFiles(TableMetadata metadata, string? symbol = null, MarketTime? startDate = null, MarketTime? endDate = null)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            string ext = metadata.FileExtension;

            if (metadata.Layout == StorageLayout.Flat)
            {
                return ResolveLeafFiles(metadata.TableDir, ext, metadata.Partition, symbol)
                    .OrderBy(f => f)
                    .ToList();
            }

            // Hive 分区拓扑：利用缓存的 年/月/日 目录拓扑进行内存快速剪枝
            var topology = _topologyCache.GetOrAdd(metadata.TableId, _ => ScanHiveTopology(metadata.TableDir));
            var matchedFiles = new List<string>();

            foreach (var yearInfo in topology.HivePartitions)
            {
                int year = yearInfo.Year;
                if (startDate.HasValue && year < startDate.Value.Year) continue;
                if (endDate.HasValue && year > endDate.Value.Year) continue;

                if (yearInfo.Months.Count > 0)
                {
                    foreach (var monthInfo in yearInfo.Months)
                    {
                        int month = monthInfo.Month;
                        if (startDate.HasValue && year == startDate.Value.Year && month < startDate.Value.Month) continue;
                        if (endDate.HasValue && year == endDate.Value.Year && month > endDate.Value.Month) continue;

                        if (monthInfo.Days.Count > 0)
                        {
                            foreach (var dayInfo in monthInfo.Days)
                            {
                                int day = dayInfo.Day;
                                if (startDate.HasValue && year == startDate.Value.Year && month == startDate.Value.Month && day < startDate.Value.Day) continue;
                                if (endDate.HasValue && year == endDate.Value.Year && month == endDate.Value.Month && day > endDate.Value.Day) continue;

                                matchedFiles.AddRange(ResolveLeafFiles(dayInfo.DirectoryPath, ext, metadata.Partition, symbol));
                            }
                        }
                        else
                        {
                            matchedFiles.AddRange(ResolveLeafFiles(monthInfo.DirectoryPath, ext, metadata.Partition, symbol));
                        }
                    }
                }
                else
                {
                    matchedFiles.AddRange(ResolveLeafFiles(yearInfo.DirectoryPath, ext, metadata.Partition, symbol));
                }
            }

            if (matchedFiles.Count == 0) return Array.Empty<string>();
            return matchedFiles.OrderBy(f => f).ToList();
        }

        /// <summary>
        /// 清除指定表或全表的本地元数据与目录拓扑缓存（支持重新扫描挂载目录）。
        /// </summary>
        /// <param name="tableId">可选表 ID，为 null 时清空全量缓存</param>
        public void ClearCache(string? tableId = null)
        {
            if (string.IsNullOrWhiteSpace(tableId))
            {
                _metadataCache.Clear();
                _topologyCache.Clear();
                _tableDirMap.Clear();
                IndexMounts();
            }
            else
            {
                _metadataCache.TryRemove(tableId, out _);
                _topologyCache.TryRemove(tableId, out _);
                _tableDirMap.Clear();
                IndexMounts();
            }
        }

        /// <summary>
        /// 统一判定表目录是否为 Hive 分区布局（供内部分析与推断器共享，遵循 DRY 原则）。
        /// </summary>
        internal static bool IsHiveLayoutDirectory(string tableDir)
        {
            return Directory.Exists(tableDir) && Directory.EnumerateDirectories(tableDir, "year=*").Any();
        }

        /// <summary>
        /// 统一查找表目录下的首个物理样本文件（支持任意深度 Hive 目录与 Flat 目录）。
        /// </summary>
        internal static string? FindFirstSampleFile(string tableDir, bool isHive, Func<string, bool> matchesFormat)
        {
            if (!Directory.Exists(tableDir)) return null;
            var option = isHive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            return Directory.EnumerateFiles(tableDir, "*.*", option)
                .Where(f => !IsHiddenOrTempPath(f, tableDir))
                .FirstOrDefault(matchesFormat);
        }

        private void IndexMounts()
        {
            foreach (var mount in _mounts)
            {
                if (!Directory.Exists(mount)) continue;

                foreach (var dir in Directory.EnumerateDirectories(mount).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string dirName = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(dirName) || dirName.StartsWith('.') || dirName.StartsWith('_'))
                    {
                        continue;
                    }

                    string? metaTableId = TryReadMetadataModel(Path.Combine(dir, MetadataFileName))?.table_id;
                    string effectiveId = !string.IsNullOrWhiteSpace(metaTableId) ? metaTableId.Trim() : dirName;

                    // 先命中先得（First-match wins）
                    _tableDirMap.TryAdd(effectiveId, dir);
                    if (!string.Equals(effectiveId, dirName, StringComparison.OrdinalIgnoreCase))
                    {
                        _tableDirMap.TryAdd(dirName, dir);
                    }
                }
            }
        }

        private string? TryResolveTableDir(string tableId)
        {
            if (_tableDirMap.TryGetValue(tableId, out var mappedDir) && Directory.Exists(mappedDir))
            {
                return mappedDir;
            }

            // 兼容相对子路径直通（如 "offline/ashare.kline.1d.raw.stockdb.parquet"）
            foreach (var mount in _mounts)
            {
                string candidate = Path.GetFullPath(Path.Combine(mount, tableId));
                if (Directory.Exists(candidate))
                {
                    _tableDirMap.TryAdd(tableId, candidate);
                    return candidate;
                }
            }

            return null;
        }

        private TableMetadata LoadTableMetadata(string tableId)
        {
            string tableDir = TryResolveTableDir(tableId)
                ?? throw new DirectoryNotFoundException($"Table '{tableId}' not found under any configured mount ({string.Join(", ", _mounts)}).");

            string metadataPath = Path.Combine(tableDir, MetadataFileName);
            MetadataModel? metadata = TryReadMetadataModel(metadataPath);

            string? timeZone = string.IsNullOrWhiteSpace(metadata?.timezone) ? null : metadata.timezone.Trim();
            IReadOnlyDictionary<string, string>? attrs = ParseAttrs(metadata?.attrs);

            if (metadata != null && metadata.schema != null)
            {
                StorageFormat format = ParseFormat(metadata.format);
                StorageLayout layout = ParseLayout(metadata.layout);
                TableCategory category = ParseCategory(metadata.category);
                PartitionMode partition = ParsePartition(metadata.partition, category, format);

                var fieldNames = metadata.schema.Keys.ToList();
                var fieldTypes = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in metadata.schema)
                {
                    fieldTypes[kvp.Key] = MapSchemaType(kvp.Value);
                }

                return new TableMetadata(tableId, tableDir, metadataPath, format, layout, fieldNames, fieldTypes, category, partition, timeZone, attrs);
            }

            // 缺少 metadata.json 或未提供完整 schema 时委托给纯函数推断器
            StorageLayout? preLayout = metadata?.layout != null ? ParseLayout(metadata.layout) : null;
            StorageFormat? preFormat = metadata?.format != null ? ParseFormat(metadata.format) : null;
            PartitionMode? prePartition = metadata?.partition != null ? ParsePartition(metadata.partition) : null;
            TableCategory? preCategory = metadata?.category != null ? ParseCategory(metadata.category) : null;

            return TableMetadataInferer.Infer(tableId, tableDir, metadataPath, preLayout, preFormat, prePartition, preCategory, timeZone, attrs);
        }

        private static MetadataModel? TryReadMetadataModel(string metadataPath)
        {
            if (!File.Exists(metadataPath)) return null;
            try
            {
                string metaJson = File.ReadAllText(metadataPath);
                return JsonSerializer.Deserialize<MetadataModel>(metaJson);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Failed to parse metadata.json at '{metadataPath}': {ex.Message}", ex);
            }
        }

        private static IEnumerable<string> ResolveLeafFiles(string directoryPath, string ext, PartitionMode partition, string? symbol)
        {
            if (partition == PartitionMode.Symbol && !string.IsNullOrEmpty(symbol))
            {
                string filePath = Path.Combine(directoryPath, $"{symbol}.{ext}");
                return File.Exists(filePath) ? new[] { filePath } : Array.Empty<string>();
            }

            string searchPattern = $"*.{ext}";
            return Directory.EnumerateFiles(directoryPath, searchPattern)
                .Where(f => !Path.GetFileName(f).StartsWith('.'));
        }

        private static bool IsHiddenOrTempPath(string filePath, string rootDir)
        {
            string fileName = Path.GetFileName(filePath);
            if (fileName.StartsWith('.') || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string rel = Path.GetRelativePath(rootDir, filePath);
            foreach (var part in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (part.StartsWith('.') || part.StartsWith('_')) return true;
            }
            return false;
        }

        private static StorageFormat ParseFormat(string? formatStr)
        {
            if (string.IsNullOrWhiteSpace(formatStr)) throw new ArgumentException("Storage format cannot be null or empty.");
            return formatStr.Trim().ToLowerInvariant() switch
            {
                "parquet" => StorageFormat.Parquet,
                "csv" => StorageFormat.Csv,
                _ => throw new NotSupportedException($"Unsupported storage format: '{formatStr}'. Supported formats are 'parquet' and 'csv'.")
            };
        }

        private static StorageLayout ParseLayout(string? layoutStr)
        {
            if (string.IsNullOrWhiteSpace(layoutStr)) return StorageLayout.Flat;
            return layoutStr.Trim().ToLowerInvariant() switch
            {
                "hive" => StorageLayout.Hive,
                "flat" => StorageLayout.Flat,
                _ => StorageLayout.Flat
            };
        }

        private static TableCategory ParseCategory(string? categoryStr)
        {
            if (string.IsNullOrWhiteSpace(categoryStr)) return TableCategory.Timeseries;
            return categoryStr.Trim().ToLowerInvariant() switch
            {
                "field" or "fields" => TableCategory.Field,
                "event" or "events" => TableCategory.Event,
                "timeseries" => TableCategory.Timeseries,
                _ => TableCategory.Timeseries
            };
        }

        private static PartitionMode ParsePartition(string? partitionStr, TableCategory category = TableCategory.Timeseries, StorageFormat format = StorageFormat.Parquet)
        {
            if (string.IsNullOrWhiteSpace(partitionStr))
            {
                return category == TableCategory.Timeseries && format == StorageFormat.Csv
                    ? PartitionMode.Symbol
                    : PartitionMode.None;
            }
            return partitionStr.Trim().ToLowerInvariant() switch
            {
                "symbol" => PartitionMode.Symbol,
                "none" => PartitionMode.None,
                _ => PartitionMode.None
            };
        }

        private static Type MapSchemaType(string schemaTypeStr)
        {
            return (schemaTypeStr ?? string.Empty).ToLowerInvariant() switch
            {
                "string" => typeof(string),
                "int64" or "long" => typeof(long),
                "int32" or "int" => typeof(int),
                "float64" or "double" => typeof(double),
                "float32" or "float" => typeof(float),
                "decimal" => typeof(decimal),
                "date" or "datetime" => typeof(DateTime),
                "boolean" or "bool" => typeof(bool),
                _ => typeof(string)
            };
        }

        private static TablePartitionTopology ScanHiveTopology(string tableDir)
        {
            var partitions = new List<HivePartitionInfo>();
            if (!Directory.Exists(tableDir))
            {
                return new TablePartitionTopology(partitions);
            }

            foreach (var yearDir in Directory.EnumerateDirectories(tableDir, "year=*"))
            {
                string dirName = Path.GetFileName(yearDir);
                var match = YearRegex.Match(dirName);
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out int year)) continue;

                var months = new List<HiveMonthInfo>();
                foreach (var monthDir in Directory.EnumerateDirectories(yearDir))
                {
                    string monthSub = Path.GetFileName(monthDir);
                    var mMatch = MonthRegex.Match(monthSub);
                    if (!mMatch.Success || !int.TryParse(mMatch.Groups[1].Value, out int month) || month < 1 || month > 12) continue;

                    var days = new List<HiveDayInfo>();
                    foreach (var dayDir in Directory.EnumerateDirectories(monthDir))
                    {
                        string daySub = Path.GetFileName(dayDir);
                        var dMatch = DayRegex.Match(daySub);
                        if (dMatch.Success && int.TryParse(dMatch.Groups[1].Value, out int day) && day >= 1 && day <= 31)
                        {
                            days.Add(new HiveDayInfo(day, dayDir));
                        }
                    }
                    days.Sort((a, b) => a.Day.CompareTo(b.Day));
                    months.Add(new HiveMonthInfo(month, monthDir, days));
                }
                months.Sort((a, b) => a.Month.CompareTo(b.Month));
                partitions.Add(new HivePartitionInfo(year, yearDir, months));
            }

            partitions.Sort((a, b) => a.Year.CompareTo(b.Year));
            return new TablePartitionTopology(partitions);
        }

        private sealed class TablePartitionTopology
        {
            public IReadOnlyList<HivePartitionInfo> HivePartitions { get; }
            public TablePartitionTopology(IReadOnlyList<HivePartitionInfo> hivePartitions) => HivePartitions = hivePartitions;
        }

        private sealed class HivePartitionInfo
        {
            public int Year { get; }
            public string DirectoryPath { get; }
            public IReadOnlyList<HiveMonthInfo> Months { get; }
            public HivePartitionInfo(int year, string directoryPath, IReadOnlyList<HiveMonthInfo> months)
            {
                Year = year;
                DirectoryPath = directoryPath;
                Months = months;
            }
        }

        private sealed class HiveMonthInfo
        {
            public int Month { get; }
            public string DirectoryPath { get; }
            public IReadOnlyList<HiveDayInfo> Days { get; }
            public HiveMonthInfo(int month, string directoryPath, IReadOnlyList<HiveDayInfo> days)
            {
                Month = month;
                DirectoryPath = directoryPath;
                Days = days;
            }
        }

        private sealed class HiveDayInfo
        {
            public int Day { get; }
            public string DirectoryPath { get; }
            public HiveDayInfo(int day, string directoryPath)
            {
                Day = day;
                DirectoryPath = directoryPath;
            }
        }

        private static IReadOnlyDictionary<string, string>? ParseAttrs(Dictionary<string, JsonElement>? rawAttrs)
        {
            if (rawAttrs == null || rawAttrs.Count == 0) return null;
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in rawAttrs)
            {
                if (kvp.Value.ValueKind == JsonValueKind.Null || kvp.Value.ValueKind == JsonValueKind.Undefined)
                    continue;
                string? val = kvp.Value.ValueKind == JsonValueKind.String
                    ? kvp.Value.GetString()
                    : kvp.Value.ToString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    result[kvp.Key] = val.Trim();
                }
            }
            return result.Count > 0 ? result : null;
        }

        private class MetadataModel
        {
            public string? table_id { get; set; }
            public string? format { get; set; }
            public string? layout { get; set; }
            public string? category { get; set; }
            public string? partition { get; set; }
            public string? timezone { get; set; }
            public Dictionary<string, JsonElement>? attrs { get; set; }
            public Dictionary<string, string>? schema { get; set; }
        }
    }
}
