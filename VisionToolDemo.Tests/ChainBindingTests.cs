using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 参数绑定（下游参数 ← 上游结果项）。
    ///
    /// 这层最容易出的错不是"算错了"，而是**出错时还在跑**：上游没跑成功、结果项改名、
    /// 结果项是文字（"OK"），如果程序照旧拿手填值执行，良率就是假的。所以下面一半用例
    /// 都是"必须阻断"的反向用例。
    /// </summary>
    public class ChainBindingTests
    {
        private static ChainStepResult Step(params (string Name, string Value)[] items)
        {
            var r = new ChainStepResult { OpName = "up", Ok = true };
            foreach (var (n, v) in items) r.Results.Add(new ResultItem(n, v, "", ResultState.Info));
            return r;
        }

        [Fact]
        public void 绑定的值写进指定槽位_其它槽位不动()
        {
            var done = new List<ChainStepResult> { Step(("中心X", "321.6")) };
            int[] values = { 77, 0 };

            string err = OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 1, SourceStep = 0, Key = "中心X" } },
                done, 1, values, out int applied, out string note);

            Assert.Null(err);
            Assert.Equal(1, applied);
            Assert.Equal(322, values[1]);   // 321.6 → 322（远离零取整，不截断）
            Assert.Equal(77, values[0]);    // 没绑的参数保持手填值
            Assert.Contains("中心X", note);
        }

        [Fact]
        public void 换算系数与偏移按_结果乘系数加偏移_生效()
        {
            var done = new List<ChainStepResult> { Step(("直径", "100")) };
            int[] values = { 0 };

            string err = OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 0, SourceStep = 0, Key = "直径", Scale = 0.01, Offset = 0.5 } },
                done, 1, values, out _, out _);

            Assert.Null(err);
            Assert.Equal(2, values[0]);     // 100×0.01+0.5 = 1.5 → 2
        }

        [Fact]
        public void 换算结果超出int范围时夹到边界而不是溢出()
        {
            var done = new List<ChainStepResult> { Step(("值", "1e12")) };
            int[] values = { 0 };

            Assert.Null(OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 0, SourceStep = 0, Key = "值" } },
                done, 1, values, out _, out _));
            Assert.Equal(int.MaxValue, values[0]);
        }

        [Fact]
        public void 引用本步或之后的步骤_必须报错()
        {
            var done = new List<ChainStepResult> { Step(("中心X", "10")), Step(("中心X", "10")) };
            int[] values = { 0 };

            string err = OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 0, SourceStep = 1, Key = "中心X" } },
                done, 1, values, out int applied, out _);

            Assert.NotNull(err);
            Assert.Contains("只能引用本步之前的步骤", err);
            Assert.Equal(0, applied);
            Assert.Equal(0, values[0]);     // 没写进去
        }

        [Fact]
        public void 上游这一步没跑成功_必须报错而不是拿手填值跑()
        {
            var done = new List<ChainStepResult> { new ChainStepResult { OpName = "up", Ok = false } };
            int[] values = { 42 };

            string err = OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 0, SourceStep = 0, Key = "中心X" } },
                done, 1, values, out _, out _);

            Assert.NotNull(err);
            Assert.Contains("失败", err);
            Assert.Equal(42, values[0]);
        }

        [Fact]
        public void 结果项不存在_报错要带上可选项()
        {
            var done = new List<ChainStepResult> { Step(("中心X", "10"), ("中心Y", "20")) };
            int[] values = { 0 };

            string err = OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 0, SourceStep = 0, Key = "中心Z" } },
                done, 1, values, out _, out _);

            Assert.NotNull(err);
            Assert.Contains("中心Z", err);
            Assert.Contains("中心X", err);       // 现场要能直接照着改
            Assert.Contains("中心Y", err);
        }

        [Fact]
        public void 结果项是文字不是数字_必须报错并说出原值()
        {
            var done = new List<ChainStepResult> { Step(("判定", "OK")) };
            int[] values = { 0 };

            string err = OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 0, SourceStep = 0, Key = "判定" } },
                done, 1, values, out _, out _);

            Assert.NotNull(err);
            Assert.Contains("不是数字", err);
            Assert.Contains("OK", err);
        }

        [Fact]
        public void 参数下标越界与空结果项名_都必须报错()
        {
            var done = new List<ChainStepResult> { Step(("中心X", "10")) };

            Assert.Contains("越界", OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 9, SourceStep = 0, Key = "中心X" } },
                done, 1, new[] { 0 }, out _, out _));

            Assert.Contains("没有指定结果项", OperatorChain.ApplyBindings(
                new List<ChainBinding> { new ChainBinding { Param = 0, SourceStep = 0, Key = "  " } },
                done, 1, new[] { 0 }, out _, out _));
        }

        [Fact]
        public void 没有绑定时一切照旧_返回null且不改数组()
        {
            int[] values = { 7 };
            Assert.Null(OperatorChain.ApplyBindings(null, new List<ChainStepResult>(), 1, values, out int n, out _));
            Assert.Equal(0, n);
            Assert.Equal(7, values[0]);
        }

        [Fact]
        public void 链文件往返保留绑定()
        {
            var chain = new List<ChainStepData>
            {
                new ChainStepData { OpName = "灰度转换", Values = new[] { 0 } },
                new ChainStepData
                {
                    OpName = "灰度转换",
                    Values = new[] { 0 },
                    Bindings = new List<ChainBinding>
                    {
                        new ChainBinding { Param = 0, SourceStep = 0, Key = "中心X", Scale = 0.5, Offset = 2 },
                    },
                },
            };

            var back = OperatorChain.FromJson(OperatorChain.ToJson(chain));

            Assert.Equal(2, back.Count);
            Assert.Null(back[0].Bindings);                       // 没绑定不写空数组
            Assert.Single(back[1].Bindings);
            Assert.Equal(0, back[1].Bindings[0].SourceStep);
            Assert.Equal("中心X", back[1].Bindings[0].Key);
            Assert.Equal(0.5, back[1].Bindings[0].Scale, 6);
            Assert.Equal(2.0, back[1].Bindings[0].Offset, 6);
        }

        [Fact]
        public void 旧链文件没有绑定字段_读进来是空绑定()
        {
            string json = "[{\"OpName\":\"灰度转换\",\"Values\":[0],\"TemplatePngBase64\":\"\"}]";
            var back = OperatorChain.FromJson(json);

            Assert.Single(back);
            Assert.Null(back[0].Bindings);   // 兼容：老文件不需要改一行就能继续用
        }

        [Fact]
        public void 端到端_第二步的参数由上游结果驱动()
        {
            using var img = new Mat(48, 48, MatType.CV_8UC3, Scalar.All(90));

            // 上游算子现场挑：不需要模板/文本参数、单步能跑通、结果里至少有一个能当数字用的项。
            // 写死算子名会被"结果项改名"打个措手不及，这里按能力挑。
            ChainStepData up = null;
            string key = null;
            foreach (string name in VisionTaskRegistry.GetVisionToolNames().Take(40))
            {
                IVisionTask t = VisionTaskRegistry.GetTask(name);
                if (t == null || t.ParamDescriptions == null || t.ParamDescriptions.Length == 0) continue;
                if (AutomationSupport.NeedsTemplate(t) || t is IStringParamTask) continue;
                try
                {
                    int[] vals = t.ParamDescriptions.Select(p => p.DefaultValue).ToArray();
                    using Mat o = t.Execute(img, (int[])vals.Clone());
                    var items = OperatorChain.CollectResults(t, o, img);
                    string k = items
                        .Where(i => double.TryParse((i.Value ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                        .Select(i => (i.Name ?? "").Trim())
                        .FirstOrDefault(x => x.Length > 0);
                    if (string.IsNullOrEmpty(k)) continue;
                    up = new ChainStepData { OpName = name, Values = vals };
                    key = k;
                    break;
                }
                catch { /* 这个算子要模型/要更多前置，换下一个 */ }
            }
            Assert.True(up != null, "没找到能给出数值结果项的算子，端到端用例无法进行");

            var chain = new List<ChainStepData>
            {
                up,
                new ChainStepData
                {
                    OpName = up.OpName,
                    Values = (int[])up.Values.Clone(),
                    Bindings = new List<ChainBinding>
                    {
                        new ChainBinding { Param = 0, SourceStep = 0, Key = key },
                    },
                },
            };

            Mat last = OperatorChain.Run(chain, img, out List<ChainStepResult> results, out string error);

            try
            {
                Assert.Null(error);
                Assert.Equal(2, results.Count);
                Assert.True(results[0].Ok && results[1].Ok);
                // 第二步的摘要里必须留下"这个参数是上游传进来的"的痕迹，否则现场无法确认绑定真的生效
                Assert.Contains("由上游传入", results[1].Summary);
            }
            finally { last?.Dispose(); }
        }

        [Fact]
        public void 端到端_绑定失败必须阻断该步_不留假结果()
        {
            using var img = new Mat(32, 32, MatType.CV_8UC3, Scalar.All(50));
            string op = VisionTaskRegistry.GetVisionToolNames().First(n => !n.Contains("模板"));  // 随便一个不需要模板的
            IVisionTask probe = VisionTaskRegistry.GetTask(op);
            int[] vals = probe.ParamDescriptions.Select(p => p.DefaultValue).ToArray();

            var chain = new List<ChainStepData>
            {
                new ChainStepData { OpName = op, Values = (int[])vals.Clone() },
                new ChainStepData
                {
                    OpName = op,
                    Values = (int[])vals.Clone(),
                    Bindings = new List<ChainBinding>
                    {
                        new ChainBinding { Param = 0, SourceStep = 0, Key = "这个结果项根本不存在" },
                    },
                },
            };

            OperatorChain.Run(chain, img, out List<ChainStepResult> results, out string error);

            Assert.NotNull(error);
            Assert.Contains("参数绑定失败", error);
            Assert.Equal(2, results.Count);
            Assert.False(results[1].Ok);                       // 第二步被判失败
            Assert.Contains("参数绑定失败", results[1].Summary);
            Assert.Null(results[1].Output);                    // 没产出图 = 没有可用的假结果
        }
    }
}
