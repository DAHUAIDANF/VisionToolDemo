using System;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 圆拟合「圆度下限」= 良品分数线。
    ///
    /// 要锁住三件事：
    /// 1) 参数追加在末尾、默认 0 —— 已保存的旧链按 Values 下标取参，不能被顶位；
    /// 2) 默认 0 时行为与以前完全一致（圆度只报数、不下判定，不给假 OK）；
    /// 3) 设了分数线才真正判 NG，且旧链的短 Values 数组不会越界崩。
    /// </summary>
    public class CircleFitThresholdTests
    {
        /// <summary>白底黑椭圆：极性=1（暗为前景）时椭圆就是前景</summary>
        private static Mat EllipseImage(int axisW, int axisH)
        {
            var img = new Mat(200, 200, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Ellipse(img, new Point(100, 100), new OpenCvSharp.Size(axisW / 2, axisH / 2),
                0, 0, 360, Scalar.All(0), -1);
            return img;
        }

        [Fact]
        public void 圆度下限追加在参数末尾且默认不判()
        {
            var task = new CircleFitTask();
            var ps = task.ParamDescriptions;

            Assert.Equal(3, ps.Length);                       // 老的两个参数位置不动
            Assert.Equal("阈值", ps[0].ParamName);
            Assert.Equal("极性 0亮/1暗", ps[1].ParamName);
            Assert.Contains("圆度下限", ps[2].ParamName);
            Assert.Equal(0, ps[2].DefaultValue);             // 0=不判，旧链行为不变
        }

        [Fact]
        public void 不设分数线时圆度只报数不下判定()
        {
            using var img = EllipseImage(140, 70);           // 2:1 的椭圆，圆度≈50%
            var task = new CircleFitTask();

            task.Execute(img, new[] { 127, 1 });             // 旧链只有 2 个值

            Assert.True(task.FitOk);
            Assert.InRange(task.FitRoundness, 0.45, 0.55);

            var round = task.LastResultItems.First(i => i.Name == "圆度");
            Assert.Equal("—", round.StateText);              // 没分数线就只报数，不制造假 OK
            Assert.Contains("%", round.Unit);
        }

        [Fact]
        public void 设了分数线才判NG()
        {
            using var img = EllipseImage(140, 70);
            var task = new CircleFitTask();

            task.Execute(img, new[] { 127, 1, 90 });          // 圆度≈50% < 90%

            var round = task.LastResultItems.First(i => i.Name == "圆度");
            Assert.Equal("NG", round.StateText);
            Assert.Contains("<", task.LastSummary);
            Assert.Contains("下限90%", task.LastSummary.Replace(" ", ""));
        }

        [Fact]
        public void 正圆在分数线之上判OK()
        {
            using var img = EllipseImage(120, 120);          // 正圆，圆度≈100%
            var task = new CircleFitTask();

            task.Execute(img, new[] { 127, 1, 90 });

            Assert.True(task.FitRoundness > 0.9, "圆度=" + task.FitRoundness);
            var round = task.LastResultItems.First(i => i.Name == "圆度");
            Assert.Equal("OK", round.StateText);
        }

        [Fact]
        public void 未拟合出轮廓时不崩溃且不给圆度假值()
        {
            using var blank = new Mat(100, 100, MatType.CV_8UC3, Scalar.All(255));
            var task = new CircleFitTask();

            task.Execute(blank, new[] { 127, 1, 90 });

            Assert.False(task.FitOk);
            Assert.True(double.IsNaN(task.FitRoundness));
            Assert.Contains(task.LastResultItems, i => i.Name == "拟合成功" && i.StateText == "NG");
        }
    }
}
