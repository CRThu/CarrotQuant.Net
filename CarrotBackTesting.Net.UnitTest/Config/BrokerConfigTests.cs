using System;
using CarrotBacktesting.NET.Abstraction.Engine;
using CarrotBacktesting.NET.Abstraction.Data;
using CarrotBacktesting.NET.Config;
using CarrotBacktesting.NET.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CarrotBackTesting.Net.UnitTest.Config
{
    [TestClass]
    public class BrokerConfigTests
    {
        [TestMethod]
        public void BrokerConfig_DefaultValues_ShouldMatchQuantBaseline()
        {
            var config = new BrokerConfig();

            Assert.AreEqual(1000000.0, config.InitialCash);
            Assert.AreEqual(0, config.SettleDays);
            Assert.IsFalse(config.AllowShort);
            Assert.AreEqual(0.001, config.FeeRate);
            Assert.AreEqual(0.0, config.MinFee);
            Assert.AreEqual(0.001, config.Slippage);
            Assert.AreEqual(0.05, config.VolumeLimit);
            Assert.IsFalse(config.CheckLimit);
            Assert.AreEqual(1.0, config.Multiplier);
            Assert.AreEqual(1.0, config.MarginRate);
            Assert.AreEqual(TimeInForce.Day, config.DefaultTimeInForce);
            Assert.IsNull(config.TimeZone);
            Assert.AreEqual(TimeZoneInfo.Utc, config.ResolvedTimeZone);
            Assert.IsNull(config.OnCheckVolume);
            Assert.IsNull(config.OnGetSettleDays);
            Assert.IsNull(config.OnGetMultiplier);
            Assert.IsNull(config.OnGetMarginRate);
            Assert.IsNull(config.OnCalculateFee);
            Assert.IsNull(config.OnCalculateSlippage);
            Assert.IsNull(config.OnCheckLimit);
        }

        [TestMethod]
        public void BrokerConfig_TimeZone_PropertyAndResolved_RoundTripAndFallback()
        {
            var config = new BrokerConfig();

            // 1. 显式给 ResolvedTimeZone 属性赋值有效时区
            var shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            config.ResolvedTimeZone = shanghai;
            Assert.AreEqual("Asia/Shanghai", config.TimeZone);
            Assert.AreEqual(shanghai, config.ResolvedTimeZone);

            // 2. 给 ResolvedTimeZone 属性赋 null，重置为未指定（TimeZone 为 null，ResolvedTimeZone 兜底 UTC）
            config.ResolvedTimeZone = null!;
            Assert.AreEqual(TimeZoneInfo.Utc, config.ResolvedTimeZone);
            Assert.IsNull(config.TimeZone);

            // 3. 显式给 TimeZone 赋值
            config.TimeZone = "UTC";
            Assert.AreEqual("UTC", config.TimeZone);
            Assert.AreEqual(TimeZoneInfo.Utc, config.ResolvedTimeZone);
        }

        [TestMethod]
        public void BrokerConfig_TimeZone_NullOrWhitespace_ResetsToUtc()
        {
            var config = new BrokerConfig();
            config.ResolvedTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

            // 空字符串重置为未指定（ResolvedTimeZone 兜底 UTC）
            config.TimeZone = "";
            Assert.IsNull(config.TimeZone);
            Assert.AreEqual(TimeZoneInfo.Utc, config.ResolvedTimeZone);

            // 纯空白字符重置为未指定（ResolvedTimeZone 兜底 UTC）
            config.ResolvedTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            config.TimeZone = "   ";
            Assert.IsNull(config.TimeZone);
            Assert.AreEqual(TimeZoneInfo.Utc, config.ResolvedTimeZone);

            // null 重置为未指定（ResolvedTimeZone 兜底 UTC）
            config.ResolvedTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            config.TimeZone = null!;
            Assert.IsNull(config.TimeZone);
            Assert.AreEqual(TimeZoneInfo.Utc, config.ResolvedTimeZone);
        }

        [TestMethod]
        public void BrokerConfig_TimeZone_InvalidId_ThrowsTimeZoneNotFoundException()
        {
            var shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            var config = new BrokerConfig { TimeZone = "Asia/Shanghai" };

            // 依据红线规范第 8 条与第 12 条：非法时区必须显式抛出强类型异常，且保持原状态原子不变
            Assert.ThrowsException<TimeZoneNotFoundException>(() =>
            {
                config.TimeZone = "NonExistent_Invalid_TimeZone_XYZ_12345";
            });
            Assert.AreEqual("Asia/Shanghai", config.TimeZone);
            Assert.AreEqual(shanghai, config.ResolvedTimeZone);
        }

        [TestMethod]
        public void BrokerConfig_Yaml_TimezoneAlias_ShouldDeserializeCorrectly()
        {
            const string yaml = """
                broker:
                  timezone: "America/New_York"
                """;
            var session = YamlSerializer.Deserialize<SessionConfig>(yaml);
            Assert.IsNotNull(session);
            Assert.AreEqual("America/New_York", session.Broker.TimeZone);
            Assert.AreEqual(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), session.Broker.ResolvedTimeZone);
        }

        [TestMethod]
        public void BrokerConfig_Hooks_ShouldStoreAndInvokeCorrectly()
        {
            var config = new BrokerConfig
            {
                OnCheckVolume = (req, bar) => req.Quantity <= 100m,
                OnGetSettleDays = sym => sym.StartsWith("sh") ? 1 : 0,
                OnGetMultiplier = (sym, fields) => sym.StartsWith("IF") ? 300.0 : 1.0,
                OnGetMarginRate = (sym, fields) => sym.StartsWith("IF") ? 0.12 : 1.0,
                OnCalculateFee = (req, turnover) => req.IsBuy ? turnover * 0.0001 : turnover * 0.0006,
                OnCalculateSlippage = (req, basePrice, bar) => req.IsBuy ? basePrice * 1.001 : basePrice * 0.999,
                OnCheckLimit = (req, bar) => true
            };

            var dummyOrder = new OrderRequest("sh.600000", OrderDirection.Buy, 50m);
            var dummyBar = new BarSnapshot(close: 10.0);

            Assert.IsTrue(config.OnCheckVolume!(dummyOrder, dummyBar));
            Assert.AreEqual(1, config.OnGetSettleDays!("sh.600000"));
            Assert.AreEqual(0, config.OnGetSettleDays!("sz.000001"));
            Assert.AreEqual(300.0, config.OnGetMultiplier!("IF2501", null));
            Assert.AreEqual(0.12, config.OnGetMarginRate!("IF2501", null));
            Assert.AreEqual(100.0 * 0.0001, config.OnCalculateFee!(dummyOrder, 100.0), 1e-6);
            Assert.AreEqual(10.0 * 1.001, config.OnCalculateSlippage!(dummyOrder, 10.0, dummyBar), 1e-6);
            Assert.IsTrue(config.OnCheckLimit!(dummyOrder, dummyBar));
        }
    }
}
