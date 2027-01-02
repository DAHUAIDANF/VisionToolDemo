using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision.Train;
using Xunit;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 训练页优化的回归测试。对应四件事：
    ///   1) 「扫描统计」只数文件、不解码（以前为了数个数把整个训练集解码一遍）
    ///   2) 标注训练集：同一张图的多个框只解码一次（以前每个框都重读一遍原图）
    ///   3) 加载有进度、能取消（以前点开始训练后界面假死，还没法停）
    ///   4) 训练按批停下 + 轮内进度（以前停止要等一整轮跑完）
    ///   5) 曲线抽样：点数有上限且保留末点（以前每轮全量重画，越训越卡）
    ///
    /// 全部用临时目录里的真实小图，不依赖屏幕/相机，可并行跑。
    /// </summary>
    public class TrainPageOptimizeTests
    {
        // ================================================================ 曲线抽样

        [Fact]
        public void ChartSampler_SmallSeries_KeepsEveryPoint()
        {
            var idx = ChartSampler.Indices(12).ToList();
            Assert.Equal(Enumerable.Range(0, 12), idx);
        }

        [Fact]
        public void ChartSampler_LongSeries_CapsCountAndKeepsLastPoint()
        {
            var idx = ChartSampler.Indices(5000).ToList();

            // 上限内（多出来的那一个是补的末点）
            Assert.InRange(idx.Count, 2, ChartSampler.DefaultMaxPoints + 1);
            Assert.Equal(0, idx[0]);                 // 首点必须是起点
            Assert.Equal(4999, idx[idx.Count - 1]);  // 末点必须保留：刻度上的"当前值"读的是它
            for (int i = 1; i < idx.Count; i++) Assert.True(idx[i] > idx[i - 1], "下标必须递增");
        }

        // ================================================================ 扫描统计不解码

        [Fact]
        public void CountFolder_CountsFilesWithoutDecoding()
        {
            string root = NewTempDir();
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "A"));
                Directory.CreateDirectory(Path.Combine(root, "B"));
                WritePng(Path.Combine(root, "A", "a1.png"), 0, 0, 255);
                // 一个假的 .png：扩展名对、内容不是图片。解码必失败，但"数文件"应当照数
                File.WriteAllText(Path.Combine(root, "A", "broken.png"), "not an image");
                WritePng(Path.Combine(root, "B", "b1.png"), 0, 255, 0);

                var stats = new DeepTrainer().CountFolder(root);

                Assert.Equal(2, stats["A"]);   // 含那张坏图 —— 说明根本没有去解码
                Assert.Equal(1, stats["B"]);
            }
            finally { Cleanup(root); }
        }

        // ================================================================ 标注集只解码一次

        [Fact]
        public void LoadAnnotated_DecodesEachImageOnce()
        {
            string root = NewTempDir();
            try
            {
                WritePng(Path.Combine(root, "one.png"), 30, 60, 90, 200, 160);
                // 同一张图上 4 个框：A×2、B×2（每类至少 2 个才允许训练）
                var items = new JArray(
                    Box("one.png", 0, 0, 50, 50, "A"),
                    Box("one.png", 60, 0, 50, 50, "A"),
                    Box("one.png", 0, 60, 50, 50, "B"),
                    Box("one.png", 60, 60, 50, 50, "B"));
                File.WriteAllText(Path.Combine(root, "标注.json"),
                    new JObject { ["format"] = "vision-annotations-v1", ["items"] = items }.ToString());

                var t = new DeepTrainer { InputSide = 16 };
                var stats = t.LoadAnnotated(root);

                Assert.Equal(4, t.Samples.Count);
                Assert.Equal(2, t.Labels.Count);
                Assert.Equal(4, stats.Values.Sum());
                // 修之前：每个框都 Cv2.ImRead 一次 → 4 次
                Assert.Equal(1, t.LastLoadImageDecodes);
            }
            finally { Cleanup(root); }
        }

        // ================================================================ 加载有进度、能取消

        [Fact]
        public void LoadFolder_ReportsProgressToCompletion()
        {
            string root = NewTempDir();
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "良品"));
                Directory.CreateDirectory(Path.Combine(root, "不良"));
                for (int i = 0; i < 3; i++)
                {
                    WritePng(Path.Combine(root, "良品", "ok" + i + ".png"), 10 + i, 20, 30);
                    WritePng(Path.Combine(root, "不良", "ng" + i + ".png"), 200, 10 + i, 30);
                }

                var t = new DeepTrainer { InputSide = 16 };
                var progress = new List<(int Done, int Total)>();
                t.OnLoadProgress = (done, total) => progress.Add((done, total));

                t.LoadFolder(root);

                Assert.Equal(6, t.Samples.Count);
                Assert.NotEmpty(progress);
                Assert.Equal(0, progress[0].Done);          // 先报一次"0/总数"，界面才知道有多长
                Assert.Equal(6, progress[0].Total);
                Assert.Equal(6, progress[progress.Count - 1].Done);   // 最后一定报到满
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void LoadFolder_StopRequested_CancelsImmediately()
        {
            string root = NewTempDir();
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "良品"));
                Directory.CreateDirectory(Path.Combine(root, "不良"));
                WritePng(Path.Combine(root, "良品", "ok.png"), 10, 20, 30);
                WritePng(Path.Combine(root, "不良", "ng.png"), 200, 10, 30);

                var t = new DeepTrainer { InputSide = 16, StopRequested = true };
                Assert.Throws<OperationCanceledException>(() => t.LoadFolder(root));
                Assert.Empty(t.Samples);
            }
            finally { Cleanup(root); }
        }

        // ================================================================ 按批停止

        [Fact]
        public void Train_StopRequestedBetweenBatches_EndsWithinThatEpoch()
        {
            string root = NewTempDir();
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "良品"));
                Directory.CreateDirectory(Path.Combine(root, "不良"));
                for (int i = 0; i < 4; i++)
                {
                    WritePng(Path.Combine(root, "良品", "ok" + i + ".png"), 30 + i, 40, 50);
                    WritePng(Path.Combine(root, "不良", "ng" + i + ".png"), 210, 30 + i, 50);
                }

                var t = new DeepTrainer
                {
                    InputSide = 16,
                    Epochs = 500,        // 故意给很多轮：修之前只在轮间检查，500 轮要跑很久
                    Batch = 1,           // 每批 1 张 → 一轮 8 批
                    Lr = 0.01f,
                };
                t.LoadFolder(root);

                int maxBatchSeen = 0;
                t.OnBatch = (ep, done, total) =>
                {
                    maxBatchSeen = Math.Max(maxBatchSeen, done);
                    if (done == 2) t.StopRequested = true;   // 第 2 批后请求停止
                };

                var model = t.Train();

                Assert.NotNull(model);
                Assert.Equal(1, model.FinalEpoch);            // 只跑完第 1 轮就收
                Assert.Equal(2, maxBatchSeen);                // 而且是"批边界"停的，不是等整轮跑完
            }
            finally { Cleanup(root); }
        }

        // ================================================================ 批内统计口径没被改坏

        [Fact]
        public void Train_ShortRun_StillLearns()
        {
            // 改了停止检查/进度回调/准确率分母之后，训练本身不能退化：
            // 两类颜色分明的合成图，30 轮内必须学得会（种子固定，结果确定，不会偶发）。
            string root = NewTempDir();
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "蓝"));
                Directory.CreateDirectory(Path.Combine(root, "红"));
                for (int i = 0; i < 4; i++)
                {
                    WritePng(Path.Combine(root, "蓝", "b" + i + ".png"), 220, 40, 40);
                    WritePng(Path.Combine(root, "红", "r" + i + ".png"), 30, 30, 220);
                }

                var t = new DeepTrainer { InputSide = 16, Epochs = 30, Lr = 0.01f, Batch = 4 };
                t.LoadFolder(root);
                var model = t.Train();

                Assert.True(model.TrainAcc >= 0.99f,
                    "两类颜色分明的图 30 轮应能完全分开，实际准确率 " + model.TrainAcc.ToString("P0"));
            }
            finally { Cleanup(root); }
        }

        // ================================================================ 工具

        private static JObject Box(string image, int x, int y, int w, int h, string label)
            => new() { ["image"] = image, ["x"] = x, ["y"] = y, ["w"] = w, ["h"] = h, ["label"] = label };

        private static string NewTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vtd_train_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Cleanup(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static void WritePng(string path, int b, int g, int r, int w = 80, int h = 80)
        {
            using var m = new Mat(h, w, MatType.CV_8UC3, new Scalar(b, g, r));
            VisionHelper.ImWriteUnicode(path, m);
        }
    }
}
