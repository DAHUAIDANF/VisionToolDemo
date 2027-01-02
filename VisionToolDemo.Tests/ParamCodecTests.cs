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
        // ===== P2 样板：已迁移的两个真实算子，形状必须与 record 严格一致 =====
        // 字段顺序（语义）靠人工逐行核对槽位名，这里能机器钉住的是：字段个数、字段类型、
        // 默认值往返幂等、以及"老配方短数组按槽位默认值补齐"的向后兼容。

        [Fact(DisplayName = "真实算子：OCR 的 16 槽位与 OcrParams 形状一致，默认值往返幂等")]
        public void RealTask_Ocr_OcrParams_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.OcrTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(OcrParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(16, defaults.Length);
            OcrParams p = ParamCodec.FromValues<OcrParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));
        }

        [Fact(DisplayName = "真实算子：OCR 老配方短数组按槽位默认值补齐（多行1/发布0/置信0/二值化0）")]
        public void RealTask_Ocr_OldShortRecipe_FillsBySlotDefault()
        {
            var task = new VisionToolDemo.Vision.Tasks.OcrTask();
            int[] defaults = ParamCodec.DefaultValues(task);

            // 老配方只有前 12 项（引入多行开关之前的版本）
            OcrParams p12 = ParamCodec.FromValues<OcrParams>(task, defaults.Take(12).ToArray());
            Assert.Equal(1, p12.MultiLine);
            Assert.Equal(0, p12.PublishOn);
            Assert.Equal(0, p12.MinConfidence);
            Assert.Equal(0, p12.BinarizeMode);
            Assert.Equal(defaults[0], p12.Engine);   // 前 12 项原样保留

            // 13/14/15 项的三代老配方同样不回归
            OcrParams p13 = ParamCodec.FromValues<OcrParams>(task, defaults.Take(13).ToArray());
            Assert.Equal(defaults[12], p13.MultiLine);
            Assert.Equal(0, p13.PublishOn);
            OcrParams p14 = ParamCodec.FromValues<OcrParams>(task, defaults.Take(14).ToArray());
            Assert.Equal(defaults[13], p14.PublishOn);
            Assert.Equal(0, p14.MinConfidence);
            OcrParams p15 = ParamCodec.FromValues<OcrParams>(task, defaults.Take(15).ToArray());
            Assert.Equal(defaults[14], p15.MinConfidence);
            Assert.Equal(0, p15.BinarizeMode);
        }

        [Fact(DisplayName = "真实算子：畸变校正的 12 槽位与 UndistortParams 形状一致，越界被夹取")]
        public void RealTask_Undistort_UndistortParams_ShapeAndClamp()
        {
            var task = new VisionToolDemo.Vision.Tasks.UndistortTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(UndistortParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(12, defaults.Length);
            UndistortParams p = ParamCodec.FromValues<UndistortParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            // 保留比例槽位 [10,150]：越界必须夹回，不能把 300 传进算子（放大系数会溢出）
            int[] evil = (int[])defaults.Clone();
            evil[10] = 300;
            evil[0] = 7;
            UndistortParams q = ParamCodec.FromValues<UndistortParams>(task, evil);
            Assert.Equal(150, q.KeepPercent);
            Assert.Equal(1, q.Source);
        }

        [Fact(DisplayName = "真实算子：OCV 的 12 槽位与 OcvParams 形状一致，短数组按槽位默认值补齐")]
        public void RealTask_Ocv_OcvParams_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.OcvTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(OcvParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(12, defaults.Length);
            OcvParams p = ParamCodec.FromValues<OcvParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            // 老配方只填了前 4 项：其余按槽位默认值补齐，不因短数组抛 IndexOutOfRange
            OcvParams shortRecipe = ParamCodec.FromValues<OcvParams>(task, defaults.Take(4).ToArray());
            Assert.Equal(defaults[0], shortRecipe.Engine);
            Assert.Equal(defaults[9], shortRecipe.CompareMode);
            Assert.Equal(defaults[11], shortRecipe.MinConfidence);
        }

        [Fact(DisplayName = "真实算子：表面划伤检测的 11 槽位与 SurfaceScratchParams 形状一致")]
        public void RealTask_SurfaceScratch_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.SurfaceScratchTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(SurfaceScratchParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(11, defaults.Length);
            SurfaceScratchParams p = ParamCodec.FromValues<SurfaceScratchParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            // 两个"上限"槽位是 0=不判：越界值必须夹回各自的 Max，不能把负数带进判定
            int[] evil = (int[])defaults.Clone();
            evil[9] = -5;
            evil[10] = 999999;
            SurfaceScratchParams q = ParamCodec.FromValues<SurfaceScratchParams>(task, evil);
            Assert.Equal(0, q.CountLimit);
            Assert.Equal(100000, q.AreaLimitX1000);
        }

        [Fact(DisplayName = "真实算子：定位算子的 10 槽位与 LocateParams 形状一致，短数组按槽位默认值补齐")]
        public void RealTask_Locate_LocateParams_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.LocateTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(LocateParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(10, defaults.Length);
            LocateParams p = ParamCodec.FromValues<LocateParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            // 老配方只填 3 项：其余按槽位默认值补齐
            LocateParams shortRecipe = ParamCodec.FromValues<LocateParams>(task, defaults.Take(3).ToArray());
            Assert.Equal(defaults[3], shortRecipe.AngleStep);
            Assert.Equal(defaults[9], shortRecipe.PassPercent);

            // 编解码只做区间夹取，不替算子做"角度反了就互换"的业务规则
            int[] swapped = (int[])defaults.Clone();
            swapped[1] = 30;
            swapped[2] = -30;
            LocateParams q = ParamCodec.FromValues<LocateParams>(task, swapped);
            Assert.Equal(30, q.AngleLow);
            Assert.Equal(-30, q.AngleHigh);
        }

        [Fact(DisplayName = "真实算子：鼠标点击的 11 槽位与 MouseClickParams 形状一致，老 8 参配方补齐后 3 项")]
        public void RealTask_MouseClick_MouseClickParams_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.MouseClickTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(MouseClickParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(11, defaults.Length);

            // 旧图只有 8 个参数：后 3 项必须是 0/0/5，且不抛 IndexOutOfRange
            MouseClickParams legacy = ParamCodec.FromValues<MouseClickParams>(task, defaults.Take(8).ToArray());
            Assert.Equal(0, legacy.VarMode);
            Assert.Equal(0, legacy.RandomMode);
            Assert.Equal(5, legacy.RandomRadius);

            // 越界值按各槽位 Min/Max 夹取（坐标范围 ±10000，随机半径下限 0）
            int[] evil = (int[])defaults.Clone();
            evil[1] = 999999;
            evil[10] = -3;
            MouseClickParams e = ParamCodec.FromValues<MouseClickParams>(task, evil);
            Assert.Equal(10000, e.X);
            Assert.Equal(0, e.RandomRadius);
        }

        [Fact(DisplayName = "真实算子：脏污坏点检测 10 槽位、形态学核取奇、两个上限短数组补齐")]
        public void RealTask_DirtDeadPixel_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.DirtDeadPixelTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(DirtDeadPixelParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(10, defaults.Length);
            DirtDeadPixelParams p = ParamCodec.FromValues<DirtDeadPixelParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            // 形态学核：参数表申明 MustOdd，传偶数必须变成奇数再进算子
            int[] even = (int[])defaults.Clone();
            even[1] = 10;
            Assert.Equal(11, ParamCodec.FromValues<DirtDeadPixelParams>(task, even).KernelSize);

            // 老配方只有前 8 项：两个上限补齐为 0（=不判）
            DirtDeadPixelParams legacy = ParamCodec.FromValues<DirtDeadPixelParams>(task, defaults.Take(8).ToArray());
            Assert.Equal(0, legacy.CountLimit);
            Assert.Equal(0, legacy.AreaLimitX1000);

            int[] over = (int[])defaults.Clone();
            over[9] = 999999;
            Assert.Equal(100000, ParamCodec.FromValues<DirtDeadPixelParams>(task, over).AreaLimitX1000);
        }

        [Fact(DisplayName = "真实算子：异物偏位检测 10 槽位、最小面积下限 1 与短数组补齐")]
        public void RealTask_OffsetInspect_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.OffsetInspectTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(OffsetInspectParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(10, defaults.Length);
            OffsetInspectParams p = ParamCodec.FromValues<OffsetInspectParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            int[] zeroArea = (int[])defaults.Clone();
            zeroArea[5] = 0;          // 参数表下限是 1：0 面积没有意义
            Assert.Equal(1, ParamCodec.FromValues<OffsetInspectParams>(task, zeroArea).MinForeignArea);

            OffsetInspectParams legacy = ParamCodec.FromValues<OffsetInspectParams>(task, defaults.Take(3).ToArray());
            Assert.Equal(defaults[4], legacy.DoAlign);
            Assert.Equal(defaults[9], legacy.MicronPerPixel);
        }

        [Fact(DisplayName = "真实算子：平行垂直度 10 槽位、角度公差夹到 4500")]
        public void RealTask_ParallelPerp_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.ParallelPerpTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(ParallelPerpParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(10, defaults.Length);
            ParallelPerpParams p = ParamCodec.FromValues<ParallelPerpParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            int[] huge = (int[])defaults.Clone();
            huge[9] = 99999;          // 角度公差上限 4500（=45°）
            Assert.Equal(4500, ParamCodec.FromValues<ParallelPerpParams>(task, huge).AngleToleranceX100);

            int[] maxContours = (int[])defaults.Clone();
            maxContours[5] = 2;       // 最大轮廓数下限 2，算子内部再 Math.Max(2, …)
            Assert.Equal(2, ParamCodec.FromValues<ParallelPerpParams>(task, maxContours).MaxContours);
        }

        [Fact(DisplayName = "真实算子：Lens缺陷检测 10 槽位、背景核取奇、面积占比上限夹取")]
        public void RealTask_LensDefect_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.LensDefectTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(LensDefectParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(10, defaults.Length);
            LensDefectParams p = ParamCodec.FromValues<LensDefectParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            int[] even = (int[])defaults.Clone();
            even[3] = 100;            // 背景核 100 → 101（MustOdd）
            Assert.Equal(101, ParamCodec.FromValues<LensDefectParams>(task, even).BackgroundKernel);

            int[] over = (int[])defaults.Clone();
            over[3] = 200;            // 越上限 151，取奇后仍是 151
            Assert.Equal(151, ParamCodec.FromValues<LensDefectParams>(task, over).BackgroundKernel);

            int[] areaOver = (int[])defaults.Clone();
            areaOver[9] = -7;         // 上限项不能为负
            Assert.Equal(0, ParamCodec.FromValues<LensDefectParams>(task, areaOver).AreaLimitX1000);
        }

        [Fact(DisplayName = "真实算子：椭圆拟合 10 槽位、手动分支短配方补齐、步长与点数下限")]
        public void RealTask_EllipseFit_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.EllipseFitTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(EllipseFitParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(10, defaults.Length);
            EllipseFitParams p = ParamCodec.FromValues<EllipseFitParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            // 手动画点分支历史上只保存过 6 项：后 4 项必须按槽位默认值补齐
            EllipseFitParams legacy = ParamCodec.FromValues<EllipseFitParams>(task, defaults.Take(6).ToArray());
            Assert.Equal(defaults[6], legacy.FitMethod);
            Assert.Equal(defaults[9], legacy.MicronPerPixel);

            int[] lo = (int[])defaults.Clone();
            lo[3] = 0;                // 扫描步长下限 1
            lo[5] = 0;                // 最大椭圆数下限 1
            lo[8] = 999999;           // 边缘点上限 200000
            EllipseFitParams q = ParamCodec.FromValues<EllipseFitParams>(task, lo);
            Assert.Equal(1, q.ScanStep);
            Assert.Equal(1, q.MaxEllipses);
            Assert.Equal(200000, q.MaxPoints);
        }

        [Fact(DisplayName = "真实算子：圆度 9 槽位、当量与两级公差往返一致")]
        public void RealTask_Roundness_ShapeAndRoundTrip()
        {
            var task = new VisionToolDemo.Vision.Tasks.RoundnessTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(RoundnessParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(9, defaults.Length);
            RoundnessParams p = ParamCodec.FromValues<RoundnessParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));       // 往返一致：链里存的还是同一组数

            int[] custom = new[] { 1, 200, 1, 3, 5, 40, 12, 8, 8 };
            RoundnessParams q = ParamCodec.FromValues<RoundnessParams>(task, custom);
            Assert.Equal(1, q.SampleMode);
            Assert.Equal(200, q.Threshold);
            Assert.Equal(3, q.ScanStep);
            Assert.Equal(5, q.MaxContours);
            Assert.Equal(40, q.MinAreaPercent);
            Assert.Equal(12, q.MicronPerPixel);      // 换算（/1000）在算子内部，这里保持原值
            Assert.Equal(8, q.TolerancePx);
        }

        [Fact(DisplayName = "真实算子：平面度 9 槽位、短数组按参数表默认值补齐")]
        public void RealTask_Flatness_ShapeAndPad()
        {
            var task = new VisionToolDemo.Vision.Tasks.FlatnessTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(FlatnessParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(9, defaults.Length);
            Assert.Equal(defaults, ParamCodec.ToValues(task, ParamCodec.FromValues<FlatnessParams>(task, defaults)));

            // 老配方只有前 6 位：补齐后取样参数取默认、公差取 0（=不判），与旧行为一致
            int[] shortRun = new[] { 1, 100, 2, 2, 3, 10 };
            FlatnessParams q = ParamCodec.FromValues<FlatnessParams>(task, shortRun);
            Assert.Equal(1, q.SampleMode);
            Assert.Equal(100, q.Threshold);
            Assert.Equal(10, q.MinAreaPercent);
            Assert.Equal(0, q.MicronPerPixel);
            Assert.Equal(0, q.TolerancePx);        // 0 = 不判，向后兼容
            Assert.Equal(0, q.ToleranceMicron);
        }

        [Fact(DisplayName = "真实算子：点到点距离 8 槽位、分割位置与最小面积按小数读")]
        public void RealTask_PointToPoint_ShapeAndValues()
        {
            var task = new VisionToolDemo.Vision.Tasks.PointToPointTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(PointToPointParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(8, defaults.Length);
            Assert.Equal(defaults, ParamCodec.ToValues(task, ParamCodec.FromValues<PointToPointParams>(task, defaults)));

            int[] custom = new[] { 90, 0, 2, 30, 5, 8, 12, 12 };
            PointToPointParams q = ParamCodec.FromValues<PointToPointParams>(task, custom);
            Assert.Equal(90, q.Threshold);
            Assert.Equal(0, q.Polarity);
            Assert.Equal(2, q.FeaturePoint);
            Assert.Equal(30, q.SplitPercent);      // 分割位置%
            Assert.Equal(5, q.MinAreaPercent);
            Assert.Equal(12, q.TolerancePx);
        }

        [Fact(DisplayName = "真实算子：直线度 9 槽位、两级公差上限夹取")]
        public void RealTask_Straightness_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.StraightnessTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(StraightnessParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(9, defaults.Length);
            StraightnessParams p = ParamCodec.FromValues<StraightnessParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            int[] tol = (int[])defaults.Clone();
            tol[7] = 999999;          // 像素公差上限 100000
            tol[8] = -5;              // 微米公差不能为负
            StraightnessParams q = ParamCodec.FromValues<StraightnessParams>(task, tol);
            Assert.Equal(100000, q.TolerancePx);
            Assert.Equal(0, q.ToleranceMicron);

            // 最大轮廓数下限 1：传 0 必须夹到 1，否则取样会拿到空轮廓
            Assert.Equal(1, ParamCodec.FromValues<StraightnessParams>(task,
                new[] { 0, 127, 0, 1, 0, 0 }).MaxContours);
        }

        [Fact(DisplayName = "真实算子：涂抹 9 槽位、老 6 项配方的涂抹方式与坐标补齐为 0")]
        public void RealTask_PaintBrush_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.PaintBrushTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(PaintBrushParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(9, defaults.Length);
            PaintBrushParams p = ParamCodec.FromValues<PaintBrushParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            PaintBrushParams legacy = ParamCodec.FromValues<PaintBrushParams>(task, defaults.Take(6).ToArray());
            Assert.Equal(0, legacy.PaintMode);
            Assert.Equal(0, legacy.CoordX);
            Assert.Equal(0, legacy.CoordY);

            int[] tiny = (int[])defaults.Clone();
            tiny[5] = 0;              // 笔刷半径下限 2
            Assert.Equal(2, ParamCodec.FromValues<PaintBrushParams>(task, tiny).Radius);
        }

        [Fact(DisplayName = "真实算子：深度学习推理 14 槽位（含 ROI 五项）、老 4 参配方兜底常量一致")]
        public void RealTask_DeepLearn_ShapeAndDefaults()
        {
            var task = new VisionToolDemo.Vision.Tasks.DeepLearnTask();
            Assert.Empty(ParamCodec.ValidateShape(task, typeof(DeepLearnParams)));

            int[] defaults = ParamCodec.DefaultValues(task);
            Assert.Equal(14, defaults.Length);
            DeepLearnParams p = ParamCodec.FromValues<DeepLearnParams>(task, defaults);
            Assert.Equal(defaults, ParamCodec.ToValues(task, p));

            // 槽位位置必须对：4 是 ROI 启用、9 置信度、10 重叠抑制、11 显示类别数、13 掩膜
            Assert.Equal(defaults[4], p.RoiEnabled);
            Assert.Equal(defaults[9], p.Confidence);
            Assert.Equal(defaults[10], p.Iou);
            Assert.Equal(defaults[11], p.TopN);
            Assert.Equal(defaults[13], p.MaskAlpha);

            // 老调用只传前 4 项：兜底值必须与原先手写的 50/45/5/0/60 一致
            DeepLearnParams legacy = ParamCodec.FromValues<DeepLearnParams>(task, defaults.Take(4).ToArray());
            Assert.Equal(50, legacy.Confidence);
            Assert.Equal(45, legacy.Iou);
            Assert.Equal(5, legacy.TopN);
            Assert.Equal(0, legacy.FaceEnhance);
            Assert.Equal(60, legacy.MaskAlpha);
            Assert.Equal(0, legacy.RoiEnabled);

            int[] evil = (int[])defaults.Clone();
            evil[9] = 999; evil[10] = 0; evil[11] = 0; evil[13] = 5; evil[5] = 999999;
            DeepLearnParams q = ParamCodec.FromValues<DeepLearnParams>(task, evil);
            Assert.Equal(99, q.Confidence);
            Assert.Equal(10, q.Iou);
            Assert.Equal(1, q.TopN);
            Assert.Equal(20, q.MaskAlpha);
            Assert.Equal(100000, q.RoiLeft);
        }
    }
}