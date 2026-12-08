using System;

namespace CarrotBacktesting.NET.Abstraction.Data
{
    /// <summary>
    /// 时序分块缓存持久化与非托管内存分页调度配置选项。
    /// 收敛分块行数、常驻页数限制、异步预读以及磁盘序列化策略。
    /// </summary>
    public sealed record TimeseriesCacheOptions
    {
        /// <summary>
        /// 默认配置选项（禁用本地缓存持久化，64MB 分块预算，4块常驻，开启预读）。
        /// </summary>
        public static readonly TimeseriesCacheOptions Default = new();

        /// <summary>
        /// 独立外置缓存根目录。为空则禁用本地磁盘分块读写。
        /// </summary>
        public string CacheDir { get; init; } = "";

        /// <summary>
        /// 是否启用本地二进制对齐分块缓存，默认为 false。
        /// </summary>
        public bool EnableCache { get; init; } = false;

        /// <summary>
        /// 单块目标体积（MB），默认 64 MB（本机 16GB RAM + NVMe 实测最优默认值）。
        /// 冷构建时依据表宽度自动换算为 chunk_rows 并固化至缓存索引中。
        /// </summary>
        public int ChunkMb { get; init; } = 64;

        /// <summary>
        /// 缓存刷新策略: Lazy (默认，首次缺失时构建一次), Auto (自动比对增量补充), Force (强制清空重建)。
        /// </summary>
        public CacheRefreshMode RefreshMode { get; init; } = CacheRefreshMode.Lazy;

        /// <summary>
        /// 缓存块压缩格式: Lz4 (默认，LZ4 原生块压缩), None (无压缩二进制块)。
        /// </summary>
        public CacheCompression Compression { get; init; } = CacheCompression.Lz4;

        /// <summary>
        /// 内存增量行定量落盘批次大小，默认 64 行。
        /// 实盘单行追加达到该行数阈值时自动触发批量 Commit 增量落盘；
        /// 设为 0 或负数则禁用定量落盘，仅在引擎停止或 Dispose 时触发保底 Commit。
        /// </summary>
        public int CommitBatchSize { get; init; } = 64;

        /// <summary>
        /// 最大常驻内存分块数，默认为 4（必须为 2 的整数幂，如 2, 4, 8, 16 等）。
        /// 底层以环形槽位管理内存分块，最老冷数据自动淘汰释放，确保超长高频回测与实盘常驻内存严格守恒。
        /// 设为 0 或负数则禁用环形淘汰（全量常驻内存）。
        /// </summary>
        public int MaxChunks { get; init; } = 4;

        /// <summary>
        /// 是否启用后台异步双缓冲预读（Prefetch），默认为 true。
        /// 仅在回测模式下生效；在实盘（Living）模式下自动物理禁用。
        /// </summary>
        public bool Prefetch { get; init; } = true;

        /// <summary>
        /// 是否运行于实盘（Living）模式。
        /// 实盘模式下将强行禁用异步预读（Prefetch），并开启增量单行追加与定量定时刷盘。
        /// </summary>
        public bool IsLive { get; init; } = false;

        /// <summary>
        /// 根据表宽度（标的数 × 元素字节数）与总行数计算持久化分块行数（2 的整数幂，契合位运算矩阵寻址）。
        /// 小表总大小不超过 ChunkMb 时自动退化为不小于 TotalRows 的最小 2 的幂（单整块）。
        /// </summary>
        public int ResolveChunkRows(int symbolCount, int elementBytes, int totalRows)
        {
            if (totalRows <= 0 || ChunkMb <= 0)
            {
                return 4096;
            }

            long bytesPerRow = Math.Max(1L, (long)symbolCount * Math.Max(1, elementBytes));
            long budgetBytes = (long)ChunkMb * 1024L * 1024L;
            long calcRows = budgetBytes / bytesPerRow;

            // 若整表可装入单块预算内，取 >= totalRows 的最小 2 的幂（确保单整块存储）
            if (calcRows >= totalRows)
            {
                uint pow2 = System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(256, totalRows));
                return (int)Math.Min(pow2, 1u << 24);
            }

            // 否则取 <= calcRows 的最大 2 的幂（不低于 256）
            uint clamped = (uint)Math.Max(256L, calcRows);
            uint floorPow2 = 1u << (31 - System.Numerics.BitOperations.LeadingZeroCount(clamped));
            return (int)floorPow2;
        }

        /// <summary>
        /// 默认构造函数。
        /// </summary>
        public TimeseriesCacheOptions() { }

        /// <summary>
        /// 基于外置缓存根目录与缓存启用状态构建配置选项。
        /// </summary>
        public TimeseriesCacheOptions(string cacheDir, bool enableCache = true) : this()
        {
            CacheDir = cacheDir ?? "";
            EnableCache = enableCache;
        }
    }
}
