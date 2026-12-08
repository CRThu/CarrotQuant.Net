using System;
using System.Collections.Generic;
using System.IO;
using CarrotBacktesting.NET.Abstraction.Data;
using CarrotBacktesting.NET.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CarrotBackTesting.Net.UnitTest.Data
{
    [TestClass]
    public class TimeseriesCacheTests
    {
        private string _tempDir = "";

        [TestInitialize]
        public void Setup()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "CarrotCacheTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, true); } catch { }
            }
        }

        [TestMethod]
        public void TestConstructor_ValidatesParameters()
        {
            Assert.ThrowsException<ArgumentException>(() => new TimeseriesCache("", "t1"));
            Assert.ThrowsException<ArgumentException>(() => new TimeseriesCache("   ", "t1"));
            Assert.ThrowsException<ArgumentException>(() => new TimeseriesCache(_tempDir, ""));
            Assert.ThrowsException<ArgumentException>(() => new TimeseriesCache(_tempDir, "   "));
            Assert.ThrowsException<ArgumentException>(() => new TimeseriesCache(_tempDir, "t1", 0));
            Assert.ThrowsException<ArgumentException>(() => new TimeseriesCache(_tempDir, "t1", 1000)); // 非 2 的幂

            var store = new TimeseriesCache(_tempDir, "table_1", 2048, CacheCompression.None);
            Assert.AreEqual("table_1", store.TableId);
            Assert.AreEqual(2048, store.PageSize);
            Assert.AreEqual(CacheCompression.None, store.Compression);
        }

        [TestMethod]
        public void TestWriteAndLoadMatrix_AcrossMultipleChunks()
        {
            const string tableId = "ashare.kline.1d.raw.baostock";
            const string fieldName = "close";
            const int pageSize = 1024;
            const int totalRows = 2500; // 跨越 3 个 chunk: 1024 + 1024 + 452
            const int width = 20;

            var store = new TimeseriesCache(_tempDir, tableId, pageSize);
            Assert.IsFalse(store.HasField(fieldName));

            // 1. 准备原始测试数据与 Buffer
            var symbols = new List<string>();
            for (int c = 0; c < width; c++) symbols.Add($"sh.60000{c:D2}");

            var tradeDates = new List<MarketTime>();
            var startDate = new MarketTime(2020, 1, 1);
            for (int r = 0; r < totalRows; r++) tradeDates.Add(startDate.AddDays(r));

            using var buffer = new ChunkMatrix2D<double>(width, pageSize, totalRows);
            for (int r = 0; r < totalRows; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    buffer[r, c] = r * 100.0 + c + 0.123;
                }
            }

            // 2. 写入缓存
            store.WriteMatrix(fieldName, buffer, symbols, tradeDates);
            Assert.IsTrue(store.HasField(fieldName));

            string fieldDir = store.GetFieldStoreDir(fieldName);
            Assert.IsTrue(File.Exists(Path.Combine(fieldDir, "chunk_0.bin")));
            Assert.IsTrue(File.Exists(Path.Combine(fieldDir, "chunk_1.bin")));
            Assert.IsTrue(File.Exists(Path.Combine(fieldDir, "chunk_2.bin")));

            // 3. 从缓存恢复加载 Buffer
            using var loadedBuffer = store.LoadMatrix<double>(fieldName);

            Assert.IsNotNull(loadedBuffer);
            Assert.AreEqual(totalRows, loadedBuffer.RowCount);
            Assert.AreEqual(width, loadedBuffer.Width);

            // 4. 全量数值精度比对
            for (int r = 0; r < totalRows; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    double expected = r * 100.0 + c + 0.123;
                    Assert.AreEqual(expected, loadedBuffer[r, c], 1e-9, $"第 {r} 行第 {c} 列数值不匹配");
                }
            }

            // 5. 校验元数据
            var meta = store.ReadMetadata(fieldName);
            Assert.IsNotNull(meta);
            Assert.AreEqual(tableId, meta.TableId);
            Assert.AreEqual(fieldName, meta.FieldName);
            Assert.AreEqual(pageSize, meta.PageSize);
            Assert.AreEqual(width, meta.Width);
            Assert.AreEqual(totalRows, meta.RowCount);
            Assert.AreEqual(startDate, meta.StartDate);
            Assert.AreEqual(tradeDates[^1], meta.EndDate);
            var storedSymbols = store.ReadSymbols();
            Assert.AreEqual(width, storedSymbols.Count);
            var storedDates = store.ReadTradeDates();
            Assert.AreEqual(totalRows, storedDates.Count);
        }

        [TestMethod]
        public void TestAppendRows_CrossChunkBoundaries()
        {
            const string tableId = "ashare.kline.1d.raw.baostock";
            const string fieldName = "open";
            const int pageSize = 1024;
            const int initialRows = 1000;
            const int appendRows = 500; // 1000 + 500 = 1500 行，跨越 1024 分页边界
            const int width = 10;

            var store = new TimeseriesCache(_tempDir, tableId, pageSize);

            var symbols = new List<string>();
            for (int c = 0; c < width; c++) symbols.Add($"sz.00000{c:D2}");

            var tradeDates = new List<MarketTime>();
            var baseDate = new MarketTime(2021, 1, 1);
            for (int r = 0; r < initialRows; r++) tradeDates.Add(baseDate.AddDays(r));

            // 初始写入 1000 行
            using (var initBuffer = new ChunkMatrix2D<float>(width, pageSize, initialRows))
            {
                for (int r = 0; r < initialRows; r++)
                {
                    for (int c = 0; c < width; c++)
                    {
                        initBuffer[r, c] = (float)(r * 10.0 + c);
                    }
                }
                store.WriteMatrix(fieldName, initBuffer, symbols, tradeDates);
            }

            // 增量追加 500 行
            var newDates = new List<MarketTime>();
            for (int r = 0; r < appendRows; r++)
            {
                newDates.Add(baseDate.AddDays(initialRows + r));
            }

            store.AppendRows<float>(fieldName, appendRows, (rowIdx, destSpan) =>
            {
                for (int c = 0; c < width; c++)
                {
                    destSpan[c] = (float)(rowIdx * 10.0 + c);
                }
            }, newDates);

            // 验证增量后的完整性
            using var loadedBuffer = store.LoadMatrix<float>(fieldName);
            Assert.AreEqual(initialRows + appendRows, loadedBuffer.RowCount);

            for (int r = 0; r < initialRows + appendRows; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    float expected = (float)(r * 10.0 + c);
                    Assert.AreEqual(expected, loadedBuffer[r, c], 1e-5f);
                }
            }

            var meta = store.ReadMetadata(fieldName);
            Assert.IsNotNull(meta);
            Assert.AreEqual(initialRows + appendRows, meta.RowCount);
            Assert.AreEqual(newDates[^1], meta.EndDate);
        }

        [TestMethod]
        public void TestAppendRows_UncompressedMode_CrossChunkBoundaries()
        {
            const string tableId = "test_none_append";
            const string fieldName = "open";
            const int pageSize = 512;
            const int initialRows = 500;
            const int appendRows = 100; // 500 + 100 = 600 行，跨越 512 边界
            const int width = 10;

            var store = new TimeseriesCache(_tempDir, tableId, pageSize, compression: CacheCompression.None);

            var symbols = new List<string>();
            for (int c = 0; c < width; c++) symbols.Add($"s_{c}");
            var tradeDates = new List<MarketTime>();
            var baseDate = new MarketTime(2021, 1, 1);
            for (int r = 0; r < initialRows; r++) tradeDates.Add(baseDate.AddDays(r));

            using (var initBuffer = new ChunkMatrix2D<float>(width, pageSize, initialRows))
            {
                for (int r = 0; r < initialRows; r++)
                {
                    for (int c = 0; c < width; c++)
                    {
                        initBuffer[r, c] = r * 10.0f + c;
                    }
                }
                store.WriteMatrix(fieldName, initBuffer, symbols, tradeDates);
            }

            var newDates = new List<MarketTime>();
            for (int r = 0; r < appendRows; r++) newDates.Add(baseDate.AddDays(initialRows + r));

            store.AppendRows<float>(fieldName, appendRows, (rowIdx, destSpan) =>
            {
                for (int c = 0; c < width; c++) destSpan[c] = rowIdx * 10.0f + c;
            }, newDates);

            using var loadedBuffer = store.LoadMatrix<float>(fieldName);
            Assert.AreEqual(initialRows + appendRows, loadedBuffer.RowCount);

            for (int r = 0; r < initialRows + appendRows; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    Assert.AreEqual(r * 10.0f + c, loadedBuffer[r, c], 1e-5f);
                }
            }
        }

        [TestMethod]
        public void TestTypeMismatch_ThrowsInvalidOperationException()
        {
            const string tableId = "test_table";
            const string fieldName = "close";
            var store = new TimeseriesCache(_tempDir, tableId, 1024);

            using var buffer = new ChunkMatrix2D<double>(5, 1024, 10);
            store.WriteMatrix(fieldName, buffer, new[] { "s1", "s2", "s3", "s4", "s5" }, new MarketTime[10]);

            // 写入的是 double，尝试作为 long 加载应抛出强类型异常
            Assert.ThrowsException<InvalidOperationException>(() => store.LoadMatrix<long>(fieldName));
        }

        [TestMethod]
        public void TestCorruptedChunkSize_ThrowsInvalidDataException()
        {
            const string tableId = "test_table";
            const string fieldName = "close";
            var store = new TimeseriesCache(_tempDir, tableId, 1024);

            using var buffer = new ChunkMatrix2D<double>(5, 1024, 10);
            store.WriteMatrix(fieldName, buffer, new[] { "s1", "s2", "s3", "s4", "s5" }, new MarketTime[10]);

            // 篡改文件大小模拟损坏
            string chunkPath = Path.Combine(store.GetFieldStoreDir(fieldName), "chunk_0.bin");
            File.WriteAllBytes(chunkPath, new byte[10]); // 故意截断为 10 字节

            Assert.ThrowsException<InvalidDataException>(() => store.LoadMatrix<double>(fieldName));
        }

        [TestMethod]
        public void TestClearAndClearTable()
        {
            const string tableId = "test_table";
            var store = new TimeseriesCache(_tempDir, tableId, 1024);

            using var buffer = new ChunkMatrix2D<double>(2, 1024, 5);
            store.WriteMatrix("close", buffer, new[] { "s1", "s2" }, new MarketTime[5]);
            store.WriteMatrix("open", buffer, new[] { "s1", "s2" }, new MarketTime[5]);

            Assert.IsTrue(store.HasField("close"));
            Assert.IsTrue(store.HasField("open"));

            store.Clear("close");
            Assert.IsFalse(store.HasField("close"));
            Assert.IsTrue(store.HasField("open"));

            store.ClearTable();
            Assert.IsFalse(store.HasField("open"));
        }

        [TestMethod]
        public void TestLz4Compression_SubstantiallyReducesSizeAndRestoresExactData()
        {
            const string tableId = "test_lz4_table";
            const string fieldName = "volume";
            const int pageSize = 1024;
            const int rows = 1024;
            const int width = 100;
            long rawByteCount = (long)rows * width * sizeof(double); // 819,200 字节

            var store = new TimeseriesCache(_tempDir, tableId, pageSize, compression: CacheCompression.Lz4);

            var symbols = new List<string>();
            for (int c = 0; c < width; c++) symbols.Add($"s_{c}");
            var dates = new List<MarketTime>();
            for (int r = 0; r < rows; r++) dates.Add(new MarketTime(2022, 1, 1).AddDays(r));

            using (var buffer = new ChunkMatrix2D<double>(width, pageSize, rows))
            {
                // 模拟具有周期性与局部相似性的量价特征数据
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < width; c++)
                    {
                        buffer[r, c] = (r % 20) * 1000.0 + (c % 10);
                    }
                }
                store.WriteMatrix(fieldName, buffer, symbols, dates);
            }

            // 1. 验证磁盘压缩效果（LZ4 应将 819KB 至少压缩 50% 以上）
            string chunkFile = Path.Combine(store.GetFieldStoreDir(fieldName), "chunk_0.bin");
            var fi = new FileInfo(chunkFile);
            Assert.IsTrue(fi.Length < rawByteCount / 2, $"LZ4 压缩效果未达标: 原始 {rawByteCount} 字节, 压缩后 {fi.Length} 字节");

            // 2. 验证解压恢复数值的 100% 纯正
            using var loaded = store.LoadMatrix<double>(fieldName);
            Assert.AreEqual(rows, loaded.RowCount);
            Assert.AreEqual(width, loaded.Width);

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    double expected = (r % 20) * 1000.0 + (c % 10);
                    Assert.AreEqual(expected, loaded[r, c], 1e-9);
                }
            }
        }

        [TestMethod]
        public void TestUncompressed_NoneMode_ExactDiskSize()
        {
            const string tableId = "test_none_table";
            const string fieldName = "price";
            const int pageSize = 512;
            const int rows = 500;
            const int width = 10;
            long expectedBytes = (long)rows * width * sizeof(float);

            var store = new TimeseriesCache(_tempDir, tableId, pageSize, compression: CacheCompression.None);

            var symbols = new List<string>();
            for (int c = 0; c < width; c++) symbols.Add($"s_{c}");
            var dates = new List<MarketTime>();
            for (int r = 0; r < rows; r++) dates.Add(new MarketTime(2023, 1, 1).AddDays(r));

            using (var buffer = new ChunkMatrix2D<float>(width, pageSize, rows))
            {
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < width; c++)
                    {
                        buffer[r, c] = r + c * 0.5f;
                    }
                }
                store.WriteMatrix(fieldName, buffer, symbols, dates);
            }

            // 无压缩模式下，文件大小必须完全等于 raw 字节
            string chunkFile = Path.Combine(store.GetFieldStoreDir(fieldName), "chunk_0.bin");
            var fi = new FileInfo(chunkFile);
            Assert.AreEqual(expectedBytes, fi.Length, "无压缩模式下 chunk 文件大小必须精确等于 raw 字节");

            using var loaded = store.LoadMatrix<float>(fieldName);
            Assert.AreEqual(rows, loaded.RowCount);
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    Assert.AreEqual(r + c * 0.5f, loaded[r, c], 1e-5f);
                }
            }
        }

        [TestMethod]
        public void TestNonFullDataAndSparseNaN_PersistAndRestoreAccuracy()
        {
            // 验证非满分块（pageSize=1024 但只有 300 行）以及真实金融场景中的稀疏 NaN（未上市/退市）
            const string tableId = "test_sparse_table";
            const string fieldName = "close";
            const int pageSize = 1024;
            const int totalRows = 300; // 非满页（仅填充满 300/1024）
            const int width = 5;

            var store = new TimeseriesCache(_tempDir, tableId, pageSize, compression: CacheCompression.Lz4);

            var symbols = new List<string> { "s_ipo_late", "s_delisted", "s_normal", "s_halted", "s_all_nan" };
            var dates = new List<MarketTime>();
            for (int r = 0; r < totalRows; r++) dates.Add(new MarketTime(2021, 1, 1).AddDays(r));

            using (var buffer = new ChunkMatrix2D<double>(width, pageSize, totalRows))
            {
                for (int r = 0; r < totalRows; r++)
                {
                    // 列 0: 晚上市股票（前 100 天为 NaN）
                    buffer[r, 0] = r < 100 ? double.NaN : 10.0 + r;

                    // 列 1: 早期退市股票（后 150 天为 NaN）
                    buffer[r, 1] = r >= 150 ? double.NaN : 20.0 + r;

                    // 列 2: 正常连续交易股票
                    buffer[r, 2] = 30.0 + r;

                    // 列 3: 停牌股票（中间 50~80 天成交量为 0 或 NaN）
                    buffer[r, 3] = (r >= 50 && r <= 80) ? 0.0 : 40.0 + r;

                    // 列 4: 全周期未上市/停牌股票（全 NaN）
                    buffer[r, 4] = double.NaN;
                }

                store.WriteMatrix(fieldName, buffer, symbols, dates);
            }

            // 从 LZ4 压缩缓存直接反序列化
            using var loaded = store.LoadMatrix<double>(fieldName);
            Assert.AreEqual(totalRows, loaded.RowCount);
            Assert.AreEqual(width, loaded.Width);

            for (int r = 0; r < totalRows; r++)
            {
                // 列 0
                if (r < 100) Assert.IsTrue(double.IsNaN(loaded[r, 0]));
                else Assert.AreEqual(10.0 + r, loaded[r, 0], 1e-9);

                // 列 1
                if (r >= 150) Assert.IsTrue(double.IsNaN(loaded[r, 1]));
                else Assert.AreEqual(20.0 + r, loaded[r, 1], 1e-9);

                // 列 2
                Assert.AreEqual(30.0 + r, loaded[r, 2], 1e-9);

                // 列 3
                if (r >= 50 && r <= 80) Assert.AreEqual(0.0, loaded[r, 3], 1e-9);
                else Assert.AreEqual(40.0 + r, loaded[r, 3], 1e-9);

                // 列 4
                Assert.IsTrue(double.IsNaN(loaded[r, 4]));
            }
        }

        [TestMethod]
        public void TestRewriteChunk_SingleBinIsolation_ZeroIoAmplification()
        {
            // 验证单分块精准重刷（RewriteChunk）机制：
            // 1. 跨越 3 个分块（Chunk 0, Chunk 1, Chunk 2 尾块）；
            // 2. 仅对 Chunk 1 实施局部数据重写/清洗；
            // 3. 验证 Chunk 0 与 Chunk 2 在磁盘上的物理文件未发生任何触碰（内容与哈希完全不变，I/O 放大比严格为单块大小）；
            // 4. 验证重新加载后，仅 Chunk 1 的数据被更新，Chunk 0 与 Chunk 2 保持历史精度；
            // 5. 校验越界分块索引抛出 ArgumentOutOfRangeException。
            const string tableId = "test_rewrite_chunk";
            const string fieldName = "close";
            const int pageSize = 1024;
            const int totalRows = 2500; // 跨越 3 个分块 (0: 1024行, 1: 1024行, 2: 452行)
            const int width = 4;

            var store = new TimeseriesCache(_tempDir, tableId, pageSize, compression: CacheCompression.Lz4);

            var symbols = new List<string> { "s0", "s1", "s2", "s3" };
            var dates = new List<MarketTime>();
            for (int r = 0; r < totalRows; r++) dates.Add(new MarketTime(2021, 1, 1).AddDays(r));

            // 1. 初始构建 3 个分块的缓存
            using (var buffer = new ChunkMatrix2D<double>(width, pageSize, totalRows))
            {
                for (int r = 0; r < totalRows; r++)
                {
                    for (int c = 0; c < width; c++)
                    {
                        buffer[r, c] = r * 10.0 + c;
                    }
                }
                store.WriteMatrix(fieldName, buffer, symbols, dates);
            }

            string fieldDir = Path.Combine(_tempDir, tableId, fieldName);
            string chunk0Path = Path.Combine(fieldDir, "chunk_0.bin");
            string chunk1Path = Path.Combine(fieldDir, "chunk_1.bin");
            string chunk2Path = Path.Combine(fieldDir, "chunk_2.bin");

            Assert.IsTrue(File.Exists(chunk0Path));
            Assert.IsTrue(File.Exists(chunk1Path));
            Assert.IsTrue(File.Exists(chunk2Path));

            byte[] chunk0BytesBefore = File.ReadAllBytes(chunk0Path);
            byte[] chunk2BytesBefore = File.ReadAllBytes(chunk2Path);

            // 2. 精确重刷 Chunk 1 (行 1024 ~ 2047)
            store.RewriteChunk<double>(fieldName, pageIndex: 1, (globalRow, rowSpan) =>
            {
                for (int c = 0; c < width; c++)
                {
                    rowSpan[c] = 88888.0 + globalRow * 100.0 + c;
                }
            });

            // 3. 断言物理隔离性：Chunk 0 与 Chunk 2 字节内容绝对未变（零触碰，零 I/O 放大）
            byte[] chunk0BytesAfter = File.ReadAllBytes(chunk0Path);
            byte[] chunk2BytesAfter = File.ReadAllBytes(chunk2Path);
            CollectionAssert.AreEqual(chunk0BytesBefore, chunk0BytesAfter, "Chunk 0 不应被写入或触碰");
            CollectionAssert.AreEqual(chunk2BytesBefore, chunk2BytesAfter, "Chunk 2 不应被写入或触碰");

            // 4. 重新反序列化全量 Buffer 校验数据精度
            using var loaded = store.LoadMatrix<double>(fieldName);
            Assert.AreEqual(totalRows, loaded.RowCount);
            Assert.AreEqual(width, loaded.Width);

            for (int r = 0; r < totalRows; r++)
            {
                if (r < 1024)
                {
                    // Chunk 0: 保持原值
                    for (int c = 0; c < width; c++)
                    {
                        Assert.AreEqual(r * 10.0 + c, loaded[r, c], 1e-9);
                    }
                }
                else if (r < 2048)
                {
                    // Chunk 1: 已更新为清洗重刷后的新值
                    for (int c = 0; c < width; c++)
                    {
                        Assert.AreEqual(88888.0 + r * 100.0 + c, loaded[r, c], 1e-9);
                    }
                }
                else
                {
                    // Chunk 2: 保持原值
                    for (int c = 0; c < width; c++)
                    {
                        Assert.AreEqual(r * 10.0 + c, loaded[r, c], 1e-9);
                    }
                }
            }

            // 5. 校验非法分块索引异常拦截
            Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            {
                store.RewriteChunk<double>(fieldName, pageIndex: -1, (_, _) => { });
            });
            Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            {
                store.RewriteChunk<double>(fieldName, pageIndex: 3, (_, _) => { });
            });
        }

        [TestMethod]
        public void TestVariableWidthChunks_AutoExpandOnLoad_HistoricalChunksUntouched()
        {
            // 验证 Scheme B 物理存储模型：
            // 1. Chunk 0 为历史分块（宽 2），Chunk 1 为当前活跃分块（宽 2）；
            // 2. 当有新股票 IPO 上市扩充时，仅重写当前活跃分块 Chunk 1（扩宽至 4 列）；
            // 3. 断言历史分块 Chunk 0 磁盘文件物理零触碰（大小、修改时间与内容严格不变，避免冗余 0/NaN 存储膨胀）；
            // 4. 载入 Buffer 时，目标宽度为 4，历史分块 Chunk 0 自动在内存中拓宽（前 2 列保留原始值，后 2 列自动补 NaN）；
            // 5. 当前分块 Chunk 1 完整包含 4 列全部有效数值。
            const string tableId = "test_var_width";
            const string fieldName = "close";
            const int pageSize = 1024;
            const int totalRows = 1500; // Chunk 0 (1024行), Chunk 1 (476行)
            const int initialWidth = 2;

            var store = new TimeseriesCache(_tempDir, tableId, pageSize, compression: CacheCompression.Lz4);

            var initialSymbols = new List<string> { "s0", "s1" };
            var dates = new List<MarketTime>();
            for (int r = 0; r < totalRows; r++) dates.Add(new MarketTime(2021, 1, 1).AddDays(r));

            // 1. 初始构建 2 列分块
            using (var buffer = new ChunkMatrix2D<double>(initialWidth, pageSize, totalRows))
            {
                for (int r = 0; r < totalRows; r++)
                {
                    buffer[r, 0] = r * 10.0 + 0;
                    buffer[r, 1] = r * 10.0 + 1;
                }
                store.WriteMatrix(fieldName, buffer, initialSymbols, dates);
            }

            string fieldDir = Path.Combine(_tempDir, tableId, fieldName);
            string chunk0Path = Path.Combine(fieldDir, "chunk_0.bin");
            string chunk1Path = Path.Combine(fieldDir, "chunk_1.bin");

            byte[] chunk0BytesBefore = File.ReadAllBytes(chunk0Path);

            // 2. 模拟新标的上市：仅重写当前活跃分块 Chunk 1（pageIndex: 1, 宽度扩展为 4 列）
            var expandedSymbols = new List<string> { "s0", "s1", "s2", "s3" };
            store.RewriteChunk<double>(
                fieldName,
                pageIndex: 1,
                (globalRow, rowSpan) =>
                {
                    rowSpan[0] = globalRow * 10.0 + 0;
                    rowSpan[1] = globalRow * 10.0 + 1;
                    rowSpan[2] = globalRow * 10.0 + 2;
                    rowSpan[3] = globalRow * 10.0 + 3;
                },
                newChunkWidth: 4,
                updatedSymbols: expandedSymbols);

            // 3. 断言历史分块 Chunk 0 物理文件零触碰（零写 I/O 放大，零历史膨胀）
            byte[] chunk0BytesAfter = File.ReadAllBytes(chunk0Path);
            CollectionAssert.AreEqual(chunk0BytesBefore, chunk0BytesAfter, "历史分块 Chunk 0 绝对不可被重写或触碰");

            // 4. 校验元数据自描述：各 Chunk 拥有独立的宽度描述
            var meta = store.ReadMetadata(fieldName);
            Assert.IsNotNull(meta);
            Assert.AreEqual(4, meta.Width);
            Assert.AreEqual(2, meta.GetChunkWidth(0), "Chunk 0 应保持宽度 2");
            Assert.AreEqual(4, meta.GetChunkWidth(1), "Chunk 1 应更新为宽度 4");

            // 5. 载入 4 列宽度的完整内存 Buffer，验证内存自动拓宽对齐
            using var loaded = store.LoadMatrix<double>(fieldName, 4);
            Assert.AreEqual(totalRows, loaded.RowCount);
            Assert.AreEqual(4, loaded.Width);

            // 验证 Chunk 0（历史分块）：前 2 列保留原始数值，后 2 列自动补 NaN
            for (int r = 0; r < 1024; r++)
            {
                Assert.AreEqual(r * 10.0 + 0, loaded[r, 0], 1e-9);
                Assert.AreEqual(r * 10.0 + 1, loaded[r, 1], 1e-9);
                Assert.IsTrue(double.IsNaN(loaded[r, 2]), $"第 {r} 行历史分块未上市股票必须自动补 NaN");
                Assert.IsTrue(double.IsNaN(loaded[r, 3]), $"第 {r} 行历史分块未上市股票必须自动补 NaN");
            }

            // 验证 Chunk 1（当前活跃分块）：4 列全部包含有效数据
            for (int r = 1024; r < totalRows; r++)
            {
                Assert.AreEqual(r * 10.0 + 0, loaded[r, 0], 1e-9);
                Assert.AreEqual(r * 10.0 + 1, loaded[r, 1], 1e-9);
                Assert.AreEqual(r * 10.0 + 2, loaded[r, 2], 1e-9);
                Assert.AreEqual(r * 10.0 + 3, loaded[r, 3], 1e-9);
            }
        }

        [TestMethod]
        public void TestIsCompatible_EdgeCases_ReturnsFalse()
        {
            const string tableId = "compat_test_table";
            const string fieldName = "close";
            var store = new TimeseriesCache(_tempDir, tableId, 1024);

            var symbols = new List<string> { "sh.600000", "sh.600001" };
            var dates = new List<MarketTime> { MarketTime.UtcNow };
            using (var buffer = new ChunkMatrix2D<double>(2, 1024, 1))
            {
                buffer[0, 0] = 1.0;
                buffer[0, 1] = 2.0;
                store.WriteMatrix(fieldName, buffer, symbols, dates);
            }

            // 1. 类型不匹配
            Assert.IsFalse(store.IsCompatible(fieldName, symbols, typeof(int), out _));

            // 2. PageSize 不匹配 (用 pageSize=2048 的 store 检查)
            var store2048 = new TimeseriesCache(_tempDir, tableId, 2048);
            Assert.IsFalse(store2048.IsCompatible(fieldName, symbols, typeof(double), out _));

            // 3. 股票代码集合缩减
            var reducedSymbols = new List<string> { "sh.600000" };
            Assert.IsFalse(store.IsCompatible(fieldName, reducedSymbols, typeof(double), out _));

            // 4. 股票代码前缀不守恒 (顺序或内容不一致)
            var alteredSymbols = new List<string> { "sh.600001", "sh.600000" };
            Assert.IsFalse(store.IsCompatible(fieldName, alteredSymbols, typeof(double), out _));

            // 5. 不存在的字段
            Assert.IsFalse(store.IsCompatible("non_existent", symbols, typeof(double), out _));

            // 6. 时间区间不匹配（防范外置缓存跨回测区间误命中）
            var otherDates = new List<MarketTime> { new DateTime(2026, 1, 2) };
            Assert.IsFalse(store.IsCompatible(fieldName, symbols, typeof(double), out _, otherDates));
            Assert.IsTrue(store.IsCompatible(fieldName, symbols, typeof(double), out _, dates));
        }

        [TestMethod]
        public void TestRewriteChunk_InvalidIndex_ThrowsException()
        {
            const string tableId = "rewrite_invalid_idx";
            var store = new TimeseriesCache(_tempDir, tableId, 64);
            var symbols = new List<string> { "sh.600000" };
            var dates = new List<MarketTime> { MarketTime.UtcNow };

            using (var buffer = new ChunkMatrix2D<double>(1, 64, 1))
            {
                store.WriteMatrix("close", buffer, symbols, dates);
            }

            // 负数索引抛出 ArgumentOutOfRangeException
            Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            {
                store.RewriteChunk<double>("close", -1, (r, span) => span.Fill(1.0));
            });

            // 超界索引抛出 ArgumentOutOfRangeException
            Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            {
                store.RewriteChunk<double>("close", 100, (r, span) => span.Fill(1.0));
            });
        }

        [TestMethod]
        public void TestTryReadChunk_ReadsSingleChunk_Accurately()
        {
            const string tableId = "try_read_chunk_table";
            var store = new TimeseriesCache(_tempDir, tableId, 16, CacheCompression.Lz4);
            var symbols = new List<string> { "sh.600000", "sz.000001" };
            var dates = new List<MarketTime>();
            for (int i = 0; i < 35; i++) dates.Add(MarketTime.UtcNow.AddDays(i));

            using (var buffer = new ChunkMatrix2D<double>(2, 16, 35))
            {
                for (int r = 0; r < 35; r++)
                {
                    buffer[r, 0] = r * 1.0;
                    buffer[r, 1] = r * 2.0;
                }
                store.WriteMatrix("close", buffer, symbols, dates);
            }

            // 读取第 0 块（16 行，32 个 double）
            double[] chunk0 = new double[32];
            bool ok0 = store.TryReadChunk<double>("close", 0, chunk0, out int rows0);
            Assert.IsTrue(ok0);
            Assert.AreEqual(16, rows0);
            Assert.AreEqual(0.0, chunk0[0]);
            Assert.AreEqual(15.0, chunk0[30]); // 第 15 行第 0 列

            // 读取第 2 块（最后 3 行：35 - 32 = 3 行，6 个 double）
            double[] chunk2 = new double[32];
            bool ok2 = store.TryReadChunk<double>("close", 2, chunk2, out int rows2);
            Assert.IsTrue(ok2);
            Assert.AreEqual(3, rows2);
            Assert.AreEqual(32.0, chunk2[0]); // 第 32 行

            // 读取不存在的第 5 块
            bool ok5 = store.TryReadChunk<double>("close", 5, chunk0, out _);
            Assert.IsFalse(ok5);

            // 缓冲区容量不足安全返回 false
            double[] small = new double[5];
            bool okSmall = store.TryReadChunk<double>("close", 0, small, out _);
            Assert.IsFalse(okSmall);
        }

        [TestMethod]
        public void TestLoadMatrix_CorruptCompressedChunkFile_ThrowsInvalidDataException()
        {
            var store = new TimeseriesCache(_tempDir, "table_corrupt", 16, CacheCompression.Lz4);
            var symbols = new[] { "sh.600000" };
            var dates = new[] { MarketTime.UtcNow };

            using (var buffer = new ChunkMatrix2D<double>(width: 1, pageSize: 16, initialRowCount: 1))
            {
                buffer[0, 0] = 100.5;
                store.WriteMatrix("close", buffer, symbols, dates);
            }

            string chunkFile = Path.Combine(_tempDir, "table_corrupt", "close", "chunk_0.bin");
            Assert.IsTrue(File.Exists(chunkFile));

            // 1. 损坏场景 A：文件小于 4 字节
            File.WriteAllBytes(chunkFile, new byte[] { 0x01, 0x02 });
            var ex1 = Assert.ThrowsException<InvalidDataException>(() =>
            {
                store.LoadMatrix<double>("close");
            });
            StringAssert.Contains(ex1.Message, "Corrupt compressed chunk file");

            // 2. 损坏场景 B：头部声明的解压长度与期望长度不符
            byte[] invalidLenBytes = new byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(invalidLenBytes.AsSpan(0, 4), 99999);
            File.WriteAllBytes(chunkFile, invalidLenBytes);
            var ex2 = Assert.ThrowsException<InvalidDataException>(() =>
            {
                store.LoadMatrix<double>("close");
            });
            StringAssert.Contains(ex2.Message, "Decompressed length mismatch");

            // 3. 损坏场景 C：头部声明长度匹配，但有效载荷无法被 LZ4 正常解压
            byte[] badLz4Bytes = new byte[12];
            // 真实期望是 1行 * 1列 * 8字节 = 8字节
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(badLz4Bytes.AsSpan(0, 4), 8);
            badLz4Bytes[4] = 0xFF;
            badLz4Bytes[5] = 0xFF;
            File.WriteAllBytes(chunkFile, badLz4Bytes);
            var ex3 = Assert.ThrowsException<InvalidDataException>(() =>
            {
                store.LoadMatrix<double>("close");
            });
            StringAssert.Contains(ex3.Message, "LZ4 decoding failed");
        }

        [TestMethod]
        public void TestTimeseriesCache_WriteMatrixAndAppend_IndexFiles_SymbolsAndMarketTime()
        {
            var store = new TimeseriesCache(_tempDir, "table_dates_format", 16, CacheCompression.Lz4);
            var symbols = new[] { "sh.600000" };

            // 1. 验证写入矩阵后，自动生成表级双标尺索引: symbols.idx 与 time.idx
            var dailyDate = new MarketTime(2025, 1, 6);
            using (var dailyBuffer = new ChunkMatrix2D<double>(width: 1, pageSize: 16, initialRowCount: 1))
            {
                dailyBuffer[0, 0] = 10.0;
                store.WriteMatrix("close_daily", dailyBuffer, symbols, new[] { dailyDate });
            }

            Assert.IsTrue(File.Exists(store.GetSymbolsIndexPath()), "symbols.idx 应该存在");
            Assert.IsTrue(File.Exists(store.GetTimeIndexPath()), "time.idx 应该存在");

            var dailyMeta = store.ReadMetadata("close_daily");
            Assert.IsNotNull(dailyMeta);
            var dailyDates = store.ReadTradeDates();
            Assert.AreEqual(1, dailyDates.Count);
            Assert.AreEqual(dailyDate, dailyDates[0]);
            var dailySymbols = store.ReadSymbols();
            Assert.AreEqual(1, dailySymbols.Count);
            Assert.AreEqual("sh.600000", dailySymbols[0]);

            // 验证 meta.json 纯粹瘦化，不再包含 symbols 与 trade_dates 数组
            string metaJson = File.ReadAllText(Path.Combine(store.GetFieldStoreDir("close_daily"), "meta.json"));
            Assert.IsFalse(metaJson.Contains("\"symbols\""), "meta.json 不应冗余存储 symbols");
            Assert.IsFalse(metaJson.Contains("\"trade_dates\""), "meta.json 不应冗余存储 trade_dates");

            // 2. 验证多字段独立表写入高精度日内时间戳 (MarketTime)
            var minuteStore = new TimeseriesCache(_tempDir, "table_minute_format", 16, CacheCompression.Lz4);
            var minuteDate = new MarketTime(2025, 1, 6, 9, 30, 0);
            using (var minuteBuffer = new ChunkMatrix2D<double>(width: 1, pageSize: 16, initialRowCount: 1))
            {
                minuteBuffer[0, 0] = 10.5;
                minuteStore.WriteMatrix("close_minute", minuteBuffer, symbols, new[] { minuteDate });
            }

            var minuteMeta = minuteStore.ReadMetadata("close_minute");
            Assert.IsNotNull(minuteMeta);
            var minuteDates = minuteStore.ReadTradeDates();
            Assert.AreEqual(1, minuteDates.Count);
            Assert.AreEqual(minuteDate, minuteDates[0]);

            // 3. 验证增量追加新行并写入二进制 time.idx
            var newMinuteDate = new MarketTime(2025, 1, 6, 9, 31, 0);
            minuteStore.AppendRows<double>("close_minute", 1, (row, span) => span[0] = 10.6, new[] { newMinuteDate });

            var appendedMeta = minuteStore.ReadMetadata("close_minute");
            Assert.IsNotNull(appendedMeta);
            var appendedDates = minuteStore.ReadTradeDates();
            Assert.AreEqual(2, appendedDates.Count);
            Assert.AreEqual(minuteDate, appendedDates[0]);
            Assert.AreEqual(newMinuteDate, appendedDates[1]);

            // 4. 直接验证 time.idx 物理文件二进制大小与内容
            var diskTradeDates = minuteStore.ReadTradeDates();
            Assert.AreEqual(2, diskTradeDates.Count);
            Assert.AreEqual(minuteDate, diskTradeDates[0]);
            Assert.AreEqual(newMinuteDate, diskTradeDates[1]);

            var diskSymbols = minuteStore.ReadSymbols();
            Assert.AreEqual(1, diskSymbols.Count);
            Assert.AreEqual("sh.600000", diskSymbols[0]);
        }

        [TestMethod]
        public void TestTimeseriesCache_TableLevelIndices_MultiFieldAppend_NoDuplicateTimeIndex()
        {
            var store = new TimeseriesCache(_tempDir, "table_multi_field_idx", 16, CacheCompression.Lz4);
            var symbols = new[] { "sh.600000", "sz.000001" };
            var baseDate = new MarketTime(2025, 1, 2);

            // 初始化两个字段: close 与 open
            using (var buf = new ChunkMatrix2D<double>(width: 2, pageSize: 16, initialRowCount: 1))
            {
                buf[0, 0] = 10.0;
                buf[0, 1] = 20.0;
                store.WriteMatrix("close", buf, symbols, new[] { baseDate });
                store.WriteMatrix("open", buf, symbols, new[] { baseDate });
            }

            Assert.AreEqual(1, store.ReadTradeDates().Count);

            // 模拟两个字段各自 Commit 追加相同的新时间戳
            var newDate1 = new MarketTime(2025, 1, 3);
            var newDate2 = new MarketTime(2025, 1, 4);
            var appendDates = new[] { newDate1, newDate2 };

            // Field 1: close 追加 2 行 (总行数 3)
            store.AppendRows<double>("close", 2, (r, span) => { span[0] = 11.0; span[1] = 21.0; }, appendDates);
            Assert.AreEqual(3, store.ReadTradeDates().Count);

            // Field 2: open 同步追加相同的 2 行 (总行数 3)，此时 time.idx 已达到目标行数 3，不应发生重复写入
            store.AppendRows<double>("open", 2, (r, span) => { span[0] = 10.5; span[1] = 20.5; }, appendDates);
            var allDates = store.ReadTradeDates();
            Assert.AreEqual(3, allDates.Count, "time.idx 中不应存在多字段提交导致的重复时间记录");
            Assert.AreEqual(baseDate, allDates[0]);
            Assert.AreEqual(newDate1, allDates[1]);
            Assert.AreEqual(newDate2, allDates[2]);
        }

        [TestMethod]
        public void TestTimeseriesCache_CorruptedTimeIndex_ThrowsInvalidDataException()
        {
            var store = new TimeseriesCache(_tempDir, "table_corrupt_time_idx", 16, CacheCompression.Lz4);
            string timeIdxPath = store.GetTimeIndexPath();
            Directory.CreateDirectory(store.GetTableDir());

            // 故意写入 13 字节（非 8 的整数倍）残损数据
            File.WriteAllBytes(timeIdxPath, new byte[13]);

            // 1. ReadTradeDates 必须显式拦截并抛出 InvalidDataException
            var ex1 = Assert.ThrowsException<InvalidDataException>(() => store.ReadTradeDates());
            StringAssert.Contains(ex1.Message, "not a multiple of 8");

            // 2. AppendTradeDates 同样必须显式拦截残损文件，坚决杜绝错位追加
            var ex2 = Assert.ThrowsException<InvalidDataException>(() =>
                store.AppendTradeDates(new[] { new MarketTime(2025, 1, 2) }));
            StringAssert.Contains(ex2.Message, "not a multiple of 8");
        }

        [TestMethod]
        public void TestTimeseriesCache_AppendTradeDates_OutOfSyncLag_ThrowsInvalidOperationException()
        {
            var store = new TimeseriesCache(_tempDir, "table_lag_time_idx", 16, CacheCompression.Lz4);
            store.WriteTradeDates(new[] { new MarketTime(2025, 1, 2), new MarketTime(2025, 1, 3) }); // 2 行

            // 模拟 targetRowCount 为 10，新追加 2 行（期望 baseCount = 8，但 time.idx 只有 2 行，出现时空断层）
            var ex = Assert.ThrowsException<InvalidOperationException>(() =>
                store.AppendTradeDates(new[] { new MarketTime(2025, 1, 10), new MarketTime(2025, 1, 11) }, targetRowCount: 10));

            StringAssert.Contains(ex.Message, "out of sync");
        }

        [TestMethod]
        public void TestTimeseriesCache_MissingSymbolsIndex_IsCompatibleReturnsFalse()
        {
            var store = new TimeseriesCache(_tempDir, "table_missing_symbols_idx", 16, CacheCompression.Lz4);
            var symbols = new[] { "sh.600000", "sz.000001" };
            using (var buf = new ChunkMatrix2D<double>(width: 2, pageSize: 16, initialRowCount: 1))
            {
                store.WriteMatrix("close", buf, symbols, new[] { new MarketTime(2025, 1, 2) });
            }

            // 正常兼容
            Assert.IsTrue(store.IsCompatible("close", symbols, typeof(double), out var meta));
            Assert.IsNotNull(meta);
            Assert.AreEqual(2, meta.Width);
            Assert.AreEqual(2, store.ReadSymbols().Count);

            // 物理删除 symbols.idx
            File.Delete(store.GetSymbolsIndexPath());

            // 再次校验必须安全返回 false，坚决杜绝假阳性穿透
            Assert.IsFalse(store.IsCompatible("close", symbols, typeof(double), out var metaCorrupt));
        }

        [TestMethod]
        public void TestTimeseriesCache_HighPrecisionMarketTime_RoundtripBitwiseIdentical()
        {
            var store = new TimeseriesCache(_tempDir, "table_high_precision_time", 16, CacheCompression.Lz4);
            // 构造亚微秒高精刻度 Ticks
            long customTicks1 = 638712345678901234L;
            long customTicks2 = 638712345679999999L;
            var time1 = MarketTime.FromTicks(customTicks1);
            var time2 = MarketTime.FromTicks(customTicks2);

            store.WriteTradeDates(new[] { time1, time2 });

            var loaded = store.ReadTradeDates();
            Assert.AreEqual(2, loaded.Count);
            Assert.AreEqual(customTicks1, loaded[0].Ticks);
            Assert.AreEqual(customTicks2, loaded[1].Ticks);
            Assert.AreEqual(time1, loaded[0]);
            Assert.AreEqual(time2, loaded[1]);
        }

        [TestMethod]
        public void TestTimeseriesCache_WriteSymbols_PrefixIdempotencyAndExpansionAndConflict()
        {
            var store = new TimeseriesCache(_tempDir, "table_symbols_conflict", 16, CacheCompression.Lz4);

            // 1. 首次写入 2 只标的
            store.WriteSymbols(new[] { "sh.600000", "sz.000001" });
            Assert.AreEqual(2, store.ReadSymbols().Count);

            // 2. 局部字段只传入子集前缀 ["sh.600000"]，必须安全保留已有 2 只标的，杜绝截断
            store.WriteSymbols(new[] { "sh.600000" });
            var preserved = store.ReadSymbols();
            Assert.AreEqual(2, preserved.Count);
            Assert.AreEqual("sh.600000", preserved[0]);
            Assert.AreEqual("sz.000001", preserved[1]);

            // 3. 全局扩充第 3 只标的，允许单调递增扩充
            store.WriteSymbols(new[] { "sh.600000", "sz.000001", "bj.830001" });
            var expanded = store.ReadSymbols();
            Assert.AreEqual(3, expanded.Count);
            Assert.AreEqual("bj.830001", expanded[2]);

            // 4. 传入乱序或冲突代码集，必须拦截报错
            var ex = Assert.ThrowsException<InvalidOperationException>(() =>
                store.WriteSymbols(new[] { "sz.000001", "sh.600000", "bj.830001" }));
            StringAssert.Contains(ex.Message, "conflict");
        }

        [TestMethod]
        public void TestTimeseriesCache_WriteSymbols_InvalidCharacters_ThrowsArgumentException()
        {
            var store = new TimeseriesCache(_tempDir, "table_symbols_invalid_char", 16, CacheCompression.Lz4);

            // 空或纯空格
            Assert.ThrowsException<ArgumentException>(() => store.WriteSymbols(new[] { "" }));
            Assert.ThrowsException<ArgumentException>(() => store.WriteSymbols(new[] { "   " }));

            // 包含换行符（破坏行索引文本结构）
            Assert.ThrowsException<ArgumentException>(() => store.WriteSymbols(new[] { "sh.600000\nsz.000001" }));
            Assert.ThrowsException<ArgumentException>(() => store.WriteSymbols(new[] { "sh.600000\r" }));
        }

        [TestMethod]
        public void TestTimeseriesCache_AppendRows_MissingChunkAtNonZeroOffset_ThrowsFileNotFoundException()
        {
            var store = new TimeseriesCache(_tempDir, "table_missing_chunk_append", 16, CacheCompression.Lz4);
            var symbols = new[] { "sh.600000" };
            using (var buf = new ChunkMatrix2D<double>(width: 1, pageSize: 16, initialRowCount: 5))
            {
                store.WriteMatrix("close", buf, symbols, new[]
                {
                    new MarketTime(2025, 1, 1),
                    new MarketTime(2025, 1, 2),
                    new MarketTime(2025, 1, 3),
                    new MarketTime(2025, 1, 4),
                    new MarketTime(2025, 1, 5)
                });
            }

            // 物理删除 chunk_0.bin，此时元数据 RowCount=5 (offset=5 > 0)
            string chunk0 = Path.Combine(store.GetFieldStoreDir("close"), "chunk_0.bin");
            File.Delete(chunk0);

            // 追加新行时，绝不能假填充全 0 覆写，必须立即抛出 FileNotFoundException
            Assert.ThrowsException<FileNotFoundException>(() =>
            {
                store.AppendRows<double>("close", 1, (r, span) => span[0] = 99.0, new[] { new MarketTime(2025, 1, 6) });
            });
        }

        [TestMethod]
        public void TestTimeseriesCache_WriteMatrix_ShrinkRows_CleansOrphanChunks()
        {
            var store = new TimeseriesCache(_tempDir, "table_orphan_chunks_clean", 16, CacheCompression.Lz4);
            var symbols = new[] { "sh.600000" };
            // 写入 32 行（刚好占用 chunk_0.bin 与 chunk_1.bin 两个分块）
            var dates32 = new MarketTime[32];
            for (int i = 0; i < 32; i++) dates32[i] = new MarketTime(2025, 1, 1).AddDays(i);

            using (var buf32 = new ChunkMatrix2D<double>(width: 1, pageSize: 16, initialRowCount: 32))
            {
                store.WriteMatrix("close", buf32, symbols, dates32);
            }

            string chunk0 = Path.Combine(store.GetFieldStoreDir("close"), "chunk_0.bin");
            string chunk1 = Path.Combine(store.GetFieldStoreDir("close"), "chunk_1.bin");
            Assert.IsTrue(File.Exists(chunk0));
            Assert.IsTrue(File.Exists(chunk1));

            // 缩容重写为 10 行（仅需 chunk_0.bin）
            var dates10 = new MarketTime[10];
            Array.Copy(dates32, dates10, 10);
            using (var buf10 = new ChunkMatrix2D<double>(width: 1, pageSize: 16, initialRowCount: 10))
            {
                store.WriteMatrix("close", buf10, symbols, dates10);
            }

            // 验证 chunk_0 存在，而 chunk_1 孤儿文件已被彻底清理删除
            Assert.IsTrue(File.Exists(chunk0));
            Assert.IsFalse(File.Exists(chunk1), "多余的旧分块文件 chunk_1.bin 应该被自动清理，杜绝孤儿文件");
        }

        [TestMethod]
        public void TestResolveChunkRows_BoundaryAndPowerOfTwo()
        {
            var opt = new TimeseriesCacheOptions { ChunkMb = 64 };
            Assert.AreEqual(4096, opt.ResolveChunkRows(100, sizeof(double), 0));
            Assert.AreEqual(4096, (new TimeseriesCacheOptions { ChunkMb = 0 }).ResolveChunkRows(100, sizeof(double), 10000));

            // 小表：总大小 < 64MB -> 取 >= Math.Max(256, totalRows) 的最小 2 的幂
            Assert.AreEqual(256, opt.ResolveChunkRows(10, sizeof(double), 100));
            Assert.AreEqual(1024, opt.ResolveChunkRows(10, sizeof(double), 600));

            // 大表：5000 标的 * 8B = 40KB/行, 1MB = 1048576 / 40000 = 26 -> 下取整至少 256
            var opt1Mb = new TimeseriesCacheOptions { ChunkMb = 1 };
            int largeChunkRows = opt1Mb.ResolveChunkRows(100, sizeof(double), 100000);
            Assert.IsTrue(largeChunkRows >= 256 && (largeChunkRows & (largeChunkRows - 1)) == 0);
        }

        [TestMethod]
        public void TestWriteFromSource_ZeroRows_MultiPage_And_OrphanCleanup()
        {
            const string tableId = "write_from_source_test";
            var emptySrc = new SimpleCacheTestSource(Array.Empty<string>(), 0);
            var storeEmpty = new TimeseriesCache(_tempDir, tableId + "_empty", pageSize: 4, CacheCompression.Lz4);
            storeEmpty.WriteFromSource<double>("close", emptySrc, emptySrc.Symbols, emptySrc.TradeDates);
            var metaEmpty = storeEmpty.ReadMetadata("close");
            Assert.IsNotNull(metaEmpty);
            Assert.AreEqual(0, metaEmpty.RowCount);

            // 多页写入 (10 行, pageSize=4 -> 3 页)，随后缩容为 3 行 (1 页) 验证孤儿块清理
            var src10 = new SimpleCacheTestSource(new[] { "sh.600000", "sz.000001" }, 10);
            var store = new TimeseriesCache(_tempDir, tableId, pageSize: 4, CacheCompression.Lz4);
            store.WriteFromSource<double>("close", src10, src10.Symbols, src10.TradeDates);

            Assert.IsTrue(File.Exists(Path.Combine(store.GetFieldStoreDir("close"), "chunk_2.bin")));
            using (var loaded = store.LoadMatrix<double>("close"))
            {
                Assert.AreEqual(10, loaded.RowCount);
                Assert.AreEqual(src10.TradeDates.Count, loaded.RowCount);
            }

            var src3 = new SimpleCacheTestSource(new[] { "sh.600000", "sz.000001" }, 3);
            store.WriteFromSource<double>("close", src3, src3.Symbols, src3.TradeDates);
            Assert.IsTrue(File.Exists(Path.Combine(store.GetFieldStoreDir("close"), "chunk_0.bin")));
            Assert.IsFalse(File.Exists(Path.Combine(store.GetFieldStoreDir("close"), "chunk_1.bin")));
            Assert.IsFalse(File.Exists(Path.Combine(store.GetFieldStoreDir("close"), "chunk_2.bin")));
        }

        private sealed class SimpleCacheTestSource : ITimeseriesSource
        {
            public IReadOnlyList<string> Symbols { get; }
            public IReadOnlyList<MarketTime> TradeDates { get; }
            public IReadOnlyList<string> FieldNames { get; } = new[] { "close" };
            private readonly Dictionary<string, int> _symIndex = new(StringComparer.OrdinalIgnoreCase);

            public SimpleCacheTestSource(IReadOnlyList<string> symbols, int rowCount)
            {
                Symbols = symbols;
                for (int i = 0; i < symbols.Count; i++) _symIndex[symbols[i]] = i;
                var dates = new MarketTime[rowCount];
                for (int i = 0; i < rowCount; i++) dates[i] = new MarketTime(2025, 1, 1).AddDays(i);
                TradeDates = dates;
            }

            public int GetSymbolIndex(string symbol) => _symIndex.TryGetValue(symbol, out int idx) ? idx : -1;
            public int GetDateIndex(MarketTime date) => Array.IndexOf((MarketTime[])TradeDates, date);
            public Type GetFieldType(string fieldName) => typeof(double);
            public void ReadSymbolSeries<T>(string symbol, string fieldName, int startIndex, int length, Span<T> destination) where T : unmanaged
            {
                int col = GetSymbolIndex(symbol);
                for (int i = 0; i < length; i++)
                {
                    double val = (startIndex + i) * 10.0 + col;
                    destination[i] = (T)Convert.ChangeType(val, typeof(T));
                }
            }
            public void Dispose() { }
        }

        [TestMethod]
        public void TestConcurrentFieldStoreAndIndexStoreWrites_DoNotThrow()
        {
            const string tableId = "concurrent_meta_test";
            var symbols = new List<string> { "sh.600000", "sz.000001" };
            var dates = new List<MarketTime> { new(2025, 1, 2), new(2025, 1, 3) };

            var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            {
                var idxStore = new TimeseriesIndexStore(_tempDir, tableId);
                var fieldStore = new TimeseriesFieldStore(_tempDir, tableId, "close", 16, CacheCompression.Lz4, idxStore);
                idxStore.WriteSymbols(symbols);
                idxStore.WriteTradeDates(dates);
                fieldStore.SaveMetadata(new TimeseriesMetadata
                {
                    TableId = tableId,
                    FieldName = "close",
                    DataType = nameof(Double),
                    Compression = "lz4",
                    PageSize = 16,
                    Width = 2,
                    RowCount = 2
                });
                var read = fieldStore.ReadMetadata();
                Assert.IsNotNull(read);
            })).ToArray();

            Task.WaitAll(tasks);
        }
    }
}

