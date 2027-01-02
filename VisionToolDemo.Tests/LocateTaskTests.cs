using System;
using System.Linq;
using System.Text.RegularExpressions;
using OpenCvSharp;
using Xunit;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 生产级定位算子（LocateTask）的契约测试。
    ///
    /// 这个算子的定位是"给出基准坐标系"（下游做对位/引导抓取），所以验收点不是"能跑"而是：
    ///   1) 给定图与模板，必须找得到、中心误差在 2px 内、分数可信；
    ///   2) 没有模板/没有输入时**不许抛异常**，但必须在摘要与结构化结果里说清原因
    ///      （现场最常见的投诉是"什么都没发生"，不是"报错了"）；
    ///   3) 参数全中文且带提示（操作员照着提示就能调，不用查文档）。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class LocateTaskTests : IDisposable
    {
        private readonly Mat _src;
        private readonly Mat _tpl;
        private const int TplSize = 50;
        private const int TplX = 70;
        private const int TplY = 70;

        public LocateTaskTests()
        {
            // 合成一张有足够纹理的图：整片暗底 + 亮矩形 + 暗圆 + 斜线，
            // 保证归一化相关有明确峰值（纯色块的模板会处处 1.0，测不出定位能力）
            _src = new Mat(240, 240, MatType.CV_8UC3, new Scalar(22, 22, 22));
            Cv2.Rectangle(_src, new Rect(80, 90, 40, 30), new Scalar(205, 205, 205), -1);
            Cv2.Circle(_src, new Point(100, 105), 10, new Scalar(60, 60, 60), -1);
            Cv2.Line(_src, new Point(70, 132), new Point(140, 68), new Scalar(250, 250, 250), 3);
            Cv2.Rectangle(_src, new Rect(TplX + 4, TplY + 6, 12, 12), new Scalar(140, 140, 140), -1);

            _tpl = new Mat(_src, new Rect(TplX, TplY, TplSize, TplSize)).Clone();
        }

        public void Dispose()
        {
            _src.Dispose();
            _tpl.Dispose();
        }

        /// <summary>参数数组：搜索范围/角度下限/角度上限/步长/最小分数/亚像素/降采样/精修/单位/良品分数线</summary>
        private static int[] V(int searchPct = 100, int a0 = 0, int a1 = 0, int step = 5, int minScore = 60,
            int subpix = 1, int ds = 1, int refine = 1, int unit = 0, int pass = 0)
            => new[] { searchPct, a0, a1, step, minScore, subpix, ds, refine, unit, pass };

        [Fact]
        public void TaskName_IsRegisteredAsChineseOperator()
        {
            Assert.Equal("定位算子", new LocateTask().TaskName);
        }

        [Fact]
        public void ParamDescriptions_AreAllChineseWithTips()
        {
            var defs = new LocateTask().ParamDescriptions;
            Assert.Equal(10, defs.Length);
            foreach (var d in defs)
            {
                Assert.False(string.IsNullOrWhiteSpace(d.ParamName));
                Assert.True(Regex.IsMatch(d.ParamName, @"\p{IsCJKUnifiedIdeographs}"),
                    "参数名必须是中文（现场按中文名对参数，英文名对不上）：" + d.ParamName);
                Assert.False(string.IsNullOrWhiteSpace(d.Tip), "参数缺少提示：" + d.ParamName);
                Assert.True(d.Min <= d.DefaultValue && d.DefaultValue <= d.Max,
                    "默认值必须落在区间内：" + d.ParamName);
            }
        }

        [Fact]
        public void Execute_FindsTemplateAtKnownPosition()
        {
            var task = new LocateTask { TemplateMat = _tpl };
            using Mat output = task.Execute(_src, V());

            Assert.True(task.Found, "合成图上必须定位成功：" + task.LastSummary);
            Assert.True(task.Score > 0.9, "同图取模板的相关分数应接近 1，实际 " + task.Score);
            // 模板 50x50、左上角 (70,70) → 中心 (95,95)；亚像素+精修后误差应在 2px 内
            Assert.InRange(task.CenterPx.X, 93, 97);
            Assert.InRange(task.CenterPx.Y, 93, 97);
            Assert.InRange(task.BestBox.X, 68, 72);
            Assert.InRange(task.BestBox.Y, 68, 72);
            Assert.True(task.AnglesTried >= 1);
            Assert.False(output.Empty(), "定位成功时结果图应是原图副本（供下游步骤继续用）");
            Assert.Contains("定位 OK", task.LastSummary);
        }

        [Fact]
        public void Execute_NoInput_ReturnsEmptyAndExplainsWithoutThrowing()
        {
            var task = new LocateTask { TemplateMat = _tpl };
            using Mat output = task.Execute(null, V());

            Assert.True(output.Empty());
            Assert.False(task.Found);
            Assert.Equal("没有输入图像", task.LastSummary);
        }

        [Fact]
        public void Execute_NoTemplate_ReturnsCloneAndExplainsWithoutThrowing()
        {
            var task = new LocateTask();
            using Mat output = task.Execute(_src, V());

            Assert.False(output.Empty());
            Assert.False(task.Found);
            Assert.Contains("模板", task.LastSummary);
            Assert.Equal(_src.Rows, output.Rows);
        }

        [Fact]
        public void Execute_TemplateNotSmallerThanImage_ExplainsInsteadOfHanging()
        {
            var task = new LocateTask { TemplateMat = _src.Clone() };
            try
            {
                using Mat output = task.Execute(_src, V());
                Assert.False(task.Found);
                Assert.Contains("不小于图像", task.LastSummary);
            }
            finally { task.TemplateMat.Dispose(); }
        }

        [Fact]
        public void StructuredResults_NoTemplate_GivesPlaceholderInsteadOfEmptyList()
        {
            // 结果面板不能因为"这次没算出分数"就一片空白：至少要有一行说明"分数无"
            var task = new LocateTask();
            using Mat output = task.Execute(_src, V());

            var items = task.LastResultItems;
            Assert.NotNull(items);
            Assert.NotEmpty(items);
            Assert.Contains(items, i => i.Name == "定位分数" && i.Value == "—");
        }

        [Fact]
        public void StructuredResults_WhenScored_GiveScoreAngleMsAndVerdict()
        {
            // 现场排查最需要的是"最高分多少、阈值多少、角度多少"——只报"没找到"等于没给信息
            var task = new LocateTask { TemplateMat = _tpl };
            using Mat output = task.Execute(_src, V());

            var items = task.LastResultItems;
            Assert.Contains(items, i => i.Name == "定位分数" && i.State == ResultState.Ok);
            Assert.Contains(items, i => i.Name == "角度" && i.Unit == "°");
            Assert.Contains(items, i => i.Name == "耗时" && i.Unit == "ms");
            Assert.Contains(items, i => i.Name == "判定" && i.Value == "OK");
        }

        [Fact]
        public void StructuredResults_AfterSuccess_CarryCenterAndScore()
        {
            var task = new LocateTask { TemplateMat = _tpl };
            using Mat output = task.Execute(_src, V());

            var items = task.LastResultItems;
            Assert.Contains(items, i => i.Name == "定位分数" && i.State == ResultState.Ok);
            Assert.Contains(items, i => i.Name == "角度");
            Assert.Contains(items, i => i.Name == "判定" && i.Value == "OK");
        }

        [Fact]
        public void State_RoundTrip_KeepsTemplateForChainReload()
        {
            // 链存盘再读回时靠 SaveState/LoadState 还原模板图，丢了就得每次重新框选
            var task = new LocateTask { TemplateMat = _tpl };
            string state = task.SaveState();

            var reloaded = new LocateTask();
            reloaded.LoadState(state);
            Assert.NotNull(reloaded.TemplateMat);
            Assert.False(reloaded.TemplateMat.Empty());
            Assert.Equal(TplSize, reloaded.TemplateMat.Width);

            try
            {
                using Mat output = reloaded.Execute(_src, V());
                Assert.True(reloaded.Found, "读回模板后必须还能定位：" + reloaded.LastSummary);
            }
            finally { reloaded.TemplateMat.Dispose(); }
        }

        [Fact]
        public void Execute_NoRealMatch_ReportsNgButStillGivesBestCandidate()
        {
            // "最小分数" 决定有没有结果；低于阈值时必须给 NG，但仍要报出最高分与角度供排查。
            // 用固定种子的随机噪声做模板：它在合成图上没有任何真实对应，分数必然远低于阈值。
            using var noise = new Mat(40, 40, MatType.CV_8UC3);
            var rng = new RNG(20270101);
            rng.Fill(noise, DistributionType.Uniform, new Scalar(0, 0, 0), new Scalar(255, 255, 255));

            var task = new LocateTask { TemplateMat = noise.Clone() };
            try
            {
                using Mat output = task.Execute(_src, V(minScore: 90));

                Assert.False(task.Found);
                Assert.False(double.IsNaN(task.Score), "算过了就必须报分数，不能留 NaN");
                Assert.Contains("定位 NG", task.LastSummary);
                Assert.Contains(task.LastResultItems, i => i.Name == "判定" && i.Value == "NG");
                Assert.Contains(task.LastResultItems, i => i.Name == "定位分数" && i.State == ResultState.Ng);
            }
            finally { task.TemplateMat.Dispose(); }
        }

        [Fact]
        public void Execute_SmallChip_AnnotateDoesNotSmearTheImage()
        {
            // 64×64 的 chip 在视觉页会被放大十几倍：标注（框线/十字/角度线/文字）若仍按
            // 固定像素画，放大后就是一大团绿把目标盖住（实机截图里正是这样）。
            // 这里守"小图上改动像素不超过 6%"：只允许细框 + 短十字 + 短指示线，文字不上图。
            using var chip = new Mat(64, 64, MatType.CV_8UC3, new Scalar(25, 25, 25));
            Cv2.Rectangle(chip, new Rect(18, 20, 26, 24), new Scalar(200, 200, 200), -1);
            Cv2.Circle(chip, new Point(31, 32), 6, new Scalar(80, 80, 80), -1);
            Cv2.Line(chip, new Point(14, 46), new Point(50, 18), new Scalar(240, 240, 240), 2);

            var tpl = new Mat(chip, new Rect(16, 18, 30, 28)).Clone();
            var task = new LocateTask { TemplateMat = tpl };
            try
            {
                using Mat output = task.Execute(chip, V(a0: -5, a1: 5, step: 5, minScore: 40));
                Assert.True(task.Found, "自身模板必须定位成功：" + task.LastSummary);

                int changed = 0;
                for (int y = 0; y < output.Rows; y++)
                    for (int x = 0; x < output.Cols; x++)
                    {
                        var a = chip.At<Vec3b>(y, x);
                        var b = output.At<Vec3b>(y, x);
                        if (a.Item0 != b.Item0 || a.Item1 != b.Item1 || a.Item2 != b.Item2) changed++;
                    }
                double pct = changed * 100.0 / (output.Rows * output.Cols);
                Assert.True(changed > 0, "定位成功却没有标注");
                Assert.True(pct < 6.0, "小图标注糊满了画面：改动像素 " + changed + " 个（" + pct.ToString("F1") + "%）");
            }
            finally { tpl.Dispose(); }
        }
    }
}
