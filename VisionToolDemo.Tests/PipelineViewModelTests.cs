using System;
using System.IO;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Wpf;                   // NodeCatalog（算子目录）在 Wpf 命名空间
using VisionToolDemo.Vision.Tasks;
using VisionToolDemo.Wpf.ViewModels;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 视觉流水线页 ViewModel 的**纯函数**契约（第 4 批 MVVM 迁移的护栏）。
    ///
    /// 这一批把算子链、参数防御、运行、结果面板全部搬进 PipelineViewModel；其中能脱离界面验证的
    /// 就是这几个不吃控件、不吃 Dispatcher 的静态判定。它们恰好也是"运行即崩"的老病根：
    /// 旧链/导入链的 Values 短一位就 paramValues[i] 越界，Mat 释放后 Empty() 直接抛。
    /// 所以这里按行为逐条钉住，重构时改坏了会立刻红。
    /// </summary>
    public class PipelineViewModelTests
    {
        /// <summary>取一个真实注册的算子（不写死名字：算子表会增删，测试不该跟着改）</summary>
        private static IVisionTask FirstTask()
        {
            var item = NodeCatalog.All.FirstOrDefault(i => !string.IsNullOrEmpty(i.OpName));
            Assert.True(item != null, "算子目录为空，取不到可测算子");
            var task = VisionTaskRegistry.GetTask(item.OpName);
            Assert.True(task != null, "取不到算子实例：" + item.OpName);
            return task;
        }

        [Fact]
        public void PadValues_NullTask_ReturnsEmpty()
        {
            var r = PipelineViewModel.PadValues(null, null);
            Assert.Empty(r);
        }

        [Fact]
        public void PadValues_NullValues_FillsDefaultsToDeclaredLength()
        {
            var task = FirstTask();
            int roi = RoiRegion.RoiTotal(task.ParamDescriptions, task.GetType().Name);
            var r = PipelineViewModel.PadValues(task, null);
            Assert.Equal(task.ParamDescriptions.Length + roi, r.Length);
            for (int i = 0; i < task.ParamDescriptions.Length; i++)
                Assert.Equal(task.ParamDescriptions[i].DefaultValue, r[i]);
        }

        [Fact]
        public void PadValues_ShortValues_KeepsPrefixAndPadsTail()
        {
            var task = FirstTask();
            if (task.ParamDescriptions.Length < 2) return;      // 单参数算子没得测（不制造假失败）
            var input = new[] { 7, 9 };
            var r = PipelineViewModel.PadValues(task, input);
            Assert.True(r.Length >= 2, "长度不该短于入参");
            Assert.Equal(7, r[0]);
            Assert.Equal(9, r[1]);
            for (int i = 2; i < r.Length; i++)
                Assert.Equal(i < task.ParamDescriptions.Length
                    ? task.ParamDescriptions[i].DefaultValue
                    : RoiRegion.DefaultValues[i - task.ParamDescriptions.Length], r[i]);
        }

        [Fact]
        public void PadValues_ExactLength_ReturnsSameInstance()
        {
            var task = FirstTask();
            int roi = RoiRegion.RoiTotal(task.ParamDescriptions, task.GetType().Name);
            var exact = new int[task.ParamDescriptions.Length + roi];
            // 长度正好时直接复用（不复制）：运行期每步都补一次数组，这里必须是无额外分配的直通
            Assert.Same(exact, PipelineViewModel.PadValues(task, exact));
        }

        [Fact]
        public void MatAlive_NullEmptyDisposed_AreAllDead()
        {
            Assert.False(PipelineViewModel.MatAlive(null), "null 应判为不可用");
            using (var empty = new Mat())
                Assert.False(PipelineViewModel.MatAlive(empty), "空 Mat 应判为不可用");

            var mat = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(1));
            Assert.True(PipelineViewModel.MatAlive(mat), "正常 Mat 应判为可用");
            mat.Dispose();
            Assert.False(PipelineViewModel.MatAlive(mat), "已释放的 Mat 必须判为不可用（Empty() 会抛 ObjectDisposedException）");
        }

        [Fact]
        public void BuildStepTexts_OnlyTextSlotsAreFilled()
        {
            var task = NodeCatalog.All
                .Select(i => string.IsNullOrEmpty(i.OpName) ? null : VisionTaskRegistry.GetTask(i.OpName))
                .FirstOrDefault(t => t?.ParamDescriptions?.Any(d => d.TextDefault != null) == true);
            if (task == null) return;   // 一个文本参数算子都没有时跳过（不制造假失败）

            var texts = PipelineViewModel.BuildStepTexts(task);
            Assert.Equal(task.ParamDescriptions.Length, texts.Length);
            for (int i = 0; i < texts.Length; i++)
            {
                if (task.ParamDescriptions[i].TextDefault == null)
                    Assert.Null(texts[i]);                 // 非文本槽位必须是 null，否则导入导出会串位
                else
                    Assert.NotNull(texts[i]);              // 文本槽位必须有值（默认值兜底）
            }
        }

        // ---------- 第 5/6 批：算子实例业务收口后的契约 ----------

        /// <summary>
        /// 参数改值的唯一写入口：step=null（算子库里预览、还没入链）时写浏览器值数组。
        /// 这条钉住的是"滑块改了参数，预览用的却是旧值"这种分叉 —— 之前 View 直接改局部数组。
        /// </summary>
        [Fact]
        public void SetStepValue_NullStep_WritesBrowserValues()
        {
            var vm = new PipelineViewModel();
            var item = NodeCatalog.All.FirstOrDefault(i => !string.IsNullOrEmpty(i.OpName));
            Assert.True(item != null, "算子目录为空");
            vm.SelectOperator(item);
            if (vm.BrowserValues == null || vm.BrowserValues.Length == 0) return;   // 无参数算子跳过

            int before = vm.BrowserValues[0];
            vm.SetStepValue(null, 0, before == 7 ? 8 : 7);
            Assert.Equal(before == 7 ? 8 : 7, vm.BrowserValues[0]);

            vm.SetStepValue(null, 9999, 1);      // 越界必须静默忽略，不能抛（控件回填会打到这里）
            vm.SetStepValue(null, -1, 1);
        }

        /// <summary>链步模式：写入落到 step.Values，且 null step 不会碰链数据</summary>
        [Fact]
        public void SetStepValue_ChainStep_WritesStepValues()
        {
            var vm = new PipelineViewModel();
            var item = NodeCatalog.All.FirstOrDefault(i => !string.IsNullOrEmpty(i.OpName));
            Assert.True(item != null, "算子目录为空");
            var task = VisionTaskRegistry.GetTask(item.OpName);
            Assert.True(task != null);

            var step = new PipelineViewModel.ChainStep
            {
                OpName = item.OpName,
                Task = task,
                Values = PipelineViewModel.PadValues(task, null),
            };
            int before = step.Values[0];
            vm.SetStepValue(step, 0, before == 3 ? 4 : 3);
            Assert.Equal(before == 3 ? 4 : 3, step.Values[0]);
        }

        /// <summary>保存当前图像：没图时返回原因（不能假成功），空路径同样给原因</summary>
        [Fact]
        public void SaveDisplayImage_NoImage_ReturnsReason()
        {
            var vm = new PipelineViewModel();
            Assert.True(vm.SaveDisplayImage("") != null, "空路径应返回原因");
            Assert.True(vm.SaveDisplayImage(Path.Combine(Path.GetTempPath(), "x.png")) != null, "没图时应返回原因");
        }

        /// <summary>保存当前图像：png/jpg 真落盘，且扩展名按用户选的走（不跟全局设置混）</summary>
        [Fact]
        public void SaveDisplayImage_WritesPngAndJpeg()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vtd_save_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            Mat mat = null;
            try
            {
                mat = new Mat(16, 24, MatType.CV_8UC3, new Scalar(30, 60, 90));
                var vm = new PipelineViewModel();
                vm.SetInputImage(mat, "test.png");

                string png = Path.Combine(dir, "a.png");
                string jpg = Path.Combine(dir, "b.jpg");
                Assert.Null(vm.SaveDisplayImage(png));
                Assert.Null(vm.SaveDisplayImage(jpg));
                Assert.True(new FileInfo(png).Length > 0, "png 应该写出来了");
                Assert.True(new FileInfo(jpg).Length > 0, "jpg 应该写出来了");
                // 读回尺寸一致，确认存的是"显示图"而不是空图
                using (var back = VisionHelper.ImReadUnicode(png, ImreadModes.Color))
                    Assert.Equal(new Size(24, 16), back.Size());
            }
            finally
            {
                mat?.Dispose();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>
        /// 换输入图必须把上一轮的结果面板清掉。
        /// 实机：视觉页跑完 Canny 后从「相机取帧…」换了一张 640×480 的图，结果表和统计还挂着
        /// 上一张 64×64 的"边缘 299 点 / 11ms"——操作员很容易拿旧结论判新图。
        /// </summary>
        [Fact]
        public void SetInputImage_换图后清空上一轮结果面板()
        {
            Mat first = null, second = null;
            try
            {
                first = new Mat(8, 8, MatType.CV_8UC3, new Scalar(10, 20, 30));
                second = new Mat(8, 8, MatType.CV_8UC3, new Scalar(40, 50, 60));
                var vm = new PipelineViewModel();
                vm.SetInputImage(first, "a.png");

                // 造一条"上一轮的结果"（ResultRows 暴露的是内部列表引用，可直接加）
                vm.ResultRows.Add(new ResultRow { OpName = "Canny", Name = "边缘", Value = "299", Step = 1 });
                Assert.Single(vm.ResultRows);

                vm.SetInputImage(second, "b.png");

                Assert.Empty(vm.ResultRows);
                Assert.Contains("运行一次", vm.ResultStats);
            }
            finally
            {
                first?.Dispose();
                second?.Dispose();
            }
        }

        [Fact]
        public void ChainStep_Sub_EmptyStateAndElapsed()
        {
            var step = new PipelineViewModel.ChainStep { OpName = "灰度化" };
            Assert.Equal("（还没运行）", step.Sub);
            Assert.Equal("灰度化", step.Title);

            step.Ms = 5;
            Assert.Contains("5ms", step.Sub);
        }

        [Fact(DisplayName = "接参数目标：文本槽位不出现在菜单里，包装型 ROI 的 5 项追加在末尾")]
        public void NumericParamSlots_SkipsText_AppendsRoi()
        {
            // 带文本参数的算子：它的文本槽位不能出现在"接参数"菜单里（文字参数接数字没意义）
            var qr = new QrCodeGenTask();
            var qrStep = new PipelineViewModel.ChainStep { Task = qr, OpName = qr.TaskName };
            var qrSlots = PipelineViewModel.NumericParamSlots(qrStep);
            int[] textIdx = qr.ParamDescriptions
                .Select((d, i) => (d, i)).Where(x => x.d.TextDefault != null).Select(x => x.i).ToArray();
            Assert.NotEmpty(textIdx);
            Assert.All(textIdx, i => Assert.DoesNotContain(qrSlots, s => s.Index == i));
            Assert.NotEmpty(qrSlots);

            // 包装型 ROI 的算子（SupportRoi，参数表里没有 ROI）：末尾 5 项（启用区域/X/Y/宽/高）也要能接
            // —— 用上游结果定 ROI 是常见用法
            var bil = new BilateralFilterTask();
            var bilStep = new PipelineViewModel.ChainStep { Task = bil, OpName = bil.TaskName };
            var bilSlots = PipelineViewModel.NumericParamSlots(bilStep);
            int defsCount = bil.ParamDescriptions.Length;
            Assert.Equal(defsCount + 5, bilSlots.Count);
            Assert.StartsWith("启用区域", bilSlots[defsCount].Label);
            for (int k = 0; k < 5; k++)
                Assert.Equal(defsCount + k, bilSlots[defsCount + k].Index);

            // 没有算子（空链步）不能抛
            Assert.Empty(PipelineViewModel.NumericParamSlots(new PipelineViewModel.ChainStep()));
        }

        /// <summary>
        /// "用图上选区当模板"的取图来源：显示图是带前一步标注的结果图时，必须退回原图裁同一矩形。
        /// 实机：几何定位 → 形状匹配 两步链，在第 2 步的结果图上拉框设模板，存下来的模板带着
        /// 第 1 步的绿框和黄十字；同一张图上匹配还行，换张图标注位置一挪分数就掉。
        /// </summary>
        [Fact(DisplayName = "取模板来源：同尺寸退回原图，尺寸变了才用显示图，没图不抛")]
        public void CleanTemplateSource_同尺寸退回原图_尺寸不同用显示图()
        {
            Mat src = null, annotated = null, resized = null;
            try
            {
                src = new Mat(64, 64, MatType.CV_8UC3, new Scalar(10, 20, 30));
                annotated = new Mat(64, 64, MatType.CV_8UC3, new Scalar(10, 20, 30));
                Cv2.Rectangle(annotated, new OpenCvSharp.Rect(8, 8, 20, 20), Scalar.LimeGreen, 1);   // 假装前一步的框
                resized = new Mat(32, 32, MatType.CV_8UC3, new Scalar(10, 20, 30));

                var vm = new PipelineViewModel();
                vm.SetInputImage(src, "chip_00.bmp");

                // 显示的是某步结果图（同尺寸）→ 退回原图，不能拿带框的这张去当模板
                Assert.Same(vm.SourceMat, vm.CleanTemplateSource(annotated, out bool cleanAnnotated));
                Assert.True(cleanAnnotated, "退回原图裁出来的块是干净的，状态栏不能误报\"含标注\"");

                // 显示的就是原图 → 原样返回，也不算"含标注"
                Assert.Same(vm.SourceMat, vm.CleanTemplateSource(vm.SourceMat, out bool cleanSrc));
                Assert.True(cleanSrc, "原图本身就不带标注");

                // 链里改过尺寸（裁剪/缩放）→ 坐标映射不成立，只能用它自己，并如实说"含标注"
                Assert.Same(resized, vm.CleanTemplateSource(resized, out bool cleanResized));
                Assert.False(cleanResized, "坐标对不上时必须如实提示，不能假装干净");

                // 没图 / 已释放：原样返回，不抛
                var empty = new PipelineViewModel();
                Assert.Null(empty.CleanTemplateSource(null, out bool cleanNull));
                Assert.True(cleanNull);
                Assert.Same(annotated, empty.CleanTemplateSource(annotated, out bool cleanNoSrc));
                Assert.False(cleanNoSrc, "没有原图可比对时无法替换，必须按\"可能含标注\"如实提示");
            }
            finally
            {
                src?.Dispose();
                annotated?.Dispose();
                resized?.Dispose();
            }
        }
    }
}
