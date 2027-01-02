using System.Collections.Generic;
using System.Linq;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using OpenCvSharp;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>图上几何交互的种类（决定"拖一条线"还是"点两下"还是"画两个圆"）。</summary>
    public enum GeomToolKind
    {
        None = 0,
        Line = 1,          // 卡尺扫描线
        Circle = 2,        // 圆卡尺（起点=圆心）
        TwoLines = 3,      // 线线距离 / 两线夹角 / 平行垂直度
        LinePlusPoint = 4, // 测量线 + 一个测量点
        Seeds = 5,         // 分水岭 / 漫水的种子点
        GrabCut = 6,       // 前景框（+可选排除框）
        ThreePoints = 7,   // 三点角度
        TwoPoints = 8,     // 点到点距离
        FitPoints = 9,     // 点集拟合（圆/椭圆/直线/圆度/直线度）
        TwoCircles = 10,   // 同心度（外圆四点 + 内圆四点）
    }

    /// <summary>几何提示条的内容：文字 + 是否已有几何（有才给"清除"按钮）。</summary>
    public readonly struct GeomHint
    {
        public GeomHint(string text, bool hasGeom)
        {
            Text = text ?? "";
            HasGeom = hasGeom;
        }

        public string Text { get; }

        public bool HasGeom { get; }
    }

    /// <summary>
    /// 图上几何交互的纯逻辑：属于哪一类、提示文案怎么写、清除时调哪个方法。
    /// 原来这部分是 PipelinePage.BuildGeomHint 里一个 160 行的 switch + 另一个清除 switch，
    /// 混在控件创建里既没法单测也没法复用；搬到这里后 View 只剩"把文字和按钮摆出来"。
    /// 拖拽过程中的中间状态（拖到第几步、当前预览图形）仍归 View，因为它们跟着鼠标走。
    /// </summary>
    public static class GeomTool
    {
        /// <summary>按算子类型判定几何交互种类。顺序与画布交互的判定保持一致（越具体的越先判）。</summary>
        public static GeomToolKind Of(IVisionTask task)
        {
            if (task is ILineCaliper) return GeomToolKind.Line;
            if (task is CircleCaliperTask) return GeomToolKind.Circle;
            if (task is LineLineDistanceTask || task is Angle2LinesTask || task is ParallelPerpTask) return GeomToolKind.TwoLines;
            if (task is PointLineDistanceTask) return GeomToolKind.LinePlusPoint;
            if (task is WatershedTask || task is FloodFillSegmentTask) return GeomToolKind.Seeds;
            if (task is GrabCutTask) return GeomToolKind.GrabCut;
            if (task is Angle3PointTask) return GeomToolKind.ThreePoints;
            if (task is PointToPointTask) return GeomToolKind.TwoPoints;
            if (task is CircleFitTask || task is EllipseFitTask || task is LineFitTask
                || task is RoundnessTask || task is StraightnessTask) return GeomToolKind.FitPoints;
            if (task is ConcentricityTask) return GeomToolKind.TwoCircles;
            return GeomToolKind.None;
        }

        /// <summary>点集拟合类算子至少需要几个点（椭圆 5、圆/圆度 3、直线/直线度 2）。</summary>
        public static int FitMinPoints(IVisionTask task)
        {
            if (task is EllipseFitTask) return 5;
            if (task is CircleFitTask || task is RoundnessTask) return 3;
            return 2;
        }

        /// <summary>已加的手动点或种子点个数（拟合类看 ManualPoints，分水岭/漫水看 Seeds）。</summary>
        public static int PointCount(IVisionTask task)
        {
            if (task is WatershedTask ws) return ws.Seeds?.Count ?? 0;
            if (task is FloodFillSegmentTask ff) return ff.Seeds?.Count ?? 0;
            if (task is CircleFitTask cf) return cf.ManualPoints?.Count() ?? 0;
            if (task is EllipseFitTask ef) return ef.ManualPoints?.Count() ?? 0;
            if (task is LineFitTask lf) return lf.ManualPoints?.Count() ?? 0;
            if (task is RoundnessTask rt) return rt.ManualPoints?.Count() ?? 0;
            if (task is StraightnessTask st) return st.ManualPoints?.Count() ?? 0;
            if (task is Angle3PointTask a3) return a3.ManualPoints?.Count() ?? 0;
            if (task is PointToPointTask pp) return pp.ManualPoints?.Count() ?? 0;
            return 0;
        }

        /// <summary>
        /// 提示条文字：没几何时是"怎么画"，有几何时是"当前是什么 + 怎么改/清除"。
        /// 文案沿用现场已验收的措辞，不要在这里精简。
        /// </summary>
        public static GeomHint Hint(IVisionTask task, GeomToolKind kind)
        {
            if (task == null || kind == GeomToolKind.None) return new GeomHint("", false);

            string tipTxt, doneTxt;
            bool hasGeom;

            switch (kind)
            {
                case GeomToolKind.Circle:
                {
                    var cc = (CircleCaliperTask)task;
                    tipTxt = "未设置：在「原图」上按住左键拖动，起点=圆心、松手处=圆周（半径=拖动距离）。";
                    doneTxt = string.Format("圆心 ({0},{1})  半径 {2}px", cc.Center.X, cc.Center.Y, cc.Radius);
                    hasGeom = cc.HasCircle;
                    break;
                }
                case GeomToolKind.TwoLines:
                {
                    // 线线距离 / 两线夹角 / 平行垂直度 都画两条线，但状态与清除方式不同，按类型分派
                    if (task is LineLineDistanceTask ld2)
                    {
                        tipTxt = ld2.HasLine1
                            ? "第 1 条线已画好：再按住左键拖动画第 2 条线，完成后自动计算两条线距离。"
                            : "未设置：按住左键拖动画第 1 条线 → 再拖动画第 2 条线。";
                        doneTxt = ld2.HasLine1 && ld2.HasLine2 ? "两条线已就位" : ld2.HasLine1 ? "已画第 1 条线" : "（还没有线）";
                        hasGeom = ld2.HasLine1 || ld2.HasLine2;
                    }
                    else if (task is Angle2LinesTask a2)
                    {
                        tipTxt = a2.HasManualLines
                            ? "两条线已画好：显示两线夹角。重新拖动 = 改线位置/角度。"
                            : "未设置：按住左键拖动画第 1 条线 → 再拖动画第 2 条线，完成后自动计算夹角。";
                        doneTxt = a2.HasManualLines ? "两条线已就位（夹角已算）" : "（还没有线）";
                        hasGeom = a2.HasManualLines;
                    }
                    else if (task is ParallelPerpTask pp2)
                    {
                        tipTxt = pp2.HasManualLines
                            ? "两条线已画好：判定平行/垂直。重新拖动 = 改线位置/角度。"
                            : "未设置：按住左键拖动画第 1 条线 → 再拖动画第 2 条线，完成后判定平行/垂直。";
                        doneTxt = pp2.HasManualLines ? "两条线已就位（判定已出）" : "（还没有线）";
                        hasGeom = pp2.HasManualLines;
                    }
                    else   // 兜底：保持旧行为，不会崩
                    {
                        var ld = (LineLineDistanceTask)task;
                        tipTxt = ld.HasLine1
                            ? "第 1 条线已画好：再按住左键拖动画第 2 条线，完成后自动计算两条线距离。"
                            : "未设置：按住左键拖动画第 1 条线 → 再拖动画第 2 条线。";
                        doneTxt = ld.HasLine1 && ld.HasLine2 ? "两条线已就位" : ld.HasLine1 ? "已画第 1 条线" : "（还没有线）";
                        hasGeom = ld.HasLine1 || ld.HasLine2;
                    }
                    break;
                }
                case GeomToolKind.LinePlusPoint:
                {
                    var pd = (PointLineDistanceTask)task;
                    tipTxt = pd.HasLine
                        ? "测量线已画好：单击图上一点作为测量点（距离=点到直线垂距）。"
                        : "未设置：按住左键拖动画测量线 → 再单击一点作为测量点。";
                    doneTxt = pd.HasLine && pd.HasPoint ? "线 + 测量点已就位" : pd.HasLine ? "已画线，等测量点" : "（还没有几何）";
                    hasGeom = pd.HasLine || pd.HasPoint;
                    break;
                }
                case GeomToolKind.Seeds:
                {
                    int n = PointCount(task);
                    tipTxt = "未设置：单击「原图」上每个目标内部加一个种子点（可连续加多个）。";
                    doneTxt = n > 0 ? "已加 " + n + " 个种子点（单击可继续加）" : "（还没有种子）";
                    hasGeom = n > 0;
                    break;
                }
                case GeomToolKind.GrabCut:
                {
                    var gc = (GrabCutTask)task;
                    tipTxt = gc.InitRect.Width > 0
                        ? "前景框已设：可再拖一次画排除框（可选），或直接看抠图结果。"
                        : "未设置：按住左键拖一个框框住前景目标（第一次拖动）→ 再拖一次画排除框（可选）。";
                    doneTxt = gc.InitRect.Width > 0
                        ? string.Format("前景框 {0}x{1} @ ({2},{3})", gc.InitRect.Width, gc.InitRect.Height, gc.InitRect.X, gc.InitRect.Y)
                        : "（还没有框）";
                    hasGeom = gc.InitRect.Width > 0;
                    break;
                }
                case GeomToolKind.ThreePoints:
                {
                    var a3 = (Angle3PointTask)task;
                    tipTxt = "未设置：依次单击「顶点 → 第1个臂端点 → 第2个臂端点」（自动取点对不上时用手动）。";
                    doneTxt = a3.HasManualPoints
                        ? string.Format("三点已指定：顶点({0:F0},{1:F0})", a3.ManualPoints[0].X, a3.ManualPoints[0].Y)
                        : "（还没有手动点；重点 3 次即可）";
                    hasGeom = a3.HasManualPoints;
                    break;
                }
                case GeomToolKind.TwoPoints:
                {
                    var pp = (PointToPointTask)task;
                    tipTxt = "未设置：依次单击两个测量点（自动取点对不上时用手动）。";
                    doneTxt = pp.HasManualPoints
                        ? string.Format("两点已指定：({0:F0},{1:F0})→({2:F0},{3:F0})", pp.ManualPoints[0].X, pp.ManualPoints[0].Y, pp.ManualPoints[1].X, pp.ManualPoints[1].Y)
                        : "（还没有手动点；重点 2 次即可）";
                    hasGeom = pp.HasManualPoints;
                    break;
                }
                case GeomToolKind.FitPoints:
                {
                    int needPts = FitMinPoints(task);
                    int n = PointCount(task);
                    if (task is CircleFitTask) tipTxt = "单击加测量点（至少 " + needPts + " 点），拟合圆（自动选最大轮廓对不上时用手动）。";
                    else if (task is EllipseFitTask) tipTxt = "单击加测量点（至少 " + needPts + " 点），拟合椭圆。";
                    else if (task is LineFitTask) tipTxt = "单击加测量点（至少 " + needPts + " 点），拟合直线。";
                    else if (task is RoundnessTask) tipTxt = "单击加测量点（至少 " + needPts + " 点），评估圆度。";
                    else tipTxt = "单击加测量点（至少 " + needPts + " 点），评估直线度。";
                    tipTxt = "单击加测量点（至少 " + needPts + " 点，可继续加更准；自动取样对不上时用手动）。";
                    doneTxt = n > 0 ? "已加 " + n + " 个测量点" : "（还没有手动点）";
                    hasGeom = n > 0;
                    break;
                }
                case GeomToolKind.TwoCircles:
                {
                    var ccx = (ConcentricityTask)task;
                    tipTxt = "未设置：依次单击「外圆圆心 → 外圆圆周 → 内圆圆心 → 内圆圆周」（自动找内外圆对不上时用手动）。";
                    doneTxt = ccx.HasManualCircles
                        ? string.Format("两圆已指定：外R {0:F0}px 内R {1:F0}px", ccx.ManualOuter.R, ccx.ManualInner.R)
                        : "（还没有手动圆；点 4 次即可）";
                    hasGeom = ccx.HasManualCircles;
                    break;
                }
                default:   // 卡尺线（以及其他落到默认的）
                {
                    var cl = (ILineCaliper)task;
                    tipTxt = "未设置卡尺：在「原图」上按住左键拖一条扫描线（起点→终点），软件沿该线提取灰度剖面找边缘。";
                    doneTxt = cl.HasCaliper ? "扫描线已设置（重新拖 = 改位置/角度/长度）" : "（还没有卡尺）";
                    hasGeom = cl.HasCaliper;
                    break;
                }
            }

            string text = (hasGeom ? doneTxt + "\n" : "") + (hasGeom ? "重新在图上操作即可改；下方按钮可清除。" : tipTxt);
            return new GeomHint(text, hasGeom);
        }

        /// <summary>
        /// 清除当前算子上的几何设置。只算子实例操作，不碰界面状态；
        /// 拖拽中间态（_fitPts、预览图形）由 View 的 ResetGeomToolState 一起复位。
        /// </summary>
        public static void ClearGeometry(IVisionTask task, GeomToolKind kind)
        {
            if (task == null) return;

            switch (kind)
            {
                case GeomToolKind.Circle:
                    ((CircleCaliperTask)task).ClearCircle();
                    break;
                case GeomToolKind.TwoLines:
                    if (task is LineLineDistanceTask lld) lld.ClearGeometry();
                    else if (task is Angle2LinesTask a2c) a2c.ClearManualLines();
                    else if (task is ParallelPerpTask ppc) ppc.ClearManualLines();
                    break;
                case GeomToolKind.LinePlusPoint:
                    ((PointLineDistanceTask)task).ClearGeometry();
                    break;
                case GeomToolKind.Seeds:
                    if (task is WatershedTask w) w.ClearSeeds();
                    if (task is FloodFillSegmentTask f) f.ClearSeeds();
                    break;
                case GeomToolKind.GrabCut:
                {
                    var g = (GrabCutTask)task;
                    // 前景框与排除框一起复位，否则下一次拖框会当成"第二框"（原逻辑如此）
                    g.InitRect = new Rect();
                    g.ExcludeRect = new Rect();
                    break;
                }
                case GeomToolKind.ThreePoints:
                    ((Angle3PointTask)task).ClearManualPoints();
                    break;
                case GeomToolKind.TwoPoints:
                    ((PointToPointTask)task).ClearManualPoints();
                    break;
                case GeomToolKind.FitPoints:
                    if (task is CircleFitTask c1) c1.ClearManualPoints();
                    else if (task is EllipseFitTask e1) e1.ClearManualPoints();
                    else if (task is LineFitTask l1) l1.ClearManualPoints();
                    else if (task is RoundnessTask r1) r1.ClearManualPoints();
                    else if (task is StraightnessTask s1) s1.ClearManualPoints();
                    break;
                case GeomToolKind.TwoCircles:
                    ((ConcentricityTask)task).ClearManualCircles();
                    break;
                default:
                    ((ILineCaliper)task).ClearCaliper();
                    break;
            }
        }
    }

    /// <summary>
    /// 参数区顶部的几何提示条：一行说明 + 一个"清除几何"按钮。
    /// 原来这整块由 PipelinePage.BuildGeomHint 手工拼 TextBlock/Button，现在只暴露状态。
    /// </summary>
    public sealed class GeomHintViewModel
    {
        private bool _visible;
        private string _text = "";
        private IReadOnlyList<PanelAction> _actions = System.Array.Empty<PanelAction>();

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        public bool Visible
        {
            get => _visible;
            private set { if (_visible == value) return; _visible = value; Raise(nameof(Visible)); }
        }

        public string Text
        {
            get => _text;
            private set { if (_text == value) return; _text = value ?? ""; Raise(nameof(Text)); }
        }

        /// <summary>清除按钮（没有几何时为空 → 界面不显示按钮）</summary>
        public IReadOnlyList<PanelAction> Actions
        {
            get => _actions;
            private set { _actions = value ?? System.Array.Empty<PanelAction>(); Raise(nameof(Actions)); }
        }

        /// <summary>当前判定的几何种类（点按钮时要按它分派清除）</summary>
        public GeomToolKind Kind { get; private set; }

        public void Load(IVisionTask task)
        {
            Kind = GeomTool.Of(task);
            if (Kind == GeomToolKind.None)
            {
                Visible = false;
                Text = "";
                Actions = System.Array.Empty<PanelAction>();
                return;
            }

            var hint = GeomTool.Hint(task, Kind);
            Text = hint.Text;
            Actions = hint.HasGeom
                ? new[] { new PanelAction("清除几何（重新画）", PanelActionKind.清除几何) }
                : System.Array.Empty<PanelAction>();
            Visible = true;
        }

        private void Raise(string name)
            => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
}
