using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 图像预处理算子的形态契约测试。
    ///
    /// 预处理算子（灰度/伽马/二值/形态学/模糊锐化/对比度/光照校正/锐化）是流水线里被复用最多的环节，
    /// 一旦它们"悄悄改了图像尺寸/通道"或"换个参数就崩"，后面所有定位与测量全跟着错。
    /// 这里固定四件事：
    ///   1) 尺寸契约：输出与输入同尺寸（预处理不该改变坐标参照系）；
    ///   2) 通道契约：输出只能是 1 或 3 通道（界面上只支持这两种四通道/16 位渲染）；
    ///   3) 像素契约：同图同参连跑两次，结果必须逐像素完全相同（产线重复性）；
    ///   4) 边界契约：每个参数的 Min 与 Max 各跑一次，不得抛异常。
    /// 纯色图与 1x1 极小图另测：这类图最容易触发除零/直方图越界/滤波核越界。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class ImageOperatorContractTests
    {
        private static IEnumerable<IVisionTask> Preprocessors()
        {
            yield return new GrayscaleTask();
            yield return new GammaCorrectionTask();
            yield return new ThresholdTask();
            yield return new MorphologyExTask();
            yield return new BlurSharpenTask();
            yield return new ContrastEnhanceTask();
            yield return new IlluminationTask();
            yield return new SharpenTask();
        }

        /// <summary>工业样图：暗底 + 亮块 + 圆 + 斜线 + 噪声（既要纹理，也要有多种灰度层次）</summary>
        private static Mat Scene()
        {
            var img = new Mat(200, 280, MatType.CV_8UC3, new Scalar(70, 75, 80));
            Cv2.Rectangle(img, new Rect(30, 30, 80, 60), new Scalar(210, 215, 220), -1);
            Cv2.Circle(img, new Point(200, 70), 28, new Scalar(30, 40, 200), -1, LineTypes.AntiAlias);
            Cv2.Line(img, new Point(15, 170), new Point(265, 150), new Scalar(240, 240, 240), 2, LineTypes.AntiAlias);
            var rnd = new Random(77);
            for (int i = 0; i < 260; i++)
                Cv2.Circle(img, new Point(rnd.Next(2, 278), rnd.Next(2, 198)), 1,
                    new Scalar(rnd.Next(256), rnd.Next(256), rnd.Next(256)), -1);
            return img;
        }

        private static int[] Defaults(IVisionTask t)
            => t.ParamDescriptions.Select(p => p.DefaultValue).ToArray();


        /// <summary>
        /// 逐像素最大绝对差（0 表示两图完全相同）。
        ///
        /// 不能用 Cv2.CountNonZero(diff)：那个函数只接受单通道图，对 3 通道 BGR 图会抛
        /// OpenCVException: cn == 1。预处理算子的输出多数是 3 通道，所以必须走 MinMaxLoc
        /// （它对多通道是合法的，返回跨通道极值）。
        /// </summary>
        private static double MaxAbsDiff(Mat a, Mat b)
        {
            Assert.Equal(a.Type(), b.Type());
            using Mat diff = new();
            Cv2.Absdiff(a, b, diff);
            Cv2.MinMaxLoc(diff, out _, out double maxVal, out _, out _);
            return maxVal;
        }

        public static IEnumerable<object[]> All()
            => Preprocessors().Select(t => new object[] { t.TaskName });

        private static IVisionTask Make(string name)
            => Preprocessors().First(t => t.TaskName == name);

        [Theory]
        [MemberData(nameof(All))]
        public void 预处理算子_输出尺寸与通道契约(string name)
        {
            using Mat scene = Scene();
            IVisionTask task = Make(name);
            using Mat output = task.Execute(scene, Defaults(task));

            Assert.False(output == null || output.Empty(), $"{name}: 默认参数下输出为空");
            Assert.Equal(scene.Rows, output.Rows);
            Assert.Equal(scene.Cols, output.Cols);
            Assert.True(output.Channels() == 1 || output.Channels() == 3, $"{name}: 输出 {output.Channels()} 通道，只支持 1/3");
        }

        [Theory]
        [MemberData(nameof(All))]
        public void 预处理算子_同图同参连跑两次结果逐像素一致(string name)
        {
            using Mat scene = Scene();
            IVisionTask task = Make(name);
            int[] p = Defaults(task);

            using Mat a = task.Execute(scene, p);
            using Mat b = task.Execute(scene, p);

            using Mat diff = new();
            Assert.Equal(a.Type(), b.Type());
            Cv2.Absdiff(a, b, diff);
            Assert.True(MaxAbsDiff(a, b) == 0, $"{name}: 两次执行结果不一致（重复性不满足）");
        }

        [Theory]
        [MemberData(nameof(All))]
        public void 预处理算子_输入图不被改写(string name)
        {
            using Mat scene = Scene();
            using Mat refCopy = scene.Clone();

            IVisionTask task = Make(name);
            using Mat _ = task.Execute(scene, Defaults(task));

Assert.True(MaxAbsDiff(scene, refCopy) == 0, $"{name}: 改写了输入图（上下游会互相踩）");
        }

        [Theory]
        [MemberData(nameof(All))]
        public void 预处理算子_参数取到上下限也不得抛异常(string name)
        {
            using Mat scene = Scene();
            IVisionTask task = Make(name);
            var defs = task.ParamDescriptions;

            for (int i = 0; i < defs.Length; i++)
            {
                if (defs[i].TextDefault != null) continue;   // 文本槽不进 int 参数，跳过

                foreach (int v in new[] { defs[i].Min, defs[i].Max })
                {
                    int[] p = Defaults(task);
                    p[i] = v;
                    using Mat output = task.Execute(scene, p);
                    Assert.False(output == null || output.Empty(),
                        $"{name}: 参数「{defs[i].ParamName}」取 {v} 时输出为空");
                    Assert.Equal(scene.Rows, output.Rows);
                }
            }
        }

        [Theory]
        [MemberData(nameof(All))]
        public void 预处理算子_纯色图与极小图不崩(string name)
        {
            using var flat = new Mat(64, 64, MatType.CV_8UC3, new Scalar(128, 128, 128));
            using var tiny = new Mat(1, 1, MatType.CV_8UC3, new Scalar(0, 0, 0));
            using var gray = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(200));

            IVisionTask task = Make(name);
            int[] p = Defaults(task);

            foreach (Mat m in new[] { flat, tiny, gray })
            {
                using Mat output = task.Execute(m, p);
                Assert.False(output == null, $"{name}: 输入 {m.Rows}x{m.Cols}/{m.Channels()} 通道时返回 null");
                if (!output.Empty())
                    Assert.Equal(m.Rows, output.Rows);
            }
        }
    }
}
