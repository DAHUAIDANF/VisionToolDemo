using System;
using System.Drawing;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 工作流代码审查（只读审查 → 修复）的回归测试。
    ///
    /// 每条用例对应审查报告里的一个缺陷；断言只取"本次运行/本次调用"的返回值
    /// （NodeSummaries / Error / Lines / Verdict …），不读 AutomationContext 的全局表 ——
    /// 全局表会被并行跑的其他用例 BeginRound 清掉，读它必然偶发失败。
    ///
    /// 覆盖：
    ///   P1-1 截图换算比必须按"抓的是哪块区域"算（主屏/自定区域曾被算成 2.0/2.4）
    ///   P1-2 没有检测目标时"全局变量"节点必须跳过，不能把 (0,0) 当坐标写出去
    ///   P2-1 循环守卫 push/pop 严格配对（循环结束后残留栈 → "结束循环"跳错节点）
    ///   P3-1 嵌套循环结束后 {循环序号} 要还原成外层值
    ///   P3-2 结果聚合：0 条规则 + 跳过不计入时仍按"无规则时判定"配置
    ///   P3-3 窗口"是否存在"找不到算正常答案，不算动作跳过
    /// </summary>
[Collection(AutomationGlobals.CollectionName)]
    public class WorkflowReviewFixTests : IDisposable
    {
        // ================================================================ P1-1 换算比

        [Theory]
        // 图宽, 图高, 区域宽, 区域高, 期望换算比, 场景
        [InlineData(1920, 1080, 1920, 1080, 1.0, "100% 缩放，全屏截图")]
        [InlineData(1280, 720, 1280, 720, 1.0, "100% 缩放，主屏截图")]
        [InlineData(1920, 1080, 1280, 720, 1280.0 / 1920.0, "150% 缩放，抓到物理像素")]
        [InlineData(800, 600, 800, 600, 1.0, "自定区域（旧代码会算成 虚拟桌面宽/图宽 = 2.4）")]
        [InlineData(1200, 900, 800, 600, 800.0 / 1200.0, "自定区域 + 150% 缩放")]
        [InlineData(1920, 1080, 1920, 1080, 1.0, "双显示器抓主屏：图 1920 / 虚拟桌面 3840，旧代码会算成 2.0")]
        public void ImageToScreenScale_UsesCaptureRegion_NotGuess(
            int imgW, int imgH, int regionW, int regionH, double expected, string scene)
        {
            using var img = new Mat(imgH, imgW, MatType.CV_8UC3);
            var region = new Rectangle(0, 0, regionW, regionH);

            double s = CoordinateSpace.ImageToScreenScale(img, region);

            Assert.True(Math.Abs(s - expected) < 1e-6,
                string.Format("场景「{0}」：期望 {1:F4}，实际 {2:F4}", scene, expected, s));
        }

        [Fact]
        public void ImageToScreenScale_InvalidInputs_ReturnsOne()
        {
            using var img = new Mat(100, 100, MatType.CV_8UC3);
            Assert.Equal(1.0, CoordinateSpace.ImageToScreenScale(img, new Rectangle(0, 0, 0, 0)));   // 没有区域
            Assert.Equal(1.0, CoordinateSpace.ImageToScreenScale(null, new Rectangle(0, 0, 100, 100)));
        }

        // ================================================================ P1-2 无目标不得写 0,0

        [Fact]
        public void SetVar_NoDetectionTarget_SkipsInsteadOfWritingZero()
        {
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();      // DetectionStore.Clear()：这一轮没有任何目标

            var task = new SetVarTask { NodeText = "回审_中心坐标" };
            using var dst = task.Execute(null, new[] { 1, 0, 0 });   // 值来源=1（中心横坐标）

            Assert.True(task.Skipped, "没有检测目标时必须跳过，不能写 0");
            Assert.Contains("还没有检测到目标", task.LastSummary);
            Assert.Equal("", task.VarValue);
        }

        [Fact]
        public void SetVar_ScoreSource_NaNIsSkipped()
        {
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();
            // 造一个"命中但没有得分"的目标（镜头检测就是这种：只给坐标，不给分）
            DetectionStore.Publish(new Point2f(10, 20), double.NaN, "镜头检测");

            var task = new SetVarTask { NodeText = "回审_得分" };
            using var dst = task.Execute(null, new[] { 4, 0, 0 });   // 值来源=4（得分）

            Assert.True(task.Skipped);
            Assert.Contains("NaN", task.LastSummary);
        }

        // ================================================================ P2-1 / P3-1 循环

        private static AutomationRunResult RunGraph(AutomationGraph g, int maxSteps = 60)
        {
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();
            return AutomationRunner.Run(g, maxSteps, null);
        }

        /// <summary>造一个"全局变量 ← 固定文本"，当循环体里的无害节点用</summary>
        private static AutoNode AddNoopVar(AutomationGraph g, string name)
        {
            var n = g.Add(AutoNodeKind.SetVar, 0, 0);
            n.Params = [6, 0, 0];      // 值来源=6 固定文本
            g.SetNodeText(n.Id, name);
            g.SetNodeKey(n.Id, "1");
            return n;
        }

        [Fact]
        public void BreakLoop_AfterCompletedLoop_ReportsNotInsideAnyLoop()
        {
            // 开始 → 循环(1 次){ 体 → 回到循环 } → 收尾 → 结束循环(在循环外) → 结束
            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var loop = g.Add(AutoNodeKind.Loop, 0, 1);
            loop.Params = [1, 0];                 // 次数=1，次数来源=固定次数
            var body = AddNoopVar(g, "回审_循环体");
            var mid = AddNoopVar(g, "回审_收尾");
            var brk = g.Add(AutoNodeKind.BreakLoop, 0, 3);
            var end = g.Add(AutoNodeKind.End, 0, 4);

            start.NextId = loop.Id;
            loop.AltNextId = body.Id;
            body.NextId = loop.Id;                // 回边
            loop.NextId = mid.Id;
            mid.NextId = brk.Id;
            brk.NextId = end.Id;

            var r = RunGraph(g);

            // 修好之后：循环结束时守卫栈已清空 → 循环外的"结束循环"被守卫拦下。
            // 修之前：栈里残留 1 个已结束循环的 id → 它静默跳到该循环的主出口（收尾节点），
            // 于是 收尾→结束循环→收尾… 一直打到步数上限，报的完全是另一个错。
            Assert.False(r.Ok);
            Assert.Contains("当前不在任何循环里", r.Error);
            Assert.DoesNotContain("步数超过上限", r.Error);
            Assert.True(r.Steps < 20, "步数异常偏大（" + r.Steps + "），疑似在循环出口上打转");
        }

        [Fact]
        public void BreakLoop_InsideNestedLoop_ExitsOuterLoop()
        {
            // 开始 → 外层循环(2 次){ 内层循环(1 次){ 体 → 回到内层 } → 结束循环 } → 结束
            // 内层跑完后紧跟的"结束循环"必须跳出**外层**循环（栈顶就是外层）。
            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var outer = g.Add(AutoNodeKind.Loop, 0, 1);
            outer.Params = [2, 0];
            var inner = g.Add(AutoNodeKind.Loop, 0, 2);
            inner.Params = [1, 0];
            var body = AddNoopVar(g, "回审_内层体");
            var brk = g.Add(AutoNodeKind.BreakLoop, 0, 3);
            var end = g.Add(AutoNodeKind.End, 0, 4);

            start.NextId = outer.Id;
            outer.AltNextId = inner.Id;   // 外层循环体 = 内层循环
            outer.NextId = end.Id;        // 外层主出口
            inner.AltNextId = body.Id;
            inner.NextId = brk.Id;        // 内层跑完 → 结束循环（意图跳出外层）
            body.NextId = inner.Id;
            brk.NextId = end.Id;

            var r = RunGraph(g);

            Assert.True(r.Ok, "嵌套循环里的“结束循环”应当跳出外层循环，实际：" + r.Error);

            // 关键断言：被结束的必须是外层循环。修之前栈顶残留的是内层循环，
            // 日志会写成「提前结束循环（循环节点 #内层）」，然后再弹一次才轮到外层。
            string innerTag = "（循环节点 #" + inner.Id + "）";
            Assert.Contains(r.Lines, l => l.Contains("结束循环") && l.Contains("（循环节点 #" + outer.Id + "）"));
            Assert.DoesNotContain(r.Lines, l => l.Contains("结束循环") && l.Contains(innerTag));
        }

        [Fact]
        public void LoopLabel_RestoredAfterInnerLoop()
        {
            // 外层循环(2 次){ 内层循环(1 次){ 体 → 回到内层 } → 记录 {循环序号} → 回到外层 } → 结束
            // 第 2 轮外层里读到的 {循环序号} 必须是 2，内层的 1 不能泄漏出来。
            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var outer = g.Add(AutoNodeKind.Loop, 0, 1);
            outer.Params = [2, 0];
            var inner = g.Add(AutoNodeKind.Loop, 0, 2);
            inner.Params = [1, 0];
            var body = AddNoopVar(g, "回审_内层体2");
            var snapshot = g.Add(AutoNodeKind.SetVar, 0, 3);
            snapshot.Params = [8, 0, 0];          // 值来源=8 表达式
            g.SetNodeText(snapshot.Id, "回审_序号快照");
            g.SetNodeKey(snapshot.Id, "{循环序号}");
            var end = g.Add(AutoNodeKind.End, 0, 4);

            start.NextId = outer.Id;
            outer.AltNextId = inner.Id;
            outer.NextId = end.Id;
            inner.AltNextId = body.Id;
            inner.NextId = snapshot.Id;
            body.NextId = inner.Id;
            snapshot.NextId = outer.Id;

            var r = RunGraph(g);

            Assert.True(r.Ok, "运行不应失败：" + r.Error);
            Assert.True(r.NodeSummaries.TryGetValue(snapshot.Id, out string summary),
                "记录节点没有留下摘要");
            // 最后一轮（第 2 轮外层）写入的值必须是 2
            Assert.Contains("= \"2\"", summary);
        }

        // ================================================================ P3-2 结果聚合口径

        [Theory]
        [InlineData(0, 1, 1, "NG")]   // 计入跳过=0、无规则时NG=1、有 1 个跳过 → 仍按"无规则"判 NG
        [InlineData(1, 1, 1, "NG")]   // 计入跳过=1、有跳过 → NG
        [InlineData(0, 1, 0, "NG")]   // 计入跳过=0、无跳过、无规则、无规则时NG=1 → NG
        [InlineData(0, 0, 0, "OK")]   // 计入跳过=0、无跳过、无规则、无规则时OK → OK
        public void Aggregate_NoRulesRespectsPolicy(int countSkips, int ngWhenNoRule, int skippedActions, string expectVerdict)
        {
            AutomationContext.BeginRound();
            AutomationContext.SkippedActionCount = skippedActions;

            var task = new AggregateTask();
            using var dst = task.Execute(null, new[] { countSkips, ngWhenNoRule });

            Assert.Equal(expectVerdict, task.Verdict);
        }

        // ================================================================ P3-3 窗口是否存在

        [Fact]
        public void Window_ExistsCheck_NotFound_IsNotSkipped()
        {
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();

            var task = new WindowTask
            {
                // 槽 0 = 窗口标题，槽 1 = 变量名
                NodeStringProvider = slot => slot == 0 ? "回审_绝对不存在的窗口标题_ZZZ" : "回审_窗口存在",
            };
            using var dst = task.Execute(null, new[] { 2, 0 });   // 动作=2 是否存在

            Assert.False(task.Exists);
            Assert.False(task.Skipped);      // 这是正常答案，不能算"动作被跳过"
            Assert.Contains("不存在", task.LastSummary);
        }

        // ================================================================ P1-3 返回值可能是输入本身

        [Fact]
        public void VisionOp_ReturningInputUnchanged_DoesNotLeaveDisposedImage()
        {
            // 没有截图节点时输入是空图；"裁剪矩形"这类算子在输入为空/越界跳过/失败时
            // 会把 srcMat 原样 return（不是独立对象）。运行器又在 finally 里释放了那张临时输入图，
            // 于是结果里挂着一张已释放的 Mat —— 之后任何 Empty()/Clone() 都抛
            // "Cannot access a disposed object."（表现为节点执行出错、整链中止）。
            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var op = g.Add(AutoNodeKind.VisionOp, 0, 1);
            op.OpName = "裁剪矩形";
            op.Params = new CropRectTask().ParamDescriptions.Select(d => d.DefaultValue).ToArray();
            var end = g.Add(AutoNodeKind.End, 0, 2);
            start.NextId = op.Id;
            op.NextId = end.Id;

            var r = RunGraph(g, 10);
            try
            {
                Assert.True(r.Ok, "空输入下的裁剪应当被跳过而不是中止：" + r.Error);
                Assert.DoesNotContain("disposed", r.Error ?? "");
                // 跳过时不算有输出：结果图不能是那张已死掉的图（真实执行里会有真实截图，这里本来就该空）
                Assert.True(r.FinalImage == null || r.FinalImage.Empty(),
                    "跳过的裁剪不应该留下“输出图”");
            }
            finally
            {
                r.DisposeImages();
            }
        }

        // ================================================================ P3-4 "原图"页签取第一张

        [Fact]
        public void InputImage_IsFirstCapture_NotLastCaptureNorCrop()
        {
            // 开始 → 截图(自定区域 120x90) → 区域裁剪(60x45) → 截图(自定区域 240x180) → 结束
            // 界面“原图”页签是用户的对照基准，必须是**第一张**进来的图（120x90）；
            // 修之前它取的是最后一次截图（240x180），跟“原图”两个字对不上。
            // 裁剪结果（60x45）也不能顶替原图——那只是从原图上裁出来的局部。
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();

            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var cap1 = g.Add(AutoNodeKind.Capture, 0, 1);
            cap1.Params = [2, 0, 0, 120, 90, 0, 0, 0];      // 区域=2 自定，120x90
            var crop = g.Add(AutoNodeKind.Roi, 0, 2);
            crop.Params = [0, 10, 10, 60, 45];              // 区域来源=0 固定，裁 60x45
            var cap2 = g.Add(AutoNodeKind.Capture, 0, 3);
            cap2.Params = [2, 0, 0, 240, 180, 0, 0, 0];     // 240x180
            var end = g.Add(AutoNodeKind.End, 0, 4);

            start.NextId = cap1.Id;
            cap1.NextId = crop.Id;
            crop.NextId = cap2.Id;
            cap2.NextId = end.Id;

            var r = AutomationRunner.Run(g, 30, null);
            try
            {
                Assert.True(r.Ok, "运行不应失败：" + r.Error);
                Assert.NotNull(r.InputImage);
                Assert.Equal(120, r.InputImage.Cols);
                Assert.Equal(90, r.InputImage.Rows);

                // 结果图仍是最后一张截图，两者不能混为一谈
                Assert.NotNull(r.FinalImage);
                Assert.Equal(240, r.FinalImage.Cols);
            }
            finally
            {
                r.DisposeImages();
            }
        }
    
        /// <summary>用例结束复位干跑开关：它是进程级静态，只开不关会污染同集合里的后续类
        /// （典型表现：标定不写变换文件、批量续跑判为失败，单独跑这些用例却是好的）。</summary>
        public void Dispose()
        {
            AutomationContext.DryRun = false;
            AutomationContext.BeginRound();
        }
}
}
