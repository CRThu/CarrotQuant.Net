using System;
using System.Collections.Generic;
using CarrotBacktesting.NET.Abstraction.Data;
using CarrotBacktesting.NET.Abstraction.Engine;

namespace CarrotBacktesting.NET.Config
{
    /// <summary>
    /// 全局会话配置根（SessionConfig Root）。
    /// 作为全任务总配置（All-in-one Configuration）的一体化管理契约，统筹五大正交子系统：
    /// 1. <see cref="Engine"/>: 引擎运行模式与起止时间 (<see cref="EngineConfig"/>)
    /// 2. <see cref="Broker"/>: 虚拟经纪商资金、费率与风控 (<see cref="BrokerConfig"/>)
    /// 3. <see cref="Data"/>: 数据层物理存储与时序/事件/维表挂载 (<see cref="DataConfig"/>)
    /// 4. <see cref="Pipeline"/>: 策略流水线拓扑编排 (<see cref="PipelineConfiguration"/>)
    /// 5. <see cref="Analysis"/>: 绩效分析与报表导出配置 (<see cref="AnalysisConfig"/>)
    /// </summary>
    public class SessionConfig
    {
        /// <summary>
        /// 引擎运行参数设置（模式、起止时间）。
        /// </summary>
        public EngineConfig Engine { get; set; } = new();

        /// <summary>
        /// 虚拟经纪商设置（资金账户、结算天数、成本滑点、风控与资产乘数）。
        /// </summary>
        public BrokerConfig Broker { get; set; } = new();

        /// <summary>
        /// 数据层配置。
        /// </summary>
        public DataConfig Data { get; set; } = new();

        /// <summary>
        /// 策略流水线配置（可选）。支持直接内嵌配置对象，也支持赋值为外部共享配置文件的相对路径（如 "shared/pipeline.yaml"）。
        /// </summary>
        public PipelineConfiguration? Pipeline { get; set; }

        /// <summary>
        /// 绩效分析与报表导出配置（可选）。支持直接内嵌配置对象，也支持赋值为外部共享配置文件的相对路径（如 "shared/analysis.yaml"）。
        /// </summary>
        public AnalysisConfig? Analysis { get; set; }

        #region 统一门面方法 (Unified Facade APIs)

        /// <summary>
        /// 从指定 YAML 配置文件物理路径加载会话配置，自动解析相对路径与多态外链配置。
        /// </summary>
        /// <param name="configFilePath">YAML 配置文件物理路径。</param>
        /// <returns>解析并完成物理路径合并的完整 SessionConfig 实例。</returns>
        public static SessionConfig Load(string configFilePath) => SessionConfigLoader.Load(configFilePath);

        /// <summary>
        /// 从 YAML 格式文本字符串反序列化会话配置模型，支持传入可选的基础目录解析相对路径。
        /// </summary>
        /// <param name="yamlContent">YAML 文本内容。</param>
        /// <param name="baseDirectory">相对路径解析基准目录（若为 null 则缺省为当前运行目录）。</param>
        /// <returns>反序列化并完成路径归一化的 SessionConfig 实例。</returns>
        public static SessionConfig FromYaml(string yamlContent, string? baseDirectory = null) => SessionConfigLoader.FromYaml(yamlContent, baseDirectory);

        /// <summary>
        /// 将当前会话配置实例序列化为标准下划线命名规范的 YAML 文本内容。
        /// </summary>
        public string ToYaml() => YamlSerializer.Serialize(this);

        /// <summary>
        /// 将当前会话配置实例序列化并保存至指定物理文件。
        /// </summary>
        /// <param name="filePath">输出文件物理路径。</param>
        public void Save(string filePath) => YamlSerializer.Save(this, filePath);

        #endregion
    }

    /// <summary>
    /// 引擎运行参数设置（纯引擎自身配置）。
    /// </summary>
    public class EngineConfig
    {
        public string Mode { get; set; } = "backtest";
        public MarketTime? StartDate { get; set; }
        public MarketTime? EndDate { get; set; }

        /// <summary>
        /// 策略决策与更新时态相位（EnginePhase）。
        /// 默认为 EnginePhase.Close（收盘相位更新），即当期 Bar 完全走完时驱动 OnUpdate。
        /// </summary>
        public EnginePhase UpdatePhase { get; set; } = EnginePhase.Close;
    }

    /// <summary>
    /// 数据区与数据源配置，可作为独立 data.yaml 在多策略间复用。
    /// </summary>
    public class DataConfig
    {
        /// <summary>
        /// 按优先级排序的数据区挂载目录路径列表（如 offline / living / external）。
        /// </summary>
        public List<string> Mounts { get; set; } = new();

        /// <summary>
        /// 基于当前挂载配置创建单点权威 IStorageResolver 实例。
        /// </summary>
        public IStorageResolver CreateResolver()
        {
            return new Data.StorageResolver(Mounts);
        }

        /// <summary>
        /// 全局缓存配置节点（统一控制缓存开关、外置独立目录、刷新模式、压缩格式与单块目标体积 ChunkMb）。
        /// </summary>
        public CacheConfig Cache { get; set; } = new();

        /// <summary>
        /// 需要加载的时序行情矩阵列表（稠密数据）。
        /// </summary>
        public List<TimeseriesConfig> Timeseries { get; set; } = new();

        /// <summary>
        /// 需要挂载的异构事件流列表（稀疏数据）。
        /// </summary>
        public List<EventStreamConfig> Events { get; set; } = new();

        /// <summary>
        /// 需要挂载的静态字段与多维属性字典表列表（如行业、概念、标的静态资料）。
        /// </summary>
        public List<FieldTableConfig> Fields { get; set; } = new();

        /// <summary>
        /// 价格复权设置。
        /// </summary>
        public AdjustmentConfig Adjust { get; set; } = new();

        /// <summary>
        /// 将当前独立数据配置序列化为标准下划线命名规范的 YAML 文本内容。
        /// </summary>
        public string ToYaml() => YamlSerializer.Serialize(this);

        /// <summary>
        /// 将当前独立数据配置序列化并保存至指定物理文件。
        /// </summary>
        /// <param name="filePath">输出文件物理路径。</param>
        public void Save(string filePath) => YamlSerializer.Save(this, filePath);
    }

    /// <summary>
    /// 全局统一缓存配置模型（SSOT）。
    /// 默认将缓存隔离至独立外置目录 ".cache"，保证只读数据挂载区（Mounts）零污染。
    /// </summary>
    public class CacheConfig
    {
        /// <summary>
        /// 是否启用二进制对齐分块缓存，默认为 true。
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// 独立外置缓存根目录，默认 ".cache"。
        /// </summary>
        public string Dir { get; set; } = ".cache";

        /// <summary>
        /// 缓存刷新策略：Lazy / Auto / Force。
        /// </summary>
        public CacheRefreshMode Refresh { get; set; } = CacheRefreshMode.Lazy;

        /// <summary>
        /// 缓存块压缩格式：Lz4（默认）/ None。
        /// </summary>
        public CacheCompression Compression { get; set; } = CacheCompression.Lz4;

        /// <summary>
        /// 单块目标体积（MB），默认 64 MB。
        /// </summary>
        public int ChunkMb { get; set; } = 64;

        /// <summary>
        /// 内存最大常驻分块数（2 的整数幂），默认 4。
        /// </summary>
        public int MaxChunks { get; set; } = 4;

        /// <summary>
        /// 实盘增量行定量落盘批次大小，默认 64 行。
        /// </summary>
        public int CommitBatchSize { get; set; } = 64;

        /// <summary>
        /// 是否启用后台异步预读（Prefetch），默认为 true（实盘 Living 下自动禁用）。
        /// </summary>
        public bool Prefetch { get; set; } = true;

        /// <summary>
        /// 转换为底层 TimeseriesCacheOptions。
        /// </summary>
        public TimeseriesCacheOptions ToCacheOptions(bool isLive = false)
        {
            return new TimeseriesCacheOptions
            {
                CacheDir = Dir,
                EnableCache = Enabled,
                RefreshMode = Refresh,
                Compression = Compression,
                ChunkMb = ChunkMb,
                CommitBatchSize = CommitBatchSize,
                MaxChunks = MaxChunks,
                Prefetch = Prefetch,
                IsLive = isLive
            };
        }
    }

    /// <summary>
    /// 单个时序行情表配置。
    /// </summary>
    public class TimeseriesConfig
    {
        public string TableId { get; set; } = "";
        public List<string>? Fields { get; set; }

        /// <summary>
        /// 是否作为推进回测的主时钟表。
        /// 仅配置单表时默认 true；配置多表时默认第一张表为 true。
        /// </summary>
        public bool Primary { get; set; } = false;

        /// <summary>
        /// 时间戳平移偏移量（如 "15:00:00"、"15h" 等）。
        /// 若数据自带具体时刻（如 15:00:00）无需配置；若为 00:00:00 纯日期且主轴为日内高频时，可配置此项调整生效时刻。
        /// </summary>
        public string? TimeOffset { get; set; }

        /// <summary>
        /// 数据源时间戳时区标识符（遵循 IANA 标准如 "Asia/Shanghai", "America/New_York", "UTC"）。
        /// 若数据源时间戳为无时区本地时间，将根据此时区转换为全局单调的 UTC 时间戳。
        /// 若为 null 或空字符串，则假定数据源时间戳本身已为 UTC 时间。
        /// </summary>
        public string? TimeZone { get; set; }

        /// <summary>
        /// 非空必填字段清单（YAML 配置：required_fields）。
        /// 未配置时采用时序表默认核心列；显式配置时整体覆盖；配为 ["*"] 表示全表严禁 NULL；其余列遇到 NULL 自动转为 NaN。
        /// </summary>
        public List<string>? RequiredFields { get; set; }
    }

    /// <summary>
    /// 单个事件流配置。
    /// </summary>
    public class EventStreamConfig
    {
        public string Name { get; set; } = "";
        public string TableId { get; set; } = "";
        public List<string>? Fields { get; set; }

        /// <summary>
        /// 事件数据源时间戳时区标识符（遵循 IANA 标准如 "Asia/Shanghai", "America/New_York", "UTC"）。
        /// 若为 null 或空字符串，则假定事件数据源时间戳本身已为 UTC 时间。
        /// </summary>
        public string? TimeZone { get; set; }

        /// <summary>
        /// 非空必填字段清单（YAML 配置：required_fields）。
        /// 未配置时采用事件表默认核心列 ["symbol", "datetime", "timestamp"]；其余列遇到 NULL 自动转为 "" / NaN。
        /// </summary>
        public List<string>? RequiredFields { get; set; }
    }

    /// <summary>
    /// 单个静态字段/维表配置。
    /// </summary>
    public class FieldTableConfig
    {
        public string Name { get; set; } = "";
        public string TableId { get; set; } = "";
        public string? KeyColumn { get; set; }
        public List<string>? ValueColumns { get; set; }

        /// <summary>
        /// 非空必填字段清单（YAML 配置：required_fields）。
        /// 未配置时默认为空（允许普通属性缺失）；显式配置时严格校验对应列。
        /// </summary>
        public List<string>? RequiredFields { get; set; }
    }

    /// <summary>
    /// 行情复权配置。
    /// </summary>
    public class AdjustmentConfig
    {
        /// <summary>
        /// 复权模式: Post (后复权), None (未复权物理价，默认)。
        /// </summary>
        public AdjustmentMode Mode { get; set; } = AdjustmentMode.None;

        /// <summary>
        /// 除权因子事件表唯一标识 ID，默认 "adjustments"。
        /// </summary>
        public string TableId { get; set; } = "adjustments";

        /// <summary>
        /// 因子值字段名，默认 "back_adj_factor"。
        /// </summary>
        public string FactorField { get; set; } = "back_adj_factor";

        /// <summary>
        /// 默认需同步复权的价格类字段白名单（open, high, low, close）。
        /// </summary>
        public static readonly string[] DefaultPriceFields =
        [
            StandardFields.Open,
            StandardFields.High,
            StandardFields.Low,
            StandardFields.Close
        ];

        /// <summary>
        /// 需同步复权的价格类字段白名单，默认 ["open", "high", "low", "close"]。
        /// </summary>
        public List<string> PriceFields { get; set; } = new(DefaultPriceFields);
    }
}
