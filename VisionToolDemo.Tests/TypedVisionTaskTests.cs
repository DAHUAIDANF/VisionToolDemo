using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Params;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>三个槽位、默认值互不相同，用来验证"字段顺序 == 参数表顺序"。</summary>
    public sealed record SampleParams(int Kernel, int Threshold, int Mode) : ITaskParams;

    /// <summary>演示基类用法的最小算子：不读 int[]，只拿强类型参数。</summary>
    internal sealed class SampleTypedTask : TypedVisionTask<SampleParams>
    {
        public SampleParams Seen;
        public int Calls;

        public override string TaskName => "同型取样";
        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "核大小", Min = 3, Max = 31, DefaultValue = 5,
                                ForceOdd = true, DisplayFormat = "k:{0}", Tip = "必须为奇数" },
            new TaskParamDesc { ParamName = "阈值", Min = 0, Max = 255, DefaultValue = 128,
                                DisplayFormat = "t:{0}", Tip = "二值化阈值" },
            new TaskParamDesc { ParamName = "模式 0甲1乙", Min = 0, Max = 1, DefaultValue = 0,
                                DisplayFormat = "m:{0}", Tip = "两种模式的开关" },
        };

        protected override Mat ExecuteTyped(Mat srcMat, SampleParams p)
        {
            Seen = p;
            Calls++;
            return srcMat == null || srcMat.Empty() ? new Mat() : srcMat.Clone();
        }
    }

    public class TypedVisionTaskTests
    {
        [Fact(DisplayName = "基类转接：空数组走默认值，ExecuteTyped 拿到的是规范化后的参数")]
        public void Execute_EmptyValues_UsesDefaults()
        {
            var task = new SampleTypedTask();
            using var src = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(10));
            using Mat dst = task.Execute(src, null);

            Assert.Equal(1, task.Calls);
            Assert.NotNull(task.Seen);
            Assert.Equal(5, task.Seen.Kernel);
            Assert.Equal(128, task.Seen.Threshold);
            Assert.Equal(0, task.Seen.Mode);
        }

        [Fact(DisplayName = "基类转接：越界值被夹取、偶数核被取奇后才交给子类")]
        public void Execute_OutOfRange_ClampedBeforeChild()
        {
            var task = new SampleTypedTask();
            using var src = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(10));

            using Mat dst1 = task.Execute(src, new[] { 10, 9999, -3 });
            Assert.Equal(11, task.Seen.Kernel);      // 10 → 11（取奇）
            Assert.Equal(255, task.Seen.Threshold);  // 9999 → 255
            Assert.Equal(0, task.Seen.Mode);         // -3 → 0

            using Mat dst2 = task.Execute(src, new[] { 32, 0, 9 });
            Assert.Equal(31, task.Seen.Kernel);      // 32 → 夹到 31 且为奇数
            Assert.Equal(0, task.Seen.Threshold);
            Assert.Equal(1, task.Seen.Mode);
        }

        [Fact(DisplayName = "基类转接：老配方只存前两项时第三项按槽位默认值补齐")]
        public void Execute_ShortRecipe_Padded()
        {
            var task = new SampleTypedTask();
            using var src = new Mat(4, 4, MatType.CV_8UC1, Scalar.All(1));
            using Mat dst = task.Execute(src, new[] { 7, 60 });

            Assert.Equal(7, task.Seen.Kernel);
            Assert.Equal(60, task.Seen.Threshold);
            Assert.Equal(0, task.Seen.Mode);
        }

        [Fact(DisplayName = "基类转接：参数写回往返幂等（保存配方再打开语义不变）")]
        public void WriteRead_RoundTrip()
        {
            var task = new SampleTypedTask();
            int[] defaults = ParamCodec.DefaultValues(task);
            var p = ParamCodec.FromValues<SampleParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            var again = ParamCodec.FromValues<SampleParams>(task, ParamCodec.ToValues(task, p));
            Assert.Equal(p, again);
        }

        [Fact(DisplayName = "基类转接：record 字段数与参数表不符时立刻抛，而不是运行时错位读值")]
        public void Execute_WrongShape_Throws()
        {
            var bad = new BadShapeTypedTask();
            using var src = new Mat(4, 4, MatType.CV_8UC1, Scalar.All(1));
            var ex = Assert.Throws<System.InvalidOperationException>(() => bad.Execute(src, new[] { 1, 2 }));
            Assert.Contains("参数形状不符", ex.Message);
            Assert.Contains("同型取样错形状", ex.Message);
        }

        private sealed record TwoFieldParams(int A, int B) : ITaskParams;

        private sealed class BadShapeTypedTask : TypedVisionTask<TwoFieldParams>
        {
            public override string TaskName => "同型取样错形状";
            public override TaskParamDesc[] ParamDescriptions => new[]
            {
                new TaskParamDesc { ParamName = "甲", Min = 0, Max = 10, DefaultValue = 0, DisplayFormat = "{0}", Tip = "甲" },
                new TaskParamDesc { ParamName = "乙", Min = 0, Max = 10, DefaultValue = 0, DisplayFormat = "{0}", Tip = "乙" },
                new TaskParamDesc { ParamName = "丙", Min = 0, Max = 10, DefaultValue = 0, DisplayFormat = "{0}", Tip = "丙" },
            };

            protected override Mat ExecuteTyped(Mat srcMat, TwoFieldParams p) => new Mat();
        }
    }
}
