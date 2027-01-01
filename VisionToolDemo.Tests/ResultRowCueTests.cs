using System.Collections.Generic;
using System.Linq;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// "点结果行 → 图上打十字线"的纯逻辑部分。
    ///
    /// 界面绘制没法在单测里验证，但**能不能定位**这件事是纯数据判断：
    /// 行必须挂着原始结果项、项必须带归一化坐标。这两条错了，界面画出来的
    /// 就是一条指向图角 (0,0) 的假十字线 —— 比不画更容易误导人。
    /// </summary>
    public class ResultRowCueTests
    {
        private static ChainStepResult Step(params ResultItem[] items) => new ChainStepResult
        {
            OpName = "某算子",
            Ms = 3,
            Ok = true,
            Results = items.ToList(),
        };

        [Fact]
        public void 带坐标的结果项_行上能拿到位置()
        {
            var withPos = R.At("中心横坐标", 28.0, 0.4375, 0.289, "px", 1);
            var rep = ResultReport.Build(new[] { Step(withPos) });

            var row = rep.Rows.Single();
            Assert.True(row.HasPos, "带归一化坐标的行必须能被定位");
            Assert.Equal(0.4375, row.Item.X, 6);
            Assert.Equal(0.289, row.Item.Y, 6);
        }

        [Fact]
        public void 没有坐标的结果项_不给定位()
        {
            var noPos = R.Num("匹配分数", 100.0, "%", 1, ResultState.Ok);
            var rep = ResultReport.Build(new[] { Step(noPos) });

            var row = rep.Rows.Single();
            Assert.False(row.HasPos, "没有坐标却给出定位 = 画一条假十字线");
            Assert.True(double.IsNaN(row.Item.X));
            Assert.True(double.IsNaN(row.Item.Y));
        }

        [Fact]
        public void 反射兜底出来的项_一律不带坐标()
        {
            var items = ResultProbe.Probe(new FakeWithFields());
            Assert.NotEmpty(items);
            Assert.All(items, i => Assert.True(double.IsNaN(i.X), "反射项没有真实的图像位置，不能带坐标"));
        }

        private sealed class FakeWithFields : IVisionTask
        {
            public string TaskName => "字段算子";
            public TaskParamDesc[] ParamDescriptions => System.Array.Empty<TaskParamDesc>();
            public OpenCvSharp.Mat Execute(OpenCvSharp.Mat srcMat, int[] paramValues) => srcMat;

            public double Angle = 12.5;
            public int Count = 3;
        }
    }
}
