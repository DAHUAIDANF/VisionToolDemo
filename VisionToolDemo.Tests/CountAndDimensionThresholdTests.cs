using System;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 计数类（斑点数）/ 占比类（ΔE 匹配率）/ 尺寸类（卡尺边缘距离）的良品分数线。
    ///
    /// 这一批原来是"检出即 OK"：斑点数 1 个、匹配率 0.3%、尺寸差 50px 全都判绿。
    /// 锁三件事：参数追加在末尾且默认 0=不判、默认时行为与旧版一致、设了分数线才真正判 NG。
    /// 判定阈值一律取"实测值 ± 余量"，不写死数字 —— 检测器内部参数会随 OpenCV 版本微调，
    /// 写死会让测试变成"验证 OpenCV 而不是验证我们的判定逻辑"。
    /// </summary>
    public class CountAndDimensionThresholdTests
    {
        // ============================== 斑点检测 ==============================

        /// <summary>白底 + n 个黑色实心圆（极性=1 时是暗斑）</summary>
        private static Mat DotImage(int n)
        {
            var img = new Mat(160, 240, MatType.CV_8UC3, Scalar.All(255));
            for (int i = 0; i < n; i++)
            {
                int x = 30 + (i % 6) * 36;
                int y = 40 + (i / 6) * 60;
                Cv2.Circle(img, new Point(x, y), 9, Scalar.All(0), -1, LineTypes.AntiAlias);
            }
            return img;
        }

        [Fact]
        public void 斑点数上下限追加在参数末尾且默认不判()
        {
            var ps = new BlobDetectTask().ParamDescriptions;

            Assert.Equal(6, ps.Length);
            Assert.Equal("最小半径", ps[0].ParamName);        // 老的四项位置不动
            Assert.Equal("检测阈值", ps[3].ParamName);
            Assert.Equal("个数下限", ps[4].ParamName);
            Assert.Equal("个数上限", ps[5].ParamName);
            Assert.Equal(0, ps[4].DefaultValue);
            Assert.Equal(0, ps[5].DefaultValue);
        }

        [Fact]
        public void 斑点数旧链不越界且维持旧口径()
        {
            using var img = DotImage(4);
            var task = new BlobDetectTask();

            // 旧流水线只存了 4 个参数
            task.Execute(img, new[] { 2, 30, 1, 10 });

            Assert.Equal(0, task.BlobMin);
            Assert.Equal(0, task.BlobMax);
            Assert.True(task.BlobCount > 0, "合成图上应检出斑点");
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "斑点数").StateText);
        }

        [Fact]
        public void 斑点数按上下限判NG()
        {
            using var img = DotImage(4);
            var task = new BlobDetectTask();

            task.Execute(img, new[] { 2, 30, 1, 10 });
            int n = task.BlobCount;
            Assert.InRange(n, 1, 12);

            // 下限比实测多 1：缺件必须 NG
            task.Execute(img, new[] { 2, 30, 1, 10, n + 1, 0 });
            Assert.Equal(n + 1, task.BlobMin);
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "斑点数").StateText);
            Assert.Contains("NG", task.LastSummary);

            // 上限比实测少 1：多料必须 NG
            task.Execute(img, new[] { 2, 30, 1, 10, 0, n - 1 });
            Assert.Equal(n - 1, task.BlobMax);
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "斑点数").StateText);

            // 下限放在实测值上：同一张图必须 OK（分数线真的在起作用，不是恒 NG）
            task.Execute(img, new[] { 2, 30, 1, 10, n, 0 });
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "斑点数").StateText);
        }

        // ============================== 色差 ΔE ==============================

        /// <summary>上半红、下半蓝：取样取上半时匹配率应在 50% 附近</summary>
        private static Mat HalfRedHalfBlue()
        {
            var img = new Mat(200, 200, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Rectangle(img, new Rect(0, 0, 200, 100), new Scalar(0, 0, 255), -1);     // BGR: 红
            Cv2.Rectangle(img, new Rect(0, 100, 200, 100), new Scalar(255, 0, 0), -1);   // BGR: 蓝
            return img;
        }

        [Fact]
        public void 匹配率下限追加在参数末尾且默认不判()
        {
            var ps = new ColorDeltaETask().ParamDescriptions;

            Assert.Equal(7, ps.Length);
            Assert.Equal("取样中心横坐标（%）", ps[0].ParamName);      // 老的六项位置不动
            Assert.Equal("去噪核", ps[5].ParamName);
            Assert.Equal("匹配率下限%", ps[6].ParamName);
            Assert.Equal(0, ps[6].DefaultValue);
        }

        [Fact]
        public void 匹配率旧链不越界且维持旧口径()
        {
            using var img = HalfRedHalfBlue();
            var task = new ColorDeltaETask();

            // 旧流水线只存了 6 个参数；取样取上半（红）→ 匹配率约 50%
            task.Execute(img, new[] { 50, 25, 10, 80, 0, 0 });

            Assert.Equal(0, task.MatchMinPct);
            // MatchFraction 本身就是百分数：面板与摘要必须是同一个数（早先面板多乘 100 显示 5000%）
            Assert.InRange(task.MatchFraction, 30.0, 70.0);
            var item = task.LastResultItems.First(i => i.Name == "匹配率");
            Assert.Equal("OK", item.StateText);
            Assert.Equal(task.MatchFraction.ToString("F2", System.Globalization.CultureInfo.InvariantCulture), item.Value);
        }

        [Fact]
        public void 匹配率低于下限判NG()
        {
            using var img = HalfRedHalfBlue();
            var task = new ColorDeltaETask();
            task.Execute(img, new[] { 50, 25, 10, 80, 0, 0 });
            double pct = task.MatchFraction;                  // 已是百分数

            // 下限设成比实测高 10 个点：色偏/漏印必须 NG
            task.Execute(img, new[] { 50, 25, 10, 80, 0, 0, (int)Math.Ceiling(pct + 10) });
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "匹配率").StateText);
            Assert.Contains("NG", task.LastSummary);

            // 下限设成低于实测：同一张图必须 OK
            task.Execute(img, new[] { 50, 25, 10, 80, 0, 0, (int)Math.Floor(pct - 10) });
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "匹配率").StateText);
        }

        // ============================== 直线卡尺尺寸公差 ==============================

        /// <summary>白底中间一条 40px 宽的黑色竖带：卡尺水平穿过就是两条边缘</summary>
        private static Mat BandImage(int bandWidth)
        {
            var img = new Mat(160, 240, MatType.CV_8UC3, Scalar.All(255));
            int x0 = 120 - bandWidth / 2;
            Cv2.Rectangle(img, new Rect(x0, 0, bandWidth, 160), Scalar.All(0), -1);
            return img;
        }

        [Fact]
        public void 卡尺尺寸上下限追加在参数末尾且默认不判()
        {
            var ps = new CaliperTask().ParamDescriptions;

            Assert.Equal(5, ps.Length);
            Assert.Equal("边缘阈值", ps[0].ParamName);
            Assert.Equal("检测带宽", ps[1].ParamName);
            Assert.Equal("尺寸下限", ps[2].ParamName);
            Assert.Equal("尺寸上限", ps[3].ParamName);
            Assert.Equal("像素当量（微米）", ps[4].ParamName);
            Assert.Equal(0, ps[2].DefaultValue);
            Assert.Equal(0, ps[4].DefaultValue);
            Assert.Equal(0, ps[3].DefaultValue);
        }

        [Fact]
        public void 卡尺旧链不越界且边缘距离只报数()
        {
            using var img = BandImage(40);
            var task = new CaliperTask();
            task.SetCaliper(new Point(20, 80), new Point(220, 80));

            task.Execute(img, new[] { 30, 100 });             // 旧链只有 2 个参数

            Assert.Equal(0, task.SizeMin);
            Assert.Equal(0, task.SizeMax);
            Assert.InRange(task.EdgeDistance, 38.0, 42.0);    // 带宽 40px
            Assert.Equal("—", task.LastResultItems.First(i => i.Name == "边缘距离").StateText);
        }

        [Fact]
        public void 卡尺尺寸超出公差判NG()
        {
            using var img = BandImage(40);
            var task = new CaliperTask();
            task.SetCaliper(new Point(20, 80), new Point(220, 80));
            task.Execute(img, new[] { 30, 100 });
            double d = task.EdgeDistance;

            // 上下限夹住实测值 → OK
            int lo = (int)Math.Floor(d) - 5;
            int hi = (int)Math.Ceiling(d) + 5;
            task.Execute(img, new[] { 30, 100, lo, hi });
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "边缘距离").StateText);

            // 上限比实测小 5px → NG，摘要与图上都要写出来
            task.Execute(img, new[] { 30, 100, 0, (int)Math.Floor(d) - 5 });
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "边缘距离").StateText);
            Assert.Contains("NG", task.LastSummary);

            // 下限比实测大 5px → 也 NG
            task.Execute(img, new[] { 30, 100, (int)Math.Ceiling(d) + 5, 0 });
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "边缘距离").StateText);
        }

        [Fact]
        public void 卡尺没画卡尺时报表不出现判定项()
        {
            using var img = BandImage(40);
            var task = new CaliperTask();                     // 没 SetCaliper

            task.Execute(img, new[] { 30, 100, 10, 20 });

            var items = task.LastResultItems;
            Assert.False(task.HasCaliper);
            Assert.DoesNotContain(items, i => i.Name == "边缘距离");
            Assert.DoesNotContain(items, i => i.StateText == "OK");
        }

        [Fact]
        public void 卡尺像素当量把实测尺寸换算成毫米()
        {
            using var img = BandImage(40);
            var task = new CaliperTask();
            task.SetCaliper(new Point(20, 80), new Point(220, 80));

            // 不填当量：只报 px，不出现 mm 行
            task.Execute(img, new[] { 30, 100, 0, 0 });
            Assert.Equal(0, task.PixelUm);
            Assert.True(double.IsNaN(task.EdgeDistanceMm));
            Assert.DoesNotContain(task.LastResultItems, i => i.Name == "实测尺寸");

            // 200 µm/px：40px 的带 ≈ 8mm
            task.Execute(img, new[] { 30, 100, 0, 0, 200 });
            double px = task.EdgeDistance;
            Assert.Equal(200, task.PixelUm);
            Assert.Equal(px * 0.2, task.EdgeDistanceMm, 6);

            var mm = task.LastResultItems.First(i => i.Name == "实测尺寸");
            Assert.Equal("mm", mm.Unit);
            Assert.InRange(task.EdgeDistanceMm, 7.0, 9.0);   // 40px ± 抗锯齿

            // 设了公差：摘要里必须同时给出 px 与 mm，现场对图纸不用自己换算
            int lo = (int)Math.Floor(px) - 5;
            int hi = (int)Math.Ceiling(px) + 5;
            task.Execute(img, new[] { 30, 100, lo, hi, 200 });
            Assert.Contains("mm", task.LastSummary);
            Assert.Contains("OK", task.LastSummary);
            Assert.Equal("OK", task.LastResultItems.First(i => i.Name == "实测尺寸").StateText);
        }
    }
}
