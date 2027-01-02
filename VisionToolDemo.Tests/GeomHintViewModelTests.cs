using VisionToolDemo.Vision.Tasks;
using VisionToolDemo.Wpf.ViewModels;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 图上几何交互的判定与文案（原来混在 PipelinePage.BuildGeomHint 的 160 行 switch 里）。
    /// 这里断言的是"哪类算子按哪类几何处理""提示怎么写""能不能清除"，画布拖拽本身不在单测范围。
    /// </summary>
    [Trait("Category", "MVVM")]
    public class GeomHintViewModelTests
    {
        [Fact(DisplayName = "几何种类：卡尺算子按扫描线，圆卡尺按圆，两线类三种都归两线")]
        public void Kind_JudgedByTaskType()
        {
            Assert.Equal(GeomToolKind.Line, GeomTool.Of(new CaliperTask()));
            Assert.Equal(GeomToolKind.Circle, GeomTool.Of(new CircleCaliperTask()));
            Assert.Equal(GeomToolKind.TwoLines, GeomTool.Of(new LineLineDistanceTask()));
            Assert.Equal(GeomToolKind.TwoLines, GeomTool.Of(new Angle2LinesTask()));
            Assert.Equal(GeomToolKind.TwoLines, GeomTool.Of(new ParallelPerpTask()));
            Assert.Equal(GeomToolKind.LinePlusPoint, GeomTool.Of(new PointLineDistanceTask()));
            Assert.Equal(GeomToolKind.Seeds, GeomTool.Of(new WatershedTask()));
            Assert.Equal(GeomToolKind.Seeds, GeomTool.Of(new FloodFillSegmentTask()));
            Assert.Equal(GeomToolKind.GrabCut, GeomTool.Of(new GrabCutTask()));
            Assert.Equal(GeomToolKind.ThreePoints, GeomTool.Of(new Angle3PointTask()));
            Assert.Equal(GeomToolKind.TwoPoints, GeomTool.Of(new PointToPointTask()));
            Assert.Equal(GeomToolKind.FitPoints, GeomTool.Of(new CircleFitTask()));
            Assert.Equal(GeomToolKind.FitPoints, GeomTool.Of(new EllipseFitTask()));
            Assert.Equal(GeomToolKind.FitPoints, GeomTool.Of(new LineFitTask()));
            Assert.Equal(GeomToolKind.FitPoints, GeomTool.Of(new RoundnessTask()));
            Assert.Equal(GeomToolKind.FitPoints, GeomTool.Of(new StraightnessTask()));
            Assert.Equal(GeomToolKind.TwoCircles, GeomTool.Of(new ConcentricityTask()));
        }

        [Fact(DisplayName = "几何种类：不需要图上画几何的算子一律无，提示条不出现")]
        public void Kind_NoneForOperatorsWithoutGeometry()
        {
            Assert.Equal(GeomToolKind.None, GeomTool.Of(new TemplateMatchTask()));
            Assert.Equal(GeomToolKind.None, GeomTool.Of(new TrackTask()));
            Assert.Equal(GeomToolKind.None, GeomTool.Of(null));

            var vm = new GeomHintViewModel();
            vm.Load(new TemplateMatchTask());
            Assert.False(vm.Visible);
            Assert.Empty(vm.Actions);
        }

        [Fact(DisplayName = "点集拟合最少点数：椭圆 5、圆与圆度 3、直线与直线度 2")]
        public void FitMinPoints_ByTask()
        {
            Assert.Equal(5, GeomTool.FitMinPoints(new EllipseFitTask()));
            Assert.Equal(3, GeomTool.FitMinPoints(new CircleFitTask()));
            Assert.Equal(3, GeomTool.FitMinPoints(new RoundnessTask()));
            Assert.Equal(2, GeomTool.FitMinPoints(new LineFitTask()));
            Assert.Equal(2, GeomTool.FitMinPoints(new StraightnessTask()));
        }

        [Fact(DisplayName = "几何提示：没设几何时给怎么画的说明，且不给清除按钮")]
        public void Hint_NotSet_ShowsHowTo_NoClearAction()
        {
            var vm = new GeomHintViewModel();
            var task = new CircleCaliperTask();
            vm.Load(task);

            Assert.True(vm.Visible);
            Assert.Equal(GeomToolKind.Circle, vm.Kind);
            Assert.Contains("未设置", vm.Text);
            Assert.Contains("圆心", vm.Text);
            Assert.Empty(vm.Actions);      // 没几何就没有可清除的东西
        }

        [Fact(DisplayName = "几何提示：已设几何时显示当前值，并给清除按钮")]
        public void Hint_HasGeometry_ShowsState_WithClearAction()
        {
            var vm = new GeomHintViewModel();
            var task = new CircleCaliperTask();
            task.SetCircle(new OpenCvSharp.Point(10, 20), 30);   // 直接设一个圆
            vm.Load(task);

            Assert.True(vm.Visible);
            Assert.Contains("圆心 (10,20)", vm.Text);
            Assert.Contains("半径 30px", vm.Text);
            Assert.Single(vm.Actions);
            Assert.Equal(PanelActionKind.清除几何, vm.Actions[0].Kind);
        }

        [Fact(DisplayName = "清除几何：清掉算子上的几何设置，提示条回到未设置")]
        public void ClearGeometry_ResetsOperatorState()
        {
            var task = new CircleCaliperTask();
            task.SetCircle(new OpenCvSharp.Point(10, 20), 30);

            GeomTool.ClearGeometry(task, GeomTool.Of(task));

            Assert.False(task.HasCircle);
            var vm = new GeomHintViewModel();
            vm.Load(task);
            Assert.Contains("未设置", vm.Text);
            Assert.Empty(vm.Actions);
        }

        [Fact(DisplayName = "清除几何：空算子不抛异常")]
        public void ClearGeometry_NullTask_DoesNothing()
        {
            GeomTool.ClearGeometry(null, GeomToolKind.Circle);   // 只要求不抛
        }
    }
}
