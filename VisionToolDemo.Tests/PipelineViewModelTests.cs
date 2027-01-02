using System;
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

        [Fact]
        public void ChainStep_Sub_EmptyStateAndElapsed()
        {
            var step = new PipelineViewModel.ChainStep { OpName = "灰度化" };
            Assert.Equal("（还没运行）", step.Sub);
            Assert.Equal("灰度化", step.Title);

            step.Ms = 5;
            Assert.Contains("5ms", step.Sub);
        }
    }
}
