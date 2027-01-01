using System;
using System.IO;
using VisionToolDemo.Vision.Train;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 训练页配套件的测试：
    ///   LruCache —— 标注图解码缓存（翻页不重解码，但内存有上限）
    ///   TrainConfig —— 训练参数持久化（坏文件不许把训练页打不开）
    /// </summary>
    public class TrainInfraTests
    {
        // ================================================================ LruCache

        [Fact]
        public void LruCache_EvictsLeastRecentlyUsed()
        {
            var c = new LruCache<string, string>(2);
            c.Set("a", "A");
            c.Set("b", "B");

            Assert.True(c.TryGet("a", out var a));   // 命中即提为最近使用
            Assert.Equal("A", a);

            c.Set("c", "C");                          // 超容量 → 淘汰最久没用的 b

            Assert.False(c.TryGet("b", out _), "b 应该已被淘汰");
            Assert.True(c.TryGet("a", out _));
            Assert.True(c.TryGet("c", out _));
            Assert.Equal(2, c.Count);
        }

        [Fact]
        public void LruCache_SetExistingKey_UpdatesWithoutGrowing()
        {
            var c = new LruCache<string, string>(2);
            c.Set("a", "A1");
            c.Set("a", "A2");

            Assert.Equal(1, c.Count);
            Assert.True(c.TryGet("a", out var v));
            Assert.Equal("A2", v);
        }

        [Fact]
        public void LruCache_NullValueIsIgnored_AndCapacityMustBePositive()
        {
            var c = new LruCache<string, string>(2);
            c.Set("a", null);
            Assert.Equal(0, c.Count);
            Assert.Throws<ArgumentOutOfRangeException>(() => new LruCache<string, string>(0));
        }

        // ================================================================ TrainConfig

        [Fact]
        public void TrainConfig_SaveThenLoad_RoundTrips()
        {
            string path = TempFile();
            string oldOverride = TrainConfig.ConfigPathOverride;
            try
            {
                TrainConfig.ConfigPathOverride = path;
                var cfg = new TrainConfig
                {
                    Dir = @"D:\数据集\钢板",
                    InputSide = 48,
                    Epochs = 250,
                    Lr = 0.0015f,
                    Batch = 16,
                    Seed = 12345,
                    Augment = true,
                    UseAnnotated = true,
                };
                Assert.Null(cfg.Save());

                var back = TrainConfig.Load();
                Assert.Equal(cfg.Dir, back.Dir);
                Assert.Equal(48, back.InputSide);
                Assert.Equal(250, back.Epochs);
                Assert.Equal(0.0015f, back.Lr);
                Assert.Equal(16, back.Batch);
                Assert.Equal(12345, back.Seed);
                Assert.True(back.Augment);
                Assert.True(back.UseAnnotated);
            }
            finally { TrainConfig.ConfigPathOverride = oldOverride; TryDelete(path); }
        }

        [Fact]
        public void TrainConfig_MissingFileOrBrokenJson_FallsBackToDefaults()
        {
            string path = TempFile();
            string oldOverride = TrainConfig.ConfigPathOverride;
            try
            {
                TrainConfig.ConfigPathOverride = path;
                var d1 = TrainConfig.Load();          // 文件不存在
                Assert.Equal(32, d1.InputSide);
                Assert.Equal(100, d1.Epochs);
                Assert.Equal(8, d1.Batch);

                File.WriteAllText(path, "{ 这不是 json");
                var d2 = TrainConfig.Load();          // 坏文件不能抛，直接回默认
                Assert.Equal(32, d2.InputSide);
                Assert.Equal(0.003f, d2.Lr);
            }
            finally { TrainConfig.ConfigPathOverride = oldOverride; TryDelete(path); }
        }

        [Fact]
        public void TrainConfig_PartialOrOutOfRange_KeepsDefaults()
        {
            string path = TempFile();
            string oldOverride = TrainConfig.ConfigPathOverride;
            try
            {
                TrainConfig.ConfigPathOverride = path;
                // 只有目录字段 + 一个非法边长（网络要求偶数 16~256）
                File.WriteAllText(path, "{\"Dir\":\"E:\\\\数据\",\"InputSide\":17,\"Epochs\":0,\"Batch\":0}");
                var cfg = TrainConfig.Load();

                Assert.Equal(@"E:\数据", cfg.Dir);
                Assert.Equal(32, cfg.InputSide);   // 17 非法 → 默认
                Assert.Equal(100, cfg.Epochs);
                Assert.Equal(8, cfg.Batch);
            }
            finally { TrainConfig.ConfigPathOverride = oldOverride; TryDelete(path); }
        }

        // ================================================================ 工具

        private static string TempFile()
            => Path.Combine(Path.GetTempPath(), "vtd_traincfg_" + Guid.NewGuid().ToString("N") + ".json");

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
