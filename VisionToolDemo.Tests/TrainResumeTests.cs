using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision.Train;
using Xunit;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 训练页"跑得久"相关的三件事（日志落盘 / 断点续训 / 缩略图条虚拟化）里能脱离界面测的部分：
    ///   1) TrainLogFile —— 每次训练一个文件、满一批自动落盘、关掉前把尾巴写完
    ///   2) TrainCheckpoint —— 断点存读、只认同一个训练集、坏文件当没有
    ///   3) DeepTrainer 的断点钩子 —— 每 N 轮回调一次、快照权重与后续训练脱钩、停止=未完成
    ///
    /// 列表虚拟化属于 XAML 布局行为（VirtualizingStackPanel），测试工程没有 UseWPF，
    /// 只能靠编译期 XAML 校验 + 代码走查，这里不硬测。
    /// </summary>
    public class TrainResumeTests
    {
        // ================================================================ 日志落盘

        [Fact]
        public void LogFile_WritesLines_AndFlushesOnDispose()
        {
            string root = NewTempDir();
            try
            {
                var log = TrainLogFile.TryCreate(new DateTime(2027, 1, 1, 16, 43, 4), root);
                Assert.NotNull(log);
                Assert.EndsWith("train-20270101-164304.log", log.Path);

                log.Write("==== 开始训练：类别 A/B");
                log.Write("轮 1/100  loss=0.9000");
                log.Dispose();   // 不显式 Flush，关掉也要把尾巴写完

                string text = File.ReadAllText(log.Path);
                Assert.Contains("开始训练", text);
                Assert.Contains("轮 1/100", text);
                Assert.Equal(2, text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Length);
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void LogFile_FlushesAutomaticallyWhenBufferIsFull()
        {
            string root = NewTempDir();
            try
            {
                var log = TrainLogFile.TryCreate(DateTime.Now, root);
                Assert.NotNull(log);
                // 写够超过一批的量；此时还没 Dispose，文件里就应该已经有内容
                string line = new string('x', 100);
                for (int i = 0; i < TrainLogFile.FlushChars / 100 + 20; i++) log.Write(line);

                long len = new FileInfo(log.Path).Length;
                Assert.True(len > 0, "缓冲超过一批就该落盘，不该等 Dispose");

                log.Dispose();
                Assert.True(new FileInfo(log.Path).Length > len, "关掉后剩下的尾巴也要写进去");
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void LogFile_SameSecondGetsDistinctNames_AndWriteAfterDisposeIsSafe()
        {
            string root = NewTempDir();
            try
            {
                var when = new DateTime(2027, 1, 1, 8, 0, 0);
                var a = TrainLogFile.TryCreate(when, root);
                var b = TrainLogFile.TryCreate(when, root);
                Assert.NotNull(a);
                Assert.NotNull(b);
                Assert.NotEqual(a.Path, b.Path);      // 同一秒连开两个不能互相覆盖

                a.Dispose();
                a.Write("关掉以后再写：不能抛异常（只丢这一行）");
                a.Dispose();                           // 重复 Dispose 也要安全

                Assert.True(File.Exists(a.Path));
                Assert.True(File.Exists(b.Path));
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void LogFile_BadFolder_ReturnsNullInsteadOfThrowing()
        {
            // 用一个"肯定建不出来"的目录名：Windows 下文件名里的非法字符
            string bogus = Path.Combine(Path.GetTempPath(), "vtd_bad<>|?", "logs");
            var log = TrainLogFile.TryCreate(DateTime.Now, bogus);
            Assert.Null(log);
        }

        // ================================================================ 断点存读

        [Fact]
        public void Checkpoint_SaveThenLoad_KeepsWeightsAndProgress()
        {
            string root = NewTempDir();
            try
            {
                var model = FakeModel(new[] { "良品", "划痕" }, side: 32, epoch: 40);
                var meta = NewMeta(@"D:\数据\钢板", "folder", new[] { "良品", "划痕" }, 32, 100, 40, 90);

                Assert.Null(TrainCheckpoint.Save(model, meta, root));
                Assert.True(TrainCheckpoint.Exists(root));

                var back = TrainCheckpoint.TryLoad(out var weights, root);
                Assert.NotNull(back);
                Assert.NotNull(weights);
                Assert.Equal(100, back.TargetEpochs);
                Assert.Equal(40, back.DoneEpochs);
                Assert.Equal(60, back.Remaining);       // 还剩 60 轮
                Assert.Equal(@"D:\数据\钢板", back.Dir);
                Assert.Equal(new[] { "良品", "划痕" }, back.Labels);
                // 权重真的回来了（不是空壳）
                Assert.Equal(model.Conv1W.Length, weights.Conv1W.Length);
                Assert.Equal(model.FcW[3], weights.FcW[3]);
                Assert.Equal(40, weights.FinalEpoch);
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void Checkpoint_ClearRemovesBothFiles()
        {
            string root = NewTempDir();
            try
            {
                TrainCheckpoint.Save(FakeModel(new[] { "a", "b" }, 32, 5),
                    NewMeta(@"C:\d", "folder", new[] { "a", "b" }, 32, 10, 5, 8), root);
                Assert.True(TrainCheckpoint.Exists(root));

                TrainCheckpoint.Clear(root);

                Assert.False(TrainCheckpoint.Exists(root));
                Assert.Null(TrainCheckpoint.TryLoad(out var m, root));
                Assert.Null(m);
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void Checkpoint_BrokenMetaOrWeights_TreatedAsMissing()
        {
            string root = NewTempDir();
            try
            {
                // 1) 元信息是坏 json
                Directory.CreateDirectory(root);
                File.WriteAllText(TrainCheckpoint.MetaPath(root), "{ 这不是 json");
                DeepTrainer.SaveModel(FakeModel(new[] { "a", "b" }, 32, 5), TrainCheckpoint.ModelPath(root));
                Assert.Null(TrainCheckpoint.TryLoad(out _, root));

                // 2) 元信息正常、权重文件被截断
                TrainCheckpoint.Save(FakeModel(new[] { "a", "b" }, 32, 5),
                    NewMeta(@"C:\d", "folder", new[] { "a", "b" }, 32, 10, 5, 8), root);
                File.WriteAllText(TrainCheckpoint.ModelPath(root), "{}");
                Assert.Null(TrainCheckpoint.TryLoad(out _, root));

                // 3) 只有权重没有元信息（写到一半崩溃）
                File.Delete(TrainCheckpoint.MetaPath(root));
                Assert.Null(TrainCheckpoint.TryLoad(out _, root));
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void Checkpoint_Mismatch_IdentifiesWhatChanged()
        {
            var meta = NewMeta(@"D:\数据\钢板", "folder", new[] { "良品", "划痕" }, 32, 100, 40, 90);

            // 完全对上（结尾多一个分隔符、大小写不同也算同一个目录）
            Assert.Null(meta.Mismatch(@"d:\数据\钢板\", "folder", 32, new[] { "良品", "划痕" }, 90));

            Assert.Contains("输入边长", meta.Mismatch(@"D:\数据\钢板", "folder", 64, new[] { "良品", "划痕" }, 90));
            Assert.Contains("加载方式", meta.Mismatch(@"D:\数据\钢板", "annot", 32, new[] { "良品", "划痕" }, 90));
            Assert.Contains("类别", meta.Mismatch(@"D:\数据\钢板", "folder", 32, new[] { "良品", "油污" }, 90));
            Assert.Contains("样本数", meta.Mismatch(@"D:\数据\钢板", "folder", 32, new[] { "良品", "划痕" }, 91));
            Assert.Contains("训练集目录", meta.Mismatch(@"D:\数据\铝板", "folder", 32, new[] { "良品", "划痕" }, 90));
        }

        // ================================================================ 训练器断点钩子

        [Fact]
        public void Trainer_CheckpointHook_FiresEveryNthEpochButNotOnLast()
        {
            string root = NewTempDir();
            try
            {
                // 两类图完全相同 → 训练不可能提前收敛，能保证按 6 轮跑满
                var t = BuildHardTrainer(root);
                t.Epochs = 6;
                t.Lr = 0.01f;
                t.CheckpointEvery = 2;

                var seen = new List<int>();
                var snapshots = new List<DeepTrainer.TrainedModel>();
                t.OnCheckpoint = (ep, snap) => { seen.Add(ep); snapshots.Add(snap); };

                var model = t.Train();

                Assert.True(t.LastRunCompleted);
                Assert.Equal(new[] { 2, 4 }, seen);          // 最后一轮不存（马上返回最终模型）
                Assert.All(snapshots, s => Assert.Equal(2, s.Labels.Count));
                // 快照是克隆的：后面训练改了权重也不会影响已经拿到的快照
                Assert.NotSame(model.Conv1W, snapshots[snapshots.Count - 1].Conv1W);
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void Trainer_StoppedRun_IsNotCompleted_AndEpochOffsetShiftsNumbers()
        {
            string root = NewTempDir();
            try
            {
                var t = BuildHardTrainer(root);
                t.Epochs = 50;
                t.Lr = 0.01f;
                t.EpochOffset = 40;      // 模拟"上一次已经跑了 40 轮，这次接着跑"

                var epochs = new List<int>();
                t.OnEpoch = (ep, _, _) =>
                {
                    epochs.Add(ep);
                    if (epochs.Count == 2) t.StopRequested = true;   // 跑两轮后用户点停止
                };
                var model = t.Train();

                Assert.False(t.LastRunCompleted);            // 停下=未完成，页面会存成断点
                Assert.NotNull(model);
                Assert.All(epochs, ep => Assert.True(ep > 40, "回调和日志里的轮号应该是累计值"));
                Assert.True((model?.FinalEpoch ?? 0) > 40);
                Assert.Equal(42, model.FinalEpoch);
            }
            finally { Cleanup(root); }
        }

        // ================================================================ 训练模式判定

        [Fact]
        public void TrainMode_HasAnnotations_DependsOnFileNotOnSubfolders()
        {
            string root = NewTempDir();
            try
            {
                Assert.False(TrainMode.HasAnnotations(root));
                Assert.False(TrainMode.HasAnnotations(""));
                Assert.False(TrainMode.HasAnnotations(null));

                // 有子文件夹但没有 标注.json：仍然是"子文件夹=类别"
                Directory.CreateDirectory(Path.Combine(root, "良品"));
                Assert.False(TrainMode.HasAnnotations(root));

                File.WriteAllText(Path.Combine(root, TrainMode.AnnotFile), "{}");
                Assert.True(TrainMode.HasAnnotations(root));
            }
            finally { Cleanup(root); }
        }

        [Fact]
        public void TrainMode_Describe_NamesTheMode()
        {
            Assert.Contains("标注", TrainMode.Describe(true));
            Assert.Contains("子文件夹", TrainMode.Describe(false));
            Assert.Equal(TrainMode.Describe(true), TrainMode.Describe(true));   // 稳定文案，界面不会跳
        }

        /// <summary>
        /// 标注模式但目录里没有 标注.json：异常文案必须带上目录，并说清两条出路
        /// （以前只有"目录里没有 标注.json"，用户不知道是哪个目录、也不知道能切回文件夹模式）。
        /// </summary>
        [Fact]
        public void LoadAnnotated_MissingFile_MessageNamesDirAndBothWays()
        {
            string root = NewTempDir();
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "良品"));
                var t = new DeepTrainer();
                var ex = Assert.Throws<InvalidOperationException>(() => t.LoadAnnotated(root));

                Assert.Contains(root, ex.Message);
                Assert.Contains("保存标注", ex.Message);
                Assert.Contains("扫描统计", ex.Message);
            }
            finally { Cleanup(root); }
        }

        // ================================================================ 工具

        /// <summary>造一个 2 类 × 4 张 64×64 的两色数据集（够训练器的最低要求）</summary>
        private static (DeepTrainer trainer, string dir) BuildDataset(string root)
        {
            string a = Path.Combine(root, "A");
            string b = Path.Combine(root, "B");
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);
            for (int i = 0; i < 4; i++)
            {
                WritePng(Path.Combine(a, "a" + i + ".png"), 0, 0, 255);
                WritePng(Path.Combine(b, "b" + i + ".png"), 0, 255, 0);
            }
            var t = new DeepTrainer { InputSide = 16, Batch = 4, Seed = 7 };
            t.LoadFolder(root);
            return (t, root);
        }

        /// <summary>
        /// 两类图完全一样的数据集：训练分不开，也就不会"100% 收敛提前结束"，
        /// 适合验证断点回调/停止这类"需要跑满好几轮"的行为。
        /// </summary>
        private static DeepTrainer BuildHardTrainer(string root)
        {
            string a = Path.Combine(root, "A");
            string b = Path.Combine(root, "B");
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);
            for (int i = 0; i < 4; i++)
            {
                WritePng(Path.Combine(a, "a" + i + ".png"), 120, 120, 120);
                WritePng(Path.Combine(b, "b" + i + ".png"), 120, 120, 120);
            }
            var t = new DeepTrainer { InputSide = 16, Batch = 4, Seed = 7 };
            t.LoadFolder(root);
            return t;
        }

        private static DeepTrainer.TrainedModel FakeModel(string[] labels, int side, int epoch)
        {
            int D = 16 * (side / 4) * (side / 4);
            int C = labels.Length;
            return new DeepTrainer.TrainedModel
            {
                Labels = labels.ToList(),
                InputSide = side,
                Conv1W = Enumerable.Repeat(0.01f, 8 * 3 * 3 * 3).ToArray(),
                Conv1B = new float[8],
                Conv2W = Enumerable.Repeat(0.02f, 16 * 8 * 3 * 3).ToArray(),
                Conv2B = new float[16],
                FcW = Enumerable.Range(0, C * D).Select(i => i * 0.001f).ToArray(),
                FcB = new float[C],
                FinalEpoch = epoch,
                TrainAcc = 0.95f,
                FinalLoss = 0.12f,
            };
        }

        private static TrainCheckpoint NewMeta(string dir, string mode, string[] labels,
            int side, int target, int done, int samples)
            => new()
            {
                Dir = dir,
                Mode = mode,
                Labels = labels.ToList(),
                InputSide = side,
                TargetEpochs = target,
                DoneEpochs = done,
                SampleCount = samples,
            };

        private static string NewTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vtd_resume_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Cleanup(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static void WritePng(string path, int b, int g, int r, int w = 64, int h = 64)
        {
            using var m = new Mat(h, w, MatType.CV_8UC3, new Scalar(b, g, r));
            VisionHelper.ImWriteUnicode(path, m);
        }
    }
}
