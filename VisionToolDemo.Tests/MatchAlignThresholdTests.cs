using System;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 匹配/配准/圆测量这一批算子的"良品分数线"与结构化结果接线。
    ///
    /// 这一批原来共同的毛病是"算出来就给结论"：
    ///   · 图像配准算出位移就永远对齐，相机歪 30px 也照常成功；
    ///   · 亚像素圆只要拟合出一个圆就永远 OK，被遮挡的残缺圆也算合格；
    ///   · 形状/多尺度/特征点/深度相似度只有一句摘要，结果面板靠反射猜字段。
    ///
    /// 这里锁四件事：新参数一律追加在末尾且默认 0=不判、默认时行为与旧版完全一致、
    /// 设了分数线才真正判 NG、旧链的短 Values 数组不会越界崩。
    /// </summary>
    public class MatchAlignThresholdTests
    {
        // ============================== 公共素材 ==============================

        /// <summary>白底 + 几个黑色矩形（有直边和角点，形状匹配/特征点都能用）</summary>
        private static Mat SceneImage()
        {
            var img = new Mat(240, 320, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Rectangle(img, new Rect(60, 50, 80, 60), Scalar.All(0), -1);
            Cv2.Rectangle(img, new Rect(200, 150, 60, 40), Scalar.All(30), -1);
            Cv2.Circle(img, new Point(120, 190), 18, Scalar.All(60), -1);
            Cv2.Line(img, new Point(10, 220), new Point(300, 232), Scalar.All(0), 3);
            return img;
        }

        /// <summary>填充圆（作为"真正的圆"）</summary>
        private static Mat FilledCircle(int r)
        {
            var img = new Mat(200, 200, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Circle(img, new Point(100, 100), r, Scalar.All(0), -1, LineTypes.AntiAlias);
            return img;
        }

        /// <summary>填充方块（拟合圆会明显偏，用来验证误差分数线）</summary>
        private static Mat FilledSquare(int side)
        {
            var img = new Mat(200, 200, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Rectangle(img, new Rect(100 - side / 2, 100 - side / 2, side, side), Scalar.All(0), -1);
            return img;
        }

        // ============================== 图像配准 ==============================

        [Fact]
        public void 图像配准位移上限追加在参数末尾且默认不判()
        {
            var ps = new ImageAlignTask().ParamDescriptions;

            Assert.Equal(3, ps.Length);                         // 老的两个参数位置不动
            Assert.Equal("输出模式", ps[0].ParamName);
            Assert.Equal("绘制箭头", ps[1].ParamName);
            Assert.Equal("位移上限", ps[2].ParamName);
            Assert.Equal(0, ps[2].DefaultValue);                // 0=不判，旧链行为不变
        }

        [Fact]
        public void 图像配准算出已知平移并对超限判NG()
        {
            using var reference = SceneImage();
            using var moved = new Mat();
            // 把参考图整体右移 4px、下移 3px：合成位移 = 5px
            using (Mat m = Mat.FromPixelData(2, 3, MatType.CV_32F, new float[] { 1, 0, 4, 0, 1, 3 }))
                Cv2.WarpAffine(reference, moved, m, reference.Size(), InterpolationFlags.Cubic, BorderTypes.Replicate);

            var task = new ImageAlignTask { TemplateMat = reference };

            // 旧链只有 2 个参数：必须不越界，且"位移"只报数不下判定
            task.Execute(moved, new[] { 1, 0 });
            Assert.Equal(0, task.MaxShiftPx);
            Assert.InRange(Math.Abs(task.ShiftX), 3.0, 5.0);
            Assert.InRange(Math.Abs(task.ShiftY), 2.0, 4.0);
            Assert.InRange(task.ShiftMagnitude, 4.0, 6.5);

            var free = task.LastResultItems.First(i => i.Name == "位移");
            Assert.Equal("—", free.StateText);                  // 没分数线不制造假 OK

            // 上限 2px：本次 5px 位移必须判 NG，且摘要写明原因
            task.Execute(moved, new[] { 1, 0, 2 });
            Assert.Equal(2, task.MaxShiftPx);
            Assert.False(task.ShiftOk);

            var judged = task.LastResultItems.First(i => i.Name == "位移");
            Assert.Equal("NG", judged.StateText);
            Assert.Contains("NG", task.LastSummary);

            // 上限 10px：同一张图必须判 OK（分数线真的在起作用，不是恒 NG）
            task.Execute(moved, new[] { 1, 0, 10 });
            Assert.True(task.ShiftOk);
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "位移").StateText);
        }

        [Fact]
        public void 图像配准没有参考图时不下判定()
        {
            using var img = SceneImage();
            var task = new ImageAlignTask();

            task.Execute(img, new[] { 0, 1, 2 });               // 没设参考图

            Assert.True(double.IsNaN(task.ShiftX));
            var list = task.LastResultItems;
            Assert.Equal("—", list.First(i => i.Name == "位移").Value);
            Assert.DoesNotContain(list, i => i.StateText == "OK");
        }

        // ============================== 亚像素圆测量 ==============================

        [Fact]
        public void 亚像素圆误差上限追加在参数末尾且默认不判()
        {
            var ps = new SubPixelCircleTask().ParamDescriptions;

            Assert.Equal(4, ps.Length);
            Assert.Equal("二值化阈值", ps[0].ParamName);
            Assert.Equal("半径下限", ps[1].ParamName);
            Assert.Equal("半径上限", ps[2].ParamName);
            Assert.Equal("拟合误差上限", ps[3].ParamName);
            Assert.Equal(0, ps[3].DefaultValue);
        }

        [Fact]
        public void 亚像素圆好圆误差小设了上限仍OK()
        {
            using var img = FilledCircle(40);
            var task = new SubPixelCircleTask();

            // 旧链只有 3 个值：不越界，且只报数
            task.Execute(img, new[] { 127, 5, 0 });
            Assert.Equal(0, task.MaxFitErrorPct);
            Assert.True(task.Found);
            Assert.InRange(task.Radius, 38.0, 42.0);
            Assert.InRange(task.FitErrorPct, 0.0, 4.0);        // 真圆的 RMS 偏离很小
            Assert.Equal("—", task.LastResultItems.First(i => i.Name == "拟合误差").StateText);

            // 定 10% 分数线：真圆仍然合格
            task.Execute(img, new[] { 127, 5, 0, 10 });
            Assert.True(task.FitOk);
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "拟合误差").StateText);
        }

        [Fact]
        public void 亚像素圆方块拟合误差超标判NG()
        {
            using var img = FilledSquare(80);
            var task = new SubPixelCircleTask();

            task.Execute(img, new[] { 127, 5, 0, 5 });          // 5% 分数线

            Assert.True(task.Found);                            // 方块也能"拟合出一个圆"（这正是原问题）
            Assert.True(task.FitErrorPct > 5.0, "方块拟合圆的误差应明显超标，实测 " + task.FitErrorPct);
            Assert.False(task.FitOk);
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "拟合误差").StateText);
        }

        [Fact]
        public void 亚像素圆结果带圆心坐标供面板定位()
        {
            using var img = FilledCircle(30);
            var task = new SubPixelCircleTask();
            task.Execute(img, new[] { 127, 5, 0 });

            var cx = task.LastResultItems.First(i => i.Name == "圆心横坐标");
            var cy = task.LastResultItems.First(i => i.Name == "圆心纵坐标");

            Assert.InRange(cx.X, 0.0, 1.0);                     // 归一化坐标，界面直接乘宽度
            Assert.InRange(cy.Y, 0.0, 1.0);
            Assert.Equal(cx.X, cy.X, 6);                        // 同一位置，十字线才对得上
        }

        // ============================== 匹配类算子的结果接线 ==============================

        [Theory]
        [InlineData("形状匹配")]
        [InlineData("多尺度模板匹配")]
        [InlineData("特征点匹配定位")]
        public void 匹配类算子给出结构化结果且判定与命中一致(string op)
        {
            using var scene = SceneImage();
            using var tpl = new Mat(scene, new Rect(60, 50, 80, 60)).Clone();   // 直接取场景里的矩形当模板

            IVisionTask task = op switch
            {
                "形状匹配" => new ShapeMatchTask { TemplateMat = tpl },
                "多尺度模板匹配" => new MultiScaleMatchTask { TemplateMat = tpl },
                _ => new FeatureMatchTask { TemplateMat = tpl },
            };

            var ps = task.ParamDescriptions;
            task.Execute(scene, ps.Select(p => p.DefaultValue).ToArray());

            var items = OperatorChain.CollectResults(task, null, scene);

            Assert.NotEmpty(items);
            // 必须有一项承载"命中/未命中"的结论，且与算子的 Found 一致（不能出现"没命中但绿灯"）
            var verdict = items.FirstOrDefault(i => i.State != ResultState.Info);
            Assert.NotNull(verdict);
            bool found = task switch
            {
                ShapeMatchTask s => s.Found,
                MultiScaleMatchTask m => m.Found,
                FeatureMatchTask f => f.Found,
                _ => false,
            };
            Assert.Equal(found ? ResultState.Ok : ResultState.Ng, verdict!.State);
        }

        [Fact]
        public void 形状匹配未命中时也给出分数供排查()
        {
            using var scene = SceneImage();
            // 纯噪声模板：分数必然低于阈值，但"最高分是多少"必须还给现场
            using var noise = new Mat(40, 40, MatType.CV_8UC3, Scalar.All(255));
            var rnd = new Random(7);
            for (int y = 0; y < noise.Rows; y++)
                for (int x = 0; x < noise.Cols; x++)
                    noise.Set(y, x, new Vec3b((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)));

            var task = new ShapeMatchTask { TemplateMat = noise };
            task.Execute(scene, new[] { 90, 0, 5, 20, 1, 20, 250, 4 });

            var score = task.LastResultItems.First(i => i.Name == "匹配分数");
            Assert.NotEqual("—", score.Value);                  // 未命中也要有数
            Assert.Equal(task.Found ? "OK" : "NG", score.StateText);
        }

        [Fact]
        public void 深度相似度没加载模型时不给假OK()
        {
            using var img = SceneImage();
            var task = new DeepSimTask();                        // FeatureModelPath 为空

            task.Execute(img, new[] { 70, 0 });

            var items = task.LastResultItems;
            Assert.Equal("—", items.First(i => i.Name == "相似度").Value);
            Assert.DoesNotContain(items, i => i.StateText == "OK");
        }
    }
}
