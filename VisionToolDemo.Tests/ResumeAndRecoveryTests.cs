using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 生产增强两项的回归测试：
    ///   1) 批量断点续跑：跑到一半断了，重启不该从头再来；
    ///   2) 相机掉线自愈：重开失败后必须继续按间隔重试，不能进永久死态（必须人工点"连接"）。
    ///
    /// 两项都不需要真实硬件：续跑走临时目录 + 8x8 小图，自愈走纯逻辑策略类。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class ResumeAndRecoveryTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _logDir;

        public ResumeAndRecoveryTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "resume-tests-" + Guid.NewGuid().ToString("N"));
            _logDir = Path.Combine(_dir, "logs");
            Directory.CreateDirectory(_dir);
            // 整类按 x_结果.png 断言：显式钉住格式，不受别的用例切换 png/jpg 影响
            ImageSaveFormat.Current = ImageSaveFormat.Kind.Png;
            // BatchProcessor.Run 会写 AppLog：先指到临时目录，避免懒初始化到真实 %LOCALAPPDATA%
            AppLog.Enabled = true;
            AppLog.Initialize(_logDir);
        }

        public void Dispose()
        {
            AppLog.Enabled = true;
            AppLog.Initialize(Path.Combine(Path.GetTempPath(), "visiontool-tests-logs"));
            try { Directory.Delete(_dir, true); } catch { }
        }

        // ==================== 工具 ====================

        private static List<ChainStepData> GrayChain()
        {
            string op = VisionTaskRegistry.GetVisionToolNames().First(n => n.Contains("灰度"));
            return new List<ChainStepData>
            {
                new ChainStepData
                {
                    OpName = op,
                    Values = VisionTaskRegistry.CreateTask(op).ParamDescriptions.Select(p => p.DefaultValue).ToArray(),
                },
            };
        }

        private static void WriteImage(string path)
        {
            using var img = new OpenCvSharp.Mat(8, 8, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.All(128));
            VisionHelper.ImWriteUnicode(path, img);
        }

        private string MakeInput(string name, params string[] files)
        {
            string input = Path.Combine(_dir, name);
            Directory.CreateDirectory(input);
            foreach (var f in files) WriteImage(Path.Combine(input, f));
            return input;
        }

        // ==================== 批量断点续跑 ====================

        [Fact]
        public void 续跑_已有非空结果图的图片不再重算()
        {
            string input = MakeInput("续跑输入", "a.png", "b.png", "c.png");
            string outDir = Path.Combine(_dir, "续跑输出");
            Directory.CreateDirectory(outDir);
            // 上一轮已经跑完 a、b 两张（结果图存在）
            WriteImage(Path.Combine(outDir, "a_结果.png"));
            WriteImage(Path.Combine(outDir, "b_结果.png"));

            var rows = BatchProcessor.Run(input, outDir, GrayChain(), null, null, out _, out _,
                default, resume: true);

            Assert.Equal(3, rows.Count);
            Assert.Equal(2, rows.Count(r => r.Skipped));
            Assert.Equal(new[] { "a.png", "b.png" }, rows.Where(r => r.Skipped).Select(r => r.File).OrderBy(x => x).ToArray());
            var done = rows.Single(r => !r.Skipped);
            Assert.Equal("c.png", done.File);
            Assert.True(done.Ok, "没跳过的那张必须真的跑过：" + done.Error + " / " + done.Summary);
            // 跑过的那张才会写结果图；跳过的不能被覆盖（时间戳变化说明被重写了）
            Assert.True(File.Exists(Path.Combine(outDir, "c_结果.png")));
        }

        [Fact]
        public void 续跑_零字节结果图不算已完成_必须重跑()
        {
            string input = MakeInput("断电输入", "a.png");
            string outDir = Path.Combine(_dir, "断电输出");
            Directory.CreateDirectory(outDir);
            // 断电留下的空文件：把它当完成品交给现场，等于交付一张坏图
            File.WriteAllBytes(Path.Combine(outDir, "a_结果.png"), Array.Empty<byte>());

            var rows = BatchProcessor.Run(input, outDir, GrayChain(), null, null, out _, out _,
                default, resume: true);

            var row = Assert.Single(rows);
            Assert.False(row.Skipped);
            Assert.True(row.Ok, "断电留下的空结果图必须重跑：" + row.Error + " / " + row.Summary);
            Assert.True(new FileInfo(Path.Combine(outDir, "a_结果.png")).Length > 0);
        }

        [Fact]
        public void 不勾续跑时_全部重跑_行为与原来一致()
        {
            string input = MakeInput("全量输入", "a.png", "b.png");
            string outDir = Path.Combine(_dir, "全量输出");
            Directory.CreateDirectory(outDir);
            WriteImage(Path.Combine(outDir, "a_结果.png"));

            var rows = BatchProcessor.Run(input, outDir, GrayChain(), null, null, out _, out _);

            Assert.Equal(2, rows.Count);
            Assert.DoesNotContain(rows, r => r.Skipped);
            Assert.All(rows, r => Assert.True(r.Ok));
        }

        [Fact]
        public void 续跑_报告与CSV都标明跳过数且不参与良率统计()
        {
            string input = MakeInput("报告输入", "a.png", "b.png");
            string outDir = Path.Combine(_dir, "报告输出");
            Directory.CreateDirectory(outDir);
            WriteImage(Path.Combine(outDir, "a_结果.png"));

            var rows = BatchProcessor.Run(input, outDir, GrayChain(), null, null, out string report, out _,
                default, resume: true);

            // 报告：跳过张数单独写，读报告的人不能把"跳过"当成"跑出来是 OK"
            Assert.Contains("续跑跳过 1", report);
            Assert.Contains("[跳过] a.png", report);
            Assert.Contains("不参与上面的 OK/NG 统计", report);

            // CSV：跳过的留一行，项目列写明是续跑跳过（判定列仍是 —，不污染 OK/NG 枚举）
            string csv = BatchProcessor.BuildCsv(rows);
            Assert.Contains("a.png", csv);
            Assert.Contains("（续跑跳过）", csv);

            // XLSX 合计行：良率分母只算本轮真跑过的
            var sheets = BatchProcessor.BuildWorkbook(rows);
            var all = string.Join("|", sheets.SelectMany(s => s.Rows ?? new List<string[]>()).Select(r => string.Join(",", r ?? Array.Empty<string>())));
            Assert.Contains("续跑跳过 1 个", all);
        }

        [Fact]
        public void 续跑_进度回调仍按总数推进_界面不会卡在0()
        {
            string input = MakeInput("进度输入", "a.png", "b.png", "c.png");
            string outDir = Path.Combine(_dir, "进度输出");
            Directory.CreateDirectory(outDir);
            WriteImage(Path.Combine(outDir, "a_结果.png"));

            int lastDone = -1;
            BatchProcessor.Run(input, outDir, GrayChain(), null, (done, total, cur) =>
            {
                lastDone = Math.Max(lastDone, done);
                Assert.Equal(3, total);
            }, out _, out _, default, resume: true);

            Assert.Equal(3, lastDone);   // 跳过也算进度并走到总数，界面不会停在 1/3
        }

        // ==================== 相机掉线自愈 ====================

        [Fact]
        public void 自愈_连续失败不到阈值不重开()
        {
            var rec = new CameraRecovery(3, 3000);
            rec.ReportFailure();
            rec.ReportFailure();

            Assert.Equal(2, rec.FailStreak);
            Assert.False(rec.TryBeginReopen(100000));
            Assert.Equal(0, rec.ReopenAttempts);
        }

        [Fact]
        public void 自愈_达到阈值且过了间隔才重开()
        {
            var rec = new CameraRecovery(3, 3000);
            for (int i = 0; i < 3; i++) rec.ReportFailure();

            Assert.True(rec.TryBeginReopen(100000));
            Assert.Equal(1, rec.ReopenAttempts);
        }

        [Fact]
        public void 自愈_间隔内不重复抢设备()
        {
            var rec = new CameraRecovery(3, 3000);
            for (int i = 0; i < 3; i++) rec.ReportFailure();

            Assert.True(rec.TryBeginReopen(100000));
            // 刚重开过（还没到 3 秒）：再来一次必须被挡回去，否则高频取帧会把设备抢崩
            Assert.False(rec.TryBeginReopen(101000));
            Assert.False(rec.TryBeginReopen(102999));
            Assert.True(rec.TryBeginReopen(103000));
            Assert.Equal(2, rec.ReopenAttempts);
        }

        [Fact]
        public void 自愈_重开失败后隔一个间隔仍会再试_不进永久死态()
        {
            var rec = new CameraRecovery(3, 3000);
            for (int i = 0; i < 3; i++) rec.ReportFailure();

            Assert.True(rec.TryBeginReopen(100000));
            rec.RecordReopen(false, "设备被占用");

            // 这是本次修复的核心：原实现重开失败后计数停在原地、且 Grab 早退，相机永久死态
            Assert.False(rec.TryBeginReopen(101000));   // 间隔内仍要等
            Assert.True(rec.ShouldReopen(103000));
            Assert.True(rec.TryBeginReopen(103000));
            Assert.True(rec.TryBeginReopen(106500));    // 又失败一次，还能继续试
            Assert.Equal(3, rec.ReopenAttempts);
            Assert.Equal("设备被占用", rec.LastReopenError);
        }

        [Fact]
        public void 自愈_重开成功后计数归零_再掉线要重新累计()
        {
            var rec = new CameraRecovery(3, 3000);
            for (int i = 0; i < 3; i++) rec.ReportFailure();
            Assert.True(rec.TryBeginReopen(100000));
            rec.RecordReopen(true);

            Assert.Equal(0, rec.FailStreak);
            Assert.Equal(1, rec.ReopenSuccesses);
            Assert.Equal("", rec.LastReopenError);

            // 刚恢复就抖一下，不该立刻重开（防抖）：先累计到 3 次
            rec.ReportFailure();
            Assert.False(rec.ShouldReopen(110000));
        }

        [Fact]
        public void 自愈_从未打开过也能按间隔重试()
        {
            // 首次 Open 就失败（拔线/相机没上电）：失败计数是 0，等阈值永远等不到
            var rec = new CameraRecovery(3, 3000);
            Assert.False(rec.TryBeginReopen(100000));
            Assert.True(rec.TryBeginReopen(100000, bypassThreshold: true));
            rec.RecordReopen(false, "未发现相机");
            Assert.False(rec.TryBeginReopen(101000, bypassThreshold: true));
            Assert.True(rec.TryBeginReopen(103000, bypassThreshold: true));
        }

        [Fact]
        public void 自愈_成功一次即清零连续失败()
        {
            var rec = new CameraRecovery(3, 3000);
            rec.ReportFailure();
            rec.ReportFailure();
            rec.ReportSuccess();

            Assert.Equal(0, rec.FailStreak);
            rec.ReportFailure();
            rec.ReportFailure();
            Assert.False(rec.ShouldReopen(200000));   // 只有 2 次，还不到阈值
        }

        [Fact]
        public void 自愈_描述文本能分清等待_失败_已恢复()
        {
            var rec = new CameraRecovery(3, 3000);
            Assert.Contains("等待重开", rec.Describe("海康"));

            for (int i = 0; i < 3; i++) rec.ReportFailure();
            rec.TryBeginReopen(100000);
            rec.RecordReopen(false, "0x80000006");
            Assert.Contains("重开失败 1 次", rec.Describe("海康"));
            Assert.Contains("0x80000006", rec.Describe("海康"));

            rec.TryBeginReopen(103000);
            rec.RecordReopen(true);
            Assert.Contains("已自动恢复 1 次", rec.Describe("海康"));
        }

        [Fact]
        public void 自愈_重置后回到初始状态()
        {
            var rec = new CameraRecovery(3, 3000);
            for (int i = 0; i < 3; i++) rec.ReportFailure();
            rec.TryBeginReopen(100000);
            rec.RecordReopen(false, "x");
            rec.Reset();

            Assert.Equal(0, rec.FailStreak);
            Assert.False(rec.TryBeginReopen(100000));            // 阈值没到，不重开
            Assert.True(rec.TryBeginReopen(100000, true));       // 但"从未打开"分支立刻可用
        }
    }
}
