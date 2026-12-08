using System;
using System.Collections.Generic;
using CarrotBacktesting.NET.Abstraction.Data;
using CarrotBacktesting.NET.Config;

namespace CarrotBacktesting.NET.Data
{
    /// <summary>
    /// 时序表装配工厂，负责将物理时序源、磁盘分块缓存与分块调度器装配为运行期时序表实例 <see cref="TimeseriesTable"/>。
    /// </summary>
    public static class TimeseriesTableFactory
    {
        /// <summary>
        /// 基于时序数据源与分块缓存选项装配时序表实例。
        /// </summary>
        public static TimeseriesTable Create(
            string name,
            bool isPrimary,
            ITimeseriesSource source,
            TimeseriesCacheOptions? options = null,
            int[]? subRowMap = null,
            bool ownsSource = false)
        {
            return Create(name, isPrimary, source, source, options, subRowMap, ownsSource);
        }

        /// <summary>
        /// 基于指定元数据、时序数据源与分块缓存选项装配时序表实例。
        /// </summary>
        public static TimeseriesTable Create(
            string name,
            bool isPrimary,
            IMarketMetadata metadata,
            ITimeseriesSource source,
            TimeseriesCacheOptions? options = null,
            int[]? subRowMap = null,
            bool ownsSource = false)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(source);

            var managerFactory = CreateManagerFactory(source, metadata, name, options);

            return new TimeseriesTable(
                name,
                isPrimary,
                metadata,
                managerFactory,
                subRowMap,
                ownsSource ? source : null);
        }

        /// <summary>
        /// 根据路径寻址解析器与单表配置装配时序表实例。
        /// </summary>
        public static TimeseriesTable Create(
            IStorageResolver resolver,
            TimeseriesConfig config,
            bool isPrimary,
            MarketTime? startDate = null,
            MarketTime? endDate = null,
            bool isLive = false,
            int[]? subRowMap = null,
            CacheConfig? globalCache = null)
        {
            ArgumentNullException.ThrowIfNull(resolver);
            ArgumentNullException.ThrowIfNull(config);
            ArgumentException.ThrowIfNullOrWhiteSpace(config.TableId);

            var metadata = resolver.GetMetadata(config.TableId);

            var requiredFields = config.RequiredFields != null
                ? new HashSet<string>(config.RequiredFields, StringComparer.OrdinalIgnoreCase)
                : null;
            var source = TimeseriesSourceFactory.Create(metadata, resolver, startDate, endDate, requiredFields);
            var options = globalCache?.ToCacheOptions(isLive) ?? TimeseriesCacheOptions.Default;
            string cacheKey = BuildRangeScopedTableKey(config.TableId, startDate, endDate);

            var managerFactory = CreateManagerFactory(source, source, cacheKey, options);
            return new TimeseriesTable(
                config.TableId,
                isPrimary,
                source,
                managerFactory,
                subRowMap,
                source);
        }

        /// <summary>
        /// 按 [startDate, endDate] 生成确定性缓存子目录键（格式：{tableId}/{start}_{end} 或 {tableId}/all），
        /// 使不同回测时间窗口的缓存天然隔离、互不覆盖。
        /// </summary>
        internal static string BuildRangeScopedTableKey(string tableId, MarketTime? startDate, MarketTime? endDate)
        {
            if (!startDate.HasValue && !endDate.HasValue)
            {
                return System.IO.Path.Combine(tableId, "all");
            }
            string s = startDate.HasValue ? startDate.Value.ToDateTime().ToString("yyyyMMdd") : "min";
            string e = endDate.HasValue ? endDate.Value.ToDateTime().ToString("yyyyMMdd") : "max";
            return System.IO.Path.Combine(tableId, $"{s}_{e}");
        }

        /// <summary>
        /// 构建分块调度器工厂委托。
        /// </summary>
        public static Func<string, Type, ITimeseriesCacheManager> CreateManagerFactory(
            ITimeseriesSource source,
            IMarketMetadata? metadata = null,
            string tableId = "primary",
            TimeseriesCacheOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            var opt = options ?? TimeseriesCacheOptions.Default;
            var meta = metadata ?? source;
            string cacheDir = opt.CacheDir;

            return (fieldName, dataType) =>
            {
                ITimeseriesCache? store = null;
                int? effectivePageSize = null;

                if (opt.EnableCache && !string.IsNullOrWhiteSpace(cacheDir))
                {
                    effectivePageSize = ResolveEffectivePageSize(cacheDir, tableId, fieldName, meta, dataType, opt);
                    store = new TimeseriesCache(cacheDir, tableId, effectivePageSize.Value, opt.Compression);
                }

                var managerType = typeof(TimeseriesCacheManager<>).MakeGenericType(dataType);
                return (ITimeseriesCacheManager)Activator.CreateInstance(
                    managerType,
                    fieldName,
                    meta,
                    source,
                    store,
                    opt,
                    effectivePageSize)!;
            };
        }

        private static int ResolveEffectivePageSize(
            string cacheDir,
            string tableId,
            string fieldName,
            IMarketMetadata meta,
            Type dataType,
            TimeseriesCacheOptions opt)
        {
            // 若持久化缓存已存在且未强制重建，优先沿用缓存元数据固化的 PageSize
            if (opt.RefreshMode != CacheRefreshMode.Force)
            {
                string fieldMetaPath = System.IO.Path.Combine(System.IO.Path.GetFullPath(cacheDir), tableId, fieldName, "meta.json");
                if (System.IO.File.Exists(fieldMetaPath))
                {
                    try
                    {
                        var existing = System.Text.Json.JsonSerializer.Deserialize<TimeseriesMetadata>(System.IO.File.ReadAllText(fieldMetaPath));
                        if (existing != null && existing.PageSize > 0 && (existing.PageSize & (existing.PageSize - 1)) == 0)
                        {
                            return existing.PageSize;
                        }
                    }
                    catch
                    {
                        // 忽略损坏元数据，回退重新计算
                    }
                }
            }

            int elemBytes = System.Runtime.InteropServices.Marshal.SizeOf(dataType);
            return opt.ResolveChunkRows(meta.Symbols.Count, elemBytes, meta.TradeDates.Count);
        }
    }
}
