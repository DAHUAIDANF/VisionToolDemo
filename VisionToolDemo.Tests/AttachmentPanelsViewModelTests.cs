using System.Linq;
using VisionToolDemo.Vision.Tasks;
using VisionToolDemo.Wpf.ViewModels;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 附件面板（模板 / 模型 / 跟踪）的按钮集合与状态文案。
    /// 这部分原来在 PipelinePage 的 BuildTemplateRow / BuildModelRow / BuildTrackRow 里手工拼控件，
    /// 搬进 AttachmentPanelsViewModel 之后可以在这里断言："这个算子该给哪些按钮"。
    /// </summary>
    [Trait("Category", "MVVM")]
    public class AttachmentPanelsViewModelTests
    {
        [Fact(DisplayName = "附件面板：模板匹配算子给模板面板，没模板时状态提示未设置")]
        public void TemplateOperator_ShowsTemplatePanel()
        {
            var vm = new AttachmentPanelsViewModel();
            vm.Load(new TemplateMatchTask(), null);

            Assert.True(vm.Template.Visible);
            Assert.False(vm.Template.HasThumbnail);                       // 还没设模板 → 不出缩略图
            Assert.Equal(
                new[] { "导入模板图…", "用图上选区当模板" },                  // 没模板就不该有"清除模板"
                vm.Template.Actions.Select(a => a.Text).ToArray());
            Assert.Contains("还没有", vm.Template.StatusText);

            Assert.False(vm.Model.Visible);
            Assert.False(vm.Track.Visible);
        }

        [Fact(DisplayName = "附件面板：深度学习推理给模型与标签两个按钮，没模型时不显清除模型")]
        public void DeepLearn_ShowsModelPanel()
        {
            using var task = new DeepLearnTask();
            var vm = new AttachmentPanelsViewModel();
            vm.Load(task, null);

            Assert.True(vm.Model.Visible);
            Assert.Equal(
                new[] { "选择模型(.onnx)…", "选择标签(.txt)…" },
                vm.Model.Actions.Select(a => a.Text).ToArray());
            Assert.DoesNotContain(vm.Model.Actions, a => a.Kind == PanelActionKind.清除模型);

            Assert.False(vm.Template.Visible);
            Assert.False(vm.Track.Visible);
        }

        [Fact(DisplayName = "附件面板：深度学习相似度换成特征模型，并给设参考与清参考按钮")]
        public void DeepSim_ShowsReferenceActions()
        {
            using var task = new DeepSimTask();
            var vm = new AttachmentPanelsViewModel();
            vm.Load(task, null);

            Assert.True(vm.Model.Visible);
            var texts = vm.Model.Actions.Select(a => a.Text).ToArray();
            Assert.Equal(
                new[] { "选择特征模型(.onnx)…", "设当前主图为参考", "清除参考" },
                texts);
            Assert.DoesNotContain("选择标签(.txt)…", texts);              // 相似度不分类别
        }

        [Fact(DisplayName = "附件面板：跟踪算子给跟踪面板两个按钮，其它面板收起")]
        public void TrackOperator_ShowsTrackPanel()
        {
            var vm = new AttachmentPanelsViewModel();
            vm.Load(new TrackTask(), null);

            Assert.True(vm.Track.Visible);
            Assert.Equal(
                new[] { "框选目标", "重置" },
                vm.Track.Actions.Select(a => a.Text).ToArray());
            Assert.False(vm.Template.Visible);
            Assert.False(vm.Model.Visible);
        }

        [Fact(DisplayName = "附件面板：换算子时上一块的按钮不会残留")]
        public void SwitchingOperator_DoesNotKeepOldActions()
        {
            var vm = new AttachmentPanelsViewModel();

            vm.Load(new TemplateMatchTask(), null);
            Assert.NotEmpty(vm.Template.Actions);

            vm.Load(new TrackTask(), null);                               // 换到跟踪算子
            Assert.False(vm.Template.Visible);
            Assert.Empty(vm.Template.Actions);                            // 收起时按钮清空，避免误点上一个算子的动作
            Assert.True(vm.Track.Visible);
        }

        [Fact(DisplayName = "附件面板：掩膜算子出掩膜提示条，没掩膜时不给清除按钮")]
        public void MaskOperator_ShowsMaskPanel()
        {
            var vm = new AttachmentPanelsViewModel();
            vm.Load(new MaskTask(), null);

            Assert.True(vm.Mask.Visible);
            Assert.Contains("未设置掩膜", vm.Mask.StatusText);
            Assert.Empty(vm.Mask.Actions);                 // 没掩膜就没东西可清
            Assert.False(vm.Paint.Visible);
            Assert.False(vm.Geom.Visible);
        }

        [Fact(DisplayName = "附件面板：涂抹算子出涂抹提示条，没涂抹时不给清除按钮")]
        public void PaintOperator_ShowsPaintPanel()
        {
            var vm = new AttachmentPanelsViewModel();
            vm.Load(new PaintBrushTask(), null);

            Assert.True(vm.Paint.Visible);
            Assert.Contains("未涂抹", vm.Paint.StatusText);
            Assert.Empty(vm.Paint.Actions);
            Assert.False(vm.Mask.Visible);
        }

        [Fact(DisplayName = "附件面板：空算子时三块全收起")]
        public void NoTask_HidesAllPanels()
        {
            var vm = new AttachmentPanelsViewModel();
            vm.Load(null, null);

            Assert.False(vm.Template.Visible);
            Assert.False(vm.Model.Visible);
            Assert.False(vm.Track.Visible);
        }
    }
}
