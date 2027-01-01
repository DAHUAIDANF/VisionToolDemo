using System;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 形位公差算子的良品分数线（第四批）。
    ///
    /// 这批原来全部只报数：圆度 0.42mm、直线度 0.08mm 后面没有任何 OK/NG，
    /// 结果面板一排"—"，判不判全靠人看。现在统一在 GdtTaskBase 里判：
    /// 公差可填 px 或 µm（µm 需先填像素当量），都不填=不判，摘要与旧版逐字一致。
    ///
    /// 阈值一律取"本次实测值 ± 余量"，不写死数字：取样点的分布随 OpenCV 版本微调，
    /// 写死会变成在验证 OpenCV 而不是验证我们的判定口径。
    /// </summary>
    public class GdtToleranceTests
    {
        // ------------------------------------------------------------ 合图工具

        /// <summary>白底黑圆（暗前景，极性=1）</summary>
        private static Mat CircleImage(Point center, int r)
        {
            var img = new Mat(240, 240, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Circle(img, center, r, Scalar.All(0), -1, LineTypes.AntiAlias);
            return img;
        }

        /// <summary>白底一条横向细条（直线度的标准件）</summary>
        private static Mat BarImage()
        {
            var img = new Mat(160, 240, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Rectangle(img, new Rect(20, 75, 200, 6), Scalar.All(0), -1);
            return img;
        }

        /// <summary>白底黑矩形（平面度的标准件）</summary>
        private static Mat RectImage()
        {
            var img = new Mat(200, 240, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Rectangle(img, new Rect(40, 40, 160, 120), Scalar.All(0), -1);
            return img;
        }

        /// <summary>白底黑圆环：外圆 (100,100) r=45，内圆中心可偏移</summary>
        private static Mat RingImage(int innerDx)
        {
            var img = new Mat(220, 220, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Circle(img, new Point(110, 110), 45, Scalar.All(0), -1, LineTypes.AntiAlias);
            Cv2.Circle(img, new Point(110 + innerDx, 110), 15, Scalar.All(255), -1, LineTypes.AntiAlias);
            return img;
        }

        // ------------------------------------------------------------ 参数追加锁

        [Theory]
        [InlineData("roundness")]
        [InlineData("straightness")]
        [InlineData("flatness")]
        [InlineData("concentricity")]
        [InlineData("point2point")]
        public void 长度类公差参数追加在末尾且默认不判(string kind)
        {
            var ps = Params(kind);
            Assert.Equal("公差上限（像素）", ps[ps.Length - 2].ParamName);
            Assert.Equal("公差上限（微米）", ps[ps.Length - 1].ParamName);
            Assert.Equal(0, ps[ps.Length - 2].DefaultValue);
            Assert.Equal(0, ps[ps.Length - 1].DefaultValue);
            // 老参数位置不动：第一项仍是取样相关
            Assert.NotEqual("公差上限（像素）", ps[0].ParamName);
        }

        [Theory]
        [InlineData("angle3")]
        [InlineData("parallelperp")]
        public void 角度类公差参数单位是001度(string kind)
        {
            var ps = Params(kind);
            Assert.Equal("角度公差（0.01度）", ps[ps.Length - 1].ParamName);
            Assert.Equal(0, ps[ps.Length - 1].DefaultValue);
        }

        private static TaskParamDesc[] Params(string kind)
        {
            switch (kind)
            {
                case "roundness": return new RoundnessTask().ParamDescriptions;
                case "straightness": return new StraightnessTask().ParamDescriptions;
                case "flatness": return new FlatnessTask().ParamDescriptions;
                case "concentricity": return new ConcentricityTask().ParamDescriptions;
                case "point2point": return new PointToPointTask().ParamDescriptions;
                case "angle3": return new Angle3PointTask().ParamDescriptions;
                case "parallelperp": return new ParallelPerpTask().ParamDescriptions;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        // ------------------------------------------------------------ 圆度

        [Fact]
        public void 圆度按分数线判并保持旧链行为()
        {
            using var img = CircleImage(new Point(120, 120), 40);
            var task = new RoundnessTask();

            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0 });        // 旧链 7 个参数
            double v = task.RoundnessValue;
            Assert.InRange(v, 0.1, 6.0);                              // 抗锯齿圆：包容带几个像素
            Assert.Equal(ResultState.Info, task.TolState);
            Assert.DoesNotContain("≤", task.LastSummary);

            int tol = (int)Math.Ceiling(v) + 1;
            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0, tol, 0 });
            Assert.Equal(ResultState.Ok, task.TolState);
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "圆度").StateText);
            Assert.Contains("≤", task.LastSummary);

            // 椭圆：包容带 = 长半轴 - 短半轴 = 12px 左右，公差 2px 必 NG
            using var oval = new Mat(240, 240, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Ellipse(oval, new Point(120, 120), new Size(46, 34), 0, 0, 360, Scalar.All(0), -1, LineTypes.AntiAlias);
            task.Execute(oval, new[] { 0, 127, 1, 1, 1, 0, 0 });
            Assert.InRange(task.RoundnessValue, 5.0, 20.0);
            task.Execute(oval, new[] { 0, 127, 1, 1, 1, 0, 0, 2, 0 });
            Assert.Equal(ResultState.Ng, task.TolState);
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "圆度").StateText);
            Assert.Contains("NG", task.LastSummary);
        }

        [Fact]
        public void 圆度公差可按微米判并且没当量时明确不判()
        {
            using var img = CircleImage(new Point(120, 120), 40);
            var task = new RoundnessTask();
            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0 });
            double vPx = task.RoundnessValue;

            // 当量 100µm/px：圆度 ~2px ≈ 0.2mm。公差 50µm(=0.05mm=0.5px) 必 NG
            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 100, 0, 50 });
            Assert.Equal(ResultState.Ng, task.TolState);
            Assert.Equal("mm", task.LastResultItems.First(i => i.Name == "圆度").Unit);

            // 公差给足：0.5mm = 500µm → 5px，必 OK
            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 100, 0, 500 });
            Assert.Equal(ResultState.Ok, task.TolState);

            // 填了 µm 却没当量：不猜、不判，摘要要写清原因
            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0, 0, 500 });
            Assert.Equal(ResultState.Info, task.TolState);
            Assert.False(string.IsNullOrEmpty(task.TolNote));
            Assert.Contains("公差未判", task.LastSummary);
            Assert.True(vPx > 0);
        }

        // ------------------------------------------------------------ 直线度 / 平面度

        [Fact]
        public void 直线度按分数线判()
        {
            using var img = BarImage();
            var task = new StraightnessTask();
            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0 });
            double v = task.StraightnessValue;
            Assert.InRange(v, 0.5, 20.0);

            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0, (int)Math.Ceiling(v) + 1, 0 });
            Assert.Equal(ResultState.Ok, task.TolState);

            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0, Math.Max(1, (int)Math.Floor(v / 2)), 0 });
            Assert.Equal(ResultState.Ng, task.TolState);
            Assert.Contains("NG", task.LastSummary);
        }

        [Fact]
        public void 平面度按分数线判()
        {
            using var img = RectImage();
            var task = new FlatnessTask();
            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0 });
            double v = task.FlatnessValue;
            // 规整矩形的四条边都是直线，平面度应接近 0（这正是合格品的定义）
            Assert.InRange(v, 0.0, 2.0);
            Assert.Equal(ResultState.Info, task.TolState);

            task.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0, 2, 0 });
            Assert.Equal(ResultState.Ok, task.TolState);
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "平面度").StateText);

            // 圆：外接矩形的四条边各摊到一段圆弧，直线度必然超差
            using var round = CircleImage(new Point(120, 120), 40);
            task.Execute(round, new[] { 0, 127, 1, 1, 1, 0, 0 });
            Assert.True(task.FlatnessValue > 2.0, "圆弧边的平面度应显著大于 2px");
            task.Execute(round, new[] { 0, 127, 1, 1, 1, 0, 0, 2, 0 });
            Assert.Equal(ResultState.Ng, task.TolState);
        }

        // ------------------------------------------------------------ 同心度 / 点到点

        [Fact]
        public void 同心度按分数线判()
        {
            using var ring = RingImage(0);
            var task = new ConcentricityTask();
            task.Execute(ring, new[] { 127, 1, 90, 180, 0 });
            double offset = task.Offset;
            Assert.InRange(offset, 0.0, 2.0);                        // 同心环：偏心≈0

            task.Execute(ring, new[] { 127, 1, 90, 180, 0, 0, 0 });   // 旧链不越界
            Assert.Equal(ResultState.Info, task.TolState);

            task.Execute(ring, new[] { 127, 1, 90, 180, 0, 1, 0 });
            Assert.Equal(ResultState.Ok, task.TolState);

            // 内圆偏 8px：同心度必须超 1px 公差而判 NG
            using var off = RingImage(8);
            task.Execute(off, new[] { 127, 1, 90, 180, 0, 0, 0 });
            double realOffset = task.Offset;
            Assert.InRange(realOffset, 4.0, 14.0);
            task.Execute(off, new[] { 127, 1, 90, 180, 0, 1, 0 });
            Assert.Equal(ResultState.Ng, task.TolState);
        }

        [Fact]
        public void 点到点距离按分数线判且手动模式也判()
        {
            var task = new PointToPointTask();
            using var img = new Mat(100, 100, MatType.CV_8UC3, Scalar.All(255));

            // 手动两点：距离正好 50
            task.SetManualPoints(new GeometryFit.P2(10, 10), new GeometryFit.P2(40, 50));
            task.Execute(img, new[] { 127, 1, 0, 50, 0, 0 });
            Assert.Equal(50.0, task.Distance, 3);
            Assert.Equal(ResultState.Info, task.TolState);

            task.Execute(img, new[] { 127, 1, 0, 50, 0, 0, 60, 0 });
            Assert.Equal(ResultState.Ok, task.TolState);
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "距离").StateText);

            task.Execute(img, new[] { 127, 1, 0, 50, 0, 0, 40, 0 });
            Assert.Equal(ResultState.Ng, task.TolState);
            Assert.Contains("NG", task.LastSummary);
        }

        // ------------------------------------------------------------ 角度类

        [Fact]
        public void 三点角度按偏差判公差()
        {
            var task = new Angle3PointTask();
            using var img = new Mat(100, 100, MatType.CV_8UC3, Scalar.All(255));

            // 直角：偏差 0，任何非零公差都应 OK
            task.SetManualPoints(new GeometryFit.P2(10, 90), new GeometryFit.P2(60, 90),
                new GeometryFit.P2(10, 40));
            task.Execute(img, new[] { 127, 1, 0, 50, 0 });
            Assert.Equal(90.0, task.AngleDeg, 2);
            Assert.Equal(ResultState.Info, task.AngleTolState);

            task.Execute(img, new[] { 127, 1, 0, 50, 0, 20 });        // ±0.20°
            Assert.Equal(ResultState.Ok, task.AngleTolState);

            // 斜 10°：偏差 ~10°，±1° 公差必 NG
            double rad = 100.0 * Math.PI / 180.0;
            task.ClearManualPoints();
            task.SetManualPoints(new GeometryFit.P2(10, 90), new GeometryFit.P2(60, 90),
                new GeometryFit.P2(10 + 40 * Math.Cos(rad * (1 - 0.0)), 90 - 40 * Math.Sin(rad)));
            task.Execute(img, new[] { 127, 1, 0, 50, 0 });
            double dev = task.DeviationFrom90;
            Assert.InRange(dev, 5.0, 15.0);

            task.Execute(img, new[] { 127, 1, 0, 50, 0, 100 });       // ±1.00°
            Assert.Equal(ResultState.Ng, task.AngleTolState);
            Assert.Contains("NG", task.LastSummary);
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "与90偏差").StateText);
        }

        [Fact]
        public void 平行垂直度按偏差判公差()
        {
            var task = new ParallelPerpTask();
            using var img = new Mat(200, 200, MatType.CV_8UC3, Scalar.All(255));

            // 两条水平线：平行，偏差 0
            task.SetManualLines(new GeometryFit.P2(10, 40), new GeometryFit.P2(150, 40),
                new GeometryFit.P2(10, 120), new GeometryFit.P2(150, 120));
            task.Execute(img, new[] { 0, 0, 127, 0, 1, 2, 0, 0, 0 });
            Assert.InRange(Math.Abs(task.AngleDeviation), 0.0, 0.01);

            task.Execute(img, new[] { 0, 0, 127, 0, 1, 2, 0, 0, 0, 10 });
            Assert.Equal(ResultState.Ok, task.AngleTolState);

            // 第二条线抬 10°：偏差 10°，±0.5° 必 NG
            task.ClearManualLines();
            task.SetManualLines(new GeometryFit.P2(10, 40), new GeometryFit.P2(150, 40),
                new GeometryFit.P2(10, 120), new GeometryFit.P2(10 + 140 * Math.Cos(10 * Math.PI / 180.0),
                    120 - 140 * Math.Sin(10 * Math.PI / 180.0)));
            task.Execute(img, new[] { 0, 0, 127, 0, 1, 2, 0, 0, 0, 50 });
            Assert.Equal(ResultState.Ng, task.AngleTolState);
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "偏差").StateText);
        }

        // ------------------------------------------------------------ 结构化结果齐全

        [Fact]
        public void 形位公差算子的结构化结果都带中文项()
        {
            using var img = RectImage();
            var flat = new FlatnessTask();
            flat.Execute(img, new[] { 0, 127, 1, 1, 1, 0, 0, 5, 0 });
            var names = flat.LastResultItems.Select(i => i.Name).ToArray();
            Assert.Contains("平面度", names);
            Assert.Contains("宽", names);
            Assert.Contains("矩形度", names);
            // 公差不再单开一行"公差上限"，而是挂在实测行上（面板"公差/余量"两列）
            Assert.DoesNotContain("公差上限", names);
            var primary = flat.LastResultItems.First(i => i.Name == "平面度");
            Assert.StartsWith("≤", primary.LimitText);
            Assert.True(primary.MarginText.StartsWith("余") || primary.MarginText.StartsWith("超"));
            foreach (var item in flat.LastResultItems)
                Assert.DoesNotMatch("[A-Za-z]", item.Name);
        }

        [Fact]
        public void 椭圆拟合无结果时也给诊断项()
        {
            var task = new EllipseFitTask();
            var items = task.LastResultItems;                          // 未执行：EllipseCount=0
            Assert.Contains(items, i => i.Name == "椭圆个数" && i.Value == "0");
            Assert.DoesNotContain(items, i => i.Name == "拟合均方根");     // 没椭圆就别报 RMS
        }
    }
}
