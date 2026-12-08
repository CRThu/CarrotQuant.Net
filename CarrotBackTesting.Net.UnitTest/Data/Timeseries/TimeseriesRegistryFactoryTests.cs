using CarrotBacktesting.NET.Abstraction.Data;
using CarrotBacktesting.NET.Config;
using CarrotBacktesting.NET.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.IO;

namespace CarrotBackTesting.Net.UnitTest.Data
{
    [TestClass]
    public class TimeseriesRegistryFactoryTests
    {
        [TestMethod]
        public void TestFactoryCreation()
        {
            var storageRoot = Path.Combine(AppContext.BaseDirectory, "TestData", "test_data_root", "csv");
            var tableId = "ashare.kline.1d.raw.baostock";
            
            using var source = TimeseriesSourceFactory.Create(storageRoot, tableId);

            var provider = TimeseriesRegistryFactory.Create(source, new TimeseriesCacheOptions(storageRoot));
            
            Assert.IsNotNull(provider);
            Assert.IsInstanceOfType(provider, typeof(TimeseriesRegistry));

            var customOptions = new TimeseriesCacheOptions
            {
                CacheDir = storageRoot,
                ChunkMb = 32,
                EnableCache = false,
                RefreshMode = CacheRefreshMode.Lazy,
                Compression = CacheCompression.Lz4,
                CommitBatchSize = 32,
                MaxChunks = 8,
                Prefetch = false,
                IsLive = true
            };

            var providerWithCustomParams = TimeseriesRegistryFactory.Create(
                source,
                customOptions,
                tableId: tableId);

            Assert.IsNotNull(providerWithCustomParams);
            Assert.IsInstanceOfType(providerWithCustomParams, typeof(TimeseriesRegistry));
            ((System.IDisposable)provider).Dispose();
            ((System.IDisposable)providerWithCustomParams).Dispose();
        }

        [TestMethod]
        public void TimeseriesRegistryFactory_CreateFromConfig_ShouldWorkAndSupportStepTo()
        {
            var storageRoot = Path.Combine(AppContext.BaseDirectory, "TestData", "test_data_root", "csv");
            var config = new TimeseriesConfig
            {
                TableId = "ashare.kline.1d.raw.baostock"
            };

            var resolver = new StorageResolver(storageRoot);
            var registry = TimeseriesRegistryFactory.Create(resolver, config);

            Assert.IsNotNull(registry);
            Assert.IsTrue(registry.Primary.HasField("close"));
            Assert.IsTrue(registry.Primary.Metadata.Symbols.Count > 0);

            // 验证 ITimeseriesScheduler.StepTo 契约方法可被直接调用
            ((CarrotBacktesting.NET.Abstraction.Data.ITimeseriesScheduler)registry).StepTo(0);

            var matrix = registry.Primary.GetMatrix<double>("close");
            Assert.IsNotNull(matrix);
            Assert.IsTrue(matrix.RowCount > 0);

            ((System.IDisposable)registry).Dispose();

            // 测试 resolver 直接构建
            var registry2 = TimeseriesRegistryFactory.Create(new StorageResolver(storageRoot), config);
            Assert.IsNotNull(registry2);
            ((System.IDisposable)registry2).Dispose();
        }

        public class FactoryRequiredFieldKlineSample
        {
            public string Symbol { get; set; } = "sh.600000";
            public DateTime Date { get; set; }
            public double? Close { get; set; }
        }

        [TestMethod]
        public async Task TimeseriesRegistryFactory_WithRequiredFieldsInConfig_AllowsNullInParquet()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "test_factory_nullable_" + Guid.NewGuid().ToString("N"));
            string tableDir = Path.Combine(tempDir, "test_table");
            Directory.CreateDirectory(tableDir);

            try
            {
                var samples = new List<FactoryRequiredFieldKlineSample>
                {
                    new() { Symbol = "sh.600000", Date = new DateTime(2025, 1, 2), Close = null },
                    new() { Symbol = "sh.600000", Date = new DateTime(2025, 1, 3), Close = 30.0 }
                };

                string parquetPath = Path.Combine(tableDir, "data.parquet");
                using (var fs = File.Create(parquetPath))
                {
                    await Parquet.Serialization.ParquetSerializer.SerializeAsync(samples, fs);
                }

                // 1. 未配置 RequiredFields 时，读取时必须抛出诊断异常
                var strictConfig = new TimeseriesConfig
                {
                    TableId = "test_table"
                };
                var strictRegistry = TimeseriesRegistryFactory.Create(new StorageResolver(tempDir), strictConfig);
                var ex = Assert.ThrowsException<InvalidDataException>(() =>
                {
                    strictRegistry.Primary.GetMatrix<double>("Close");
                });
                Assert.IsTrue(ex.Message.Contains("Close") && ex.Message.Contains("共 1/2 行无效"));
                ((System.IDisposable)strictRegistry).Dispose();

                // 2. 在 TimeseriesConfig 中显式覆写 RequiredFields 为空列表，允许 Close 缺省并映射为 NaN
                var allowConfig = new TimeseriesConfig
                {
                    TableId = "test_table",
                    RequiredFields = new List<string>()
                };
                var allowRegistry = TimeseriesRegistryFactory.Create(new StorageResolver(tempDir), allowConfig);
                var matrix = allowRegistry.Primary.GetMatrix<double>("Close");
                Assert.IsNotNull(matrix);
                Assert.AreEqual(2, matrix.RowCount);
                Assert.IsTrue(double.IsNaN(matrix[0, 0]));
                Assert.AreEqual(30.0, matrix[1, 0], 1e-4);
                ((System.IDisposable)allowRegistry).Dispose();
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void TimeseriesAndEvents_TimestampPriority_And_LiteralUtcDefault_ShouldWork()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"tz_fallback_{Guid.NewGuid():N}");
            try
            {
                // 1. 同时存在 timestamp(UTC ms) 与 datetime 时，必须绝对优先读取 timestamp，且 metadata.json["timezone"] 不扣减输入时间
                string tsWithEpochDir = Path.Combine(tempDir, "ashare.kline.epoch");
                Directory.CreateDirectory(tsWithEpochDir);
                File.WriteAllText(Path.Combine(tsWithEpochDir, "metadata.json"), """
                {
                  "table_id": "ashare.kline.epoch",
                  "category": "timeseries",
                  "format": "csv",
                  "layout": "flat",
                  "partition": "symbol",
                  "timezone": "Asia/Shanghai",
                  "schema": { "symbol": "String", "datetime": "String", "timestamp": "Int64", "close": "Float64" }
                }
                """);
                long utcMs = new DateTimeOffset(2025, 1, 2, 1, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                File.WriteAllText(Path.Combine(tsWithEpochDir, "sh.600000.csv"), $"datetime,timestamp,close\n2025-01-02 09:30:00,{utcMs},10.0\n");

                // 2. 仅存在无时区 datetime 文本时：一律按字面/UTC 解析（不被 metadata.json["timezone"] 自动扣减）
                string tsNaiveDir = Path.Combine(tempDir, "ashare.kline.1m");
                Directory.CreateDirectory(tsNaiveDir);
                File.WriteAllText(Path.Combine(tsNaiveDir, "metadata.json"), """
                {
                  "table_id": "ashare.kline.1m",
                  "category": "timeseries",
                  "format": "csv",
                  "layout": "flat",
                  "partition": "symbol",
                  "timezone": "Asia/Shanghai",
                  "schema": { "symbol": "String", "datetime": "String", "close": "Float64" }
                }
                """);
                File.WriteAllText(Path.Combine(tsNaiveDir, "sh.600000.csv"), "datetime,close\n2025-01-02 09:30:00,10.0\n");

                string evNaiveDir = Path.Combine(tempDir, "ashare.events");
                Directory.CreateDirectory(evNaiveDir);
                File.WriteAllText(Path.Combine(evNaiveDir, "metadata.json"), """
                {
                  "table_id": "ashare.events",
                  "category": "event",
                  "format": "csv",
                  "layout": "flat",
                  "partition": "none",
                  "timezone": "Asia/Shanghai",
                  "schema": { "symbol": "String", "datetime": "String", "factor": "Float64" }
                }
                """);
                File.WriteAllText(Path.Combine(evNaiveDir, "data.csv"), "symbol,datetime,factor\nsh.600000,2025-01-02 01:00:00,2.0\n");

                var resolver = new StorageResolver(tempDir);

                using var tsEpoch = TimeseriesRegistryFactory.Create(resolver, new TimeseriesConfig { TableId = "ashare.kline.epoch", Primary = true });
                Assert.AreEqual(new MarketTime(2025, 1, 2, 1, 30, 0), tsEpoch.Primary.Metadata.TradeDates[0]);

                using var tsLiteral = TimeseriesRegistryFactory.Create(resolver, new TimeseriesConfig { TableId = "ashare.kline.1m", Primary = true });
                Assert.AreEqual(new MarketTime(2025, 1, 2, 9, 30, 0), tsLiteral.Primary.Metadata.TradeDates[0]);

                var evLiteral = EventRegistryFactory.Create(resolver, new[] { new EventStreamConfig { Name = "ev", TableId = "ashare.events" } });
                Assert.AreEqual(new MarketTime(2025, 1, 2), evLiteral["ev"].Dates.First());
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }
    }
}
