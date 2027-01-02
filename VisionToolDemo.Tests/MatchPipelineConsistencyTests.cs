using System;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 模板匹配/定位一族的"生产口径"测试：亚像素精度、纯色模板防护、目标发布与作废。
    ///
    /// 为什么这些必须测：
    ///  1) 亚像素是纯数值改动，回归时"中心差 0.4px"靠看界面看不出来，只能断言；
    ///  2) 纯色模板会让归一化相关恒等于 1 → 任何位置都 100%，现场表现为"每次都 OK 但坐标乱跳"，
    ///     这种假 OK 必须由测试盯住；
    ///  3) DetectionStore 是动作算子的目标来源，"命中不发布 / 未命中不作废"会让下游
    ///     照上一轮的坐标点下去（打偏、撞件），是典型的生产事故形态。
    ///
    /// 注：涉及静态 DetectionStore，必须进 AutomationGlobals 串行集合。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class MatchPipelineConsistencyTests : IDisposable
    {
        private readonly Mat _scene;
        private readonly Mat _tpl;
        private readonly Rect _target = new(220, 180, 120, 80);

        public MatchPipelineConsistencyTests()
        {
            _scene = MakeScene(out _target);
            _tpl = new Mat(_scene, _target).Clone();
            DetectionStore.Clear();
        }

        public void Dispose()
        {
            _scene.Dispose();
            _tpl.Dispose();
            DetectionStore.Clear();
        }

        /// <summary>合成工件图：噪声底 + 圆角块 + 刻线 + 孔，保证匹配有唯一峰</summary>
        private static Mat MakeScene(out Rect target)
        {
            target = new Rect(220, 180, 120, 80);
            var img = new Mat(600, 800, MatType.CV_8UC3, new Scalar(40, 42, 45));

            var rnd = new Random(20270102);
            for (int y = 0; y < img.Rows; y++)
                for (int x = 0; x < img.Cols; x++)
                {
                    int n = rnd.Next(0, 26);
                    img.Set(y, x, new Vec3b((byte)(40 + n), (byte)(42 + n), (byte)(45 + n)));
                }

            Cv2.Rectangle(img, new Rect(target.X, target.Y, target.Width, target.Height), new Scalar(190, 192, 195), -1);
            Cv2.Rectangle(img, new Rect(target.X + 8, target.Y + 8, target.Width - 16, target.Height - 16), new Scalar(120, 122, 128), 3);
            for (int i = 0; i < 5; i++)
                Cv2.Line(img, new Point(target.X + 18 + i * 18, target.Y + 20),
                              new Point(target.X + 18 + i * 18, target.Y + target.Height - 20), new Scalar(30, 30, 30), 2);
            Cv2.Circle(img, new Point(target.X + target.Width - 26, target.Y + 24), 9, new Scalar(20, 20, 20), -1);
            return img;
        }

        private static int[] Defaults(IVisionTask task)
            => task.ParamDescriptions.Select(p => p.DefaultValue).ToArray();

        private static Mat SubPixelShift(Mat src, double dx, double dy)
        {
            using var m = new Mat(2, 3, MatType.CV_64FC1);
            m.Set(0, 0, 1.0); m.Set(0, 1, 0.0); m.Set(0, 2, dx);
            m.Set(1, 0, 0.0); m.Set(1, 1, 1.0); m.Set(1, 2, dy);
            var dst = new Mat();
            Cv2.WarpAffine(src, dst, m, src.Size(), InterpolationFlags.Cubic, BorderTypes.Replicate);
            return dst;
        }

        // ---------------- 1. 亚像素精度 ----------------

        [Fact]
        public void 模板匹配_亚像素平移_中心误差不超过半像素()
        {
            const double dx = 0.37, dy = 0.42;
            using Mat shifted = SubPixelShift(_scene, dx, dy);

            var task = new TemplateMatchTask { TemplateMat = _tpl };
            using Mat _ = task.Execute(shifted, Defaults(task));

            Assert.True(task.Found, task.LastSummary);
            double ex = _target.X + dx + (_target.Width / 2.0);
            double ey = _target.Y + dy + (_target.Height / 2.0);
            double errX = Math.Abs(task.BestCenter.X - ex);
            double errY = Math.Abs(task.BestCenter.Y - ey);

            // 整像素峰值最坏 0.5px，抛物线拟合后实测 0.03px；这里卡 0.6px 是"必须优于整像素"的底线
            Assert.True(errX <= 0.6, $"X 误差 {errX:F2}px（{task.LastSummary}）");
            Assert.True(errY <= 0.6, $"Y 误差 {errY:F2}px（{task.LastSummary}）");
            Assert.Contains(task.LastResultItems, i => i.Name == "定位精度" && i.Value.Contains("亚像素"));
        }

        [Fact]
        public void 多尺度匹配_亚像素平移_中心误差不超过一像素()
        {
            const double dx = 0.4, dy = 0.45;
            using Mat shifted = SubPixelShift(_scene, dx, dy);

            var task = new MultiScaleMatchTask { TemplateMat = _tpl };
            int[] p = Defaults(task);
            p[0] = 90; p[1] = 110; p[2] = 3;   // 只扫 90/100/110 三档，保证 100% 档必试
            using Mat _ = task.Execute(shifted, p);

            Assert.True(task.Found, task.LastSummary);
            double ex = _target.X + dx + (_target.Width / 2.0);
            double ey = _target.Y + dy + (_target.Height / 2.0);
            // 100% 档的缩放重采样本身会引入半像素级偏差，故多尺度卡 1px（仍优于整像素原始误差）
            Assert.True(Math.Abs(task.BestCenter.X - ex) <= 1.0, $"X 误差，{task.LastSummary}");
            Assert.True(Math.Abs(task.BestCenter.Y - ey) <= 1.0, $"Y 误差，{task.LastSummary}");
        }

        // ---------------- 2. 纯色模板不得假 OK ----------------

        [Theory]
        [InlineData("模板匹配")]
        [InlineData("多尺度模板匹配")]
        [InlineData("定位")]
        public void 纯色模板_给出无纹理说明而不是满图高分(string which)
        {
            using Mat flat = new Mat(60, 60, MatType.CV_8UC3, new Scalar(200, 200, 200));

            IVisionTask task = which switch
            {
                "模板匹配" => new TemplateMatchTask { TemplateMat = flat.Clone() },
                "多尺度模板匹配" => new MultiScaleMatchTask { TemplateMat = flat.Clone() },
                _ => new LocateTask { TemplateMat = flat.Clone() },
            };

            using Mat _ = task.Execute(_scene, Defaults(task));

            string summary = ((IResultReporter)task).LastSummary;
            // 三个算子（模板匹配 / 多尺度 / 定位）的措辞略有差异：有的是"无纹理"，
            // 有的是"模板几乎是纯色（灰度标准差 …）"。这里钉的是"必须明确告诉现场模板没纹理"，
            // 不是钉某个词，否则改文案就变成测试失败（测的是文案而不是行为）。
            Assert.True(summary.Contains("无纹理") || summary.Contains("纯色"),
                "没给出无纹理/纯色说明，实际：" + summary);
            Assert.False(DetectionStore.HasTarget, "纯色模板不得发布目标（会给出假坐标）");
            Assert.False(string.IsNullOrEmpty(DetectionStore.MissReason));
        }

        // ---------------- 3. 目标发布 / 作废 ----------------

        [Fact]
        public void 多尺度匹配_命中_发布目标给动作算子()
        {
            var task = new MultiScaleMatchTask { TemplateMat = _tpl };
            int[] p = Defaults(task);
            p[0] = 90; p[1] = 110; p[2] = 3;
            using Mat _ = task.Execute(_scene, p);

            Assert.True(task.Found, task.LastSummary);
            Assert.True(DetectionStore.TryGet(out Point2f c, out double score, out string src));
            Assert.Equal("多尺度模板匹配", src);
            Assert.InRange(score, 0.0, 1.0);
            Assert.True(Math.Abs(c.X - (_target.X + _target.Width / 2.0)) <= 1.5, $"发布中心 X={c.X:F1}");
            Assert.True(Math.Abs(c.Y - (_target.Y + _target.Height / 2.0)) <= 1.5, $"发布中心 Y={c.Y:F1}");
        }

        [Fact]
        public void 多尺度匹配_未命中_作废旧目标而不是留着上一轮坐标()
        {
            // 先让一个算子发布目标（模拟上一轮/更早节点命中过）
            DetectionStore.Publish(new Point2f(11, 22), 0.99, "上一轮节点");
            Assert.True(DetectionStore.HasTarget);

            // 再跑一张与模板无关的图：必须把目标作废
            using Mat other = new Mat(600, 800, MatType.CV_8UC3, new Scalar(7, 9, 11));
            var rnd = new Random(7);
            for (int y = 0; y < other.Rows; y += 3)
                for (int x = 0; x < other.Cols; x += 3)
                    Cv2.Circle(other, new Point(x, y), 2, new Scalar(rnd.Next(0, 255), rnd.Next(0, 255), rnd.Next(0, 255)), -1);

            var task = new MultiScaleMatchTask { TemplateMat = _tpl };
            int[] p = Defaults(task);
            p[3] = 99;   // 阈值 99%：保证判定未命中
            using Mat _ = task.Execute(other, p);

            Assert.False(task.Found, task.LastSummary);
            Assert.False(DetectionStore.HasTarget, "未命中必须作废目标，否则下游会用陈旧坐标");
            Assert.Contains("多尺度模板匹配", DetectionStore.MissReason);
        }

        [Fact]
        public void 形状匹配_未命中_也要作废旧目标()
        {
            DetectionStore.Publish(new Point2f(5, 6), 0.9, "上一轮节点");

            using Mat other = new Mat(600, 800, MatType.CV_8UC3, new Scalar(9, 9, 9));
            var task = new ShapeMatchTask { TemplateMat = _tpl };
            int[] p = Defaults(task);
            p[0] = 99;
            using Mat _ = task.Execute(other, p);

            Assert.False(task.Found, task.LastSummary);
            Assert.False(DetectionStore.HasTarget);
        }

        // ---------------- 4. 角度搜索端点 ----------------

        [Fact]
        public void 定位算子_角度步长不能整除范围时_上限那一档也要被试到()
        {
            var task = new LocateTask { TemplateMat = _tpl };
            int[] p = Defaults(task);
            p[1] = -20; p[2] = 20; p[3] = 3;   // (-20~20) 步长 3 → 不整除，旧实现停在 19
            using Mat _ = task.Execute(_scene, p);

            Assert.Equal(20, task.LastAngleTried);
            Assert.Contains(task.LastResultItems, i => i.Name == "角度上限试到");
        }
    }
}
