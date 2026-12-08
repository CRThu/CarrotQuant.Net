# CarrotQuant .NET 核心架构与开发规范

## 一、系统架构总览 (Software Architecture)

CarrotQuant.NET 采用契约解耦的**多层分离架构**，各层之间通过瘦接口契约解耦，同层物理隔离，支持回测与实盘双引擎。

> 💡 **系统全景架构拓扑图**：全系统六大分层、所有子系统组件契约与端到端核心数据流向单一事实来源（SSOT）详见专门白皮书 👉 **[系统全景架构拓扑 (docs/diagram.md)](docs/diagram.md)**。

### 1. 核心分层职责与流向

| 分层 | 核心职责 | 核心组件 / 契约 |
| :--- | :--- | :--- |
| **Data Layer (数据层)** | 数据获取、格式转换、内存缓冲与统一供给 | `StorageResolver`, `CsvTimeseriesSource`, `ParquetTimeseriesSource`, `TimeseriesRegistry`, `TimeseriesCacheManager<T>`, `ITimeseriesRegistry`, `ITimeseriesTable`, `TimeseriesTableFactory`, `TimeseriesRegistryFactory`, `TimeseriesCacheOptions`, `IEventTable`, `IEventRegistry`, `IFieldRegistry`, `FieldRegistry`, `FieldSourceFactory`, `FieldTable` |
| **Indicator Layer (指标体系)** | 增量流式指标计算、全市场标的数组连续容器、多策略共享单次驱动与极简取价门面 | `IIndicator`, `IIndicatorStream`, `IndicatorPool`, `IndicatorPool<T>`, `IndicatorRegistry`, `Sma`, `Ema`, `Wma`, `Vwap`, `Kdj`, `Sar`, `Macd`, `BollingerBands`, `Atr`, `Rsi` |
| **Broker & Exchange Layer (经纪商与交易所层)** | 账户资产财务账本、两阶段挂单冻结、标的桶化订单簿、摩擦撮合与实盘柜台适配 | `IBroker`, `Broker`, `AccountLedger`, `PositionData`, `IExchangeGateway`, `IExchangeGatewayProvider`, `ISimulatedExchange`, `SimulatedExchangeGateway`, `OrderBook`, `MatchingEngine` |
| **Engine Layer (引擎驱动层)** | 回测时间步驱动与状态机、实盘增量事件循环、上下文注入、可观测性监控 | `IEngine`, `BacktestingEngine`, `LivingEngine`, `IEngineContext`, `EngineContext`, `IMonitor`, `ICheckpointable` |
| **Strategy Layer (策略层)** | 特征分析、信号生产、组合规划与交易风控 | `IStrategy`, `RuleStrategyBase`, `StrategyPipeline`, `SequentialPipeline`, `ParallelPipeline` |
| **Analysis Layer (绩效分析与报表层)** | 交易事实沉淀、单路径分析器管线、四层量化统计、Alpha信号前向质量评估与多渠道报告呈现 | `ITradingRecorder`, `TradingRecorder`, `TradingResult`, `IAnalysisEngine`, `AnalysisEngine`, `IAnalyzer`, `AnalyzerBase<T>`, `IAnalysisResult`, `PortfolioAnalyzer`, `CapitalAnalyzer`, `TradeAnalyzer`, `CostAnalyzer`, `SignalAnalyzer`, `PortfolioStatistics`, `CapitalStatistics`, `TradeStatistics`, `CostStatistics`, `SignalStatistics`, `AnalysisReport`, `ConsoleExporter` |

- **数据与执行流向**: (`ITimeseriesRegistry`, `IEventRegistry`, `IFieldRegistry`) → `IEngine` → (`IndicatorRegistry` / `Broker` / `SimulatedExchangeGateway` / `IMonitor`) → `IEngineContext` → 策略层
- **交易执行流向**: 策略通过 `context.Broker` 发出订单意图 → `Broker` 驱动 `AccountLedger` 完成两阶段预冻结 → 通过 `IExchangeGateway` 路由至 `SimulatedExchangeGateway`（回测）或实盘柜台（实盘）→ 撮合成交回报通过 Open Calls 无锁异步回调通知策略
- **指标计算流向**: 引擎主时钟驱动 `_indicators.Step(_context)` 批量泵送当前 Bar 行情 → 全市场标的指标池单步单次增量递推更新 → 策略在 `OnUpdate` 中通过 `pool[symbolIndex]` 或 `context.Indicators.Get<T>()` 常数时间直取最新指标值
- **策略流水线典型流向**: 信号生产 (Alpha 策略) → 组合持仓规划 → 交易风控执行 (`IStrategy` / `RuleStrategyBase`)
- **事实与分析流向**: 引擎主循环与成交回报流水记账 (`TradingRecorder`) → 终局生成不可变 `TradingResult` → `IAnalysisEngine` (`AnalysisEngine`) 单路径调度各 `IAnalyzer` 管线 → `AnalysisReport` 聚合根 → 终端与多渠道报表呈现。

### 3. 策略协作模型概要
- **黑板解耦模式**: 通过 `context.Market`（`IMarketState`）统一交换强类型信号与状态，实现生产端（Alpha 生产策略）与消费端（组合规划/执行策略）正交解耦。
- **组合管线拓扑**: 基于组合模式（Composite Pattern）通过 `SequentialPipeline`（串行有序）与 `ParallelPipeline`（多核并发）自由编排策略层次。
- **运行期密封优化**: 引擎启动前调用 `Compile()` 固化拓扑与 Lookback 深度，消除运行期拓扑变动与越界检查开销。详细契约与机制见 [第二节](#二策略与黑板体系-strategy--blackboard-architecture)。

---

## 二、策略与黑板体系 (Strategy & Blackboard Architecture)

> 💡 详细组合管线拓扑、多核并发驱动、黑板解耦模式与 Roslyn 动态编译实践详见专门白皮书 [策略子系统与管线开发指南 (docs/strategy.md)](docs/strategy.md)。

### 1. 核心契约分层
- `IStrategy`: 统一顶层抽象，单一 `OnUpdate(IEngineContext context)` 与离散事件 `OnEvent(IEngineContext context, string tableName, IReadOnlyList<IDataRow> events)` 入口，信号生产（Alpha）与交易风控统一基于此契约，原生支持全市场截面排序、单标的时序与网格双向调仓。
- `StrategyBase`: 通用策略抽象基类，内置默认 `Name`、`Lookback` 及安全生命周期虚方法，开发者仅需覆写 `OnUpdate`，消灭空白样板代码。
- `RuleStrategyBase`: 规则交易便利模板基类，继承自 `StrategyBase`，内部按标的遍历并分发至 `CheckEntry(context, symbol)` 与 `CheckExit(context, symbol, position)`。
- `IStrategyPipeline`: 组合策略管线契约，定义拓扑添加 `Add`、密封优化 `Compile`、策略展开 `GetStrategies` 与递归最大 `Lookback` 汇总。
- **高频交易动词与上下文直通门面**: 策略在 `OnUpdate` 中可直接调用 `context.Buy(...)`、`context.Sell(...)`、`context.ClosePosition(...)` 以及条件风控单 `context.StopLoss(...)`、`context.TakeProfit(...)`、`context.Bracket(...)`，配合 `context.Symbols` / `context.GetSymbolIndex(...)` 进行极简直通交易与标的遍历，彻底消除多层穿透与底层 `OrderRequest` 样板代码。
- **流式指标与统一门面调用**: 策略在 `OnStart` 中通过 `context.Indicators.GetOrAdd` 声明全市场标的池并持有极速索引引用，在 `OnUpdate` 中利用 `pool[symbolIndex]` 高速直取或通过 `context.Indicators.Get<T>` 免声明读取，详见 [第六节](#六流式指标与计算属性体系-indicator--computed-property-architecture)。

### 2. 通用强类型黑板 (`IMarketState`)
- **通用强类型状态容器**: 基于显式键值对（Key-Value）提供纯强类型 `GetState<T>(key)`、`SetState<T>(key, state)`、`TryGetState<T>(key, out state, out time)`、`TryTakeState<T>(key, out state, out time)`、`HasState<T>(key)`、`ClearState<T>(key)` 与 `Clear()`，底层采用线程安全字典与自描述快照管理，用于策略间正交解耦与异步数据交换。彻底移除弱类型非泛型冗余方法。
- **强制显式 Key 隔离（彻底拔除单例）**:
  - 强制显式 Key：所有读写与消费方法均强制传入显式 `key`（如标的代码、特征 Tag 或策略命名空间），彻底杜绝按类型单例引发的跨模块盲目覆盖与同类型冲突；
  - 规范接口签名：遵循先 key 后 value / 先 key 后 out 规范（如 `SetState(key, state)` 与 `TryGetState(key, out state, out time)`）。
- **纯内存运行与零开销**: 运行热路径纯内存运行，无类型强转与 JSON 序列化开销；底层采用 `ConcurrentDictionary<string, StateEntry>` 保证多核并发管线下的线程安全。

### 3. 策略管线体系 (Composite Pipeline)
- **架构对称性与单一职责**:
  - `StrategyPipeline`: 抽象基类，统筹生命周期管理、Lookback 递归汇总锁定、`Compile()` 不可变数组固化、Roslyn 动态编译上下文收集与 `IDisposable` 卸载。
  - `SequentialPipeline`: 串行具体管线，严格按序执行子策略 `OnUpdate` 与 `OnEvent`，适用于前后存在因果依赖的阶段（特征分析 → 信号融合 → 仓位规划 → 风控执行）。
  - `ParallelPipeline`: 并行具体管线，默认采用确定性单线程顺序执行（`Concurrent = false`）；显式开启 `Concurrent = true` 且子策略数大于 1 时，利用 `System.Threading.Tasks.Parallel.For` 零 GC 实例委托复用多核并发驱动 `OnUpdate` 与 `OnEvent`，适用于无时序依赖的独立 Alpha 生产。
  - 便捷工厂方法：`StrategyPipeline.Sequential()` 与 `StrategyPipeline.Parallel()`。
- **密封优化 (`Compile()`)**:
  - 递归密封优化所有嵌套子管线；
  - 拓扑不可变数组固化（`IStrategy[]`），消除 .NET JIT 循环时的数组边界检查（BCE）开销；
  - 锁定全局最大 `Lookback` 深度，底层环形缓冲区运行期零二次扩容；
  - 锁定拓扑结构，杜绝运行期竞态修改（子策略 `OnStart(context)` 生命周期预热由引擎在正式循环前按拓扑统一步进触发）。
- **外部策略动态载入 (Roslyn)**:
  - 内置 `Microsoft.CodeAnalysis.CSharp` 动态编译 `.cs` 源码为原生机器码；
  - 采用 `CollectibleAssemblyLoadContext` 支持热重载与参数调优卸载，杜绝元数据内存泄露；
  - 自动捕获 Roslyn Diagnostics 诊断信息，精准提示语法错误位置。
- **YAML 声明式驱动 (`StrategyPipelineFactory`)**:
  - 支持强类型 `PipelineMode`（`Sequential` / `Parallel`）配置；
  - 支持多层子管线嵌套（`pipeline:` 列表递归装配）；
  - 支持 Roslyn 源码文件（`source: path.cs`）与已编译类型（`type: ClassName`）；
  - 支持强类型属性（含枚举与基元类型）自动反射注入（`params:` 字典）。

---

## 三、数据层契约 (Data Layer Contracts)

> 💡 详细内存矩阵、分块轮转缓存与三大供给子系统深度设计详见专门白皮书 [数据层内存架构与供给体系 (docs/data.md)](docs/data.md)；底层物理存储与 Hive 分区规范详见 [数据存储与格式规范 (docs/data_format.md)](docs/data_format.md)。

所有接口位于 `CarrotBacktesting.NET/Abstraction/Data/`，禁止上层绕过接口直接访问物理存储。

### 1. 物理层抽象（ETL 层）

| 接口 / 类型 | 文件 | 职责 |
| :--- | :--- | :--- |
| `IMarketMetadata` | `Abstraction/Data/IMarketMetadata.cs` | 统一只读元数据契约（描述时间与代码维度及物理寻址） |
| `IMutableMarketMetadata` | `Abstraction/Data/IMutableMarketMetadata.cs` | 动态追加元数据写端契约（实盘增量写入与动态扩列拓宽） |
| `ITimeseriesSource`  | `Abstraction/Data/ITimeseriesSource.cs`   | 批量读取个股序列（Col = 股票，Row = 时间序列） |

**物理实现与设计细节**：
- `TimeseriesSourceBase`: 模板方法抽象基类，收敛参数边界检查、ArrayPool 内存池租借与自适应翻倍扩容、时间戳排序、以及 `MarketDataAligner.AlignAndFill` 全局交易日历投射与 NaN 哨兵填充管线。
- `TimeseriesSourceFactory`: 时序数据源工厂，根据 `StorageResolver.GetFormat(tableId)` 自动派发构建 `CsvTimeseriesSource` 或 `ParquetTimeseriesSource`，调用端零物理格式耦合。
- `ReadSymbolSeries<T>(symbol, fieldName, startIndex, length, destination)`: 直接写入调用方提供的内存块，严格零拷贝；`T : unmanaged` 约束兼容 MMF/连续内存布局。
- `CsvTimeseriesSource`: 遵循 `PartitionMode.Symbol` 强制标准规范，支持 Hive 分区 `{root}/{table_id}/year={yyyy}/{symbol}.csv` 与 Flat 结构；基于 Sylvan.Data.Csv 流式解析，标的代码权威绑定文件名，行内绝无 symbol 列比对与分配开销，泛型分发 `ValueConverter<T>` 零装箱转换。
- `ParquetTimeseriesSource`: 支持按年/月/日三级 Hive 分区 `{mount}/{table_dir}/year={yyyy}/[month={mm}/[day={dd}/]]data.parquet` 或单文件；采用流式无常驻文件池按块提取（`ReadFieldRange`），通过 `Unsafe.As` 零拷贝转换。**实行非空必填清单（`required_fields`）契约**：默认仅对核心结构与基础行情列（`symbol`/`timestamp`/`open`/`high`/`low`/`close`）严禁 NULL，其余衍生列安全映射为 `NaN`/哨兵；支持在 YAML 中通过 `required_fields`（含通配符 `["*"]`）灵活覆写。
- **统一稠密矩阵载体**：系统统一采用 `ChunkMatrix2D<T>`（`IReadOnlyMatrix2D<T>`）作为全市场稠密数据载体。横向截面快照统一由行切片（`ReadOnlyRowView<T>`）提供，纵向时序统一由列切片（`ReadOnlyColumnView<T>`）提供，回测与实盘统一由 Matrix 供给。

### 2. 内存层接口与 Matrix 访问

| 接口 / 类型 | 文件 | 职责 |
| :--- | :--- | :--- |
| `ITimeseriesRegistry` | `Abstraction/Data/ITimeseriesRegistry.cs` | 时序注册中心，统一管理主时序表 `Primary` 与子表 `this[name]`，提供 `IsUpdated` 常数时间变更感知与 `GetTableIndex` |
| `ITimeseriesTable` | `Abstraction/Data/ITimeseriesTable.cs` | 单一时序表契约，提供 `GetMatrix<T>` 返回 `IReadOnlyMatrix2D<T>`、`GetCurrentRowIndex` 时间轴映射与 `GetCurrentRow`/`GetCurrentValue` 切片访问 |
| `ITimeseriesWriter` | `Abstraction/Data/ITimeseriesWriter.cs` | 实盘时序写入与一致性落盘契约（`AppendRow`, `AppendCol`, `Commit`） |
| `IFieldTable` | `Abstraction/Data/IFieldTable.cs` | 标的静态维表契约，单一内核支持动态点查与 `.Get<T>()`/`.As<T>()` 强类型流式 LINQ |
| `IFieldRegistry` | `Abstraction/Data/IFieldRegistry.cs` | 标的静态属性与维表对应契约，支持 1:1 单值点查、1:N 多值标签及 N:1 双向倒排索引选股 |
| `IDataRow` | `Abstraction/Data/IDataRow.cs` | 动态数据行纯契约抽象，物理隔离具体实现 |
| `IEventTable` | `Abstraction/Data/IEventTable.cs` | 异构事件与离散数据表契约，单一内核支持 `[date, symbol]` 复合索引、截面字典遍历与流式 LINQ |
| `IEventRegistry` | `Abstraction/Data/IEventRegistry.cs` | 事件注册表，统一管理外部时态事件流，提供 `HasNewEvents(time, tableName)` 事件到达轻量探测 |

**变更感知掩码与事件到达感知 (Change Mask & Event Detection)**：
1. **位掩码常数时间判定 (`ITimeseriesRegistry.IsUpdated`)**:
   - 引擎使用 64 位无符号位掩码 `_updatedMask` 记录当前时间步各时序表的更新状态，单寄存器位运算完成，零 GC、零装箱；
   - 引擎驱动闭环：回测引擎在启动前由 `BuildStepUpdatedMasks` 预编译每步的位掩码数组，主循环步进时由寄存器级赋值刷新，激活跨周期事件驱动跳步优化；
   - 容量越界防御：分配序号时若 `tableIndex >= 64`，显式抛出 `NotSupportedException` 防御状态穿透；
   - 读无锁并发设计：支持通过 `GetTableIndex(tableName)` 缓存索引，按表名读路径纯无锁并发安全。
2. **多时序 As-Of 因果对齐与时间偏移 (`time_offset`)**:
   - 严格因果律（Zero Lookahead Bias）：回测时间轴完全由主时钟表推进，辅助子表通过 `TimeseriesTimelineRouter.BuildAsOfMap` 预编译为连续数组 `int[] _subRowMap`，仅当 $\tau_{\text{close}} \le t_{\text{primary}}$ 时子表 Bar 才可见；
   - `time_offset` 支持正负双向有符号平移：日内收盘闭合（纯日期日线配 `15:00:00`，缺省为次日零点自然日闭合）、跨时区对齐（如副表 UTC 配 `-8h`）及期末标记时间戳校准（如次日零点配 `-9h`）；
   - 热路径零 GC：`TimeseriesTable` 采用 `HashSet<string>` 消除字段判断闭包，`_matrixCache` 直出只读矩阵实例，固化一维数组迭代调度器消灭集合快照拷贝。
3. **事件到达轻量探测 (`IEventRegistry.HasNewEvents`)**:
   - `HasNewEvents(DateTime time, string? tableName = null)`：在主时钟推进时，常数时间探测指定时刻全表或特定事件表是否存在新到达事件，避免空跑无用事件处理逻辑。

**核心内存约束 (SSOT)**：
1. `ITimeseriesTable.GetMatrix<T>()` 必须返回只读类型 `IReadOnlyMatrix2D<T>`，严禁暴露可写 Matrix。单标的（$N=1$）回测通过 `table.GetSeries<T>()` 获取只读一维时序序列。主表矩阵通过 `registry.Primary.GetMatrix<T>()` 获取，子表矩阵通过 `registry[tableName].GetMatrix<T>()` 获取。
2. 维度严格对齐：`IMarketMetadata.Symbols` 顺序对应列索引；`TradeDates` 顺序对应行索引。
3. 零内存暴露：严禁对外暴露 `List<T>`、`T[]` 等分配型集合供外部持有。
4. **Symbol 维度契约（只增不减，只多不少）**：在系统生命周期内，标的代码（Symbols）具有全局唯一且单调递增的列索引（`SymbolIndex`）。退市标的绝不剔除（以 `NaN` 占位），新增标的只追加在尾部。已有列索引绝对不可变动，杜绝幸存者偏差。

### 3. ChunkMatrix2D 内存容器与视图契约

```
ITimeseriesSource ──(构造时扫描)──► IMarketMetadata (TradeDates, Symbols)
         │
         │  ReadSymbolSeries<T>()
         ▼
  ChunkMatrix2D<T> ──(实现)──► IReadOnlyMatrix2D<T> ──► ITimeseriesTable.GetMatrix<T>()
```
- 架构归属：核心抽象契约与切片内存视图统一位于 `CarrotBacktesting.NET.Abstraction.Data`。
- 关键类型：`ChunkMatrix2D<T>`、`IReadOnlyMatrix2D<T>`、`IMatrix2D<T>`、`ReadOnlyRowView<T>`、`ReadOnlyColumnView<T>`、`RowView<T>`、`ColumnView<T>`、`MatrixExtensions`。

### 4. 异构事件流系统 (Event System)

针对复权因子、龙虎榜、分红、停牌等异构 KV 数据，采用与稠密矩阵分离的多模态双轨架构：

| 特性 | **ITimeseriesRegistry (稠密矩阵)** | **IEventRegistry (稀疏事件/KV)** |
| :--- | :--- | :--- |
| **物理形态** | 连续内存块 (`ChunkMatrix2D`, MMF) | 字典树、实体列表 (`Dictionary<DateTime, Dictionary<string, IReadOnlyList<T>>>`) |
| **访问范式** | 批量切片、二维索引 `(row, col)` 访问 | 随机、点对点 `(date, symbol)` 检索 |
| **应用场景** | 向量化指标计算（OHLCV、MACD、因子合成） | 决策分支（停牌拦截、分红除权、事件驱动） |
| **对齐要求** | **强对齐**（日期与代码矩阵完整填补） | **弱对齐**（发生时存在记录，无需空位对齐） |
| **优化目标** | **高吞吐 (Throughput)**，连续内存向量化批处理 | **低延迟 (Latency)**，O(1) 常数时间点查 |

- **EventTable**: 单一内核事件表，支持二维复合索引 `table[date, symbol][col]`、强类型点查 `table.Get<T>(date, symbol)` 与流式 LINQ `table.As<T>(date)` / `table.As<T>(symbol)` / `table.As<T>()`；支持时间单调递增日期集合 `table.Dates`；支持通过 `table[date]` 获取当日截面字典（`IReadOnlyDictionary<string, IReadOnlyList<IDataRow>>`）与全局广播事件（`TryGetGlobal`）。
- **EventSourceFactory**: 工厂类，自动检测 CSV/Parquet 格式，通过 `EntityMapper` 表达式树预编译原生委托 `Func<string[], T>` 高速映射，支持构造函数参数名与列名无序自适应绑定，零装箱、零反射开销；支持按回测时间区间动态执行物理年份分区剪枝。
- **EventRegistry**: 事件流注册中心，统一管理事件表，支持索引器 `Events["name"]` 与 `Events.GetTable("name")`。

### 5. 标的静态属性与维表子系统 (Fields System)

管理板块、概念、行业及标的静态资料等无时间戳平铺维表（如东财行业对应表、东财概念对应表）：
- **IFieldTable**: 静态维表契约，单一内核同时提供免定义动态链式索引 `Fields["industry"][symbol]["col"]`、强类型点查 `table.Get<T>(symbol)`、强类型谓词倒排选股 `table.GetKeys<T>(predicate)`、强类型流式 LINQ `table.As<T>()` 与代码键值对流 `table.AsPairs<T>()`，支持 `table.Keys` 与 `foreach` 迭代，以及双向倒排选股池圈选与多模查询：
  - 动态全局倒排选股：`table.GetKeys("低空经济")`（省略列名，全表全列倒排检索）；
  - 动态指定列倒排选股：`table.GetKeys("钼", "board_name")`；
  - 强类型谓词选股：`table.GetKeys(x => x.BoardName == "钼")`（编译期安全保障，消除硬编码字符串拼写错误）；
  - 1:N 便捷多值提取：`table.GetValues("sh.600000", "board_name")`；
  - 1:N 多行安全获取：`table.GetRows("sh.600000")`。
- **FieldRegistry**: 标的维表注册中心，支持 `Fields["table"]` 索引器获取维表。
- **FieldSourceFactory**: 物理维表加载工厂，支持 CSV 与 Parquet 平铺表直接映射为单一内核动态维表（`FieldTable`），支持通过 `requiredFields` 校验指定非空列。

### 6. 存储调度与元数据注册 (StorageResolver & TableMetadata)

- **单一内核实例与正交职责**:
  - **`IStorageResolver` / `StorageResolver`**：数据区单一权威调度实例内核，支持多挂载点（`Mounts`）与 `metadata.json["table_id"]` 逻辑表跨区寻址（First-match wins），以及 Flat / Hive（`year`/`month`/`day`）多级分区拓扑缓存剪枝，全系统由 `DataConfig.CreateResolver()` 单点构建复用，随作用域 GC 回收。
  - **`TableMetadata`**：不可变元数据聚合模型（单一事实来源 SSOT），强类型统筹 `StorageFormat`、`StorageLayout`、`TableCategory`、`PartitionMode` 与 Schema 字段。
  - **`TableMetadataInferer`**：内部无状态静态纯函数，仅在表目录缺少 `metadata.json` 时流式嗅探样本文件推断 Schema，用完即走，零实例状态。
- **直通优化与工厂解耦**:
  - 工厂层（`TimeseriesSourceFactory`, `EventSourceFactory`, `FieldSourceFactory`）负责将调度器解构出 `TableMetadata` 并精准注入给底层驱动；
  - 时序数据源驱动（`TimeseriesSourceBase`, `ParquetTimeseriesSource`, `CsvTimeseriesSource`）直接持有不可变 `TableMetadata`，在冷块加载寻址时直通调用 `resolver.ResolvePhysicalFiles(_metadata, ...)`，完全跳过字典哈希查询与冗余计算，寻址复杂度降为 $O(1)$；离散驱动（Events & Fields）彻底不持有 Resolver 引用。
- **纵向批量加载流程**:
  1. `StorageResolver.ResolvePhysicalFiles()` 按表与日期区间返回物理文件列表。
  2. `CsvTimeseriesSource` / `ParquetTimeseriesSource` 构造时扫描文件建立代码与全局交易日并集（Schema 字段由 `IMarketMetadata` 自包含权威供给，零外部耦合）。
  3. `TimeseriesRegistry.GetMatrix<T>()` 调度 `TimeseriesCacheManager<T>`，优先检查外置 `ITimeseriesCache`（`Data.Cache.Dir`，按 `{tableId}/{range}` 区间隔离、LZ4 原生块压缩与 `ChunkMb` 默认 64MB 自动换算的 2 的幂分块），命中时直接单块解压注入非托管连续内存返回 `ChunkMatrix2D<T>`；未命中或不兼容时流式按页从源数据写入持久化缓存。内存采用定长环形槽位管理（`CacheConfig` 与 `TimeseriesCacheOptions` 均默认 `MaxChunks = 4`），通过单指令双边界检查拦截越界访问；引擎推进时通过 `StepTo` 自动滑动窗口淘汰冷块，并由后台异步预读（`prefetch`，默认 true；实盘 Living 下一票否决强行关闭）下一块。实盘单行追加由 `TimeseriesCacheManager.AppendRow` 驱动，达到分页边界时自动执行跨页轮转（Rollover），并通过 `Commit()` 精准增量落盘活跃分块，历史分块零写放大。单标的回测（$N=1$）可通过 `provider.GetSeries<T>()` 直接获取全周期只读一维列视图。策略回溯深度通过 `IStrategy.Lookback`（默认 200）与 `IStrategyPipeline.Lookback`（子策略自动取最大值）统筹定义。
- **ReadSymbolSeries 核心机制**:
  - 方法契约：`ReadSymbolSeries(symbol, fieldName, startIndex, length, destination)`
  - CSV：定位 `{symbol}.csv` 逐行流式解析，按日期二分查找写入 `destination`，通过 `ValueConverter<T>` 零装箱转换。
  - Parquet：流式打开命中的物理文件，按 RowGroup 提取后即释放，通过 `Unsafe.As` 零拷贝转换。

### 7. 数据层模块化物理布局 (Data Directory Structure)

`CarrotBacktesting.NET/Data/` 遵循领域高内聚（Package by Feature）与单一事实来源原则，纵向按业务子领域划分，统一归纳于 `CarrotBacktesting.NET.Data` 根命名空间：
- `Timeseries/`: 时序数据完整纵向子系统（稠密矩阵数据流）。
  - `Storage/`: 底层时序物理源驱动 (`TimeseriesSourceBase`, `CsvTimeseriesSource`, `ParquetTimeseriesSource`, `TimeseriesSourceFactory`)。
  - `Cache/`: 时序分块本地存储与内存页槽位管理 (`ITimeseriesCache`, `TimeseriesCache`, `TimeseriesCacheManager`)。
  - `Matrix/`: 连续二维非托管矩阵容器与行列切片视图 (`ChunkMatrix2D`, `MatrixExtensions`, `Views/`)。
  - `Metadata/`: 二维矩阵坐标系（代码池与日历网格）(`DynamicMarketMetadata`)。
  - `Registry/`: 统一供给门面与装配工厂 (`TimeseriesRegistry`, `TimeseriesTable`, `TimeseriesRegistryFactory`, `TimeseriesTableFactory`)。
  - `Utils/`: 交易日历网格对齐与缺失值填充 (`MarketDataAligner`)。
- `Events/`: 异构事件完整纵向子系统（离散稀疏数据流）。
  - `Storage/`: 底层事件物理抽取驱动 (`CsvEventSource`, `ParquetEventSource`, `EventSourceFactory`)。
  - 核心结构：事件表 (`EventTable`)、注册中心 (`EventRegistry`) 与装配工厂 (`EventRegistryFactory`)。
- `Fields/`: 标的静态属性与维表子系统（行业/概念/分类维表与双向倒排选股）。
  - `FieldTable`: 标的维表容器（支持动态 `IDataRow` 与强类型流式映射）。
  - `FieldRegistry`: 标的维表注册中心。
  - `FieldRegistryFactory`: 标的维表注册中心装配工厂（支持从配置清单批量装配）。
  - `FieldSourceFactory`: 静态维表加载驱动（支持 CSV/Parquet 平铺表直接映射为维表）。
- `Common/`: 跨模态共享底层基础设施。
  - `StorageResolver`: 数据区统一物理存储调度与元数据注册中心单一内核实例。
  - `IStorageResolver`: 存储调度与元数据瘦契约。
  - `TableMetadata`: 数据表权威不可变元数据聚合模型（SSOT）。
  - `TableMetadataInferer`: 内部无状态自描述推断工具（纯函数）。
  - `StorageFormat`, `StorageLayout`, `TableCategory`, `PartitionMode`: 存储层强类型领域枚举。
  - `DefaultDataColumns`: 默认标的与双时间轴基础列名契约（收敛 symbol/datetime/timestamp/date 保留字段与候选列表）。
  - `DataRow`: 轻量动态行数据结构（实现 `IDataRow`）。
  - `EntityMapper`: 通用表达式树预编译构造器（原生 IL 速度映射，零装箱，带字段上下文强类型异常防御）。
  - `CsvReaderExtensions`: CSV 流式读取通用扩展（安全探测列、列序号字典映射、混合日期解析、无装箱泛型转换）。
  - `ParquetReaderExtensions`: Parquet 列式读取通用扩展（大小写不敏感字段查找、全类型批量字符串列归一化、强类型日期列读取、Task.Run 异步隔离防死锁）。

### 8. 策略层模块化物理布局 (Strategy Directory Structure)

`CarrotBacktesting.NET/Strategy/` 遵循扁平高内聚原则，统一归纳于 `CarrotBacktesting.NET.Strategy` 根命名空间：
- `RuleStrategyBase.cs`: 规则交易便利模板基类（内置标的遍历与持仓状态分发至 `CheckEntry` 与 `CheckExit`）。
- `StrategyPipeline.cs`: 组合管线抽象基类（Lookback 递归聚合、不可变数组密封固化、生命周期分发、Roslyn ALC 收集管理、`Sequential()` 与 `Parallel()` 静态工厂）。
- `SequentialPipeline.cs`: 串行组合管线实现（严格按序单线程驱动各子策略 `OnUpdate` 与 `OnEvent`）。
- `ParallelPipeline.cs`: 并行组合管线实现（默认单线程安全执行，开启 `Concurrent` 后利用 `Parallel.For` 零 GC 委托复用多核并发驱动 `OnUpdate` 与 `OnEvent`）。
- `StrategyPipelineFactory.cs`: 策略管线装配工厂（接收强类型 `PipelineConfiguration` 配置或 YAML 文件路径装配管线，底层由 `PipelineConfigLoader` 负责 YAML 反序列化，支持强类型 `PipelineMode` 模式分发、嵌套子管线展开与属性参数反射注入）。
- `RoslynStrategyCompiler.cs`: 内置 Roslyn 动态 C# 源码内存编译器（位于 `CarrotBacktesting.NET/Scripting/`）。

---

## 四、经纪商与交易所体系 (Broker & Exchange Architecture)

> 💡 客户端经纪商与账户账本深度设计详见 [客户端经纪商与账户账本体系 (docs/broker.md)](docs/broker.md)；交易所仿真、挂单簿与撮合引擎深度设计详见 [交易所仿真与集中撮合体系 (docs/exchange.md)](docs/exchange.md)；交易规则与 Hook 详细配置详见 [配置体系与 Hook 规范 (docs/configuration.md)](docs/configuration.md)。

系统贯彻单一事实来源（SSOT）与职责分离原则，将交易账户管理与集中撮合交易所实施物理隔离：

### 1. 架构职责划分与数字孪生解耦
- **客户端领域 (`Engine/Broker/`)**：负责管理投资者账户的资金账本、持仓批次、两阶段预冻结资产及订单生命周期追踪，面向策略层暴露统一门面 `IBroker`。
- **交易所领域 (`Engine/Exchange/`)**：负责维护集中撮合挂单簿深度、限价判定、摩擦成本计算（滑点与手续费）、流动性硬约束与涨跌停拦截，面向引擎暴露 `ISimulatedExchange`。
- **网关抽象与实盘对称**：客户端 `Broker` 仅单向依赖统一网关契约 `IExchangeGateway`。回测时装配 `SimulatedExchangeGateway`，实盘时平滑替换为真实柜台网关（如 `CTPGateway` 或 `BinanceGateway`），策略层代码保持完全一致。

### 2. 核心契约分层

| 契约 / 类型 | 文件 | 职责说明 |
| :--- | :--- | :--- |
| `IBroker` | `Abstraction/Engine/IBroker.cs` | 客户端交易账户统一门面瘦契约：资金持仓查询、直通高频交易动词（`Buy`/`Sell`/`ClosePosition`/`StopLoss`/`TakeProfit`/`Bracket`）、订单提交与撤销、异步回报通知（`Step` 与 `SyncState` 物理隔离于 `IBrokerEngineDriver` 专有契约） |
| `IExchangeGateway` | `Abstraction/Engine/IExchangeGateway.cs` | 通用物理网关契约：报单 `SendOrder`、撤单 `CancelOrder`、成交回报 `OnExecution`、订单状态流转 `OnOrderStateChanged` |
| `IExchangeGatewayProvider` | `Abstraction/Engine/IExchangeGatewayProvider.cs` | 交易所网关提供者显式契约：受保护地访问底层网关，避免外部策略直接穿透两阶段预冻结 |
| `ISimulatedExchange` | `Abstraction/Engine/ISimulatedExchange.cs` | 仿真交易所驱动契约：离线时间步推进 `Step`、纯行情切片驱动撮合 `OnMarketData`、时钟显式校准 `SetCurrentTime`、当前行情物理切片查询 `GetBar` |
| `Broker` | `Engine/Broker/Broker.cs` | 客户端经纪商门面实现：维护订单生命周期追踪、锁外调用网关、锁外派发异步事件（Open Calls） |
| `AccountLedger` | `Engine/Broker/AccountLedger.cs` | 纯财务账户账本（SSOT）：资金管理、两阶段挂单冻结（Phase 1 `TryFreeze` / Phase 2 `CommitFill`）、零现金平仓支持与 T+N 跨日划转 |
| `PositionData` | `Engine/Broker/PositionData.cs` | 单标的持仓实体与批次队列：总持仓、冻结持仓、可用持仓、纯净加权成交均价（不含费用）、在途开仓手续费池（`OpenCommission` 等比分摊）、`PendingLots` 结算队列 |
| `FeeCalculator` | `Engine/Broker/FeeCalculator.cs` | 手续费单一事实来源（SSOT）无状态纯函数：统筹费率、最低费用与自定义委托计算 |
| `SimulatedExchangeGateway` | `Engine/Exchange/SimulatedExchangeGateway.cs` | 仿真交易所网关：单一撮合内核 `MatchSymbolOrders`、锁外派发回报 `DispatchReports`、纯行情驱动 `OnMarketData` |
| `OrderBook` | `Engine/Exchange/OrderBook.cs` | 标的桶化 FIFO 限价挂单簿：时间优先排队撮合、`_ordersById` 常数时间撤单寻址、空桶物理注销杜绝内存泄漏 |
| `MatchingEngine` | `Engine/Exchange/MatchingEngine.cs` | 纯计算撮合引擎：无状态纯函数、Maker/Taker 规则分发、动态滑点模型与限价截断保护、流动性与涨跌停拦截 |

### 3. 核心机制与架构约束

1. **两阶段挂单冻结、通用净持仓与结算状态机**：
   - **Phase 1: 预冻结 (`TryFreeze`) 与通用净持仓（Netting）**：
     - **原生 `ReduceOnly` 一等公民契约**：`OrderRequest` 引入核心属性 `bool ReduceOnly = false`。保护性平仓及条件单门面（`ClosePosition`、`StopLoss`、`TakeProfit`、`Bracket`）内部自动绑定 `ReduceOnly: true`。
     - **纯平仓意图守卫 (`ReduceOnly == true`)**：严格限制只平现有持仓绝对值（`|Total|` 向 0 收敛），可用平仓不足或无持仓立即拒单，`openQty` 恒为 0，绝对防范反手开仓。
     - **通用自由交易 (`ReduceOnly == false`) 与多空 100% 镜像对称翻仓**：多头卖出（$Q \le Total$ 平多，$Q > Total$ 多翻空）；空头买入（$Q \le |Total|$ 平空，$Q > |Total|$ 空翻多）。翻仓前提要求原方向持仓全部可用无挂单冻结（防并发双花竞争），自动切分为 `closeQty` 与 `openQty`。纯平仓部分预冻结现金恒为 `0.0`，原生支持零现金卖出平仓。
   - **Phase 2: 成交核销 (`CommitFill`)**：按实际成交逐段核销冻结资产，遵循资金持仓守恒结算；多次部分成交时严格按实际成交量先核销平仓、再累加开仓，多空跨越零点（Zero-Crossing）平滑无脏状态。
   - **解冻回滚 (`Unfreeze`)**：遇拒单或撤单全额解冻，多空负数可用持仓与现金双向对称回滚，退出保持零脏状态。
2. **纯计算撮合与纯行情驱动**：
   - 撮合引擎为无状态纯函数，离线时间步（`Step`）与增量行情（`OnMarketData`）统一收敛至私有单一内核 `MatchSymbolOrders` 撮合，不依赖离散业务事件。
   - 标的挂单队列遵循严格 FIFO 时间优先，空桶即时注销防止内存泄漏。
3. **并发线程安全与开放调用 (Open Calls)**：
   - 客户端 `Broker` 严禁持有内部 `_syncLock` 调用网关（`SendOrder`/`CancelOrder`）或派发外部事件（`OnTrade` 等），所有对外交互严格在释放锁后（锁外开放调用）执行，从架构层面杜绝死锁。
   - 对 128 位 `decimal` 关键状态读取施加锁保护，防止多寄存器数值撕裂读。
4. **对称 Hook 矩阵与实盘对账**：
   - 遵循“静态配置覆盖常规场景，对称 Hook 动态接管定制逻辑”原则，支持流动性、手续费、滑点、涨跌停、结算天数与合约乘数的自定义注入（详见 [docs/configuration.md](docs/configuration.md)）。
   - 实盘支持通过 `broker.SyncState(liveCash, livePositions)` 进行盘前或断线重连后的原子对账重置。
5. **券商端条件风控算法单体系 (Broker-hosted Algo Orders)**：
   - 止损单（`Stop` / `StopLimit`）、止盈单（`TakeProfit` / `TakeProfitLimit`）与成对互斥括号单（`Bracket` / `OcoGroupId`）权威单点托管于 `Broker`（`OrderStatus.Pending`）。
   - **触发前零冻结与默认 GTC**：持仓与资金在未触发前维持 100% 可用，彻底消除止损止盈双挂持仓死锁；未显式指定 TIF 时默认强制为 `TimeInForce.GoodTilCanceled` 防止隔夜持仓裸奔。
   - **四象限定价与单点纯函数裁决**：跳空开盘按 Open 惩罚成交（多头低开/空头高开），盘中击穿按 StopPrice 成交，高开止盈享受 Open 价格改善；双触碰悲观仲裁优先执行止损；触发瞬间由 Broker 权威校验 `TryFreeze`，冻结成功后转入正式报单无缝接入 `MatchingEngine` 的 `VolumeLimit` 与 `CheckLimit` 机制。

---

## 五、引擎与驱动层契约 (Engine & Execution Layer Contracts)

> 💡 详细生命周期五态有限状态机、时间步推进流水线与检查点持久化详见专门白皮书 [核心引擎与执行体系 (docs/engine.md)](docs/engine.md)。

### 1. 引擎层核心契约与实现 (`CarrotBacktesting.NET.Engine`)

| 契约 / 类型 | 文件 | 职责说明 |
| :--- | :--- | :--- |
| `IEngine` | `Abstraction/Engine/IEngine.cs` | 核心驱动瘦接口，支持 `Run` / `RunAsync` / `Pause` / `Resume` / `Stop` 与只读 `Context` 暴露 |
| `ICheckpointable` / `ICheckpointable<TState>` | `Abstraction/Engine/ICheckpointable.cs` | 检查点持久化能力契约（强类型泛型状态与备忘录模式），支持 `SaveCheckpoint` / `RestoreCheckpoint` 与逐层无损状态断点续跑 |
| `BacktestingEngine` | `Engine/BacktestingEngine.cs` | 回测驱动单一权威内核，实现 `IEngine` 与 `ICheckpointable`，统筹时间步切片裁剪、缓存滑动、跨日结算驱动、事件派发与策略生命周期 |
| `LivingEngine` | `Engine/LivingEngine.cs` | 实盘事件驱动执行引擎，支持异步行情监听、实时 Bar 追加与实时风险监控 |
| `IEngineContext` | `Abstraction/Engine/IEngineContext.cs` | 策略运行环境，封装 `ITimeseriesRegistry`, `IBroker`, `IMarketState`, `IEventRegistry`, `IFieldRegistry`, `IIndicatorRegistry`、当期极简取价门面及权威账户持仓门面 |
| `EngineContext` | `Engine/EngineContext.cs` | 策略运行上下文权威实现，单例常驻，热路径零堆分配（零 GC），支持类型化插件与扩展组件注入 |
| `IIndicatorRegistry` | `Abstraction/Indicators/IIndicatorRegistry.cs` | 全局指标注册中心统一契约，定义声明式指标注册与查询门面 |
| `IndicatorRegistry` | `Indicators/IndicatorRegistry.cs` | 全局指标注册中心权威实现，实现 `IIndicatorRegistry`，统一管理全市场标的池，热路径单次泵送与步进更新 |
| `IMarketState` | `Abstraction/Engine/IMarketState.cs` | 市场黑板上下文，支持策略间跨层异步状态共享 |
| `MarketState` | `Engine/MarketState.cs` | 通用强类型黑板实现，基于 ConcurrentDictionary 保证并发安全与类型单例索引 |
| `IMonitor` | `Abstraction/Engine/IMonitor.cs` | 统一监控抽象，管理日志输出、指标采集与告警 |
| `NullMonitor` | `Engine/NullMonitor.cs` | 零开销默认空监控实现（Null Object Pattern） |
| `ConsoleMonitor` | `Engine/ConsoleMonitor.cs` | 控制台采样节流监控与进度上报实现，实现 `IMonitor` 与 `IProgress<EngineProgress>` |
| `EngineProgress` | `Abstraction/Engine/EngineProgress.cs` | 引擎任务进度数据传输对象（当前步、总步数、当前时间、执行速度） |
| `ITradingRecorder` | `Abstraction/Analysis/ITradingRecorder.cs` | 交易事实记录器契约，管理交割单、平仓记录、未平仓持仓快照、资产曲线与信号打点 |
| `TradingRecorder` | `Analysis/TradingRecorder.cs` | 纯事实记录器权威实现，热路径零额外撮合开销，实现 `ITradingRecorder` 与 `ICheckpointable<TradingRecorderSnapshot>` |
| `TradingResult` | `Abstraction/Analysis/TradingResult.cs` | 综合交易结果模型，完整聚合交割单、平仓记录、期末在手持仓、步进资产曲线与每日快照 |
| `IAnalysisEngine` | `Abstraction/Analysis/IAnalysisEngine.cs` | 绩效分析与评估调度契约，方法 `Analyze(result, options, timeseries)` |
| `AnalysisEngine` | `Analysis/AnalysisEngine.cs` | 绩效分析调度引擎，统筹装配五大 Statistics，详见专门白皮书 [绩效分析与报表子系统 (docs/analysis.md)](docs/analysis.md) |
| `PortfolioAnalyzer` | `Analysis/Analyzers/PortfolioAnalyzer.cs` | 垂直切片单文件内聚：第一层组合净值与风险分析器，同文件包含不可变产物 `PortfolioStatistics` (实现 `IAnalysisResult`) 与静态工厂转发 |
| `CapitalAnalyzer` | `Analysis/Analyzers/CapitalAnalyzer.cs` | 垂直切片单文件内聚：第二层资本利用与敞口分析器，同文件包含不可变产物 `CapitalStatistics` 与静态工厂转发 |
| `TradeAnalyzer` | `Analysis/Analyzers/TradeAnalyzer.cs` | 垂直切片单文件内聚：第三层交易行为与执行归因分析器，同文件包含不可变产物 `TradeStatistics`、`ExitTimingStatistics` 与静态工厂转发 |
| `CostAnalyzer` | `Analysis/Analyzers/CostAnalyzer.cs` | 垂直切片单文件内聚：第四层现实交易成本与损耗分析器，同文件包含不可变产物 `CostStatistics` 与静态工厂转发 |
| `SignalAnalyzer` | `Analysis/Analyzers/SignalAnalyzer.cs` | 垂直切片单文件内聚：第五层独立 Alpha 信号前向质量评估分析器，同文件包含不可变产物 `SignalStatistics`、`SignalHorizonStatistics`、`SignalSampleStatistics` 与静态工厂转发 |
| `AnalysisReport` | `Abstraction/Analysis/AnalysisReport.cs` | 综合分析报告聚合根，包含 `Facts`, `Portfolio`, `Capital`, `Trades`, `Cost`, `Signals` 与扩展工件黑板 |
| `IAnalyzer` | `Abstraction/Analysis/IAnalyzer.cs` | 外部扩展分析器契约与 `AnalyzerBase<T>`，支持外部自定义分析测量插件挂载 |
| `ConsoleExporter` | `Analysis/Exporters/ConsoleExporter.cs` | 基于 Spectre.Console 的控制台绩效分析报表导出器，支持强类型配置开关与深色 HTML 一键落盘 |
| `IReportExporter` | `Abstraction/Analysis/IReportExporter.cs` | 报表导出器契约，解耦终端与外部交付介质，详见专门白皮书 [报表导出与呈现子系统开发指南 (docs/exporter.md)](docs/exporter.md) |

### 2. 实盘与回测双轨运行模型 (Living & Backtesting Dual-Engine Alignment)

策略体系遵循“单一内核”与“物理对称”原则，策略业务逻辑不感知运行环境差异：
1. **统一上下文驱动 (`IEngineContext`)**:
   - 策略面向统一抽象接口编程，回测注入 `BacktestContext`，实盘注入 `LivingContext`；
   - 报单、撤单与持仓查询均统一调用 `context.Broker`，实盘直接路由至真实交易所网关。
2. **行情矩阵供给对齐 (`AppendRow` 机制)**:
   - 实盘引擎收到交易所推送的新 1 分钟 Bar 时，调用底层 `TimeseriesCacheManager.AppendRow(...)` 增量写入非托管连续内存末尾，并将 `CurrentIndex` 指针自增 1，然后触发 `pipeline.OnUpdate(context)`；
   - 策略读取到的依然是紧凑的 `ReadOnlyRowView<T>`，所有指标计算函数与回测保持完全兼容。
3. **实盘历史数据自动预热 (History Warmup)**:
   - 实盘进程启动时，在执行 `Compile()` 后直接读取 `pipeline.Lookback`（全管线最大回溯依赖）；
   - 在触发 `OnStart(context)` 之前，引擎自动从外部行情源预先拉取前 $N$ 根历史 Bar 填充矩阵槽位。
4. **免停机热重载 (Live Hot-Reload)**:
   - 基于 `CollectibleAssemblyLoadContext`，实盘运行期若需要更新 Alpha 因子源码，可动态重新编译新 `.cs` 脚本，热插拔替换管线中的子节点，卸载的程序集元数据由 GC 回收。

### 3. 吞吐性能分级与横向基准 (Throughput Benchmarks)

#### (1) 数据体量物理锚点 (全市场 1 分钟线)
- **A 股市场规模**: 约 5,000 只标的；
- **日历网格**: 每年约 250 个交易日；
- **日内周期**: 每个交易日 240 根 1 分钟 Bar；
- **年化 Bar 体量**: $5,000 \times 250 \times 240 = \mathbf{300,000,000}$ (3 亿) Bars/年。

#### (2) 吞吐能力分级测算 (现代 x86_64 CPU + .NET 10)
| 测试模式 / 策略复杂度 | 预期吞吐量 (Bar/s) | 3 亿 Bar (1 年全市场 1m) 耗时 | 物理耗时与瓶颈深度归因 |
| :--- | :---: | :---: | :--- |
| **空策略 / 纯矩阵扫描 (Baseline)** | **2,000 万 ~ 5,000 万** | **6 ~ 15 秒** | 非托管 `ChunkMatrix2D` 连续内存，L1/L2 Cache 预取命中率 > 98%，消除 JIT 数组越界检查，单 Bar 仅需 20~50 纳秒，零 GC 暂停。 |
| **纯信号打点评估 (Alpha 信号)** | **1,000 万 ~ 2,500 万** | **12 ~ 30 秒** | 绕过撮合器与订单持仓状态机，直接在连续特征上评估 IC/IR 与胜率，单标的浮点运算极度紧凑。 |
| **经典技术指标 / CTA / 均线策略** | **200 万 ~ 800 万** | **35 ~ 150 秒** | 计算滑动均线、ATR 等浮点数学运算，工作集从 L1/L2 溢出至 L3 缓存，订单状态与持仓事件入队。 |
| **全市场截面选股 + Top-K 排序 + 调仓** | **50 万 ~ 200 万** | **150 ~ 600 秒** | 每 1 分钟对全市场 5,000 只标的进行一次 $O(N \log N)$ 排序并计算目标权重。 |

#### (3) 主流量化框架横向性能对比
| 框架与生态 | 核心实现语言 | 空策略吞吐 (Bar/s) | 真实策略吞吐 (Bar/s) | 3 亿 Bar 回测所需时间 | 架构机制与优劣势剖析 |
| :--- | :--- | :---: | :---: | :---: | :--- |
| **Backtrader** | 纯 Python | ~70,000 (7 万) | ~20,000 ~ 30,000 | > 1.2 小时 | 纯 Python 对象模型，依靠生成器与类封装，高频全市场分钟级回测吞吐受限。 |
| **VNPY** | Python / C++ | ~150,000 (15 万) | ~50,000 ~ 100,000 | 约 50~100 分钟 | 单线程事件驱动，事件字典频繁在 Python 层解包，受制于 GIL 锁与高频事件路由损耗。 |
| **QuantConnect (Lean)** | C# (.NET) | ~800,000 (80 万) | ~200,000 ~ 500,000 | 约 10~25 分钟 | 概念设计完整，但每时间步包装 `Slice` 与 `Dictionary`，堆分配与 GC 压力较大。 |
| **NautilusTrader** | Rust / Cython | ~2,500,000 (250 万) | ~800,000 ~ 1,500,000 | 约 3~6 分钟 | 原生零 GC 架构，Tick 级事件仿真严谨，单事件逐一路由面对全市场矩阵吞吐存在上限。 |
| **VectorBT** | Python / Numba | 2,000 万 ~ 5,000 万 | 1,000 万 ~ 3,000 万 | 约 10~30 秒 | 纯矩阵向量化广播速度快，但无法处理真实订单状态机、T+1、流动性拦截与路径依赖。 |
| **CarrotQuant .NET** | **现代 C# (.NET 10)** | **2,000 万 ~ 5,000 万** | **200 万 ~ 800 万** | **约 35~120 秒** | **兼具矩阵高吞吐与订单撮合保真度**。非托管连续内存 + AsOf 时间片 + 对称 Hook 拦截。 |

### 4. 统一取价与负向时序回溯门面与除权因子专职管理 (Pricing Facades & Adjustment Provider)

1. **统一取价与时序负向回溯门面 (`GetClose`, `GetOpen`, `GetHigh`, `GetLow`, `GetVolume`, `GetField`)**:
   - `EngineContext` 原生提供 12 个核心取价门面，统一返回原生 `double`，支持标的代码（`string symbol`）与标的全局列索引（`int symbolIndex`）双重载；
   - **负向时序回溯因果律守恒**: 统一支持 `int offset = 0` 历史回溯参数。`offset <= 0` 严格指向过去或当期（例如 `offset = -1` 获取昨日价），内部时序与因子严格对应历史时刻；当 `offset > 0` 时显式通过 Cold Throw 抛出强类型 `ArgumentOutOfRangeException`，在契约层彻底杜绝前瞻偏差（Look-ahead Bias）；
   - **热路径极致内联与零 GC**: 内部对 OHLCV 矩阵实施单次惰性解析缓存（`_resolvedClose` 等），无符号位运算消除下界检查，提取 Cold Throw 消除 IL 膨胀，确保 RyuJIT 激进内联，百万步热循环堆分配严格为 **0 bytes**。
2. **复权口径严格解耦 (`PriceMode.Post` vs `PriceMode.Raw`)**:
   - **约定优于配置**: 门面方法缺省复权模式均为 `PriceMode.Post`（后复权），消除除权除息造成的虚假价格断崖；如需原始未复权价，直接通过命名参数 `mode: PriceMode.Raw` 传入；
   - **撮合与核算 100% 物理隔离**: 交易所撮合（`SimulatedExchangeGateway`）、订单簿（`OrderBook`）与资产账本（`AccountLedger`）强制绑定物理真实原价（Raw），完全与策略分析用的后复权价（Post）物理隔离。
3. **成交量（Volume）物理守恒与白名单防护**:
   - `GetVolume` 契约固定返回物理原始成交量（Raw 股数），无论传入何种复权模式均绝不乘复权因子，坚决杜绝因价格复权计算虚假放大成交量；
   - `GetField` 引入 `_priceFields` 白名单校验，仅对声明的价格字段在 Post 模式下乘因子，市盈率（PE）、换手率、成交笔数等非价格衍生字段严格受白名单保护，杜绝误乘。
4. **除权因子专职管理 (`AdjustmentProvider`) 与本地 LZ4 缓存**:
   - 彻底与策略事件流（`Events`）解耦，废除 `IsCumulative` 临时补丁，由专职的 `AdjustmentProvider` 统一接管因子生命周期；
   - **复用全局外置缓存配置 (`Data.Cache`)**: 当全局开启 `Cache` 且配置 `Dir` 时，优先探测外置区间隔离的 LZ4 块压缩缓存（`{Dir}/{tableId}/{yyyyMMdd}_{yyyyMMdd}/`），严格校验标的代码池列宽与全序列交易日历；命中时直接解压为非托管矩阵，原始除权文件 **0 读取、0 堆解析**，启动耗时收敛至 ~5ms；
   - **全历史滚存与非交易日推进**: 缓存未命中时专职加载完整历史除权事件，有序迭代器自动推进合并周末/节假日事件，并执行行情跨模态时序前置严格比对与 Warning 诊断。

---

## 六、流式指标与计算属性体系 (Indicator & Computed Property Architecture)

> 💡 详细增量流式经典指标库、数值计算特性与双模极速开发实战详见专门白皮书 [流式指标与计算属性开发指南 (docs/indicators.md)](docs/indicators.md)。

### 1. 指标体系分层契约与核心实体模型
CarrotQuant .NET 遵循瘦契约与分层隔离原则，指标体系收敛为以下核心模型：
- **`IIndicatorRegistry` (`Abstraction/Indicators/IIndicatorRegistry.cs`)**:
  - 全局指标注册中心契约，面向策略与上下文暴露 `GetOrAdd`、`Add`、`GetPool` 与 `Get` 门面；对策略层屏蔽内部引擎时间步驱动与重置方法。
- **`IndicatorRegistry` (`Indicators/IndicatorRegistry.cs`)**:
  - 全局指标注册中心权威实现，实现 `IIndicatorRegistry`；
  - 引擎内部持有具象类引用，直接执行 `_indicators.Step(_context)` 泵送；
  - 基于显式双重检查锁定（DCL）实现并发线程安全，杜绝多线程竞争创建多余标的池（幽灵指标池）；
  - 维护写时复制（COW）不可变快照数组 `volatile IndicatorPool[] _activePools`，主循环每步执行局部变量快照读取，100% 纯无锁推进且零 GC。
- **`IIndicatorStream` (`Abstraction/Indicators/IIndicatorStream.cs`)**:
  - 只读指标时序数值流纯契约，专为指标产出的数值序列设计（如 MACD 的 DIF/DEA、布林带上轨/下轨、或单值指标自身的数据线）；
  - 属性暴露最新值 `Current`（等价于 `this[0]`）、预热指示 `IsReady`；
  - 负数时序索引器 `this[int offset]`：统一以 `0` 代表当期，`-1` 代表上期；当 `offset > 0` 时显式抛出 `ArgumentOutOfRangeException`，**在契约层彻底杜绝前瞻偏差（Look-ahead Bias）**；不包含 `Update` 或 `Reset` 驱动方法，类型系统从根源杜绝伪实现。
- **`IIndicator` (`Abstraction/Indicators/IIndicator.cs`)**:
  - 增量流式指标顶层核心计算契约，继承自 `IIndicatorStream`，作为有状态指标计算单元的统一抽象；
  - 单一增量输入入口 `Update(open, high, low, close, volume)`，以 5 个原生 `double` 寄存器参数对齐单值与复合指标需求，严格零装箱；
  - 支持生命周期状态机复位 `Reset()`，保证策略多轮重跑与网格调优退出零脏状态。
- **`IndicatorPool` & `IndicatorPool<T>` (`Abstraction/Indicators/IndicatorPool.cs`)**:
  - 全市场标的指标池连续扁平容器，非泛型基类 `IndicatorPool` 统筹 Name、Count 与 PriceMode，泛型具体类 `IndicatorPool<T>` 内部直接持有连续平铺数组 `T[] _instances`；
  - 热路径提供与原生数组等同的纳秒级寻址 `pool[symbolIndex]`（CPU L2 Cache 极致亲和），并支持标的代码寻址 `pool[symbol]`；
  - 引擎调度方法 `Step(context)` 与 `Reset()` 设为 `internal`，在引擎主循环内部流转，外部策略代码完全不可见，杜绝策略误调导致状态污染。

### 2. 增量流式经典指标库与数值特性
所有指标基于严格的 $O(1)$ 增量递推物理公式，单 Bar 仅需固定次数常数浮点运算，百万步运算仅需数毫秒：
- **`Sma`**: 简单移动平均，维护累加和与环形回溯缓冲，内建百万步高精度浮点漂移校正；连续停牌输入 `double.NaN` 时状态机与回溯缓冲完全冻结保持，复牌输入有效价格后平滑顺延计算；
- **`Ema`**: 指数移动平均，前 $p$ 期简单平均冷启动平滑对齐；原生支持自定义衰减系数 $\alpha \in (0, 1]$ 构造与等价周期换算（$N \approx \frac{2}{\alpha}-1$），暴露 `Alpha`、`Multiplier` 与 `Period` 属性；解除 `<= 0.0` 误判限制，仅防御 `double.IsNaN`，支持负数与实数差离平滑；
- **`Wma`**: 加权移动平均，赋予近期价格线性递增权重；基于数学差分递推公式 $W_t = W_{t-1} + N\cdot C_t - S_{t-1}$ 实现真 $O(1)$ 纳秒级更新，热路径零堆分配（Zero GC）；
- **`Vwap`**: 成交量加权平均价，基于典型价格 $TP = (H+L+C)/3$ 与成交量计算；支持累计全周期模式（`period = 0`）与定长滑动窗口模式（`period > 0`），成交量为 0 边界安全防御，支持日内跨日 `Reset` 复原；
- **`Kdj`**: 随机指标，严格遵循中国 A 股通达信/同花顺标准（初始 $K=50, D=50, J=3K-2D$）；极盘无波动（$H_n = L_n$）除以零边界防御，通过受控只读子流 `K`、`D`、`J` 展开；
- **`Sar`**: 抛物转向系统，严格遵循 Welles Wilder 经典物理状态机与 TA-Lib C 内核标准；首步反转对齐，极值跟踪与动态加速因子（AF）限幅，单点反转边界与多空方向无缝自适应；
- **`Macd`**: 异同移动平均复合指标，通过只读子流 `Dif`、`Dea`、`Hist` 展开（`IIndicatorStream` 契约，彻底消除伪实现与误调）；**熊市负值 DIF 严格防御**：单边下跌死叉 DIF < 0 时信号线 DEA 正常增量平滑，绝不误判为停牌；
- **`BollingerBands`**: 布林带复合指标，无偏样本标准差增量递推，通过只读子流 `Upper`、`Middle`、`Lower` 展开；
- **`Atr`**: 真实波幅均值，首步平滑对齐，精确捕获大幅跳空缺口真实波幅；
- **`Rsi`**: 相对强弱指标，单边单调价格极值防御与除以零安全兜底。

### 3. 策略端双模极速使用体验
- **持有标的池模式（高频全市场首选）**: 策略在 `OnStart` 中通过 `context.Indicators.GetOrAdd("name", factory)` 注册并持有 `IndicatorPool<T>` 实例，在 `OnUpdate` 中通过 `pool[symbolIndex]` 纳秒直取；
- **免声明直取门面模式（单标的快速读取）**: 策略在 `OnUpdate` 中通过 `context.Indicators.Get<T>("name", symbol)` 直接读取，免除类私有字段声明；
- **单步单次驱动保障**: 引擎主循环在进入策略管线前统一触发 `_indicators.Step(_context)` 批量泵送当前 Bar 行情，管线内所有串/并行子策略共享同一指标池计算状态，单步单次计算，彻底消除重复开销。

---

## 七、数据存储与元数据规范 (CarrotQuant.Data)

### 1. 核心存储标准
- **存储格式**: 统一使用 `CSV` 或 `Parquet`。
- **双时间轴契约**: 必须遵循 (`timestamp` Int64 毫秒戳, `symbol` String, `datetime` String)。
- **原子写入**: 文件写入遵循“先写 `.tmp`，后原子替换 (`os.replace`)”。
- **复权口径**: 严禁使用前复权；复权数据仅限 `raw` (原始不复权) 或 `adj` (后复权)。
- **Table ID 命名规范**: `{market}.{category}.[sub_category/freq/adj].{source}`（例如 `ashare.kline.1m.raw.custom`）。
- **物理路径布局**:
  - TimeSeries (TS): `{root}/{table_id}/year={yyyy}/[month={mm}/]{symbol}.csv` 或 `data.parquet`
  - Event (EV): `{root}/{table_id}/year={yyyy}/data.{format}`
- **分区模式 (Partition)**:
  - `symbol`: 物理文件按股票代码拆分（如 `{symbol}.csv`）。
  - `none`: 无代码分区，整表单文件存储（如 `data.parquet`）。

### 2. 元数据规范 (metadata.json)
每个表目录下应提供 `metadata.json`，核心定义：
- `schema`: 显式字段类型映射。
- `statistics` (可选): 物理巡检产出的状态描述，仅用于分析辅助。

### 3. 类型映射字典 (Polars 对齐)

| Schema 声明 | .NET 类型 | Polars 类型 | 说明 |
| :--- | :--- | :--- | :--- |
| `Int64` | `long` | `pl.Int64` | 整数/时间戳 |
| `Float64` | `double` | `pl.Float64` | 浮点数值 |
| `String` | `string` | `pl.String` | 代码、文本 |
| `Boolean` | `bool` | `pl.Boolean` | 布尔状态 |
| `Date` | `DateTime` / `DateOnly` | `pl.Date` | 日期格式 |
| `Datetime` | `DateTime` | `pl.Datetime`| 日期时间 |

---

## 八、YAML 配置规范 (`CarrotBacktesting.NET.Config`)

系统采用蛇形命名（`snake_case`）YAML 文件驱动引擎与数据层；相对路径均以当前配置文件所在物理目录为基准自动合并为绝对路径。
顶层聚合为 `SessionConfig` 全局会话配置根，统筹四大正交支柱：

- `engine`: 运行模式 (`mode: backtest/living`)、起止时间 (`start_date`, `end_date`)。
- `broker`: 账户初始资金 (`initial_cash`)、结算制度 (`settle_days`)、做空许可 (`allow_short`)、费率滑点 (`fee_rate`, `min_fee`, `slippage`)、流动性风控与合约保证金 (`volume_limit`, `check_limit`, `multiplier`, `margin_rate`)。
- `data`: 数据层统一多态入口（单一事实来源）：
  - **外链独立配置**: 赋外部文件相对路径字符串（如 `data: "shared/data.yaml"`），支持多策略复用；
  - **直接内嵌配置**: 内嵌数据层映射对象，包含 `root`、`timeseries`（含 `table_id`、`refresh: lazy/auto/force`、`compression: lz4/none` 与可选 `fields`）、`events`（含 `name` 与 `table_id`）、`fields`（含 `name`、`table_id`、可选 `key_column` 与 `value_columns`），以及 `adjust`（复权设置，含强类型枚举 `mode: none/post`、`table_id`、`factor_field`、`price_fields` 与 `cache`）。
- `pipeline`: （可选）策略管线拓扑多态入口：支持外链相对路径字符串（如 `pipeline: "shared/pipeline.yaml"`）或直接内嵌流水线节点映射。
- **统一门面 API**: `SessionConfig.Load(path)`、`SessionConfig.FromYaml(yaml, baseDir)`、`config.ToYaml()`、`config.Save(path)`，底层由权威唯一的 `YamlSerializer` 单点驱动。
- **配置模板与完整 YAML 范例**: 详见 [docs/API.md](docs/API.md#3-yaml-配置范例) 与 [docs/configuration.md](docs/configuration.md)。

---

## 九、历史版本架构与专业报表速查索引 (v3 Reference)

> 💡 源码归档于 `CarrotBacktesting.NET/V3/`，完整指南见 [V3/README.md](CarrotBacktesting.NET/V3/README.md)，供分析器迁移与 Excel 报表生成时速查。

- **AnalysisContext 数据载体**:
  - `SetArtifact<T>(obj)`: 注册结构化统计结果（`SignalAnalysisResult`, `TradeAnalysisResult`）；
  - `SetFileArtifact(key, path)` / `GetFileArtifact(key)`: 存取物理图表路径。
- **图表工件命名契约**: `Plot_{GroupName}_{PlotType}`（如 `Plot_Total_Heatmap_Signal`, `Plot_Total_Overview_Weighted`, `Plot_Total_Timeline`, `Plot_Total_Monthly`）。
- **Excel 五大标准工作表结构 (ExcelExporter)**:
  1. `Dashboard`: 标的/日历摘要、最佳持有期成效汇总、核心性能指标（累计/年化收益、最大回撤、夏普、胜率、盈亏比）；
  2. `[GroupName]_Signal`: T+N 胜率与收益双层表头明细，右侧网格 Range 锚定图表（概览与热力图）；
  3. `[GroupName]_Monthly`: 最佳持有期月度明细与时间线走势图；
  4. `[GroupName]_Exit`: 平仓后 T+1~T+N 走势与卖出时机量化分析；
  5. `All_Trades` / `Market_Daily`: 全量流水（首行冻结、自动筛选、反射展开 MarketSnapshot）与每日宏观决策指标。
- **报表工程防御红线**:
  - 中文列宽自适应：`AdjustToContents()` 基础上各列额外增加 **2 字符宽度缓冲区**，防御排版截断；
  - 布局解耦：图表必须使用单元格范围（FromCell/ToCell）锚定，严禁使用像素绝对坐标；
  - 空数据防御：报表管线必须覆盖零交易与空数据分支，实现防 NPE 保护。

---

## 十、工程研发与文档维护规范

1. **单一事实来源 (SSOT & DRY)**: 核心契约与数据结构单点权威定义，严禁冗余拷贝或散落多处定义。
2. **显式优于隐式 (Explicit > Implicit)**: 优先读取 `metadata.json` 显式类型，配置与参数清晰透明，严禁未经对齐的隐式推断与静默容错。
3. **专业工程手册文案与精炼注释（严禁营销夸大与哲学浮夸）**:
   - **专业手册定位与领域中立**: 代码注释、文档与提交信息必须定位为严谨的“专业工程手册”，重点陈述技术事实、算法复杂度、物理边界与指标契约；坚决杜绝“设计哲学”、“颠覆性”、“极致强大”、“完美无瑕”、“终极方案”、“压榨性能”、“泥沙俱下”等哲学思辨、戏剧化修辞与 AI 营销套话。
   - **示例驱动与全面详实**: 文档与 API 规范必须全面、精准，关键环节（配置、数据加载、策略生命周期、订单交互）必须提供完整、清晰、可直接对照执行的代码或 YAML 范例，杜绝空泛说明。
   - **文档链接规范**: Markdown 文档内部的接口、类与路径引用严禁使用开发机绝对路径（如 `file:///`），统一采用反引号代码标记或相对路径。
   - **精炼合理的中文注释**: 注释重点阐明“设计意图 (Why)”与“边界约束 (Constraints)”，解释非直观算法或架构决策；坚决杜绝代码复述式废话（如不要在 `GetMatrix` 上写“获取 Matrix”）。
4. **文档即代码真相（实时同步）**: 任何接口、数据结构、物理路径或配置模型的调整，必须第一时间同步维护本文档（[AGENTS.md](AGENTS.md)）、API 参考手册（[docs/API.md](docs/API.md)）与 Wiki 文档（[docs/](docs/)），消除过时信息。
5. **最小改动与精准执行**: 修改遵循最小可行原则，严禁未查明根因盲目修改无关代码或无因格式重排。
   - **编辑警示**: 在使用 `edit` 工具修改代码时，请确保 `oldText` 块精准且最小化，严禁通过包含大量无关的前后文增加匹配难度，防止误伤不相关的代码区域。
6. **测试闭环与真实断言**: 代码重构与新增特性必须同步执行单元测试（`dotnet test`），严禁使用弱条件分支掩盖故障。
