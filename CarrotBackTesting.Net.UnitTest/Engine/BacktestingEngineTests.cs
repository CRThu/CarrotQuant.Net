using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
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

namespace CarrotBackTesting.Net.UnitTest.Engine
{
    [TestClass]
    public class BacktestingEngineTests
    {
        #region 测试桩定义 (Test Doubles)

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

            public void SetMatrix<T>(string fieldName, IReadOnlyMatrix2D<T> matrix) where T : unmanaged
            {
                _primaryTable.SetMatrix(fieldName, matrix);
            }

            public IReadOnlyMatrix2D<T> GetMatrix<T>(string fieldName) where T : unmanaged
            {
                return _primaryTable.GetMatrix<T>(fieldName);
            }

            public bool HasField(string fieldName) => _primaryTable.HasField(fieldName);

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

        private class CountingStrategy : IStrategy
        {
            public string Name => "CountingStrategy";
            public int UpdateCount { get; private set; }
            public bool Started { get; private set; }
            public bool Stopped { get; private set; }
            public List<MarketTime> ExecutedTimes { get; } = new();

            public void OnStart(IEngineContext context) => Started = true;
            public void OnStop(IEngineContext context) => Stopped = true;

            public void OnUpdate(IEngineContext context)
            {
                UpdateCount++;
                ExecutedTimes.Add(context.CurrentTime);
            }
        }

        private class BrokerCallbackTrackingStrategy : IStrategy
        {
            public string Name => "BrokerCallbackTrackingStrategy";
            public List<string> OrderStatusChanges { get; } = new();
            public List<ExecutionReport> Trades { get; } = new();
            public List<PositionEvent> PositionChanges { get; } = new();

            public void OnUpdate(IEngineContext context)
            {
                if (context.CurrentIndex == 0)
                {
                    context.Broker.SubmitOrder(new OrderRequest("sh.600000", OrderDirection.Buy, OrderType.Market, 10.0, 500m));
                }
            }

            public void OnOrderStatusChanged(IEngineContext context, long orderId, OrderStatus status)
            {
                OrderStatusChanges.Add($"{orderId}:{status}");
            }

            public void OnTrade(IEngineContext context, ExecutionReport e)
            {
                Trades.Add(e);
            }

            public void OnPositionChanged(IEngineContext context, PositionEvent e)
            {
                PositionChanges.Add(e);
            }
        }

        private class SynchronizedStrategy : IStrategy
        {
            public string Name => "SynchronizedStrategy";
            public int UpdateCount { get; private set; }
            public bool Stopped { get; private set; }
            public ManualResetEventSlim StepGate { get; } = new(true);
            public ManualResetEventSlim ReachedStep { get; } = new(false);

            public void OnUpdate(IEngineContext context)
            {
                UpdateCount++;
                ReachedStep.Set();
                StepGate.Wait();
            }

            public void OnStop(IEngineContext context)
            {
                Stopped = true;
            }
        }

        private class EventTrackingStrategy : IStrategy
        {
            public string Name => "EventTrackingStrategy";
            public List<(string table, int count, MarketTime time)> ReceivedEvents { get; } = new();

            public void OnUpdate(IEngineContext context) { }

            public void OnEvent(IEngineContext context, string tableName, IReadOnlyList<IDataRow> events)
            {
                ReceivedEvents.Add((tableName, events.Count, context.CurrentTime));
            }
        }

        private static (MockTimeseriesRegistry ts, List<MarketTime> dates) CreateTestTimeseries(int daysCount, MarketTime? startDate = null)
        {
            var start = startDate ?? new MarketTime(2025, 1, 1);
            var dates = new List<MarketTime>(daysCount);
            for (int i = 0; i < daysCount; i++)
            {
                dates.Add(start.AddDays(i));
            }

            var symbols = new[] { "sh.600000", "sz.000001" };
            var meta = new DynamicMarketMetadata(symbols, dates);
            return (new MockTimeseriesRegistry(meta), dates);
        }

        #endregion

        private static Broker CreateBroker(BrokerConfig? config = null, IFieldRegistry? fields = null)
        {
            var cfg = config ?? new BrokerConfig();
            var gateway = new SimulatedExchangeGateway(cfg, fields);
            return new Broker(gateway, cfg, fields);
        }

        [TestMethod]
        public void Constructor_NullRequiredParams_ThrowsException()
        {
            var (ts, _) = CreateTestTimeseries(5);
            var broker = CreateBroker(new BrokerConfig());
            var pipeline = StrategyPipeline.Sequential();

            Assert.ThrowsException<ArgumentNullException>(() => new BacktestingEngine(null!, broker, pipeline));
            Assert.ThrowsException<ArgumentNullException>(() => new BacktestingEngine(ts, null!, pipeline));
            Assert.ThrowsException<ArgumentNullException>(() => new BacktestingEngine(ts, broker, null!));
        }

        [TestMethod]
        public void Run_EmptyStrategy_ShouldExecuteAllStepsAndComplete()
        {
            int days = 10;
            var (ts, dates) = CreateTestTimeseries(days);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            Assert.AreEqual(EngineStatus.Idle, engine.Status);
            Assert.AreEqual(0.0, engine.Progress);

            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(1.0, engine.Progress);
            Assert.IsTrue(strategy.Started);
            Assert.IsTrue(strategy.Stopped);
            Assert.AreEqual(days, strategy.UpdateCount);
            Assert.AreEqual(days, ts.SteppedRows.Count);
            Assert.AreEqual(dates[^1], engine.CurrentTime);
        }

        [TestMethod]
        public void Run_HighThroughput_ShouldProcessThousandsOfBarsQuickly()
        {
            int totalBars = 20_000;
            var (ts, _) = CreateTestTimeseries(totalBars);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);

            var sw = Stopwatch.StartNew();
            engine.Run();
            sw.Stop();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(totalBars, strategy.UpdateCount);

            // 验证吞吐性能：20,000 个时间步在空/计数策略下应在 500ms 内完成
            Assert.IsTrue(sw.ElapsedMilliseconds < 500, $"耗时超出基线: {sw.ElapsedMilliseconds}ms");
        }

        [TestMethod]
        public void Run_DateFiltering_ShouldRespectStartAndEndDate()
        {
            var (ts, dates) = CreateTestTimeseries(10, new DateTime(2025, 1, 1));
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            var config = new EngineConfig
            {
                StartDate = new DateTime(2025, 1, 3), // index 2
                EndDate = new DateTime(2025, 1, 7)    // index 6
            };

            using var engine = new BacktestingEngine(ts, broker, pipeline, config: config);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(5, strategy.UpdateCount); // 3, 4, 5, 6, 7 (共5天)
            Assert.AreEqual((MarketTime)new DateTime(2025, 1, 3), strategy.ExecutedTimes[0]);
            Assert.AreEqual((MarketTime)new DateTime(2025, 1, 7), strategy.ExecutedTimes[^1]);
        }

        [TestMethod]
        public void Run_DateFiltering_OutOfRange_ShouldCompleteGracefully()
        {
            var (ts, _) = CreateTestTimeseries(5, new DateTime(2025, 1, 1));
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            var config = new EngineConfig
            {
                StartDate = new DateTime(2025, 2, 1) // 超出范围
            };

            using var engine = new BacktestingEngine(ts, broker, pipeline, config: config);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(0, strategy.UpdateCount);
        }

        [TestMethod]
        public void CreateFactory_WithMultiplierHook_ShouldExecuteHookAndApplyMultiplier()
        {
            var (ts, _) = CreateTestTimeseries(2);
            bool multiplierCalled = false;
            var sessionConfig = new SessionConfig
            {
                Engine = new EngineConfig { Mode = "backtest" },
                Broker = new BrokerConfig
                {
                    InitialCash = 1000000.0,
                    OnGetMultiplier = (sym, fields) =>
                    {
                        multiplierCalled = true;
                        return 300.0; // 股指期货一手 300 乘数
                    }
                }
            };

            var orderStrategy = new BrokerCallbackTrackingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(orderStrategy);

            using var engine = BacktestingEngine.Create(sessionConfig, ts, pipeline);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.IsTrue(multiplierCalled, "通过 Factory 构造的 SimulatedBroker 必须成功传递 Fields 并执行 OnGetMultiplier");
        }

        [TestMethod]
        public void Run_MinuteLevelData_EndDateWithZeroTime_ShouldIncludeEntireDay()
        {
            // 构造 3 天，每天 4 根分钟 Bar（09:30, 10:30, 13:30, 15:00）
            var dates = new List<MarketTime>();
            var day1 = new MarketTime(2025, 1, 2);
            var day2 = new MarketTime(2025, 1, 3);
            var day3 = new MarketTime(2025, 1, 6);

            foreach (var d in new[] { day1, day2, day3 })
            {
                dates.Add(d.AddHours(9).AddMinutes(30));
                dates.Add(d.AddHours(10).AddMinutes(30));
                dates.Add(d.AddHours(13).AddMinutes(30));
                dates.Add(d.AddHours(15).AddMinutes(0));
            }

            var meta = new DynamicMarketMetadata(new[] { "sh.600000" }, dates);
            var ts = new MockTimeseriesRegistry(meta);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            // 配置截至日期为 Day 2 纯日期 (2025-01-03 00:00:00)
            var config = new EngineConfig
            {
                StartDate = day1,
                EndDate = day2 // 纯日期
            };

            using var engine = new BacktestingEngine(ts, broker, pipeline, config: config);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            // 应该包含 Day 1 的 4 根 Bar 和 Day 2 的 4 根 Bar，共 8 根 Bar，绝不能丢弃 Day 2
            Assert.AreEqual(8, strategy.UpdateCount, "纯日期 EndDate 必须包含截至日全天所有分钟 Bar");
            Assert.AreEqual(dates[7], strategy.ExecutedTimes[^1], "最后执行的时间戳应为 Day 2 的 15:00:00");
        }

        [TestMethod]
        public void EventRegistry_ConcurrentRegisterAndQuery_ShouldBeThreadSafe()
        {
            var registry = new EventRegistry();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var date = new DateTime(2025, 1, 2);

            var writeTask = Task.Run(() =>
            {
                int counter = 0;
                do
                {
                    var dummyTable = new EventTable($"table_{counter++}", new[] { "col" }, new());
                    registry.Register(dummyTable.Name, dummyTable);
                } while (!cts.IsCancellationRequested);
            });

            var readTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    _ = registry.HasNewEvents(date);
                    _ = registry.GetTableNames();
                }
            });

            Task.WaitAll(writeTask, readTask);
            Assert.IsTrue(registry.GetTableNames().Count > 0);
        }

        private class TPlusOneTradeStrategy : IStrategy
        {
            public string Name => "TPlusOneStrategy";
            public bool TriedSellDay0Failed { get; private set; }
            public bool SellDay1Succeeded { get; private set; }

            public void OnUpdate(IEngineContext context)
            {
                if (context.CurrentIndex == 0)
                {
                    // Day 0 买入 1000 股
                    context.Broker.SubmitOrder(new OrderRequest(
                        "sh.600000",
                        OrderDirection.Buy,
                        OrderType.Market,
                        10.0,
                        1000m));

                    // 验证当日可用持仓受 T+1 约束仍为 0，并强行提交卖单测试风控拦截（零假阳性）
                    var avail = context.Broker.GetAvailablePosition("sh.600000");
                    long sellOrdId = context.Broker.SubmitOrder(new OrderRequest(
                        "sh.600000",
                        OrderDirection.Sell,
                        OrderType.Market,
                        10.0,
                        500m));
                    var sellStatus = context.Broker.GetOrderStatus(sellOrdId);

                    if (avail == 0m && sellStatus == OrderStatus.Rejected)
                    {
                        TriedSellDay0Failed = true;
                    }
                }
                else if (context.CurrentIndex == 1)
                {
                    // Day 1 跨日后，通过 Step 驱动结算解锁，可用持仓应为 1000m
                    var avail = context.Broker.GetAvailablePosition("sh.600000");
                    if (avail == 1000m)
                    {
                        // 提交卖单平仓
                        long ordId = context.Broker.SubmitOrder(new OrderRequest(
                            "sh.600000",
                            OrderDirection.Sell,
                            OrderType.Market,
                            11.0,
                            1000m));

                        var status = context.Broker.GetOrderStatus(ordId);
                        if (status == OrderStatus.Filled)
                        {
                            SellDay1Succeeded = true;
                        }
                    }
                }
            }
        }

        [TestMethod]
        public void Run_Step_TPlusOne_ShouldUnlockSharesOnNextDay()
        {
            var (ts, _) = CreateTestTimeseries(3, new DateTime(2025, 1, 1));
            // 采用 T+1 现货配置与 Close 即时成交
            var broker = CreateBroker(new BrokerConfig { SettleDays = 1, AllowShort = false, DefaultExecutionPrice = ExecutionPriceType.Close });
            var strategy = new TPlusOneTradeStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.IsTrue(strategy.TriedSellDay0Failed, "Day 0 应该被 T+1 冻结");
            Assert.IsTrue(strategy.SellDay1Succeeded, "Day 1 经由 Step 跨日结算后应成功卖出平仓");
        }

        [TestMethod]
        public void Run_Events_ShouldDetectAndDispatchToPipeline()
        {
            var (ts, dates) = CreateTestTimeseries(5, new DateTime(2025, 1, 1));
            var broker = CreateBroker(new BrokerConfig());

            // 构造事件流并在 Day 1 (2025-01-02) 注入事件
            var eventDate = dates[1];
            var ordinals = new Dictionary<string, int> { ["factor"] = 0 };
            var row = new DataRow("sh.600000", eventDate, new[] { "1.05" }, ordinals);
            var dayMap = new Dictionary<string, List<DataRow>>
            {
                ["sh.600000"] = new List<DataRow> { row }
            };
            var dataDict = new Dictionary<MarketTime, Dictionary<string, List<DataRow>>>
            {
                [eventDate] = dayMap
            };
            var eventTable = new EventTable("adj_factor", new[] { "factor" }, dataDict);
            var eventRegistry = new EventRegistry();
            eventRegistry.Register("adj_factor", eventTable);

            var strategy = new EventTrackingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline, events: eventRegistry);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(1, strategy.ReceivedEvents.Count);
            Assert.AreEqual("adj_factor", strategy.ReceivedEvents[0].table);
            Assert.AreEqual(1, strategy.ReceivedEvents[0].count);
            Assert.AreEqual((MarketTime)eventDate, strategy.ReceivedEvents[0].time);
        }

        [TestMethod]
        public void Run_BrokerEvents_ShouldBridgeToStrategyCallbacks()
        {
            var (ts, _) = CreateTestTimeseries(2);
            var broker = CreateBroker(new BrokerConfig { SettleDays = 0, DefaultExecutionPrice = ExecutionPriceType.Close });
            var strategy = new BrokerCallbackTrackingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            engine.Run();

            Assert.AreEqual(2, strategy.OrderStatusChanges.Count, "应收到 Submitted 与 Filled 两次状态回调");
            Assert.AreEqual(1, strategy.Trades.Count, "应且仅应收到 1 次成交回报");
            Assert.AreEqual(1, strategy.PositionChanges.Count, "应且仅应收到 1 次持仓变更回报");
            Assert.AreEqual("sh.600000", strategy.Trades[0].Symbol);
            Assert.AreEqual(500m, strategy.Trades[0].FillQuantity);
            Assert.AreEqual(500m, strategy.PositionChanges[0].NewQuantity);
        }

        [TestMethod]
        public void PauseAndResume_ShouldControlExecution()
        {
            var (ts, _) = CreateTestTimeseries(50);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new SynchronizedStrategy();
            strategy.StepGate.Reset(); // 步进阻塞，防止空循环瞬间跑完全部时间步
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);

            var runTask = engine.RunAsync();
            strategy.ReachedStep.Wait(); // 等待进入第 1 步

            engine.Pause();
            strategy.StepGate.Set(); // 放行当前步，使循环在下一步开头进入 Paused 等待

            // 等待循环进入 Paused
            for (int k = 0; k < 50 && engine.Status != EngineStatus.Paused; k++)
            {
                Thread.Sleep(5);
            }

            Assert.AreEqual(EngineStatus.Paused, engine.Status);

            int countAtPause = strategy.UpdateCount;
            Thread.Sleep(20);
            Assert.AreEqual(countAtPause, strategy.UpdateCount, "暂停期间步数不应增加");

            engine.Resume();
            runTask.Wait(2000);

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(50, strategy.UpdateCount);
        }

        [TestMethod]
        public void Stop_ShouldTerminateGracefully()
        {
            var (ts, _) = CreateTestTimeseries(500);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new SynchronizedStrategy();
            strategy.StepGate.Reset(); // 步进阻塞，让测试完全控制
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);

            var runTask = engine.RunAsync();
            strategy.ReachedStep.Wait(); // 等待进入第 1 步并阻塞住

            engine.Stop();
            strategy.StepGate.Set(); // 唤醒策略

            runTask.Wait(1000);

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.IsTrue(strategy.UpdateCount < 500, "被提前停止，步数应小于总天数");
            Assert.IsTrue(strategy.Stopped, "引擎停止时应触发 Pipeline.OnStop");
        }

        [TestMethod]
        public void RunAsync_WithCancellationToken_ShouldCancelGracefully()
        {
            var (ts, _) = CreateTestTimeseries(500);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new SynchronizedStrategy();
            strategy.StepGate.Reset(); // 步进阻塞
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            using var cts = new CancellationTokenSource();

            var runTask = engine.RunAsync(cts.Token);
            strategy.ReachedStep.Wait(); // 等待进入第 1 步并阻塞住

            cts.Cancel();
            strategy.StepGate.Set(); // 唤醒策略

            runTask.Wait(1000);

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.IsTrue(strategy.UpdateCount < 500);
        }

        [TestMethod]
        public void SaveAndRestoreCheckpoint_ShouldValidateAndResumeExecution()
        {
            var (ts, dates) = CreateTestTimeseries(10);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine1 = new BacktestingEngine(ts, broker, pipeline);
            Assert.IsTrue(engine1 is ICheckpointable, "BacktestingEngine 必须实现 ICheckpointable 契约");
            var checkpointable1 = (ICheckpointable)engine1;

            var context = engine1.Context as EngineContext;
            context!.UpdateStep(6, dates[6]); // 模拟跑到了第 6 天

            byte[] checkpoint = checkpointable1.SaveCheckpoint();
            Assert.IsNotNull(checkpoint);
            Assert.IsTrue(checkpoint.Length >= 32);

            // 1. 验证空字节数组异常
            Assert.ThrowsException<ArgumentException>(() => checkpointable1.RestoreCheckpoint(Array.Empty<byte>()));

            // 2. 验证非法格式数据异常
            var corrupted = (byte[])checkpoint.Clone();
            corrupted[0] = 0xFF;
            Assert.ThrowsException<System.IO.InvalidDataException>(() => checkpointable1.RestoreCheckpoint(corrupted));

            // 3. 验证正常恢复并从第 7 天继续断点续跑 (7, 8, 9 共 3 步)
            using var engine2 = new BacktestingEngine(ts, broker, pipeline);
            var checkpointable2 = (ICheckpointable)engine2;
            checkpointable2.RestoreCheckpoint(checkpoint);

            Assert.AreEqual(6, engine2.Context.CurrentIndex);
            Assert.AreEqual(dates[6], engine2.Context.CurrentTime);
            Assert.AreEqual(EngineStatus.Idle, engine2.Status);

            engine2.Run();
            Assert.AreEqual(EngineStatus.Completed, engine2.Status);
            Assert.AreEqual(3, strategy.UpdateCount, "断点恢复后应从第 7 步跑到第 9 步，共执行 3 步");
        }

        [TestMethod]
        public void CreateFactory_WithSessionConfig_ShouldAssembleAndRun()
        {
            var (ts, _) = CreateTestTimeseries(5);
            var sessionConfig = new SessionConfig
            {
                Engine = new EngineConfig { Mode = "backtest" },
                Broker = new BrokerConfig { InitialCash = 500000.0 }
            };

            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = BacktestingEngine.Create(sessionConfig, ts, pipeline);
            Assert.AreEqual(500000.0, engine.Context.Broker.GetCash());

            engine.Run();
            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(5, strategy.UpdateCount);
        }

        private class RealDataMaStrategy : IStrategy
        {
            public string Name => "RealDataMaStrategy";
            public int TradeCount { get; private set; }
            public List<ExecutionReport> Trades { get; } = new();
            private bool _ordered = false;

            public void OnUpdate(IEngineContext context)
            {
                if (!_ordered)
                {
                    _ordered = true;
                    string symbol = context.Timeseries.Primary.Metadata.Symbols[0];
                    var matrix = context.Timeseries.Primary.GetMatrix<double>("close");
                    var close = matrix[context.CurrentIndex, 0];
                    if (close > 0)
                    {
                        context.Broker.SubmitOrder(new OrderRequest(
                            symbol,
                            OrderDirection.Buy,
                            OrderType.Market,
                            close,
                            100m));
                    }
                }
            }

            public void OnTrade(IEngineContext context, ExecutionReport e)
            {
                TradeCount++;
                Trades.Add(e);
            }
        }

        [TestMethod]
        public void Integration_EndToEnd_RealDataDriven_BacktestShouldExecuteSuccessfully()
        {
            string storageRoot = Path.Combine(AppContext.BaseDirectory, "TestData", "test_data_root", "csv");
            if (!Directory.Exists(storageRoot))
            {
                Assert.Inconclusive($"测试数据目录不存在: {storageRoot}，跳过此集成测试。");
            }

            var resolver = new StorageResolver(storageRoot);
            using var source = TimeseriesSourceFactory.Create(resolver, "ashare.kline.1d.raw.baostock");
            using var tsRegistry = TimeseriesRegistryFactory.Create(source, new TimeseriesCacheOptions { EnableCache = false });

            var industryTable = FieldSourceFactory.Create(resolver, "ashare.industry.eastmoney", keyColumn: "symbol");
            var fieldRegistry = new FieldRegistry();
            fieldRegistry.Register("industry", industryTable);

            var broker = CreateBroker(new BrokerConfig { InitialCash = 1000000.0, SettleDays = 0 });
            var strategy = new RealDataMaStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            var engineConfig = new EngineConfig
            {
                StartDate = new DateTime(2025, 1, 1),
                EndDate = new DateTime(2025, 3, 31)
            };

            using var engine = new BacktestingEngine(
                tsRegistry,
                broker,
                pipeline,
                fields: fieldRegistry,
                config: engineConfig);

            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(1, strategy.TradeCount, "真实数据回测应且仅应触发 1 次买入成交");
            string firstSymbol = tsRegistry.Primary.Metadata.Symbols[0];
            Assert.AreEqual(100m, broker.GetPosition(firstSymbol), "标的持仓应精确为 100 股");
            double cash = broker.GetCash();
            double equity = broker.GetTotalEquity();
            Assert.IsTrue(cash < 1000000.0, "资金应扣减成交金额与手续费");
            Assert.IsTrue(equity > 0.0, "总资产应为正数");
            double latestPrice = ((ISimulatedExchange)((IExchangeGatewayProvider)broker).Gateway).GetBar(firstSymbol).Close;
            Assert.AreEqual(cash + 100.0 * latestPrice, equity, 1e-2, "总资产必须精确守恒等于现金加期末最新持仓市值");
        }

        private class ThrowingStrategy : IStrategy
        {
            public string Name => "ThrowingStrategy";
            public void OnUpdate(IEngineContext context)
            {
                throw new InvalidOperationException("Strategy fault test");
            }
        }

        [TestMethod]
        public void PauseThenStop_ShouldExitImmediatelyWithoutStealingExtraStep()
        {
            var (ts, _) = CreateTestTimeseries(100);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new SynchronizedStrategy();
            strategy.StepGate.Reset(); // 步进阻塞
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);

            var runTask = engine.RunAsync();
            strategy.ReachedStep.Wait(); // 等待进入第 1 步并阻塞住

            engine.Pause();
            strategy.StepGate.Set(); // 放行第 1 步

            for (int k = 0; k < 50 && engine.Status != EngineStatus.Paused; k++)
            {
                Thread.Sleep(5);
            }
            Assert.AreEqual(EngineStatus.Paused, engine.Status);
            int countAtPause = strategy.UpdateCount;

            // 在暂停时直接调用 Stop
            engine.Stop();
            runTask.Wait(1000);

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(countAtPause, strategy.UpdateCount, "暂停后停止绝不应偷跑任何额外步数");
        }

        [TestMethod]
        public void Run_WhenNotIdle_ThrowsInvalidOperationException()
        {
            var (ts, _) = CreateTestTimeseries(5);
            var broker = CreateBroker(new BrokerConfig());
            var pipeline = StrategyPipeline.Sequential();

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            engine.Run();
            Assert.AreEqual(EngineStatus.Completed, engine.Status);

            Assert.ThrowsException<InvalidOperationException>(() => engine.Run());
        }

        [TestMethod]
        public void Run_AfterDisposed_ThrowsObjectDisposedException()
        {
            var (ts, _) = CreateTestTimeseries(5);
            var broker = CreateBroker(new BrokerConfig());
            var pipeline = StrategyPipeline.Sequential();

            var engine = new BacktestingEngine(ts, broker, pipeline);
            engine.Dispose();

            Assert.ThrowsException<ObjectDisposedException>(() => engine.Run());
        }

        [TestMethod]
        public void RestoreCheckpoint_WhenRunning_ThrowsInvalidOperationException()
        {
            var (ts, _) = CreateTestTimeseries(50);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new SynchronizedStrategy();
            strategy.StepGate.Reset();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            var checkpoint = ((ICheckpointable)engine).SaveCheckpoint();

            var task = engine.RunAsync();
            strategy.ReachedStep.Wait();

            Assert.ThrowsException<InvalidOperationException>(() => ((ICheckpointable)engine).RestoreCheckpoint(checkpoint));

            strategy.StepGate.Set();
            task.Wait(1000);
        }

        [TestMethod]
        public void Run_MultiTimezone_USMarket_TPlusOne_ShouldUnlockAcrossUtcMidnight()
        {
            // 构造纽约时间美股跨越 UTC 午夜的连续时间步：
            // Day 1 美东 15:30 (UTC 20:30) 买入
            // Day 1 美东 19:30 (UTC 00:30 次日，跨越了 UTC 00:00，但美东仍在 Day 1！) -> T+1 必须仍然冻结！
            // Day 2 美东 09:30 (UTC 14:30) 美东次日开盘 -> 必须成功解锁！
            var tz = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            var dt1_ny = new DateTime(2025, 1, 2, 15, 30, 0, DateTimeKind.Unspecified);
            var dt2_ny_afterhours = new DateTime(2025, 1, 2, 19, 30, 0, DateTimeKind.Unspecified);
            var dt3_ny_day2 = new DateTime(2025, 1, 3, 9, 30, 0, DateTimeKind.Unspecified);

            var utc1 = TimeZoneInfo.ConvertTimeToUtc(dt1_ny, tz); // 2025-01-02 20:30:00 UTC
            var utc2 = TimeZoneInfo.ConvertTimeToUtc(dt2_ny_afterhours, tz); // 2025-01-03 00:30:00 UTC (跨越了 UTC 午夜！)
            var utc3 = TimeZoneInfo.ConvertTimeToUtc(dt3_ny_day2, tz); // 2025-01-03 14:30:00 UTC

            var dates = new List<MarketTime> { (MarketTime)utc1, (MarketTime)utc2, (MarketTime)utc3 };
            var meta = new DynamicMarketMetadata(new[] { "AAPL" }, dates);
            var ts = new MockTimeseriesRegistry(meta);

            var brokerConfig = new BrokerConfig
            {
                InitialCash = 100_000.0,
                SettleDays = 1,
                TimeZone = "America/New_York",
                DefaultExecutionPrice = ExecutionPriceType.Close
            };
            var broker = CreateBroker(brokerConfig);

            var strategy = new UsMarketTPlusOneStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.IsTrue(strategy.UtcMidnightStillFrozen, "跨越 UTC 00:00 但未到纽约 00:00 时，持仓必须仍然被冻结");
            Assert.IsTrue(strategy.NextDayMorningUnlocked, "纽约次日早盘时，前一日美股持仓必须准时解锁并成功卖出");
        }

        [TestMethod]
        public void Run_ExecutionReport_Time_ShouldMatchCurrentStepTimePrecisely()
        {
            var dates = new List<MarketTime>
            {
                new MarketTime(2025, 1, 2, 9, 30, 0),
                new MarketTime(2025, 1, 2, 10, 0, 0),
                new MarketTime(2025, 1, 2, 14, 55, 0)
            };
            var meta = new DynamicMarketMetadata(new[] { "sh.600000" }, dates);
            var ts = new MockTimeseriesRegistry(meta);
            var broker = CreateBroker(new BrokerConfig { SettleDays = 0, DefaultExecutionPrice = ExecutionPriceType.Close });

            var trackingStrategy = new MinuteExecutionReportTrackingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(trackingStrategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(2, trackingStrategy.Reports.Count);
            // 验证 10:00 下单成交时间戳为 10:00，14:55 下单成交时间戳为 14:55，绝不停滞在 09:30
            Assert.AreEqual(dates[1], trackingStrategy.Reports[0].Time, "10:00 成交回报时间必须精确匹配 10:00");
            Assert.AreEqual(dates[2], trackingStrategy.Reports[1].Time, "14:55 成交回报时间必须精确匹配 14:55");
        }

        private class UsMarketTPlusOneStrategy : IStrategy
        {
            public string Name => "UsMarketTPlusOneStrategy";
            public bool UtcMidnightStillFrozen { get; private set; }
            public bool NextDayMorningUnlocked { get; private set; }

            public void OnUpdate(IEngineContext context)
            {
                if (context.CurrentIndex == 0)
                {
                    // Step 0: 买入 100 股
                    context.Broker.SubmitOrder(new OrderRequest("AAPL", OrderDirection.Buy, OrderType.Market, 150.0, 100m));
                }
                else if (context.CurrentIndex == 1)
                {
                    // Step 1: 跨越 UTC 午夜但仍在纽约 Day 1 晚间，可用应仍为 0
                    if (context.Broker.GetAvailablePosition("AAPL") == 0m)
                    {
                        UtcMidnightStillFrozen = true;
                    }
                }
                else if (context.CurrentIndex == 2)
                {
                    // Step 2: 纽约次日早盘，可用应解锁为 100m
                    if (context.Broker.GetAvailablePosition("AAPL") == 100m)
                    {
                        NextDayMorningUnlocked = true;
                    }
                }
            }
        }

        private class MinuteExecutionReportTrackingStrategy : IStrategy
        {
            public string Name => "MinuteExecutionReportTrackingStrategy";
            public List<ExecutionReport> Reports { get; } = new();

            public void OnUpdate(IEngineContext context)
            {
                if (context.CurrentIndex == 1 || context.CurrentIndex == 2)
                {
                    context.Broker.SubmitOrder(new OrderRequest("sh.600000", OrderDirection.Buy, OrderType.Market, 10.0, 10m));
                }
            }

            public void OnTrade(IEngineContext context, ExecutionReport e)
            {
                Reports.Add(e);
            }
        }

        [TestMethod]
        public void Run_StrategyThrowsException_EngineTransitionsToFaultedAndUnsubscribes()
        {
            var (ts, _) = CreateTestTimeseries(5);
            var broker = CreateBroker(new BrokerConfig());
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(new ThrowingStrategy());

            using var engine = new BacktestingEngine(ts, broker, pipeline);

            Assert.ThrowsException<InvalidOperationException>(() => engine.Run());
            Assert.AreEqual(EngineStatus.Faulted, engine.Status);
        }

        [TestMethod]
        public void Run_EndDateBeforeStartDate_ShouldCompleteWithZeroUpdates()
        {
            var (ts, _) = CreateTestTimeseries(10, new DateTime(2025, 1, 1));
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            var config = new EngineConfig
            {
                StartDate = new DateTime(2025, 1, 8),
                EndDate = new DateTime(2025, 1, 3) // 结束早于开始
            };

            using var engine = new BacktestingEngine(ts, broker, pipeline, config: config);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(0, strategy.UpdateCount);
        }

        [TestMethod]
        public void CreateFactory_WithNullPipeline_ShouldBuildFromSessionConfigOrFallback()
        {
            var (ts, _) = CreateTestTimeseries(2);

            // 1. SessionConfig 中无 Pipeline 配置，回退至默认 Sequential 管线
            var sessionConfig1 = new SessionConfig
            {
                Engine = new EngineConfig { Mode = "backtest" },
                Broker = new BrokerConfig()
            };
            using var engine1 = BacktestingEngine.Create(sessionConfig1, ts, pipeline: null);
            Assert.IsNotNull(engine1);
            Assert.AreEqual(EngineStatus.Idle, engine1.Status);

            // 2. SessionConfig 中显式声明 Pipeline 配置，工厂自动构建装配
            var sessionConfig2 = new SessionConfig
            {
                Engine = new EngineConfig { Mode = "backtest" },
                Broker = new BrokerConfig(),
                Pipeline = new PipelineConfiguration
                {
                    Name = "AutoConfigPipeline",
                    Mode = PipelineMode.Sequential,
                    Pipeline = new List<StrategyNodeConfiguration>
                    {
                        new() { Type = typeof(CountingStrategy).AssemblyQualifiedName }
                    }
                }
            };
            using var engine2 = BacktestingEngine.Create(sessionConfig2, ts, pipeline: null);
            engine2.Run();
            Assert.AreEqual(EngineStatus.Completed, engine2.Status);
        }

        [TestMethod]
        public void EmptyTradeDates_ShouldLogWarningAndComplete()
        {
            // 构造 0 个交易日的空时序元数据
            var metadata = new DynamicMarketMetadata(new[] { "sh.600000" }, Array.Empty<MarketTime>(), new Dictionary<string, Type> { { "close", typeof(double) } });
            using var emptyTable = new TimeseriesTable("primary", isPrimary: true, metadata, (sym, f) => null!);
            using var emptyTs = new TimeseriesRegistry(emptyTable);
            var broker = CreateBroker(new BrokerConfig());
            var pipeline = StrategyPipeline.Sequential();

            using var engine = new BacktestingEngine(emptyTs, broker, pipeline);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
        }

        [TestMethod]
        public void RestoreCheckpoint_InvalidVersion_ThrowsInvalidDataException()
        {
            var (ts, _) = CreateTestTimeseries(5);
            var broker = CreateBroker(new BrokerConfig());
            var pipeline = StrategyPipeline.Sequential();
            using var engine = new BacktestingEngine(ts, broker, pipeline);

            var validCheckpoint = ((ICheckpointable)engine).SaveCheckpoint();
            var state = System.Text.Json.JsonSerializer.Deserialize<EngineCheckpointState>(validCheckpoint)!;
            var invalidVersionState = state with { Version = 999 };
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(invalidVersionState);

            Assert.ThrowsException<InvalidDataException>(() => engine.RestoreCheckpoint(bytes));
        }

        [TestMethod]
        public void RestoreCheckpoint_PastEndIndex_CompletesImmediately()
        {
            var (ts, _) = CreateTestTimeseries(5);
            var broker = CreateBroker(new BrokerConfig());
            var strategy = new CountingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);
            using var engine = new BacktestingEngine(ts, broker, pipeline);

            // 构造步进索引为 10（超过总交易日数 5）的合法检查点
            var validCheckpoint = ((ICheckpointable)engine).SaveCheckpoint();
            var state = System.Text.Json.JsonSerializer.Deserialize<EngineCheckpointState>(validCheckpoint)!;
            var pastEndState = state with { CurrentIndex = 10 };
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(pastEndState);

            engine.RestoreCheckpoint(bytes);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(0, strategy.UpdateCount);
        }

        [TestMethod]
        public void DispatchEvents_GlobalEvents_ShouldDispatchToPipeline()
        {
            var (ts, dates) = CreateTestTimeseries(3, new DateTime(2025, 1, 1));
            var broker = CreateBroker(new BrokerConfig());

            // 构造全局广播事件（无标的代码，全市场广播）
            var eventDate = dates[1];
            var ordinals = new Dictionary<string, int> { ["rate"] = 0 };
            var row = new DataRow(string.Empty, eventDate, new[] { "0.025" }, ordinals);
            var globalDict = new Dictionary<MarketTime, List<DataRow>>
            {
                [eventDate] = new List<DataRow> { row }
            };
            var dataDict = new Dictionary<MarketTime, Dictionary<string, List<DataRow>>>();
            var eventTable = new EventTable("macro_rate", new[] { "rate" }, dataDict, globalDict);
            var eventRegistry = new EventRegistry();
            eventRegistry.Register("macro_rate", eventTable);

            var strategy = new EventTrackingStrategy();
            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline, events: eventRegistry);
            engine.Run();

            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(1, strategy.ReceivedEvents.Count, "策略应成功接收到全局广播事件");
            Assert.AreEqual("macro_rate", strategy.ReceivedEvents[0].table);
            Assert.AreEqual(1, strategy.ReceivedEvents[0].count);
        }

        private class InlineActionStrategy : IStrategy
        {
            private readonly Action<IEngineContext> _action;
            public string Name => "InlineActionStrategy";
            public int Lookback => 0;
            public int UpdateCount { get; private set; }
            public bool Stopped { get; private set; }

            public InlineActionStrategy(Action<IEngineContext> action) => _action = action;
            public void OnStart(IEngineContext context) { }
            public void OnStop(IEngineContext context) => Stopped = true;
            public void OnUpdate(IEngineContext context)
            {
                UpdateCount++;
                _action(context);
            }
        }

        [TestMethod]
        public void RunAsync_PausedThenCanceledByToken_ShouldCatchOperationCanceledAndFinishGracefully()
        {
            var (ts, _) = CreateTestTimeseries(100);
            var broker = CreateBroker(new BrokerConfig());

            BacktestingEngine? engineRef = null;
            var strategy = new InlineActionStrategy(ctx =>
            {
                if (ctx.CurrentIndex == 2)
                {
                    engineRef?.Pause();
                }
            });

            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            engineRef = engine;
            using var cts = new CancellationTokenSource();

            var runTask = engine.RunAsync(cts.Token);

            // 等待引擎进入 Paused 状态
            while (engine.Status != EngineStatus.Paused && !runTask.IsCompleted)
            {
                Thread.Sleep(5);
            }
            Assert.AreEqual(EngineStatus.Paused, engine.Status);

            // 取消 Token 触发 ManualResetEventSlim.Wait 的 OperationCanceledException
            cts.Cancel();

            runTask.Wait(2000);

            // 验证引擎捕获取消异常，调用 OnStop 并正常标记为 Completed
            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.IsTrue(strategy.Stopped, "引擎取消退出时应触发策略 OnStop");
            Assert.IsTrue(strategy.UpdateCount < 50, "在第 2 步暂停后取消，步数应远小于 100");
        }

        [TestMethod]
        public void Run_PendingOrdersAtEnd_ShouldCloseGatewayAndUnfreezeAll()
        {
            var (ts, _) = CreateTestTimeseries(5);
            var closeMat = new ChunkMatrix2D<double>(2, 4096, 5);
            for (int r = 0; r < 5; r++)
            {
                closeMat[r, 0] = 10.0;
                closeMat[r, 1] = 10.0;
            }
            ts.SetMatrix("close", closeMat);

            var broker = CreateBroker(new BrokerConfig { InitialCash = 100_000.0, Slippage = 0.0, FeeRate = 0.0 });

            var strategy = new InlineActionStrategy(ctx =>
            {
                // 在最后一天 (step 4) 提交一笔未成交的低价 Day 限价买单 (9.0 < 市价 10.0)，进入挂单排队冻结 9000 元
                if (ctx.CurrentIndex == 4)
                {
                    ctx.Broker.SubmitOrder(new OrderRequest("sh.600000", OrderDirection.Buy, 9.0, 1000m, timeInForce: TimeInForce.Day));
                }
            });

            var pipeline = StrategyPipeline.Sequential();
            pipeline.Add(strategy);

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            engine.Run();

            // 验证回测结束时：
            // 1. 引擎状态为 Completed
            // 2. 网关触发 CloseGateway，挂单簿中的挂单被统一撤销解冻
            // 3. Broker 的 FrozenCash 彻底清零，可用资金全额守恒恢复为 100,000 元
            Assert.AreEqual(EngineStatus.Completed, engine.Status);
            Assert.AreEqual(0.0, broker.FrozenCash, 1e-4);
            Assert.AreEqual(100_000.0, broker.GetCash(), 1e-4);
        }

        [TestMethod]
        public void BacktestingEngine_PropertiesAndLedgerVersion_ShouldReflectStateAccurately()
        {
            var (ts, _) = CreateTestTimeseries(2);
            var broker = CreateBroker(new BrokerConfig { InitialCash = 100_000.0 });
            var pipeline = StrategyPipeline.Sequential();

            using var engine = new BacktestingEngine(ts, broker, pipeline);
            
            // 验证未挂载复权与 Recorder 默认状态
            Assert.IsFalse(engine.HasAdjustments);
            Assert.IsNotNull(engine.Recorder);

            // 验证 Ledger PositionVersion
            var ledger = new AccountLedger(new BrokerConfig { InitialCash = 100_000.0 });
            Assert.IsTrue(ledger.PositionVersion >= 1);
            
            // 验证负数量预冻结拦截
            bool preFreezeResult = ledger.TryFreeze(
                new OrderRequest("sh.600000", OrderDirection.Buy, OrderType.Market, 10.0, -10m),
                estimatedPrice: 10.0,
                multiplier: 1.0,
                marginRate: 1.0,
                out _,
                out _,
                out _,
                out _,
                out string? rejectReason);
            Assert.IsFalse(preFreezeResult);
            Assert.AreEqual("Order quantity must be positive.", rejectReason);
        }

        [TestMethod]
        public void BacktestingEngine_BrokerInheritsPrimaryTimeZone_And_RespectsExplicitOverride()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"engine_tz_inherit_{Guid.NewGuid():N}");
            try
            {
                string tsDir = Path.Combine(tempDir, "ashare.kline.1m");
                Directory.CreateDirectory(tsDir);
                File.WriteAllText(Path.Combine(tsDir, "metadata.json"), """
                {
                  "table_id": "ashare.kline.1m",
                  "category": "timeseries",
                  "format": "csv",
                  "layout": "flat",
                  "partition": "symbol",
                  "timezone": "Asia/Shanghai",
                  "schema": { "symbol": "String", "timestamp": "Int64", "open": "Float64", "high": "Float64", "low": "Float64", "close": "Float64", "volume": "Float64" }
                }
                """);
                long ts0 = new DateTimeOffset(2025, 1, 1, 23, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(); // 2025-01-02 07:30 +08:00
                long ts1 = new DateTimeOffset(2025, 1, 2, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();  // 2025-01-02 15:00 +08:00
                long ts2 = new DateTimeOffset(2025, 1, 3, 1, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(); // 2025-01-03 09:30 +08:00
                long ts3 = new DateTimeOffset(2025, 1, 3, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();  // 2025-01-03 15:00 +08:00
                File.WriteAllText(Path.Combine(tsDir, "sh.600000.csv"),
                    "timestamp,open,high,low,close,volume\n" +
                    $"{ts0},10,10,10,10,100000\n" +
                    $"{ts1},11,11,11,11,100000\n" +
                    $"{ts2},12,12,12,12,100000\n" +
                    $"{ts3},13,13,13,13,100000\n");

                // 1. 未显式配置 Broker.TimeZone：自动继承主表 Asia/Shanghai，且跨 UTC 零点不切虚假日终快照、HoldingDays 为 1 天
                var cfgInherit = new SessionConfig
                {
                    Data = new DataConfig
                    {
                        Mounts = new List<string> { tempDir },
                        Cache = new CacheConfig { Enabled = false },
                        Timeseries = new List<TimeseriesConfig> { new() { TableId = "ashare.kline.1m", Primary = true } }
                    },
                    Broker = new BrokerConfig { InitialCash = 100_000.0, SettleDays = 1 }
                };

                var strategy = new CrossUtcDayStrategy();
                var pipeline = StrategyPipeline.Sequential();
                pipeline.Add(strategy);
                using var engine = BacktestingEngine.Create(cfgInherit, pipeline: pipeline);
                engine.Run();
                var result = engine.Recorder.GetResult(Array.Empty<CarrotBacktesting.NET.Abstraction.Analysis.PositionSnapshot>());

                Assert.IsNull(cfgInherit.Broker.TimeZone, "继承时不得原地篡改入参 BrokerConfig");
                Assert.AreEqual(TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"), engine.ExchangeTimeZone);
                Assert.AreEqual(1, result.ClosedTrades.Count);
                Assert.AreEqual(1, result.ClosedTrades[0].HoldingSteps, "北京时间 2025-01-02 买入至 2025-01-03 卖出，持仓天数应为 1 天");
                Assert.AreEqual(2, result.DailySnapshots.Count, "跨 UTC 零点同一北京交易日不得切出多余快照，仅应有 2025-01-02 与 2025-01-03 两日快照");
                Assert.AreEqual(OrderStatus.Submitted, strategy.DayOrderStatusAtStep1, "跨 UTC 零点但同属北京时间 2025-01-02 时，Day 挂单不得撤销");
                Assert.AreEqual(OrderStatus.Canceled, strategy.DayOrderStatusAtStep2, "跨过北京时间 2025-01-03 零点后，Day 挂单必须准时自动撤销");

                // 2. 显式配置 Broker.TimeZone = "UTC"：不得被主表时区覆盖
                var cfgExplicit = new SessionConfig
                {
                    Data = new DataConfig
                    {
                        Mounts = new List<string> { tempDir },
                        Cache = new CacheConfig { Enabled = false },
                        Timeseries = new List<TimeseriesConfig> { new() { TableId = "ashare.kline.1m", Primary = true } }
                    },
                    Broker = new BrokerConfig { InitialCash = 100_000.0, TimeZone = "UTC" }
                };
                using var engineExplicit = BacktestingEngine.Create(cfgExplicit, pipeline: StrategyPipeline.Sequential());
                Assert.AreEqual("UTC", cfgExplicit.Broker.TimeZone);
                Assert.AreEqual(TimeZoneInfo.Utc, engineExplicit.ExchangeTimeZone);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private sealed class CrossUtcDayStrategy : StrategyBase
        {
            private int _step;
            private long _dayOrderId;
            public OrderStatus DayOrderStatusAtStep1 { get; private set; }
            public OrderStatus DayOrderStatusAtStep2 { get; private set; }

            public override void OnUpdate(IEngineContext context)
            {
                if (_step == 0)
                {
                    context.Buy("sh.600000", 100m);
                    _dayOrderId = context.Broker.SubmitOrder(new OrderRequest("sh.600000", OrderDirection.Buy, OrderType.Limit, 5.0, 100m, TimeInForce: TimeInForce.Day));
                }
                else if (_step == 1)
                {
                    DayOrderStatusAtStep1 = context.Broker.GetOrderStatus(_dayOrderId);
                }
                else if (_step == 2)
                {
                    DayOrderStatusAtStep2 = context.Broker.GetOrderStatus(_dayOrderId);
                    context.Sell("sh.600000", 100m);
                }
                _step++;
            }
        }
    }
}
