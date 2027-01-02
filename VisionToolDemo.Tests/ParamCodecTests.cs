using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Params;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 参数编解码（P1 地基）的契约。
    ///
    /// 这层如果错了，后面 P2 的每个 record 都会"看着对、值错一位"，而这种错在生产上几乎不可发现：
    /// 算子照样出图、照样报 OK，只是阈值差了 10、核大小差了 2。所以这里钉的是编解码本身，
    /// 不是算法：往返必须**逐值相等**，夹取/取奇必须**只在越界时发生**。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class ParamCodecTests
    {
        /// <summary>假算子：覆盖四种槽位类型（数字 / 取奇 / 开关 / 文本），不依赖任何真实算法</summary>
        private sealed class FakeTask : IVisionTask
        {
            public string TaskName => "假算子";

            public TaskParamDesc[] ParamDescriptions => new[]
            {
                new TaskParamDesc
                {
                    ParamName = "阈值", Min = 0, Max = 255, DefaultValue = 127,
                    DisplayFormat = "阈值:{0}", Tip = "测试用",
                },
                new TaskParamDesc
                {
                    ParamName = "核大小", Min = 3, Max = 31, DefaultValue = 5, ForceOdd = true,
                    DisplayFormat = "核:{0}", Tip = "测试用（必须奇数）",
                },
                new TaskParamDesc
                {
                    ParamName = "启用 0否1是", Min = 0, Max = 1, DefaultValue = 1,
                    DisplayFormat = "启用:{0}", Tip = "测试用",
                },
                new TaskParamDesc
                {
                    ParamName = "说明文本", Min = 0, Max = 0, DefaultValue = 0,
                    DisplayFormat = "{0}", Tip = "测试用（文本槽位）", TextDefault = "",
                },
            };

            public Mat Execute(Mat srcMat, int[] paramValues) => srcMat?.Clone() ?? new Mat();
        }

        /// <summary>与假算子对应的强类型参数（字段顺序 = 槽位顺序）</summary>
        private sealed record FakeParams(int Threshold, int Kernel, bool Enabled, string Note) : ITaskParams;

        private static readonly FakeTask Task = new();

        // ==================== 基本往返 ====================

        [Fact(DisplayName = "编解码：record → int[] → record，四个字段逐值相同（含 bool 与文本）")]
        public void RoundTrip_Record()
        {
            var p = new FakeParams(200, 7, true, "工位3 定位");

            int[] values = ParamCodec.ToValues(Task, p);
            string[] texts = ParamCodec.ToTexts(Task, p);

            Assert.Equal(new[] { 200, 7, 1, 0 }, values);          // 文本槽位在 int[] 里必须是 0
            Assert.Null(texts[0]);
            Assert.Equal("工位3 定位", texts[3]);

            FakeParams back = ParamCodec.FromValues<FakeParams>(Task, values, texts);
            Assert.Equal(200, back.Threshold);
            Assert.Equal(7, back.Kernel);
            Assert.True(back.Enabled);
            Assert.Equal("工位3 定位", back.Note);
        }

        [Fact(DisplayName = "编解码：ArrayParams 原样穿过（不改值、不丢文本）")]
        public void RoundTrip_ArrayBag()
        {
            var bag = new ArrayParams(new[] { 12, 9, 0, 33 }, new[] { null, null, null, "位置A" });

            int[] values = ParamCodec.ToValues(Task, bag);
            Assert.Equal(new[] { 12, 9, 0, 0 }, values);            // 文本槽位归 0

            ArrayParams back = ParamCodec.FromValues<ArrayParams>(Task, values, bag.Texts);
            Assert.Equal(12, back.Values[0]);
            Assert.Equal("位置A", back.Texts[3]);
        }

        // ==================== 夹取与取奇 ====================

        [Theory(DisplayName = "夹取：越界值夹到 [Min,Max]，不报错但也不许原样传下去")]
        [InlineData(999, 255)]
        [InlineData(-40, 0)]
        [InlineData(127, 127)]
        public void Normalize_Clamp(int input, int expected)
        {
            var p = new FakeParams(input, 5, true, "");
            int[] values = ParamCodec.ToValues(Task, p);
            Assert.Equal(expected, values[0]);
        }

        [Theory(DisplayName = "取奇：ForceOdd 槽位偶数一律变奇数（+1 优先，越上限则 -1）")]
        [InlineData(4, 5)]
        [InlineData(6, 7)]
        [InlineData(30, 31)]
        [InlineData(31, 31)]
        [InlineData(3, 3)]
        [InlineData(1000, 31)]      // 先夹到上限 31，31 已是奇数
        public void Normalize_ForceOdd(int input, int expected)
        {
            var p = new FakeParams(127, input, true, "");
            int[] values = ParamCodec.ToValues(Task, p);
            Assert.Equal(expected, values[1]);
        }

        [Fact(DisplayName = "取奇：下限=max=1 时，偶数输入不会溢出到 2 或 0")]
        public void Normalize_ForceOdd_DegenerateRange()
        {
            var slots = new[]
            {
                new ParamSlot { Index = 0, Name = "核", Min = 1, Max = 1, ForceOdd = true, DefaultValue = 1 },
            };
            Assert.Equal(1, ParamCodec.Normalize(slots, new[] { 2 })[0]);
            Assert.Equal(1, ParamCodec.Normalize(slots, new[] { 0 })[0]);
        }

        // ==================== 形状与类型校验（开发期就该暴露）====================

        private sealed record ShortParams(int Threshold) : ITaskParams;

        [Fact(DisplayName = "形状校验：字段数少于槽位数 → 编解码直接抛异常（不静默补 0）")]
        public void ShapeMismatch_Throws()
        {
            var ex = Assert.Throws<InvalidOperationException>(
                () => ParamCodec.ToValues(Task, new ShortParams(1)));
            Assert.Contains("假算子", ex.Message);
            Assert.Contains("4", ex.Message);
        }

        [Fact(DisplayName = "形状校验：文本槽位用了 int → ValidateShape 报错（不会被当成数字）")]
        public void ValidateShape_TextSlotMustBeString()
        {
            string[] errors = ParamCodec.ValidateShape(Task, typeof(WrongTextParams));
            Assert.Contains(errors, e => e.Contains("说明文本") && e.Contains("string"));
        }

        private sealed record WrongTextParams(int Threshold, int Kernel, bool Enabled, int Note) : ITaskParams;

        /// <summary>double 字段落在"阈值"槽位（0~255）：验证非 int 数字类型也能正确转换</summary>
        private sealed record RatioParams(double Ratio, int Kernel, bool Enabled, string Note) : ITaskParams;

        [Fact(DisplayName = "编解码：double 字段按槽位转换，bool 用 0/1，文本走 string[]")]
        public void RoundTrip_OtherNumericTypes()
        {
            int[] values = ParamCodec.ToValues(Task, new RatioParams(300, 4, false, "x"));
            Assert.Equal(new[] { 255, 5, 0, 0 }, values);            // 300 夹到 255、4 取奇成 5、false→0

            RatioParams back = ParamCodec.FromValues<RatioParams>(Task, values, new[] { null, null, null, "x" });
            Assert.Equal(255.0, back.Ratio);
            Assert.Equal(5, back.Kernel);
            Assert.False(back.Enabled);
            Assert.Equal("x", back.Note);
        }

        [Fact(DisplayName = "形状校验：正确 record 零错误")]
        public void ValidateShape_Ok()
        {
            Assert.Empty(ParamCodec.ValidateShape(Task, typeof(FakeParams)));
        }

        [Fact(DisplayName = "布局：索引连续、名称非空、文本槽位唯一标记正确")]
        public void DescribeLayout_IsConsistent()
        {
            ParamSlot[] slots = ParamCodec.DescribeLayout(Task);
            Assert.Equal(4, slots.Length);
            for (int i = 0; i < slots.Length; i++)
            {
                Assert.Equal(i, slots[i].Index);
                Assert.False(string.IsNullOrWhiteSpace(slots[i].Name));
                Assert.False(string.IsNullOrWhiteSpace(slots[i].ToString()));
            }
            Assert.Equal(new[] { false, false, false, true }, slots.Select(s => s.IsText).ToArray());
            Assert.True(slots[1].ForceOdd);
        }

        // ==================== 全算子自检（199 个）====================

        [Fact(DisplayName = "全算子：默认值落在 [Min,Max] 内（越界说明算子自己的声明就错了）")]
        public void AllOperators_DefaultsWithinRange()
        {
            var bad = new List<string>();
            foreach (string name in VisionTaskRegistry.GetAllTaskNames())
            {
                IVisionTask task = VisionTaskRegistry.CreateTask(name);
                ParamSlot[] slots = ParamCodec.DescribeLayout(task);
                foreach (ParamSlot s in slots)
                {
                    if (s.IsText) continue;
                    if (s.DefaultValue < s.Min || s.DefaultValue > s.Max)
                        bad.Add($"{task.TaskName}.{s.Name}: 默认 {s.DefaultValue} 不在 [{s.Min},{s.Max}]");
                }
            }
            Assert.True(bad.Count == 0, "默认值越界：\n" + string.Join("\n", bad));
        }

        [Fact(DisplayName = "全算子：ArrayParams 往返逐值相等（codec 不改任何算子的参数口径）")]
        public void AllOperators_ArrayBagRoundTrip()
        {
            var bad = new List<string>();
            foreach (string name in VisionTaskRegistry.GetAllTaskNames())
            {
                IVisionTask task = VisionTaskRegistry.CreateTask(name);
                ParamSlot[] slots = ParamCodec.DescribeLayout(task);

                // 用默认值做样本（默认值本身合法，往返必须原样回来）
                int[] values = slots.Select(s => s.DefaultValue).ToArray();
                int[] once = ParamCodec.ToValues(task, new ArrayParams(values));
                ArrayParams back = ParamCodec.FromValues<ArrayParams>(task, once, null);
                int[] twice = ParamCodec.ToValues(task, back);

                if (!once.SequenceEqual(twice))
                    bad.Add($"{task.TaskName}: {string.Join(",", once)} != {string.Join(",", twice)}");
                if (once.Length != slots.Length)
                    bad.Add($"{task.TaskName}: 长度 {once.Length} != 槽位 {slots.Length}");
            }
            Assert.True(bad.Count == 0, "往返不一致：\n" + string.Join("\n", bad));
        }

        [Fact(DisplayName = "全算子：Normalize 之后 ForceOdd 槽位必为奇数、所有数字槽位都在范围内")]
        public void AllOperators_NormalizeKeepsInvariants()
        {
            var bad = new List<string>();
            foreach (string name in VisionTaskRegistry.GetAllTaskNames())
            {
                IVisionTask task = VisionTaskRegistry.CreateTask(name);
                ParamSlot[] slots = ParamCodec.DescribeLayout(task);

                // 故意给一组"越界 + 偶数"的坏值，看是否全部被纠正
                int[] hostile = slots.Select((s, i) => s.Max + 1000 + i).ToArray();
                int[] fixedUp = ParamCodec.ToValues(task, new ArrayParams(hostile));

                for (int i = 0; i < slots.Length; i++)
                {
                    if (slots[i].IsText) continue;
                    if (fixedUp[i] < slots[i].Min || fixedUp[i] > slots[i].Max)
                        bad.Add($"{task.TaskName}.{slots[i].Name}: {fixedUp[i]} 越界");
                    if (slots[i].ForceOdd && fixedUp[i] % 2 == 0)
                        bad.Add($"{task.TaskName}.{slots[i].Name}: {fixedUp[i]} 不是奇数");
                }
            }
            Assert.True(bad.Count == 0, "纠正失败：\n" + string.Join("\n", bad));
        }
    }
}
