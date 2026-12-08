using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CarrotBacktesting.NET;
using CarrotBacktesting.NET.Abstraction.Data;
using CarrotBacktesting.NET.Abstraction.Engine;
using CarrotBacktesting.NET.Abstraction.Strategy;
using CarrotBacktesting.NET.Config;
using CarrotBacktesting.NET.Data;
using CarrotBacktesting.NET.Engine;
using CarrotBacktesting.NET.Engine.Broker;
using CarrotBacktesting.NET.Engine.Exchange;
using CarrotBacktesting.NET.Strategy;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CarrotBackTesting.Net.UnitTest.Engine;

[TestClass]
public class BacktestSessionTests
{
    private class DummyStrategy : IStrategy
    {
        public string Name => "DummyStrategy";
        public int UpdateCount { get; private set; }

        public void OnUpdate(IEngineContext context)
        {
            UpdateCount++;
        }
    }

    private class MockTimeseriesRegistry : ITimeseriesRegistry, ITimeseriesScheduler
    {
        private readonly MockTimeseriesTable _primaryTable;
        public ITimeseriesTable Primary => _primaryTable;
        public IMarketMetadata Metadata => _primaryTable.Metadata;
        public List<int> SteppedRows { get; } = new();

        public ITimeseriesTable this[string tableName] => GetTable(tableName);
        public ITimeseriesTable GetTable(string tableName) => tableName == _primaryTable.Name ? _primaryTable : throw new KeyNotFoundException($"时序表 '{tableName}' 不存在。");
        public bool HasTable(string tableName) => tableName == _primaryTable.Name;
        public IReadOnlyList<string> GetTableNames() => new[] { _primaryTable.Name };

        public MockTimeseriesRegistry(IMarketMetadata metadata)
        {
            _primaryTable = new MockTimeseriesTable(metadata);
        }

        public IReadOnlyMatrix2D<T> GetMatrix<T>(string fieldName) where T : unmanaged => null!;
        public bool HasField(string fieldName) => true;

        public void StepTo(int currentLogicalRow)
        {
            SteppedRows.Add(currentLogicalRow);
        }

        public int RegisterTable(string tableName) => 0;
        public int GetTableIndex(string tableName) => 0;
        public string GetTableName(int tableIndex) => string.Empty;
        public bool IsUpdated(int tableIndex) => true;
        public bool IsUpdated(string tableName) => true;
    }

    private static (SessionConfig Config, BacktestingEngine Engine, DummyStrategy Strategy) CreateTestEngine()
    {
        var dates = new List<MarketTime>
        {
            new MarketTime(2025, 1, 1),
            new MarketTime(2025, 1, 2),
            new MarketTime(2025, 1, 3)
        };
        var symbols = new List<string> { "sh.600000" };
        var metadata = new DynamicMarketMetadata(symbols, dates);
        var ts = new MockTimeseriesRegistry(metadata);

        var brokerConfig = new BrokerConfig { InitialCash = 100000 };
        var gateway = new SimulatedExchangeGateway(brokerConfig);
        var broker = new Broker(gateway, brokerConfig);

        var strategy = new DummyStrategy();
        var pipeline = StrategyPipeline.Sequential().Add(strategy);

        var sessionConfig = new SessionConfig
        {
            Engine = new EngineConfig
            {
                StartDate = dates[0],
                EndDate = dates[dates.Count - 1]
            },
            Broker = brokerConfig
        };

        var engine = new BacktestingEngine(
            ts,
            broker,
            pipeline,
            config: sessionConfig.Engine,
            simExchange: gateway);

        return (sessionConfig, engine, strategy);
    }

    [TestMethod]
    public void FromConfig_NullConfig_ThrowsArgumentNullException()
    {
        Assert.ThrowsException<ArgumentNullException>(() => BacktestSession.FromConfig(null!));
    }

    [TestMethod]
    public void Analyze_BeforeRun_ThrowsInvalidOperationException()
    {
        var (config, engine, _) = CreateTestEngine();
        using var session = new BacktestSession(config, engine);

        Assert.IsNull(session.Result);
        Assert.ThrowsException<InvalidOperationException>(() => session.Analyze());
    }

    [TestMethod]
    public void Run_ExecutesEngineAndPopulatesResult()
    {
        var (config, engine, strategy) = CreateTestEngine();
        using var session = new BacktestSession(config, engine);

        var result = session.Run();

        Assert.IsNotNull(result);
        Assert.AreSame(result, session.Result);
        Assert.AreEqual(3, strategy.UpdateCount, "3 个时间步应触发 3 次 Update");
        Assert.AreEqual(EngineStatus.Completed, session.Engine.Status);
    }

    [TestMethod]
    public async Task RunAsync_ExecutesEngineAsynchronously()
    {
        var (config, engine, strategy) = CreateTestEngine();
        using var session = new BacktestSession(config, engine);

        var result = await session.RunAsync();

        Assert.IsNotNull(result);
        Assert.AreSame(result, session.Result);
        Assert.AreEqual(3, strategy.UpdateCount);
        Assert.AreEqual(EngineStatus.Completed, session.Engine.Status);
    }

    [TestMethod]
    public void RunAndAnalyze_ExecutesFullPipeline_ProducesReport()
    {
        var (config, engine, _) = CreateTestEngine();
        using var session = new BacktestSession(config, engine);

        var report = session.RunAndAnalyze(export: false);

        Assert.IsNotNull(report);
        Assert.AreSame(report, session.Report);
        Assert.IsNotNull(session.Result);
    }

    [TestMethod]
    public async Task RunAndAnalyzeAsync_ExecutesAsynchronously_ProducesReport()
    {
        var (config, engine, _) = CreateTestEngine();
        using var session = new BacktestSession(config, engine);

        var report = await session.RunAndAnalyzeAsync(export: false);

        Assert.IsNotNull(report);
        Assert.AreSame(report, session.Report);
        Assert.IsNotNull(session.Result);
        Assert.AreEqual(EngineStatus.Completed, session.Engine.Status);
    }

    [TestMethod]
    public void Analyze_WithExportTrue_InvokesExporterPipeline()
    {
        var (config, engine, _) = CreateTestEngine();
        using var session = new BacktestSession(config, engine);

        session.Run();
        // export = true 会根据配置中的 Exporters 驱动导出（测试配置默认含 ConsoleExporter）
        var report = session.Analyze(export: true);

        Assert.IsNotNull(report);
        Assert.AreSame(report, session.Report);
    }

    [TestMethod]
    public void FromConfig_WithStrategy_CreatesValidSession()
    {
        var csvRoot = System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", "test_data_root", "csv");
        var sessionConfig = new SessionConfig
        {
            Engine = new EngineConfig
            {
                StartDate = new DateTime(2025, 1, 1),
                EndDate = new DateTime(2025, 1, 3)
            },
            Broker = new BrokerConfig { InitialCash = 100000 },
            Data = new DataConfig
            {
                Mounts = new List<string> { csvRoot },
                Cache = new CacheConfig { Enabled = false },
                Timeseries = new List<TimeseriesConfig>
                {
                    new()
                    {
                        TableId = "ashare.kline.1d.raw.baostock",
                        Fields = new List<string> { "close", "volume" }
                    }
                }
            }
        };

        // 1. 传入单个 IStrategy
        var dummyStrategy = new DummyStrategy();
        using var session1 = BacktestSession.FromConfig(sessionConfig, dummyStrategy);
        Assert.IsNotNull(session1);
        Assert.IsNotNull(session1.Engine);

        // 2. 传入已有的 IStrategyPipeline
        var pipeline = StrategyPipeline.Sequential().Add(new DummyStrategy());
        using var session2 = BacktestSession.FromConfig(sessionConfig, pipeline);
        Assert.IsNotNull(session2);
        Assert.IsNotNull(session2.Engine);
    }

    [TestMethod]
    public void LoadAndRun_FromYamlConfigFile_EndToEnd()
    {
        var csvRoot = System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", "test_data_root", "csv").Replace("\\", "/");
        string tempYaml = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "test_session_" + Guid.NewGuid().ToString("N") + ".yaml");

        try
        {
            System.IO.File.WriteAllText(tempYaml, $"""
            engine:
              mode: backtest
              start_date: "2025-01-02 00:00:00"
              end_date: "2025-01-06 00:00:00"
            broker:
              initial_cash: 200000.0
            data:
              mounts:
                - "{csvRoot}"
              timeseries:
                - table_id: ashare.kline.1d.raw.baostock
                  fields:
                    - close
                    - volume
                  cache:
                    enabled: false
            analysis:
              analyzers:
                - type: TradeAnalyzer
              exporters:
                - type: ConsoleExporter
            """);

            var dummyStrategy = new DummyStrategy();
            using var session = BacktestSession.Load(tempYaml, dummyStrategy);
            Assert.IsNotNull(session);
            Assert.AreEqual(200000.0, session.Config.Broker.InitialCash);

            var report = session.RunAndAnalyze(export: false);
            Assert.IsNotNull(report);
            Assert.IsNotNull(session.Result);
            Assert.IsTrue(dummyStrategy.UpdateCount > 0);

            // 测试静态直接运行入口 BacktestSession.Run(configPath, export: false)
            var staticReport = BacktestSession.Run(tempYaml, export: false);
            Assert.IsNotNull(staticReport);
        }
        finally
        {
            if (System.IO.File.Exists(tempYaml))
            {
                System.IO.File.Delete(tempYaml);
            }
        }
    }

    [TestMethod]
    public void Dispose_CascadesToUnderlyingEngine()
    {
        var (config, engine, _) = CreateTestEngine();
        var session = new BacktestSession(config, engine);

        session.Dispose();
        // 验证重复释放幂等性
        session.Dispose();

        // 验证底层引擎已被释放：再次尝试运行必须抛出 ObjectDisposedException
        Assert.ThrowsException<ObjectDisposedException>(() => session.Run());
    }

    [TestMethod]
    public void Builder_FluentAssembly_ShouldConfigureSessionCorrectly()
    {
        var dummyStrategy = new DummyStrategy();
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Carrot_Builder_" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tempDir);

        var dates = new List<MarketTime> { new MarketTime(2021, 1, 1), new MarketTime(2021, 12, 31) };
        var symbols = new List<string> { "sh.600000" };
        var metadata = new DynamicMarketMetadata(symbols, dates);
        var mockTs = new MockTimeseriesRegistry(metadata);

        try
        {
            // 验证 BacktestSession.Create() 与 BacktestSession.CreateBuilder() 均作为标准入口产出 BacktestSessionBuilder
            BacktestSessionBuilder builder1 = BacktestSession.Create();
            BacktestSessionBuilder builder2 = BacktestSession.CreateBuilder();
            Assert.IsNotNull(builder1);
            Assert.IsNotNull(builder2);

            var session = BacktestSession.Create()
                .WithData(tempDir, "2021-01-01", "2021-12-31")
                .WithTimeseries(mockTs)
                .WithCash(500_000.0, allowShort: true)
                .WithBroker(initialCash: 500_000.0, allowShort: true, feeRate: 0.0005, minFee: 10.0, slippage: 0.001, settleDays: 0)
                .WithStrategy(dummyStrategy)
                .Configure(cfg =>
                {
                    cfg.Broker.DefaultExecutionPrice = CarrotBacktesting.NET.Abstraction.Engine.ExecutionPriceType.Close;
                })
                .Build();

            Assert.IsNotNull(session);
            Assert.AreEqual(tempDir, session.Config.Data.Mounts[0]);
            Assert.AreEqual(new MarketTime(2021, 1, 1), session.Config.Engine.StartDate);
            Assert.AreEqual(new MarketTime(2021, 12, 31), session.Config.Engine.EndDate);
            Assert.AreEqual(500_000.0, session.Config.Broker.InitialCash);
            Assert.IsTrue(session.Config.Broker.AllowShort);
            Assert.AreEqual(0.0005, session.Config.Broker.FeeRate);
            Assert.AreEqual(10.0, session.Config.Broker.MinFee);
            Assert.AreEqual(0.001, session.Config.Broker.Slippage);
            Assert.AreEqual(0, session.Config.Broker.SettleDays);
            Assert.AreEqual(CarrotBacktesting.NET.Abstraction.Engine.ExecutionPriceType.Close, session.Config.Broker.DefaultExecutionPrice);
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
            {
                System.IO.Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [TestMethod]
    public void FluentBuilder_AdditionalOverloadsAndDefaultTimeseries_ShouldConfigureCorrectly()
    {
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Carrot_Builder_Overloads_" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tempDir);

        var dates = new List<MarketTime> { new MarketTime(2025, 1, 1), new MarketTime(2025, 1, 10) };
        var symbols = new List<string> { "sh.600000" };
        var metadata = new DynamicMarketMetadata(symbols, dates);
        var mockTs = new MockTimeseriesRegistry(metadata);

        try
        {
            // 1. 测试 WithData(string, MarketTime, MarketTime)
            var builder1 = BacktestSession.Create()
                .WithData(tempDir, new MarketTime(2025, 1, 1), new MarketTime(2025, 1, 5))
                .WithTimeseries(mockTs);
            var session1 = builder1.Build();
            Assert.AreEqual(tempDir, session1.Config.Data.Mounts[0]);
            Assert.AreEqual(new MarketTime(2025, 1, 1), session1.Config.Engine.StartDate);
            Assert.AreEqual(new MarketTime(2025, 1, 5), session1.Config.Engine.EndDate);

            // 2. 测试 WithMounts 与 WithPeriod(string, string)
            var builder2 = BacktestSession.Create()
                .WithMounts(tempDir)
                .WithPeriod("2025-01-02", "2025-01-08")
                .WithTimeseries(mockTs);
            var session2 = builder2.Build();
            Assert.AreEqual(tempDir, session2.Config.Data.Mounts[0]);
            Assert.AreEqual(new MarketTime(2025, 1, 2), session2.Config.Engine.StartDate);
            Assert.AreEqual(new MarketTime(2025, 1, 8), session2.Config.Engine.EndDate);

            // 3. 测试 WithMounts 多挂载与 WithData(IEnumerable<string>, ...)
            var builder3 = BacktestSession.Create()
                .WithMounts(new List<string> { tempDir, tempDir })
                .WithPeriod(new MarketTime(2025, 1, 3), new MarketTime(2025, 1, 7))
                .WithTimeseries(mockTs);
            var session3 = builder3.Build();
            Assert.AreEqual(2, session3.Config.Data.Mounts.Count);
            Assert.AreEqual(new MarketTime(2025, 1, 3), session3.Config.Engine.StartDate);
            Assert.AreEqual(new MarketTime(2025, 1, 7), session3.Config.Engine.EndDate);

            var builder3b = BacktestSession.Create()
                .WithData(new[] { tempDir }, "2025-01-03", "2025-01-07")
                .WithTimeseries(mockTs);
            Assert.AreEqual(1, builder3b.Build().Config.Data.Mounts.Count);

            // 验证 StorageResolver 空/null 参数防线
            Assert.ThrowsException<ArgumentNullException>(() => new CarrotBacktesting.NET.Data.StorageResolver((IEnumerable<string>)null!));
            Assert.ThrowsException<ArgumentException>(() => new CarrotBacktesting.NET.Data.StorageResolver(Array.Empty<string>()));

            // 4. 测试未配置 Timeseries 且无 customTimeseries 时的默认 daily 回退装配
            string dailyDir = System.IO.Path.Combine(tempDir, "daily");
            System.IO.Directory.CreateDirectory(dailyDir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dailyDir, "metadata.json"), """
            {
                "table_id": "daily",
                "category": "timeseries",
                "format": "csv",
                "layout": "flat",
                "partition": "symbol",
                "schema": {
                    "date": "datetime",
                    "close": "double"
                }
            }
            """);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dailyDir, "sh.600000.csv"), """
            date,close
            2025-01-02,10.0
            """);

            var builder4 = BacktestSession.Create().WithMounts(tempDir);
            var session4 = builder4.Build();
            Assert.AreEqual(1, session4.Config.Data.Timeseries.Count);
            Assert.AreEqual("daily", session4.Config.Data.Timeseries[0].TableId);
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
            {
                System.IO.Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [TestMethod]
    public void FluentBuilder_RunAndRunAndAnalyze_ShouldExecuteAndReturnResults()
    {
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Carrot_Builder_Run_" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tempDir);

        var dates = new List<MarketTime> { new MarketTime(2025, 1, 1), new MarketTime(2025, 1, 2) };
        var symbols = new List<string> { "sh.600000" };
        var metadata = new DynamicMarketMetadata(symbols, dates);
        var mockTs = new MockTimeseriesRegistry(metadata);
        var dummyStrategy = new DummyStrategy();

        try
        {
            // 1. builder.Run()
            var builder1 = BacktestSession.Create()
                .WithData(tempDir, "2025-01-01", "2025-01-02")
                .WithTimeseries(mockTs)
                .WithStrategy(dummyStrategy);

            var tradingResult = builder1.Run();
            Assert.IsNotNull(tradingResult);
            Assert.AreEqual(2, dummyStrategy.UpdateCount);

            // 2. builder.RunAndAnalyze()
            var dummyStrategy2 = new DummyStrategy();
            var builder2 = BacktestSession.Create()
                .WithData(tempDir, "2025-01-01", "2025-01-02")
                .WithTimeseries(mockTs)
                .WithStrategy(dummyStrategy2);

            var report = builder2.RunAndAnalyze(export: false);
            Assert.IsNotNull(report);
            Assert.AreEqual(2, dummyStrategy2.UpdateCount);
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
            {
                System.IO.Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
