using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 生产可用性补丁的回归测试：
    ///   1) 批量报表必须落在输出目录（输入目录常是相机落盘/只读共享盘，写不进去等于报告丢了）；
    ///   2) 自动化「停止」必须真的能停（原来按钮只打印一句"甩鼠标到角落"）。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class StopAndReportDirTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _logDir;

        public StopAndReportDirTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "stopdir-tests-" + Guid.NewGuid().ToString("N"));
            _logDir = Path.Combine(_dir, "logs");
            Directory.CreateDirectory(_dir);
            // 批量 Run 会写 AppLog：必须先把日志指到临时目录，
            // 否则它会懒初始化到真实的 %LOCALAPPDATA%，与别的日志测试互相切换目录
            AppLog.Enabled = true;
            AppLog.Initialize(_logDir);
        }

        public void Dispose()
        {
            AppLog.Enabled = true;
            AppLog.Initialize(Path.Combine(Path.GetTempPath(), "visiontool-tests-logs"));
            try { Directory.Delete(_dir, true); } catch { }
        }

        // ==================== 报表目录 ====================

        [Fact]
        public void 报表目录_没填输出目录时落在输入目录的处理结果子目录()
        {
            string input = Path.Combine(_dir, "相机落盘");
            string dir = BatchProcessor.ResolveReportDir(input, "");
            Assert.Equal(Path.Combine(input, BatchProcessor.DefaultOutputFolderName), dir);

            // 空白（用户清空了控件）也走默认，不能写回输入目录
            Assert.Equal(dir, BatchProcessor.ResolveReportDir(input, "   "));
            Assert.Equal(dir, BatchProcessor.ResolveReportDir(input, null));
        }

        [Fact]
        public void 报表目录_填了输出目录时就用它()
        {
            string outDir = Path.Combine(_dir, "D盘结果");
            Assert.Equal(outDir, BatchProcessor.ResolveReportDir(Path.Combine(_dir, "输入"), outDir));
        }

        [Fact]
        public void 报表目录_永远不等于输入目录()
        {
            string input = Path.Combine(_dir, "输入");
            // 回归防线：任何情况下报告都不许写进源图目录
            Assert.NotEqual(input, BatchProcessor.ResolveReportDir(input, ""));
            Assert.NotEqual(input, BatchProcessor.ResolveReportDir(input, input + Path.DirectorySeparatorChar));
        }

        // ==================== 停止 ====================

        private static AutoNode AddNoopVar(AutomationGraph g, string name)
        {
            var n = g.Add(AutoNodeKind.SetVar, 0, 0);
            n.Params = [6, 0, 0];      // 值来源=6 固定文本
            g.SetNodeText(n.Id, name);
            g.SetNodeKey(n.Id, "1");
            return n;
        }

        [Fact]
        public void 批量输入_跳过上一轮的结果图_防止结果套结果()
        {
            // 用户把输出目录选成输入目录时，上一轮的 xxx_结果.png 会躺在同一目录里：
            // 再跑一遍就会被当成源图，生成 xxx_结果_结果.png，判定一条条全是错的
            string dir = Path.Combine(_dir, "自噬测试");
            Directory.CreateDirectory(dir);
            using (var img = new OpenCvSharp.Mat(8, 8, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.All(128)))
            {
                VisionHelper.ImWriteUnicode(Path.Combine(dir, "img0.png"), img);
                VisionHelper.ImWriteUnicode(Path.Combine(dir, "img1_结果.png"), img);
            }

            string op = VisionTaskRegistry.GetVisionToolNames().First(n => n.Contains("灰度"));
            var chain = new List<ChainStepData>
            {
                new ChainStepData { OpName = op, Values = VisionTaskRegistry.CreateTask(op).ParamDescriptions.Select(p => p.DefaultValue).ToArray() },
            };

            var rows = BatchProcessor.Run(dir, null, chain, null, null, out _, out _);

            Assert.Single(rows);
            Assert.Equal("img0.png", rows[0].File);
        }

        [Fact]
        public void 停止_一开始就命中时一步都不执行()
        {
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();

            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var body = AddNoopVar(g, "停止测试_不该执行");
            var end = g.Add(AutoNodeKind.End, 0, 2);
            start.NextId = body.Id;
            body.NextId = end.Id;

            var r = AutomationRunner.Run(g, 60, null, () => true);

            Assert.Equal("已按「停止」中止", r.Error);
            Assert.Equal(0, r.Steps);
            Assert.False(AutomationContext.TryGetVariable("停止测试_不该执行", out _));
        }

        [Fact]
        public void 停止_中途命中时停在下一个节点之前()
        {
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();

            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var one = AddNoopVar(g, "停止测试_第1个");
            var two = AddNoopVar(g, "停止测试_第2个");
            var end = g.Add(AutoNodeKind.End, 0, 3);
            start.NextId = one.Id;
            one.NextId = two.Id;
            two.NextId = end.Id;

            // 第 1 次问不停止（放行第 1 个节点），第 2 次问停止（拦在第 2 个节点之前）
            // 注意：Start 节点不进主循环（cur = start.NextId），所以 steps 不含 Start
            int asked = 0;
            var r = AutomationRunner.Run(g, 60, null, () => ++asked > 1);

            Assert.Equal("已按「停止」中止", r.Error);
            Assert.Equal(1, r.Steps);
            Assert.True(AutomationContext.TryGetVariable("停止测试_第1个", out _));
            Assert.False(AutomationContext.TryGetVariable("停止测试_第2个", out _));
        }

        [Fact]
        public void 不传停止回调时行为与原来一致()
        {
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();

            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var body = AddNoopVar(g, "停止测试_正常执行");
            var end = g.Add(AutoNodeKind.End, 0, 2);
            start.NextId = body.Id;
            body.NextId = end.Id;

            var r = AutomationRunner.Run(g, 60, null);

            Assert.Equal("", r.Error);
            Assert.True(AutomationContext.TryGetVariable("停止测试_正常执行", out _));
        }

        [Fact]
        public void 单步_到人为步数上限是暂停而不是死循环()
        {
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();

            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var one = AddNoopVar(g, "单步测试_第1个");
            var two = AddNoopVar(g, "单步测试_第2个");
            var end = g.Add(AutoNodeKind.End, 0, 3);
            start.NextId = one.Id;
            one.NextId = two.Id;
            two.NextId = end.Id;

            // 单步模式：上限 1 就是"跑一步停下"，文案必须是暂停，不能报"可能是连错死循环"
            var r = AutomationRunner.Run(g, 1, null, null, true);
            Assert.StartsWith("单步：", r.Error);
            Assert.DoesNotContain("死循环", r.Error);
            Assert.True(AutomationContext.TryGetVariable("单步测试_第1个", out _));
            Assert.False(AutomationContext.TryGetVariable("单步测试_第2个", out _));

            // 同一个上限、非单步模式：安全上限的原有语义不变（仍按"可能死循环"报）
            var r2 = AutomationRunner.Run(g, 1, null);
            Assert.Contains("死循环", r2.Error);
        }

}
}
