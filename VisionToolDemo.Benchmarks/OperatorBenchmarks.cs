using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Jobs;
using OpenCvSharp;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Benchmarks
{
    /// <summary>
    /// 核心算子的耗时基准（约定：1920×1080 灰阶，模拟产线 500 万像素级相机的常见尺寸）。
    ///
    /// 为什么要先有基准再谈优化：本项目历史上出现过两类"说不清"的问题 ——
    ///   · 有人说"换了 XX 之后快了"，但没有人量过；
    ///   · 有人为了"稳"把某步核加大，节拍从 40ms 掉到 120ms，没人发现。
    /// 基准的作用是把"哪一步占了多少毫秒"变成可复现的数字：同一张图、同一组默认参数，
    /// 谁改了什么，跑一遍就知道有没有把节拍拖下去。
    ///
    /// 参数一律取算子自己声明的**默认值**（TaskParamDesc.DefaultValue），不在基准里硬编码 int[]：
    /// 参数含义改了，基准自动跟着走，不会出现"基准还在测两年前那组参数"。
    ///
    /// 跑法（必须是 Windows，WPF/WindowsDesktop 运行时）：
    ///   dotnet run --project VisionToolDemo.Benchmarks -c Release -- --filter *
    ///   dotnet run --project VisionToolDemo.Benchmarks -c Release -- --filter *Template*
    /// 产物在 VisionToolDemo.Benchmarks/bin/Release/net8.0-windows/BenchmarkDotNet.Artifacts\
    /// </summary>
    [SimpleJob(RuntimeMoniker.Net80, warmupCount: 2, iterationCount: 5)]
    [MemoryDiagnoser]
    [MarkdownExporter]
    public class OperatorBenchmarks
    {
        private Mat _gray;      // 1920×1080 单通道（最常用）
        private Mat _color;     // 1920×1080 三通道（彩色算子用）
        private Mat _template;  // 280×200 模板（从 _gray 里裁，保证一定能对上）

        private IVisionTask _templateMatch;
        private IVisionTask _threshold;
        private IVisionTask _blur;
        private IVisionTask _morph;
        private IVisionTask _blob;
        private IVisionTask _caliper;

        private int[] _templateArgs;
        private int[] _thresholdArgs;
        private int[] _blurArgs;
        private int[] _morphArgs;
        private int[] _blobArgs;
        private int[] _caliperArgs;

        [GlobalSetup]
        public void Setup()
        {
            // 固定随机种子：基准必须可复现，否则"这次比上次慢 5ms"没法判断是代码还是图变了
            _gray = new Mat(1080, 1920, MatType.CV_8UC1);
            // 用自带种子的 RNG 填噪声（不用 Cv2.Randu 的全局种子：全局种子在并行基准里会互相干扰，
            // 出现"同一份代码两次跑出来的图不一样"，基准数字就失去可比性）
            var rng = new RNG(20270102UL);
            rng.Fill(_gray, DistributionType.Uniform, 60, 200);

            // 造一点"产品特征"：矩形本体 + 两个圆孔 + 一条亮边，避免整幅纯噪声（那是不是产线场景）
            Cv2.Rectangle(_gray, new Rect(600, 380, 320, 240), Scalar.All(235), -1);
            Cv2.Circle(_gray, new Point(690, 470), 34, Scalar.All(80), -1);
            Cv2.Circle(_gray, new Point(830, 470), 34, Scalar.All(80), -1);
            Cv2.Line(_gray, new Point(600, 620), new Point(920, 620), Scalar.All(250), 3);

            _template = new Mat(_gray, new Rect(590, 370, 340, 260)).Clone();

            _color = new Mat();
            Cv2.CvtColor(_gray, _color, ColorConversionCodes.GRAY2BGR);

            _templateMatch = VisionTaskRegistry.CreateTask("模板匹配");
            if (_templateMatch is VisionToolDemo.Vision.Tasks.TemplateMatchTask tm)
                tm.TemplateMat = _template;      // 模板必须真的给：没模板时算子直接返回原图，测出来是 0ms 假数据

            _threshold = VisionTaskRegistry.CreateTask("二值化");
            _blur = VisionTaskRegistry.CreateTask("高斯模糊");
            _morph = VisionTaskRegistry.CreateTask("形态学操作");
            _blob = VisionTaskRegistry.CreateTask("斑点检测");
            _caliper = VisionTaskRegistry.CreateTask("直线卡尺");

            _templateArgs = Defaults(_templateMatch);
            _thresholdArgs = Defaults(_threshold);
            _blurArgs = Defaults(_blur);
            _morphArgs = Defaults(_morph);
            _blobArgs = Defaults(_blob);
            _caliperArgs = Defaults(_caliper);
        }

        /// <summary>取算子自己声明的默认参数（与界面第一次选中该算子时的滑动条位置一致）</summary>
        private static int[] Defaults(IVisionTask task) =>
            task.ParamDescriptions.Select(p => p.DefaultValue).ToArray();

        [GlobalCleanup]
        public void Cleanup()
        {
            _gray?.Dispose();
            _color?.Dispose();
            _template?.Dispose();
        }

        // ==================== 定位类（最贵的一步，通常是节拍大头）====================

        [Benchmark(Baseline = true, Description = "模板匹配 1920×1080 / 模板 340×260")]
        public void TemplateMatch()
        {
            using Mat output = _templateMatch.Execute(_gray, _templateArgs);
        }

        // ==================== 预处理类（便宜，但会被链上叠好几次）====================

        [Benchmark(Description = "二值化 1920×1080")]
        public void Threshold()
        {
            using Mat output = _threshold.Execute(_gray, _thresholdArgs);
        }

        [Benchmark(Description = "高斯模糊 1920×1080")]
        public void GaussianBlur()
        {
            using Mat output = _blur.Execute(_gray, _blurArgs);
        }

        [Benchmark(Description = "形态学操作 1920×1080")]
        public void Morphology()
        {
            using Mat output = _morph.Execute(_gray, _morphArgs);
        }

        // ==================== 测量类 ====================

        [Benchmark(Description = "斑点检测 1920×1080")]
        public void Blob()
        {
            using Mat output = _blob.Execute(_gray, _blobArgs);
        }

        [Benchmark(Description = "直线卡尺 1920×1080")]
        public void Caliper()
        {
            using Mat output = _caliper.Execute(_gray, _caliperArgs);
        }

        // ==================== 典型链（真实节拍口径）====================

        /// <summary>
        /// 一条最常见的预处理链：灰度 → 高斯 → 二值化 → 形态学 → 斑点检测。
        /// 单步基准看不出"链起来到底多少毫秒"，而产线节拍是按整链算的。
        /// </summary>
        [Benchmark(Description = "典型 5 步链（灰度→高斯→二值化→形态学→斑点）")]
        public void TypicalChain()
        {
            using Mat step1 = VisionTaskRegistry.CreateTask("灰度转换").Execute(_color, Array.Empty<int>());
            using Mat step2 = _blur.Execute(step1, _blurArgs);
            using Mat step3 = _threshold.Execute(step2, _thresholdArgs);
            using Mat step4 = _morph.Execute(step3, _morphArgs);
            using Mat step5 = _blob.Execute(step4, _blobArgs);
        }
    }
}
