# 数据层内存架构与供给体系 (Data Layer Architecture)

本文档面向系统架构师与策略开发者，深入介绍 CarrotQuant.NET 数据层的内存数据组织、三大内存供给子系统（时序矩阵、异构事件流、标的静态维表）、分块轮转缓存机制以及存储调度与元数据推断体系。

---

## 目录
- [一、数据层系统架构与多模态双轨设计](#一数据层系统架构与多模态双轨设计)
- [二、时序子系统 (Timeseries Subsystem)](#二时序子系统-timeseries-subsystem)
  - [1. 核心容器：ChunkMatrix2D 与切片视图](#1-核心容器chunkmatrix2d-与切片视图)
  - [2. 全局日历对齐与物理真相投影 (MarketDataAligner)](#2-全局日历对齐与物理真相投影-marketdataaligner)
  - [3. 分块持久化缓存与轮转调度 (TimeseriesCache & TimeseriesCacheManager)](#3-分块持久化缓存与轮转调度-timeseriescache--timeseriescachemanager)
  - [4. 时序注册表统一门面 (TimeseriesRegistry)](#4-时序注册表统一门面-timeseriesregistry)
  - [5. 位掩码变更感知 (IsUpdated)](#5-位掩码变更感知-isupdated)
- [三、异构事件流子系统 (Events Subsystem)](#三异构事件流子系统-events-subsystem)
  - [1. 稀疏事件核心容器：EventTable](#1-稀疏事件核心容器eventtable)
  - [2. 表达式树高性能原生映射 (EntityMapper)](#2-表达式树高性能原生映射-entitymapper)
  - [3. 事件注册表与到达探测 (EventRegistry & HasNewEvents)](#3-事件注册表与到达探测-eventregistry--hasnewevents)
- [四、标的属性与静态维表子系统 (Fields Subsystem)](#四标的属性与静态维表子系统-fields-subsystem)
  - [1. 单一内核维表容器：FieldTable](#1-单一内核维表容器fieldtable)
  - [2. 多模式查询与全局倒排选股](#2-多模式查询与全局倒排选股)
  - [3. 维表注册中心 (FieldRegistry)](#3-维表注册中心-fieldregistry)
- [五、存储调度与元数据推断 (StorageResolver & TableMetadata)](#五存储调度与元数据推断-storageresolver--tablemetadata)
  - [1. 不可变元数据模型 (TableMetadata)](#1-不可变元数据模型-tablemetadata)
  - [2. 无状态流式样本推断 (TableMetadataInferer)](#2-无状态流式样本推断-tablemetadatainferer)
  - [3. 物理寻址与直通优化 (StorageResolver)](#3-物理寻址与直通优化-storageresolver)
- [六、多模态数据层装配工厂 (DataLayerFactory)](#六多模态数据层装配工厂-datalayerfactory)

---

## 一、数据层系统架构与多模态双轨设计

在量化投研系统中，数据形态天然具有多模态特征：
1. **稠密高频时序数据**：如行情 K 线（OHLCV），具备固定周期、规整时间轴、全市场标的多维度的特征，计算密集且极度依赖连续内存向量化；
2. **稀疏离散事件数据**：如分红配股、龙虎榜、业绩预告、停牌，发生频次低、时间不规则、字段异构；
3. **平铺静态维表数据**：如概念板块、行业分类、标的基础资料，无时间轴，呈现 1:1、1:N 或 N:1 关系。

为保证高吞吐计算与低延迟点查，CarrotQuant.NET 采用**多模态双轨架构**，将稠密矩阵与稀疏事件物理分离：

| 特性 | **时序子系统 (ITimeseriesRegistry)** | **异构事件子系统 (IEventRegistry)** | **静态维表子系统 (IFieldRegistry)** |
| :--- | :--- | :--- | :--- |
| **内存形态** | 非托管连续物理块 (`ChunkMatrix2D<T>`) | 复合字典树 (`Dictionary<DateTime, ...>`) | 标的平铺哈希桶与双向倒排索引 |
| **访问范式** | 二维坐标 `(row, col)`、行/列切片视图 | 二维复合点查 `[date, symbol]`、LINQ 流 | 键值链式索引 `[symbol]["col"]`、倒排反查 |
| **应用场景** | 向量化特征计算、滑动均线、横向排序调仓 | 决策分支、复权计算、事件驱动交易 | 标的池初筛、板块分类过滤、品种乘数查询 |
| **对齐要求** | **强对齐**（全市场标的 $\times$ 全局交易日历） | **弱对齐**（按发生时记录，无空位补齐） | **无对齐**（标的静态快照） |
| **性能目标** | **高吞吐 (Throughput)**，L1/L2 预取友好，零 GC | **低延迟 (Latency)**，$O(1)$ 常数时间点查 | **高表达 (Expressive)**，动态免定义与强类型双模 |

---

## 二、时序子系统 (Timeseries Subsystem)

时序子系统负责向策略层提供全市场标的高性能 K 线时序数据。

### 1. 核心容器：ChunkMatrix2D 与切片视图
`ChunkMatrix2D<T>` 是时序数据的底层核心容器（`T : unmanaged`），统一继承自 `IReadOnlyMatrix2D<T>`：

```
       Symbol 0    Symbol 1    ...    Symbol M-1
Row 0   [ val ]     [ val ]    ...     [ val ]   <── ReadOnlyRowView<T> (横向截面快照)
Row 1   [ val ]     [ val ]    ...     [ val ]
 ...      ...         ...      ...       ...
Row N-1 [ val ]     [ val ]    ...     [ val ]
           ▲
           └────────────── ReadOnlyColumnView<T> (纵向时序序列)
```

- **非托管连续内存**：底层通过 `NativeMemory.AllocZeroed` 或连续物理块管理，内存布局紧凑，严格规避 .NET 托管堆 GC 开销；
- **消除 JIT 边界检查 (BCE)**：行切片 `ReadOnlyRowView<T>` 与列切片 `ReadOnlyColumnView<T>` 基于指针或固定跨度索引提供 `ref readonly T this[int index]`，提速 20%~30%；
- **标的维度单调递增 (SSOT)**：标的代码对应的列索引（`SymbolIndex`）单调递增，已有列索引绝不修改；退市股票保留列位置并填充 NaN，彻底消除幸存者偏差。
- **只读描述与可变写契约物理隔离 (`IMarketMetadata` vs `IMutableMarketMetadata`)**：
  - `IMarketMetadata`：纯只读元数据契约，严格收敛为读取属性（`Symbols`, `TradeDates`, `FieldNames`, `GetSymbolIndex`, `GetDateIndex`），彻底消除抛出 `NotSupportedException` 的伪实现；
  - `IMutableMarketMetadata`：专有写端契约，仅在实盘增量写入与动态扩列场景使用（`AppendDate`, `AppendSymbol`），由可变实现 `DynamicMarketMetadata` 显式承载。

### 2. 全局日历对齐与物理真相投影 (MarketDataAligner)
原始行情源由于标的停牌、上市时间差异，其物理文件时间戳是参差不齐的。`MarketDataAligner` 负责将离散数据投射到全局交易日历网格：
- **物理事实投影**：物理文件存在的交易记录原样写入对应网格单元格；
- **标准哨兵填充**：物理缺失的单元格（停牌、未上市或退市）统一填充 IEEE 754 标准 `NaN`（整型使用 `long.MinValue` / `int.MinValue` 作为哨兵）；
- **停牌前置契约**：回测系统绝不在底层隐式猜数据或执行向前沿用（`ffill`）。停牌价格沿用必须由上游 ETL 宽表明确处理，数据层严格反映物理数据真相。

### 3. 分块持久化缓存与双标尺存储体系 (TimeseriesCache & Sub-stores)
针对长周期全市场海量时序，CarrotQuant 采用分层解耦的二进制持久化存储体系：
- **表级双标尺存储器 (`TimeseriesIndexStore`)**：
  - **列标尺 (`symbols.idx`)**：全表唯一纯文本股票代码词表，物理行号严格对应矩阵列索引（Column Index），消除多字段冗余；
  - **行标尺 (`time.idx`)**：全表唯一纯二进制绝对时间戳索引（每个条目为 8 字节 `MarketTime` 标量），物理偏移严格对应行索引（Row Index），支持零拷贝快速载入与零 GC 分配；
  - **单调扩充与幂等安全**：内部由私有表锁保护，写入时严格校验前缀单调扩充与子集包含，杜绝破坏性覆盖与代码错位；
- **单字段分块存储器 (`TimeseriesFieldStore`)**：
  - **4096 行物理分块与 LZ4 块压缩**：将时序特征按 4096 行切块（Bin，`chunk_{i}.bin`），每个分块独立自描述其包含的列宽（Variable Width per Bin）；
  - **特征元数据瘦身 (`meta.json`)**：各字段仅维护核心物理块属性（`row_count`, `width`, `page_size`, `compression`, `chunk_widths`），体积小于 200 字节，微秒级反序列化；
  - **字段级实例锁隔离**：各特征字段拥有独立的私有锁，实现跨字段分块加载与磁盘 I/O 的完全并发，零跨字段锁争用；
  - **动态列宽自动拓展**：当新增标的接入时，旧分块载入内存后自动补齐新列宽并填充 NaN，存储空间零膨胀；
- **统一门面管理器 (`TimeseriesCache`)**：
  - 作为面向外部的 Facade，完整实现 `ITimeseriesCache` 契约，对内无缝编排 `TimeseriesIndexStore` 与 `TimeseriesFieldStore`；
- **分块调度器 (`TimeseriesCacheManager<T>`)**：
  - 遵循迪米特法则，纯粹面向 `ITimeseriesCache` 编程，管理非托管连续内存矩阵与磁盘分块持久化存储间的挂载预读、实盘追加与无写放大的增量提交（`Commit`）。

### 4. 时序注册表与时序表抽象 (ITimeseriesRegistry & ITimeseriesTable)
时序数据分为注册管理层与表级抽象层，职责清晰单一：
- **时序注册中心 (`ITimeseriesRegistry`)**：纯粹的多表聚合目录与路由，暴露主时序表 `Primary`、子表索引器 `this[tableName]`、`GetTable`、`HasTable` 与 `IsUpdated` 位掩码变更感知；
- **时序表契约 (`ITimeseriesTable`)**：代表单一时序数据表（如 1 分钟主表或日线辅助表），提供二维矩阵只读访问 `GetMatrix<T>(fieldName)`、单标的一维视图 `GetSeries<T>`、以及与主时钟 As-Of 对齐的 `GetCurrentRowIndex` / `GetCurrentRow` / `GetCurrentValue`；
- **工厂装配 (`TimeseriesTableFactory` & `TimeseriesRegistryFactory`)**：负责根据时序配置或数据源装配分块缓存选项（`TimeseriesCacheOptions`）与物理持久化存储，并生成 `TimeseriesTable` 与 `TimeseriesRegistry`；
- **调度驱动契约 (`ITimeseriesScheduler`)**：专门面向回测/实盘引擎主时钟调度，暴露 `StepTo(int currentLogicalRow)`，负责滑动环形缓冲槽位并触发后台异步预读（Prefetch）；
- **写入落盘契约 (`ITimeseriesWriter`)**：面向实盘/增量数据源，暴露 `AppendRow` 与 `Commit`。

### 5. 位掩码变更感知 (IsUpdated)
引擎推进主时钟时，为了在策略层以位掩码常数时间判定各时序表当前步是否存在有效更新：
- 采用 64 位无符号整数 `_updatedMask` 记录更新状态；
- `IsUpdated(int tableIndex)` 通过单条 CPU 寄存器位运算 `(_updatedMask & (1UL << tableIndex)) != 0` 完成判定，零 GC、零装箱；
- 序号容量防护：分配表索引时若 `tableIndex >= 64`，显式抛出 `NotSupportedException` 防御状态穿透；
- 引擎驱动闭环：回测引擎在启动前由 `BuildStepUpdatedMasks` 预编译每步的时序变更位掩码数组，在主循环推进时单寄存器指令赋值，激活跨周期事件驱动跳步优化。

### 6. 多时序因果 As-Of 对齐与有符号时间偏移 (TimeseriesTimelineRouter & time_offset)
- **严格因果单向律（Zero Lookahead Bias）**：
  在多周期或跨表协同场景下（如“1分钟主表 + 日线辅助表”），回测时态必须且仅由权威主时钟表推进。辅助子表在主表当前时间步 $t_{\text{primary}}$ 下，仅当子表 Bar 满足 $\tau_{\text{close}} \le t_{\text{primary}}$ 时，历史最新已闭合 Bar 才对策略可见；
- **有符号时间偏移量 (`time_offset`) 设计哲学**：
  `time_offset` 数学上为通用有符号平移量（$\Delta t$），闭合时刻遵循公式 $T_{\text{close}} = T_{\text{source}} + \Delta t$：
  - **日内收盘闭合**：纯日期日线数据（`00:00:00`）配置 `time_offset: "15:00:00"`，表示在当天 15:00 闭合可见；缺省时采用**自然日闭合（Natural Day Rollover）**，次日零点才可见；
  - **跨时区对齐**：当副表数据使用 UTC 时间而主表为北京时间（UTC+8）时，支持配置负数偏移（如 `-8h`）完成时间戳平移校准；
  - **期末/次日结算时间戳校准**：部分数据源以结算时刻（如次日 `00:00:00`）标记日线，配置 `-9h` 可将其因果闭合时刻精准校准至当日 `15:00:00`；
- **$O(N+M)$ 双指针预编译与热路径零开销**：
  在回测会话启动前，`TimeseriesTimelineRouter.BuildAsOfMap` 一次性预编译生成子表映射数组 `int[] _subRowMap`，运行期查询为常数时间 $O(1)$ 数组下标直取；
- **热路径零 GC 与矩阵实例直出**：
  `TimeseriesTable` 采用 `HashSet<string>` 消除字段判断的 LINQ 堆分配，通过 `_matrixCache` 直出 `IReadOnlyMatrix2D<T>` 实例，并使用一维不可变数组固化调度器（`_managerArray`、`_schedulers`、`_writers`），彻底消除运行期 `ConcurrentDictionary.Values` 集合快照拷贝。

---

## 三、异构事件流子系统 (Events Subsystem)

针对复权因子、分红派息、龙虎榜明细、停牌事件等弱对齐或异构数据，事件子系统采用独立的扁平模型。

### 1. 稀疏事件核心容器：EventTable
`EventTable` 为单一内核事件表，同时提供动态无类型与强类型实体流访问：
- **二维复合索引**：`table[date, symbol][col]` 免定义即时点查；
- **当日截面字典**：`table[date]` 返回当日全部发生事件的标的字典（`IReadOnlyDictionary<string, IReadOnlyList<IDataRow>>`），遍历时无空跑标的；
- **全局广播事件**：通过 `table.TryGetGlobal(date, out var globalRows)` 获取全市场宏观事件（如降息降准、大盘公告）；
- **时间单调递增集合**：`table.Dates` 返回所有发生过事件的去重日期集合，支持时间区间快速定位。

### 2. 表达式树高性能原生映射 (EntityMapper)
为了消除传统 ORM 或反射在百万级事件解析时的性能损耗：
- **表达式树编译委托**：`EntityMapper` 动态解析目标 Record/Class 的构造函数参数名，在运行时动态编译生成原生委托 `Func<string[], T>`；
- **无序自适应绑定**：CSV/Parquet 的列顺序与模型构造函数参数顺序无关，自动按名称映射并内联类型转换代码；
- **零装箱、零反射开销**：编译后的委托与手写纯 C# 代码执行效率完全相同。

### 3. 事件注册表与到达探测 (EventRegistry & HasNewEvents)
- **统一注册管理**：`EventRegistry` 支持索引器 `Events["tableName"]` 获取特定事件表；
- **常数时间到达轻量探测**：
  ```csharp
  bool hasEvents = events.HasNewEvents(currentTime, "dragon_tiger");
  ```
  在主时钟推进时，$O(1)$ 时间探测当前时间戳是否存在新事件到达，未命中时直接跳过后续事件处理，避免无意义的遍历损耗。

---

## 四、标的属性与静态维表子系统 (Fields Subsystem)

管理板块成分、东财行业归属、合约规格乘数等无时间轴平铺资料维表。

### 1. 单一内核维表容器：FieldTable
`FieldTable` 实现 `IFieldTable` 契约，支持动态弱类型、强类型 Record 与双向倒排索引：
```csharp
namespace CarrotBacktesting.NET.Abstraction.Data;

public interface IFieldTable : IEnumerable<KeyValuePair<string, IReadOnlyList<IDataRow>>>
{
    string Name { get; }
    int Count { get; }
    IEnumerable<string> Keys { get; }
    IDataRow this[string key] { get; }

    bool TryGetRow(string key, out IDataRow? row);
    bool TryGetRows(string key, out IReadOnlyList<IDataRow> rows);
    IReadOnlyList<IDataRow> GetRows(string key);
    IReadOnlyList<string> GetValues(string key, string column);
    IReadOnlyList<string> GetKeys(string value, string? column = null);

    T Get<T>(string key) where T : class;
    bool TryGet<T>(string key, out T? value) where T : class;
    IReadOnlyList<string> GetKeys<T>(Func<T, bool> predicate) where T : class;
    IEnumerable<T> As<T>() where T : class;
    IEnumerable<KeyValuePair<string, T>> AsPairs<T>() where T : class;
}
```

### 2. 多模式查询与全局倒排选股
- **动态链式索引**：`fields["industry"]["sh.600000"]["board_name"]`；
- **1:N 多值提取**：`fields["concept"].GetValues("sh.600000", "board_name")`；
- **全局倒排选股 (省略列名)**：
  ```csharp
  var pool = fields["concept"].GetKeys("低空经济"); // 基于倒排索引直接返回标的池
  ```
- **强类型编译期安全选股**：
  ```csharp
  public record IndustryProfile(string BoardName, string BoardCode);
  var stocks = fields["industry"].GetKeys<IndustryProfile>(x => x.BoardName == "钼");
  ```
  具有强类型语法保障与 IDE 自动补全，彻底消除字符串拼写错误风险。

### 3. 维表注册中心 (FieldRegistry)
通过统一门面 `Fields["tableId"]` 提供对全部静态维表的集中索引，纯单向被 `EngineContext` 持有，供策略层及经纪商 Hook 查询。

---

## 五、存储调度与元数据推断 (StorageResolver & TableMetadata)

`StorageResolver` 担当从物理磁盘数据文件到内存数据供给层之间的权威桥梁。

### 1. 不可变元数据模型 (TableMetadata)
`TableMetadata` 是数据表元数据的**单一事实来源（SSOT）**，自包含以下不可变属性：
- `TableId`: 点分命名规范标识符；
- `StorageFormat`: `Csv` 或 `Parquet`；
- `StorageLayout`: `Hive` 分区布局或 `Flat` 单目录布局；
- `Category`: `Timeseries`、`Event` 或 `Field`；
- `PartitionMode`: `Symbol` 拆分或 `None` 单文件；
- `TimeZone`: 可选表级市场时区标识（来自 `metadata.json["timezone"]`）；
- `Attrs`: 可选表级结构化属性字典（来自 `metadata.json["attrs"]`，例如当 `attrs["adj"]` 为 `"post"`/`"pre"` 时阻断双重复权）；
- `Schema`: 强类型字段映射。

### 2. 无状态流式样本推断 (TableMetadataInferer)
当物理表目录下缺失 `metadata.json` 时：
- `TableMetadataInferer` 作为无状态静态纯函数，复用 `StorageResolver` 的拓扑与样本探测逻辑，流式嗅探首个样本数据文件；
- 结合命名规范（如 Table ID 包含 `.kline.` 则推断为 Timeseries，包含 `.concept.` 则推断为 Field）完成缺省推断；
- 用完即走，不保留任何内部实例状态。

### 3. 物理寻址与多挂载点直通优化 (StorageResolver)
- **多挂载点跨区索引 (`Mounts`)**：支持按优先级挂载多个物理数据区（如 `offline` / `living` / `external`），优先读取 `metadata.json["table_id"]` 建立逻辑表映射（First-match wins）；
- **三级分区剪枝 (Year/Month/Day Pruning)**：支持 `Flat`、`year=`、`year=/month=`、`year=/month=/day=` 全级目录剪枝，并沿用已固化的缓存分块大小与独立外置 `data.cache.dir`。

---

## 六、多模态数据层装配工厂 (DataLayerFactory)

为了解耦外部调用与数据层三大子系统（时序、事件、维表）的组装次序与依赖，系统提供 `DataLayerFactory` 作为统一装配工厂：

```csharp
using CarrotBacktesting.NET.Data;

// 根据 DataConfig 声明构建时序、事件与维表数据层
var (timeseries, events, fields) = DataLayerFactory.Create(
    config.Data,
    config.Engine?.StartDate,
    config.Engine?.EndDate);
```

- **统一元数据中枢**：工厂内部权威构建唯一的 `StorageResolver` 实例，并共享给下游三大多模态工厂；
- **起止时间智能剪枝**：自动根据引擎的 `StartDate` 与 `EndDate` 计算分区剪枝区间，时序与事件表按需扫描，大幅降低冷启动 I/O；
- **契约隔离交付**：返回标准的 `ITimeseriesRegistry`、`IEventRegistry` 与 `IFieldRegistry` 抽象契约，调用端零物理存储与具体类型耦合。
