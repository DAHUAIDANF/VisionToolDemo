using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
// 注意：不能直接 using OpenCvSharp; —— 它有 Point/Size/Rect，会和 System.Windows 的同名类型冲突（CS0104）。
// 只把真正用到的类型别名进来；Rect 一律写全名 OpenCvSharp.Rect。
using Mat = OpenCvSharp.Mat;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;

namespace VisionToolDemo.Wpf.Views
{
    /// <summary>
    /// 自动化工作流页面（WPF 版节点工作台）—— MVVM 第 3 批后的视图层。
    ///
    /// 布局与交互借鉴 OpenVisionForge Studio：
    ///   左「节点库」（搜索 + 分类 chips + 卡片，双击/拖拽添加）
    ///   中「画布」（节点卡片带参数摘要与**上次耗时**、贝塞尔连线、滚轮缩放/中键平移）
    ///   右「实例属性」（参数按 schema 生成、字符串槽、连线出口）
    ///   下「抽屉」（图像与结果 / 运行日志 / 校验结果 / 运行记录）
    ///
    /// 业务全在 AutomationViewModel：节点图数据与增删改、节点库筛选、校验、运行/停止/单步、
    /// 统计与预览图、运行记录、图 JSON / 配方 / 自动备份。
    /// 这里只剩视图职责：画布控件生成与命中测试、拖动/平移/缩放的即时视觉、实例属性控件生成、
    /// 工具栏与节点库控件生成、文件对话框、JSON/示例/配方/帮助窗口。
    /// </summary>
    public partial class AutomationPage : UserControl, IShellPage
    {
        private readonly MainWindow _shell;
        private readonly Dictionary<int, Border> _nodeVisuals = new();

        /// <summary>
        /// 画布上已画出的连线与接线点。
        /// 为什么要留住引用：拖动节点时只改这几条线的几何、切换选中只改边框颜色，
        /// 而不是"清空画布重建所有控件"—— 后者在每次点击/拖动时都会重建几十个控件与位图，
        /// 是界面卡顿的典型来源。
        /// </summary>
        private readonly List<EdgeVisual> _edges = new();
        private readonly Dictionary<int, Ellipse> _ports = new();
        private int _inspectedId = int.MinValue;

        private sealed class EdgeVisual
        {
            public int From, To;
            public bool Alt;
            public Path Path;
            public PathFigure Fig;
            public BezierSegment Seg;
        }
        private int _linkFrom = -1;                 // 正在连线的源节点（-1 = 未在连线）
        private bool _dragging;
        private int _dragId = -1;
        private Point _dragStart;
        private float _dragOrigX, _dragOrigY;
        private bool _panning;
        private Point _panStart;
        private double _panOrigX, _panOrigY;
        private double _zoom = 1.0;

        /// <summary>节点卡片摘要 TextBlock 的引用（轻量刷新用：只改文本，不重建画布）</summary>
        private readonly Dictionary<int, TextBlock> _summaryTexts = new();

        /// <summary>日志刷新定时器：把 ViewModel 里的日志缓冲按帧批量刷进日志框（原来每行刷一次）</summary>
        private System.Windows.Threading.DispatcherTimer _logTimer;

        /// <summary>运行期要禁用的工具条按钮（"停止"不在其中）</summary>
        private readonly List<Button> _editButtons = new();
        private bool _syncingParams;

        private const double NodeW = 214;
        private const double NodeH = 70;

        /// <summary>ViewModel：页面业务全在这里</summary>
        internal readonly ViewModels.AutomationViewModel Vm = new();

        /// <summary>节点图别名（只读绘制用；改图一律走 Vm 的方法）</summary>
        private AutomationGraph _graph => Vm.Graph;

        public AutomationPage(MainWindow shell)
        {
            InitializeComponent();
            DataContext = Vm;
            ThemeUi.RefreshDots(ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);
            ThemeManager.RegisterPage(this);
            _shell = shell;

            _logTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(120) };
            _logTimer.Tick += (s2, e2) => Vm.FlushLog();   // 有新内容时 VM 会发 LogFlushed

            // VM → View：只接"请重画"的信号与状态转发，不接业务
            Vm.GraphChanged += OnGraphChanged;
            Vm.EdgesChanged += RebuildEdges;
            Vm.NodeSummaryChanged += UpdateNodeVisual;
            Vm.SelectionVisualsChanged += UpdateSelectionVisuals;
            Vm.InspectorInvalidated += () => BuildInspector();
            Vm.RunStateChanged += SetEditingLocked;
            Vm.LogFlushed += () => LogBox.ScrollToEnd();
            Vm.ErrorReported += OnVmError;
            Vm.PropertyChanged += OnVmPropertyChanged;

            BuildToolbar();
            BuildLibrary();
            RebuildCanvas();
            SetStatus("节点工作台就绪：双击左侧节点库条目添加节点");
        }

        public AutomationGraph Graph => Vm.Graph;

        /// <summary>切到本页时安装顶部工具条</summary>
        public void OnShown(MainWindow shell) => BuildToolbar();

        private void SetStatus(string s)
        {
            Vm.StatusText = s ?? "";
            _shell?.SetStatus(s);
        }

        private void OnVmError(string message) => Ui.Notice(message, "出错了", true);

        /// <summary>VM 属性变化里需要动界面的那几项（状态栏、分类 chips、判定配色、校验失败切页签）</summary>
        private void OnVmPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(Vm.StatusText):
                    _shell?.SetStatus(Vm.StatusText);
                    break;
                case nameof(Vm.LibraryCategories):
                    RebuildChips();
                    break;
                case nameof(Vm.VerdictBrushKey):
                    StatVerdict.SetResourceReference(TextBlock.ForegroundProperty,
                        string.IsNullOrEmpty(Vm.VerdictBrushKey) ? "FgDim" : Vm.VerdictBrushKey);
                    break;
                case nameof(Vm.HasErrors):
                    if (Vm.HasErrors) Drawer.SelectedIndex = 2;   // 切到"校验结果"
                    break;
            }
        }

        private void OnGraphChanged()
        {
            RebuildCanvas();
            BuildInspector(true);
        }

        // ================================================================ 工具栏

        private void BuildToolbar()
        {
            if (_shell == null) return;
            var items = new List<UIElement>();

            _editButtons.Clear();        // OnShown 会重建工具条：旧按钮引用作废
            Button Btn(string text, Action click, bool primary = false)
            {
                var b = new Button
                {
                    Content = text,
                    Style = (Style)FindResource(primary ? "PrimaryButton" : "FlatButton"),
                    Margin = new Thickness(0, 0, 0, 0),
                };
                b.Padding = new Thickness(14, 6, 14, 6);
                b.Margin = new Thickness(0, 0, 8, 0);
                b.Click += (_, _) => { try { click(); } catch (Exception ex) { Error(ex.Message); } };
                items.Add(b);
                return b;
            }

            Btn("运行", () => _ = Vm.RunAsync(false), true);
            Btn("干跑", () => _ = Vm.RunAsync(true));
            var stopBtn = Btn("停止", Vm.StopRun);   // 运行期唯一保持可点的工具条按钮
            var sep = new Border { Width = 1, Margin = new Thickness(0, 4, 8, 4) };
            sep.SetResourceReference(Border.BackgroundProperty, "Line");
            items.Add(sep);
            Btn("校验", Vm.ValidateNow);
            // 自动布局会把节点摊到多列：摆完顺手缩到可视区，别让右边几列藏在实例属性面板底下
            Btn("自动布局", () => { Vm.AutoLayout(); FitGraphToView(); });
            Btn("单步", Vm.StepOnce);
            Btn("保存", SaveGraphFile);
            Btn("加载", LoadGraphFile);
            Btn("示例", SampleMenu);
            Btn("JSON", ShowJson);
            Btn("配方…", RecipeMenu);
            // 除「停止」外，工具条上的按钮都会改图/换图/重跑：运行期一律禁用（见 SetEditingLocked）。
            // items 里除了按钮还有分隔条和"干跑"复选框，这里只收 Button。
            _editButtons.AddRange(items.OfType<Button>().Where(b => b != stopBtn));

            var dry = new CheckBox
            {
                Content = "干跑(只记日志)",
                IsChecked = Vm.DryRun,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            dry.Checked += (_, _) => Vm.DryRun = true;
            dry.Unchecked += (_, _) => Vm.DryRun = false;
            items.Add(dry);

            _shell.SetToolbar(items);
        }

        // ================================================================ 节点库

        private void BuildLibrary()
        {
            LibSearch.ToolTip = "输入算子名 / 节点名 / 分类任意片段";
            RebuildChips();
        }

        /// <summary>按 VM 给的分类数据画 chips（2 列 Grid 严格对齐：WrapPanel 流式列参差；3 列会溢出左栏宽度）</summary>
        private void RebuildChips()
        {
            LibChips.Children.Clear();
            LibChips.RowDefinitions.Clear();
            int chipIndex = 0;
            foreach (var c in Vm.LibraryCategories)
            {
                var chip = new ToggleButton
                {
                    Content = c.Text,
                    IsChecked = c.Selected,
                    Style = (Style)FindResource("Chip"),
                };
                string cap = c.Name;
                chip.Click += (_, _) => Vm.LibraryCategory = cap;
                LibChips.Children.Add(chip);
                Grid.SetColumn(chip, chipIndex % 2);
                Grid.SetRow(chip, chipIndex / 2);
                chipIndex++;
            }
            for (int r = 0; r < (chipIndex + 1) / 2; r++)
                LibChips.RowDefinitions.Add(new RowDefinition());
        }

        private void LibList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => AddSelectedLibraryItem(null);

        private void LibList_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            if (LibList.SelectedItem is not CatalogItem item) return;
            DragDrop.DoDragDrop(LibList, new DataObject("vtd.node", item), DragDropEffects.Copy);
        }

        private void AddSelectedLibraryItem(Point? dropAt)
        {
            if (LibList.SelectedItem is not CatalogItem item) return;
            Point at = dropAt ?? Vm.NextFreeSpot();
            Vm.AddNode(item, at.X, at.Y);
        }

        // ================================================================ 画布

        private void RebuildCanvas()
        {
            Surface.Children.Clear();
            _nodeVisuals.Clear();
            _edges.Clear();
            _ports.Clear();
            _summaryTexts.Clear();

            // 先画连线（节点覆盖在线上，视觉更清楚）
            foreach (var n in _graph.Nodes)
            {
                if (n.NextId >= 0 && _graph.Get(n.NextId) != null) AddEdge(n, _graph.Get(n.NextId), false);
                if (n.AltNextId >= 0 && _graph.Get(n.AltNextId) != null) AddEdge(n, _graph.Get(n.AltNextId), true);
            }
            foreach (var n in _graph.Nodes) AddNodeVisual(n);
            ZoomText.Text = string.Format("{0:P0}", _zoom);
        }

        /// <summary>某个节点的摘要变了：只改那一张卡片的文本与 ToolTip（不重建画布）</summary>
        private void UpdateNodeVisual(int id)
        {
            if (_summaryTexts.TryGetValue(id, out var tb)) tb.Text = Vm.SummaryOf(id);
            var n = _graph.Get(id);
            if (n != null && _nodeVisuals.TryGetValue(id, out var card)) card.ToolTip = Vm.NodeTooltip(n);
        }

        private void AddEdge(AutoNode from, AutoNode to, bool alt)
        {
            double x1 = from.X + NodeW, y1 = from.Y + NodeH / 2;
            double x2 = to.X, y2 = to.Y + NodeH / 2;
            double dx = Math.Max(40, Math.Abs(x2 - x1) / 2);

            var seg = new BezierSegment(
                new Point(x1 + dx, y1), new Point(x2 - dx, y2), new Point(x2, y2), true);
            var fig = new PathFigure { StartPoint = new Point(x1, y1) };
            fig.Segments.Add(seg);
            var geo = new PathGeometry();
            geo.Figures.Add(fig);

            var path = new Path
            {
                Data = geo,
                // 主出口灰色实线；副出口（条件/循环节点的"否"分支）黄色实线（用户要求不用虚线）
                // 用 SetResourceReference（DynamicResource 语义）绑定，主题切换（含"冻结→替换键"路径）必跟随
                StrokeThickness = 2,
                IsHitTestVisible = false,
            };
            path.SetResourceReference(Shape.StrokeProperty, alt ? "Warn" : "FgDim");
            Surface.Children.Add(path);
            _edges.Add(new EdgeVisual { From = from.Id, To = to.Id, Alt = alt, Path = path, Fig = fig, Seg = seg });
        }

        /// <summary>只重画连线（节点视觉不动）—— 连线变了但节点没变时用，避免整画布重建</summary>
        private void RebuildEdges()
        {
            foreach (var e in _edges) Surface.Children.Remove(e.Path);
            _edges.Clear();
            foreach (var n in _graph.Nodes)
            {
                if (n.NextId >= 0 && _graph.Get(n.NextId) != null) AddEdge(n, _graph.Get(n.NextId), false);
                if (n.AltNextId >= 0 && _graph.Get(n.AltNextId) != null) AddEdge(n, _graph.Get(n.AltNextId), true);
            }
        }

        /// <summary>拖动节点时只挪这几条线的几何（直接改贝塞尔控制点，不新建对象）</summary>
        private void UpdateEdgesFor(int nodeId)
        {
            foreach (var e in _edges)
            {
                if (e.From != nodeId && e.To != nodeId) continue;
                var from = _graph.Get(e.From);
                var to = _graph.Get(e.To);
                if (from == null || to == null) continue;
                double x1 = from.X + NodeW, y1 = from.Y + NodeH / 2;
                double x2 = to.X, y2 = to.Y + NodeH / 2;
                double dx = Math.Max(40, Math.Abs(x2 - x1) / 2);
                e.Fig.StartPoint = new Point(x1, y1);
                e.Seg.Point1 = new Point(x1 + dx, y1);
                e.Seg.Point2 = new Point(x2 - dx, y2);
                e.Seg.Point3 = new Point(x2, y2);
            }
        }

        /// <summary>只更新"选中/连线中"的视觉状态（边框颜色、接线点颜色）</summary>
        private void UpdateSelectionVisuals()
        {
            foreach (var kv in _nodeVisuals)
            {
                bool sel = kv.Key == Vm.SelectedId;
                kv.Value.SetResourceReference(Border.BorderBrushProperty, sel ? "Accent" : "Line");
                kv.Value.BorderThickness = new Thickness(sel ? 2 : 1);
            }
            foreach (var kv in _ports)
                kv.Value.SetResourceReference(Shape.FillProperty, kv.Key == _linkFrom ? "Warn" : "Accent");
        }

        private void AddNodeVisual(AutoNode n)
        {
            var card = new Border
            {
                Width = NodeW,
                Height = NodeH,
                CornerRadius = new CornerRadius(8),
                // SetResourceReference = DynamicResource 语义：主题切换（含冻结→替换键路径）必跟随
                BorderThickness = new Thickness(n.Id == Vm.SelectedId ? 2 : 1),
                Cursor = Cursors.SizeAll,
                Tag = n.Id,
                ToolTip = Vm.NodeTooltip(n),
            };
            card.SetResourceReference(Border.BackgroundProperty, "CardBg");
            card.SetResourceReference(Border.BorderBrushProperty, n.Id == Vm.SelectedId ? "Accent" : "Line");
            Canvas.SetLeft(card, n.X);
            Canvas.SetTop(card, n.Y);

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var head = new StackPanel { Orientation = Orientation.Horizontal };
            var idTxt = new TextBlock
            {
                Text = "#" + n.Id,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 6, 0),
            };
            idTxt.SetResourceReference(TextBlock.ForegroundProperty, "FgDim");
            head.Children.Add(idTxt);
            var titleTxt = new TextBlock
            {
                Text = AutoNodeInfo.Title(n.Kind) + (n.Kind == AutoNodeKind.VisionOp ? " · " + (n.OpName ?? "") : ""),
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "Fg");   // 显式跟随主题（原为继承，主题切换后可能残留旧色）
            head.Children.Add(titleTxt);
            grid.Children.Add(head);

            var body = new TextBlock
            {
                Text = Vm.CanvasSummary(n),
                Style = (Style)FindResource("FaintText"),
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetRow(body, 1);
            grid.Children.Add(body);
            _summaryTexts[n.Id] = body;

            // 用到模板的节点：卡片右下角挂一张模板缩略图（几个匹配节点时能一眼分清）
            FrameworkElement cardContent = grid;
            var tpl = ViewModels.AutomationViewModel.NodeUsesTemplate(n) ? _graph.GetNodeTemplate(n.Id) : null;
            if (tpl != null && !tpl.Empty())
            {
                var thumb = new Image
                {
                    Source = MatImage.ToThumbnail(tpl, 96),
                    Stretch = Stretch.Uniform,
                    Width = 46,
                    Height = 46,
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var thumbFrame = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(1),
                    Child = thumb,
                    ToolTip = Ui.Tip("本节点使用的模板图（缩略）"),
                };
                thumbFrame.SetResourceReference(Border.BackgroundProperty, "InputBg");
                thumbFrame.SetResourceReference(Border.BorderBrushProperty, "Line");
                var dock = new DockPanel();
                DockPanel.SetDock(thumbFrame, Dock.Right);
                dock.Children.Add(thumbFrame);
                dock.Children.Add(grid);
                cardContent = dock;
            }

            card.Child = cardContent;
            card.MouseLeftButtonDown += Node_MouseLeftButtonDown;
            card.MouseMove += Node_MouseMove;
            card.MouseLeftButtonUp += Node_MouseLeftButtonUp;
            card.MouseRightButtonUp += (_, _) => Vm.SelectedId = n.Id;   // VM 会发视觉/检查器信号

            // 右侧接线点：点一下开始连线，再点目标节点完成
            var port = new Ellipse
            {
                Width = 14, Height = 14,
                StrokeThickness = 1,
                Cursor = Cursors.Cross,
                ToolTip = "点这里开始连线，再点目标节点；按 Esc 取消",
            };
            port.SetResourceReference(Shape.FillProperty, n.Id == _linkFrom ? "Warn" : "Accent");
            port.SetResourceReference(Shape.StrokeProperty, "Bg");
            port.MouseLeftButtonDown += (_, e) =>
            {
                _linkFrom = _linkFrom == n.Id ? -1 : n.Id;
                SetStatus(_linkFrom >= 0
                    ? string.Format("从 #{0} 连线中：点目标节点完成；Esc 取消", _linkFrom)
                    : "已取消连线");
                UpdateSelectionVisuals();      // 只改颜色，不重建整块画布
                e.Handled = true;
            };
            Canvas.SetLeft(port, n.X + NodeW - 7);
            Canvas.SetTop(port, n.Y + NodeH / 2 - 7);
            Surface.Children.Add(port);
            _ports[n.Id] = port;

            Surface.Children.Add(card);
            _nodeVisuals[n.Id] = card;
        }

        // ---------------- 画布交互：选择 / 拖动 / 连线 / 平移 / 缩放 ----------------

        private int HitTestNode(Point canvasPoint)
        {
            for (int i = _graph.Nodes.Count - 1; i >= 0; i--)
            {
                var n = _graph.Nodes[i];
                if (canvasPoint.X >= n.X && canvasPoint.X <= n.X + NodeW
                    && canvasPoint.Y >= n.Y && canvasPoint.Y <= n.Y + NodeH) return n.Id;
            }
            return -1;
        }

        private Point ToGraph(Point device)
            => new Point((device.X - PanT.X) / _zoom, (device.Y - PanT.Y) / _zoom);

        private void Node_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Border card || card.Tag is not int id) return;
            e.Handled = true;

            // 正在连线：这一下就是"选目标节点"
            if (_linkFrom >= 0 && _linkFrom != id)
            {
                int from = _linkFrom;
                _linkFrom = -1;
                Vm.SelectedId = id;        // 触发选中视觉 + 检查器重建（出口下拉要跟着变）
                Vm.Connect(from, id);      // 连线变了：VM 发 EdgesChanged → 只重画线
                return;
            }

            Vm.SelectedId = id;
            _dragging = true;
            _dragId = id;
            _dragStart = e.GetPosition(Surface);
            var node = _graph.Get(id);
            if (node != null) { _dragOrigX = node.X; _dragOrigY = node.Y; }
            // 捕获鼠标：拖动时鼠标移出卡片也继续收到 Move/Up，不会"拖太快就丢/卡住"
            card.CaptureMouse();
            UpdateSelectionVisuals();
        }

        private void Node_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;
            var node = _graph.Get(_dragId);
            if (node == null) return;
            var p = e.GetPosition(Surface);
            float x = _dragOrigX + (float)(p.X - _dragStart.X);
            float y = _dragOrigY + (float)(p.Y - _dragStart.Y);
            Vm.MoveNode(node.Id, x, y);
            if (_nodeVisuals.TryGetValue(node.Id, out var card))
            {
                Canvas.SetLeft(card, node.X);
                Canvas.SetTop(card, node.Y);
            }
            if (_ports.TryGetValue(node.Id, out var port))
            {
                Canvas.SetLeft(port, node.X + NodeW - 7);
                Canvas.SetTop(port, node.Y + NodeH / 2 - 7);
            }
            UpdateEdgesFor(node.Id);           // 连线跟着节点走（改控制点，不重建）
        }

        private void Node_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_dragging)
            {
                _dragging = false;
                if (sender is Border card) card.ReleaseMouseCapture();
                UpdateSelectionVisuals();
            }
        }

        private void CanvasHost_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Focus();
            if (e.MiddleButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed)
            {
                _panning = true;
                _panStart = e.GetPosition(CanvasHost);
                _panOrigX = PanT.X;
                _panOrigY = PanT.Y;
                CanvasHost.CaptureMouse();
                return;
            }
            // 点空白处：如果在连线，取消；否则取消选择
            var gp = ToGraph(e.GetPosition(CanvasHost));
            if (HitTestNode(gp) < 0)
            {
                if (_linkFrom >= 0) { _linkFrom = -1; SetStatus("已取消连线"); UpdateSelectionVisuals(); }
                else Vm.SelectedId = -1;
            }
        }

        private void CanvasHost_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_panning) return;
            var p = e.GetPosition(CanvasHost);
            PanT.X = _panOrigX + (p.X - _panStart.X);
            PanT.Y = _panOrigY + (p.Y - _panStart.Y);
        }

        private void CanvasHost_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_panning)
            {
                _panning = false;
                CanvasHost.ReleaseMouseCapture();
            }
        }

        /// <summary>
        /// 「适应窗口」：把整张图的包围盒缩放到画布可视区并居中。
        /// 自动布局/载入示例/加载图之后调用 —— 分层布局会把节点排到右侧「实例属性」面板底下
        /// （画布不透明区域并不包含那条 352px 的栏），不缩一下只看得到半张图（实机复现）。
        /// 只缩不放：放大到 &gt;100% 图会糊，也不符合"看全图"的用途。
        /// </summary>
        private void FitGraphToView()
        {
            // 节点是这一帧才摆上去的：等布局跑完再量 ActualWidth，否则量到的是上一次的尺寸
            Dispatcher.BeginInvoke(new Action(() =>
            {
                double w = CanvasHost.ActualWidth, h = CanvasHost.ActualHeight;
                var nodes = Vm.Graph?.Nodes;
                if (w < 60 || h < 60 || nodes == null || nodes.Count == 0) return;

                double minX = nodes.Min(n => n.X), minY = nodes.Min(n => n.Y);
                double maxX = nodes.Max(n => n.X + NodeW), maxY = nodes.Max(n => n.Y + NodeH);
                const double pad = 24;
                double gw = Math.Max(1, maxX - minX + pad * 2), gh = Math.Max(1, maxY - minY + pad * 2);

                double zoom = Math.Max(0.3, Math.Min(1.0, Math.Min(w / gw, h / gh)));
                _zoom = zoom;
                ZoomT.ScaleX = ZoomT.ScaleY = zoom;
                ZoomText.Text = string.Format("{0:P0}", zoom);

                // 画布坐标 → 控件坐标：x_screen = x_canvas * zoom + PanT.X
                PanT.X = (w - gw * zoom) / 2 - (minX - pad) * zoom;
                PanT.Y = (h - gh * zoom) / 2 - (minY - pad) * zoom;
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void CanvasHost_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            double old = _zoom;
            double factor = e.Delta > 0 ? 1.1 : 1 / 1.1;
            double next = Math.Max(0.3, Math.Min(2.5, old * factor));
            if (Math.Abs(next - old) < 1e-6) return;

            var p = e.GetPosition(CanvasHost);
            PanT.X = p.X - (p.X - PanT.X) * (next / old);
            PanT.Y = p.Y - (p.Y - PanT.Y) * (next / old);
            _zoom = next;
            ZoomT.ScaleX = ZoomT.ScaleY = next;
            ZoomText.Text = string.Format("{0:P0}", next);
            e.Handled = true;
        }

        private void CanvasHost_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent("vtd.node") ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void CanvasHost_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("vtd.node") || e.Data.GetData("vtd.node") is not CatalogItem item) return;
            var gp = ToGraph(e.GetPosition(CanvasHost));
            Vm.AddNode(item, Math.Max(0, gp.X), Math.Max(0, gp.Y));
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            // 运行期的改图守卫：Delete 删节点是脚本级操作，窗口级快捷键不受 IsEnabled 影响
            if (Vm.IsRunning && (e.Key == Key.Delete || e.Key == Key.Back))
            {
                SetStatus("运行中：改图入口已锁定，先点「停止」再改");
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape && _linkFrom >= 0)
            {
                _linkFrom = -1;
                SetStatus("已取消连线");
                UpdateSelectionVisuals();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Delete && Vm.SelectedId >= 0)
            {
                Vm.RemoveNode(Vm.SelectedId);   // VM 发 GraphChanged → 重建画布与检查器
                e.Handled = true;
                return;
            }
            base.OnKeyDown(e);
        }

        // ================================================================ 实例属性（动态构控件，属视图）

        private void BuildInspector(bool force = false)
        {
            // 同一个节点重复点选时不用重建：面板内容没变，重建纯属浪费（每次要新建二十几个控件）
            if (!force && _inspectedId == Vm.SelectedId && InspHost.Children.Count > 0) return;
            _inspectedId = Vm.SelectedId;

            InspHost.Children.Clear();
            var n = _graph.Get(Vm.SelectedId);
            if (n == null)
            {
                InspTitle.Text = "未选中节点";
                InspHost.Children.Add(new TextBlock
                {
                    Text = "在画布上点一个节点，这里会列出它的参数与输入内容。\n\n" +
                           "提示：双击左侧节点库条目添加节点；点节点右侧圆点再点目标节点即可连线；" +
                           "滚轮缩放、中键平移、Esc 取消连线、Delete 删除选中节点。",
                    Style = (Style)FindResource("FaintText"),
                    TextWrapping = TextWrapping.Wrap,
                });
                return;
            }

            InspTitle.Text = string.Format("#{0}  {1}{2}", n.Id, AutoNodeInfo.Title(n.Kind),
                n.Kind == AutoNodeKind.VisionOp ? "  ·  " + (n.OpName ?? "(未选算子)") : "");

            AddSection("流程连线");
            AddExitCombo(n, "主出口 →", false);
            AddExitCombo(n, "副出口 →", true);

            AddSection("输入内容");
            var slots = AutoNodeInfo.StringSlots(n.Kind);
            if (slots.Length > 0)
            {
                for (int i = 0; i < slots.Length; i++) AddStringSlot(n, i, slots[i].Name, slots[i].Tip, slots[i].MultiLine);
            }
            else
            {
                AddStringSlot(n, 0, LegacySlotLabel(n.Kind, 0), "支持 {变量} 插值", false);
                AddStringSlot(n, 1, LegacySlotLabel(n.Kind, 1), "支持 {变量} 插值", false);
            }

            if (n.Kind == AutoNodeKind.SetVar) AddSetVarRefPickers(n);

            var defs = AutoNodeInfo.Params(n);
            if (defs != null && defs.Length > 0)
            {
                AddSection("参数");
                for (int i = 0; i < defs.Length; i++) AddParamRow(n, i, defs[i]);
            }

            if (ViewModels.AutomationViewModel.NodeUsesTemplate(n))
            {
                AddSection("模板图");
                AddTemplateRow(n);
            }

            AddSection("操作");
            var del = new Button { Content = "删除该节点", Style = (Style)FindResource("FlatButton") };
            del.Click += (_, _) => Vm.RemoveNode(n.Id);
            InspHost.Children.Add(del);
        }

        private static string LegacySlotLabel(AutoNodeKind kind, int slot) => (kind, slot) switch
        {
            (AutoNodeKind.Key, 0) => "文本 / 变量名",
            (AutoNodeKind.Key, 1) => "按键 / 组合键",
            (AutoNodeKind.Popup, 0) => "弹窗正文",
            (AutoNodeKind.SetVar, 0) => "变量名",
            (AutoNodeKind.SetVar, 1) => "固定文本（值来源=固定文本 时用）",
            (AutoNodeKind.Capture, 0) => "保存目录（留空=程序目录\\截图）",
            // 相机取图同样只有"保存目录"一个字符串槽（位号走全局变量，不必再占一栏）
            (AutoNodeKind.CameraGrab, 0) => "保存目录（留空=程序目录\\运行记录，监视墙默认目录）",
            (AutoNodeKind.CameraGrab, 1) => "（本节点不用）",
            (AutoNodeKind.Condition, 0) => "变量名（判断依据=全局变量 时用）",
            (AutoNodeKind.Condition, 1) => "比较值",
            (AutoNodeKind.Loop, 0) => "变量名（次数来源=全局变量 时用）",
            (AutoNodeKind.Click, 0) => "变量名（坐标变量模式≠0；也可写两个变量 x,y）",
            (AutoNodeKind.Ocr, 0) => "识别结果写入的变量名",
            (_, 0) => "文本",
            (_, _) => "按键",
        };

        private void AddSection(string title)
        {
            InspHost.Children.Add(new TextBlock
            {
                Text = title,
                Style = (Style)FindResource("SectionHeader"),
                Margin = new Thickness(0, InspHost.Children.Count == 0 ? 0 : 10, 0, 6),
            });
        }

        private void AddExitCombo(AutoNode n, string label, bool alt)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var lb = new TextBlock { Text = label, Style = (Style)FindResource("DimText"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(lb, 0);
            row.Children.Add(lb);

            var cbo = new ComboBox();
            cbo.Items.Add("（无）");
            foreach (var other in _graph.Nodes.Where(x => x.Id != n.Id))
                cbo.Items.Add(string.Format("#{0} {1}", other.Id, AutoNodeInfo.Title(other.Kind)));
            int cur = alt ? n.AltNextId : n.NextId;
            var curNode = _graph.Get(cur);
            cbo.SelectedIndex = curNode == null ? 0 : cbo.Items.IndexOf(string.Format("#{0} {1}", curNode.Id, AutoNodeInfo.Title(curNode.Kind)));
            if (cbo.SelectedIndex < 0) cbo.SelectedIndex = 0;
            cbo.SelectionChanged += (_, _) => Vm.SetExit(n.Id, alt, ParseNodeId(cbo.SelectedItem as string));
            Grid.SetColumn(cbo, 1);
            row.Children.Add(cbo);
            InspHost.Children.Add(row);
        }

        private static int ParseNodeId(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.StartsWith("#")) return -1;
            int sp = text.IndexOf(' ');
            string num = sp > 0 ? text.Substring(1, sp - 1) : text.Substring(1);
            return int.TryParse(num, out int id) ? id : -1;
        }

        private void AddStringSlot(AutoNode n, int slot, string label, string tip, bool multiLine)
        {
            InspHost.Children.Add(new TextBlock
            {
                Text = label,
                Style = (Style)FindResource("DimText"),
                Margin = new Thickness(0, 2, 0, 3),
                ToolTip = Ui.Tip(tip),
            });

            if (multiLine)
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var preview = new TextBox
                {
                    Text = _graph.GetNodeString(n.Id, slot),
                    IsReadOnly = true,
                    MaxHeight = 60,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    ToolTip = "点右侧「编辑…」用大窗口写（多行内容）",
                };
                var btn = new Button { Content = "编辑…", Style = (Style)FindResource("FlatButton"), Margin = new Thickness(6, 0, 0, 0) };
                btn.Click += (_, _) =>
                {
                    // 表达式节点：编辑弹窗右上角带"表达式帮助"（其余槽位不带）
                    string help = (n.Kind == AutoNodeKind.Expression && slot == 0) ? ExpressionHelpText : null;
                    string text = EditLongText(label, _graph.GetNodeString(n.Id, slot), help);
                    if (text == null) return;
                    Vm.SetNodeString(n.Id, slot, text);
                    RebuildCanvas();
                    BuildInspector(true);
                };
                Grid.SetColumn(preview, 0);
                Grid.SetColumn(btn, 1);
                row.Children.Add(preview);
                row.Children.Add(btn);
                InspHost.Children.Add(row);
                return;
            }

            var box = new TextBox { Text = _graph.GetNodeString(n.Id, slot), ToolTip = Ui.Tip(tip) };
            box.TextChanged += (_, _) => Vm.SetNodeString(n.Id, slot, box.Text);   // VM 发 NodeSummaryChanged → 只更新这张卡片
            InspHost.Children.Add(box);
        }

        private void AddParamRow(AutoNode n, int index, TaskParamDesc def)
        {
            Vm.NormalizeParams();
            int cur = n.Params != null && index < n.Params.Length ? n.Params[index] : def.DefaultValue;

            var wrap = new StackPanel
            {
                Margin = new Thickness(0, 2, 0, 6),
                ToolTip = Ui.Tip(ParamDisplay.HelpText(def)),   // 图例 + 范围/默认 + 算子说明，永不空
            };
            // 参数名 + 取值图例（如「区域   0=全屏 1=主屏 2=自定」），再一行当前值的人话
            wrap.Children.Add(new TextBlock
            {
                Text = ParamDisplay.LabelText(def),
                Style = (Style)FindResource("DimText"),
                TextWrapping = TextWrapping.Wrap,
            });
            wrap.Children.Add(new TextBlock
            {
                Text = ParamDisplay.NameOf(def) + " = " + ParamDisplay.ValueText(def, cur),
                Style = (Style)FindResource("MonoText"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            });

            var row = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });

            if (def.Max - def.Min > 400)
            {
                var only = new TextBox { Text = cur.ToString(CultureInfo.InvariantCulture) };
                only.TextChanged += (_, _) =>
                {
                    if (_syncingParams) return;
                    if (!int.TryParse(only.Text, out int v)) return;
                    v = Math.Max(def.Min, Math.Min(def.Max, v));
                    SetParam(n, index, v, def, wrap);
                };
                Grid.SetColumn(only, 0);
                row.Children.Add(only);
            }
            else
            {
                var slider = new Slider
                {
                    Minimum = def.Min,
                    Maximum = def.Max,
                    Value = Math.Max(def.Min, Math.Min(def.Max, cur)),
                    IsSnapToTickEnabled = true,
                    TickFrequency = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var num = new TextBox { Text = cur.ToString(CultureInfo.InvariantCulture), Margin = new Thickness(6, 0, 0, 0) };
                slider.ValueChanged += (_, _) =>
                {
                    if (_syncingParams) return;
                    int v = (int)Math.Round(slider.Value);
                    _syncingParams = true;
                    num.Text = v.ToString(CultureInfo.InvariantCulture);
                    _syncingParams = false;
                    SetParam(n, index, v, def, wrap);
                };
                num.TextChanged += (_, _) =>
                {
                    if (_syncingParams) return;
                    if (!int.TryParse(num.Text, out int v)) return;
                    v = Math.Max(def.Min, Math.Min(def.Max, v));
                    _syncingParams = true;
                    slider.Value = v;
                    _syncingParams = false;
                    SetParam(n, index, v, def, wrap);
                    num.Text = v.ToString(CultureInfo.InvariantCulture);
                };
                Grid.SetColumn(slider, 0);
                Grid.SetColumn(num, 1);
                row.Children.Add(slider);
                row.Children.Add(num);
            }

            wrap.Children.Add(row);
            InspHost.Children.Add(wrap);
        }

        private void SetParam(AutoNode n, int index, int value, TaskParamDesc def, StackPanel wrap)
        {
            Vm.SetNodeParam(n.Id, index, value);
            // 第 2 行才是"当前值"，随拖动手柄/输入框实时更新（第 1 行是固定的取值图例）
            if (wrap.Children.Count > 1 && wrap.Children[1] is TextBlock lb)
                lb.Text = ParamDisplay.NameOf(def) + " = " + ParamDisplay.ValueText(def, value);
        }

        private void AddSetVarRefPickers(AutoNode n)
        {
            InspHost.Children.Add(new TextBlock
            {
                Text = "取值来源（比手打节点 id 友好）",
                Style = (Style)FindResource("DimText"),
                Margin = new Thickness(0, 8, 0, 3),
            });

            var nodeCbo = new ComboBox();
            nodeCbo.Items.Add("（不用：按上面的“值来源”取）");
            foreach (var other in _graph.Nodes.Where(x => x.Id != n.Id && x.Id < n.Id))
                nodeCbo.Items.Add(string.Format("#{0} {1}", other.Id, AutoNodeInfo.Title(other.Kind)));
            int refId = n.Params != null && n.Params.Length > 1 ? n.Params[1] : 0;
            nodeCbo.SelectedIndex = 0;
            for (int i = 1; i < nodeCbo.Items.Count; i++)
                if (ParseNodeId(nodeCbo.Items[i] as string) == refId) nodeCbo.SelectedIndex = i;

            var itemCbo = new ComboBox();
            foreach (string name in NodeOutput.ItemNames) itemCbo.Items.Add(name);
            int refItem = n.Params != null && n.Params.Length > 2 ? Math.Clamp(n.Params[2], 0, NodeOutput.ItemNames.Length - 1) : 0;
            itemCbo.SelectedIndex = refItem;

            nodeCbo.SelectionChanged += (_, _) => Vm.SetSetVarRef(n.Id, ParseNodeId(nodeCbo.SelectedItem as string), Math.Max(0, itemCbo.SelectedIndex));
            itemCbo.SelectionChanged += (_, _) => Vm.SetSetVarRef(n.Id, ParseNodeId(nodeCbo.SelectedItem as string), Math.Max(0, itemCbo.SelectedIndex));
            InspHost.Children.Add(nodeCbo);
            InspHost.Children.Add(itemCbo);
        }

        private void AddTemplateRow(AutoNode n)
        {
            var t = _graph.GetNodeTemplate(n.Id);
            InspHost.Children.Add(new TextBlock
            {
                Text = t == null || t.Empty() ? "还没导入模板图" : string.Format("已导入 {0}x{1}", t.Cols, t.Rows),
                Style = (Style)FindResource(t == null || t.Empty() ? "FaintText" : "DimText"),
                Margin = new Thickness(0, 0, 0, 4),
            });

            if (t != null && !t.Empty())
            {
                // 模板缩略图：手上有好几个匹配节点时，"这个节点的模板是哪张"必须一眼可见
                var thumb = new Image
                {
                    Source = MatImage.ToThumbnail(t, 180),
                    Stretch = Stretch.Uniform,
                    MaxWidth = 180,
                    MaxHeight = 120,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                var thumbFrame2 = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(3),
                    Margin = new Thickness(0, 0, 0, 6),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = thumb,
                    ToolTip = Ui.Tip("当前节点的模板图（按比例缩略）。"),
                };
                thumbFrame2.SetResourceReference(Border.BackgroundProperty, "InputBg");
                thumbFrame2.SetResourceReference(Border.BorderBrushProperty, "Line");
                InspHost.Children.Add(thumbFrame2);
            }

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var imp = new Button { Content = "导入模板图…", Style = (Style)FindResource("FlatButton") };
            imp.Click += (_, _) =>
            {
                var dlg = new OpenFileDialog
                {
                    Title = "导入模板图（小图，从屏幕或图片上裁下来的目标）",
                    Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|所有文件|*.*",
                };
                if (dlg.ShowDialog() != true) return;
                Vm.SetNodeTemplate(n.Id, dlg.FileName);   // 读图 + 写入 + 事件重画都在 VM 里
            };
            row.Children.Add(imp);

            if (t != null && !t.Empty())
            {
                var clr = new Button { Content = "清除模板", Style = (Style)FindResource("FlatButton"), Margin = new Thickness(6, 0, 0, 0) };
                clr.Click += (_, _) => Vm.ClearNodeTemplate(n.Id);
                row.Children.Add(clr);
            }
            InspHost.Children.Add(row);
        }

        private string EditLongText(string title, string current, string helpText = null)
        {
            var win = new Window
            {
                Title = "编辑 —— " + title,
                Width = 700,
                Height = 520,
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                // 深色弹窗必须显式给亮色前景：Window 默认前景是黑色，
                // 某些控件在深色背景上会显示成黑字看不清（用户反馈"弹窗的字看不清"）
                // 用 SetResourceReference 绑定，主题切换（含"冻结→替换键"路径）必跟随
            };
            win.SetResourceReference(Window.BackgroundProperty, "Bg");
            win.SetResourceReference(Window.ForegroundProperty, "Fg");
            var grid = new Grid { Margin = new Thickness(10) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // 右上角"帮助"（表达式节点等需要说明编写语法的槽位传 helpText）
            if (helpText != null)
            {
                var head = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
                var helpBtn = new Button
                {
                    Content = "表达式帮助",
                    Style = (Style)FindResource("FlatButton"),
                    Height = 28,
                    Padding = new Thickness(14, 4, 14, 4),
                    ToolTip = Ui.Tip("点开看表达式怎么编写：变量、赋值、运算符、函数清单与示例"),
                };
                DockPanel.SetDock(helpBtn, Dock.Right);
                head.Children.Add(helpBtn);
                helpBtn.Click += (_, _) => ShowHelpWindow(title, helpText);
                Grid.SetRow(head, 0);
                grid.Children.Add(head);
            }

            var box = new TextBox
            {
                Text = current ?? "",
                AcceptsReturn = true,
                AcceptsTab = true,
                TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = (FontFamily)FindResource("MonoFont"),
            };
            Grid.SetRow(box, 1);
            grid.Children.Add(box);

            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            string result = null;
            var ok = new Button { Content = "确定", Style = (Style)FindResource("PrimaryButton"), Width = 90 };
            var cancel = new Button { Content = "取消", Style = (Style)FindResource("FlatButton"), Width = 90, Margin = new Thickness(8, 0, 0, 0) };
            ok.Click += (_, _) => { result = box.Text; win.DialogResult = true; };
            cancel.Click += (_, _) => { win.DialogResult = false; };
            bar.Children.Add(ok);
            bar.Children.Add(cancel);
            Grid.SetRow(bar, 2);
            grid.Children.Add(bar);

            win.Content = grid;
            return win.ShowDialog() == true ? result : null;
        }

        /// <summary>
        /// 表达式帮助内容（"T|" = 小节标题，"C|" = 等宽代码块，"N|" = 普通说明，空行 = 间距）。
        /// 与 ExpressionEvaluator 的语法保持同步。
        /// </summary>
        private static readonly string ExpressionHelpText =
            "T|表达式怎么写\n" +
            "N|表达式节点算一个值，可以写进变量，供后面的节点用 {变量名} 引用。\n" +
            "\n" +
            "T|1. 直接算一个值\n" +
            "C|   {中心横坐标} + 20\n" +
            "C|   {得分} * 100\n" +
            "C|   拼接(\"订单 \", {订单号}, \" 已登记\")\n" +
            "\n" +
            "T|2. 变量赋值（用 ; 分隔多句，类型声明可写可不写）\n" +
            "C|   int n=1;  n=n+1;\n" +
            "C|   n = 1;\n" +
            "C|   n = n + 1;\n" +
            "N|赋值会写进全局变量表，后面的节点（弹窗/输入/截图目录名…）用 {n} 就能引用。\n" +
            "\n" +
            "T|3. 运算符\n" +
            "N|+ - * / % 四则与取模。+ 两边只要有一边是字符串就按拼接。\n" +
            "N|== != < <= > >= 比较（两边都能当数字就按数值比）。\n" +
            "N|&& || ! 逻辑；也能写 并且 / 或者 / 是 / 否。\n" +
            "\n" +
            "T|4. 常用函数（不区分大小写，中文名也行）\n" +
            "C|   取整/INT   四舍五入/ROUND   绝对值/ABS   最小/MIN   最大/MAX\n" +
            "C|   长度/LEN   子串/SUB   替换/REPLACE   包含/CONTAINS   拼接/CONCAT\n" +
            "C|   去空格/TRIM   大写/UPPER   小写/LOWER   正则/REGEX   现在/NOW\n" +
            "C|   如果/IF   毫米/MM   像素/PX   比例尺/SCALE\n" +
            "N|例：如果({得分} > 0.9, \"OK\", \"NG\")；正则({识别结果}, \"\\d{4,6}\")。\n" +
            "\n" +
            "T|5. 变量引用\n" +
            "N|花括号 {变量名} 和直接写变量名 n 都行；还没写过的变量会报错（提示先赋值）。\n" +
            "N|也可以把结果存进变量：在下面的“结果变量名”框里填名字即可。\n";

        /// <summary>弹一个可滚动、带代码块的帮助窗口（深色主题，与界面一致）</summary>
        private void ShowHelpWindow(string title, string helpText)
        {
            var win = new Window
            {
                Title = "帮助 —— " + title,
                Width = 640,
                Height = 580,
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
            };
            win.SetResourceReference(Window.BackgroundProperty, "Bg");
            win.SetResourceReference(Window.ForegroundProperty, "Fg");

            var panel = new StackPanel { Margin = new Thickness(18) };
            foreach (string line in helpText.Replace("\r", "").Split('\n'))
            {
                if (line.Length == 0)
                {
                    panel.Children.Add(new Border { Height = 8 });
                    continue;
                }
                if (line.StartsWith("T|"))
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = line.Substring(2),
                        Style = (Style)FindResource("SectionHeader"),
                        Margin = new Thickness(0, 6, 0, 6),
                    });
                }
                else if (line.StartsWith("C|"))
                {
                    var codeBd = new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(12, 8, 12, 8),
                        Margin = new Thickness(0, 3, 0, 3),
                        Child = new TextBlock
                        {
                            Text = line.Substring(2),
                            FontFamily = (FontFamily)FindResource("MonoFont"),
                            FontSize = 13,
                            TextWrapping = TextWrapping.Wrap,
                        },
                    };
                    codeBd.SetResourceReference(Border.BackgroundProperty, "CardBg");
                    (codeBd.Child as TextBlock).SetResourceReference(TextBlock.ForegroundProperty, "Fg");
                    panel.Children.Add(codeBd);
                }
                else if (line.StartsWith("N|"))
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = line.Substring(2),
                        Style = (Style)FindResource("DimText"),
                        Margin = new Thickness(0, 2, 0, 2),
                    });
                }
            }
            panel.Children.Add(new Border { Height = 6 });

            var ok = new Button { Content = "关闭", Style = (Style)FindResource("PrimaryButton"), Width = 90, HorizontalAlignment = HorizontalAlignment.Right };
            ok.Click += (_, _) => win.Close();
            panel.Children.Add(ok);

            win.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel };
            win.ShowDialog();
        }

        // ================================================================ 运行期联锁

        /// <summary>
        /// 运行期把"会改图"的界面入口整体锁掉。
        ///
        /// 执行器在后台线程跑，界面不再是"执行时被冻住所以改不了"。此时用户若添加/删除节点、
        /// 改参数、导入模板、换图或加载另一份配方，后台线程正在读的 Nodes/Params/模板 Mat 就会被改掉或释放 ——
        /// 轻则结果错乱，重则 Mat 已释放导致的崩溃。宁可拦入口，也不改数据（不加锁、不死等）。
        /// 「停止」和结果抽屉（日志/校验/记录）保持可用，界面上不会看起来像死了。
        /// </summary>
        private void SetEditingLocked(bool locked)
        {
            try
            {
                LibList.IsEnabled = !locked;         // 节点库（双击/拖拽添加）
                CanvasHost.IsEnabled = !locked;      // 画布（拖动节点、连线、框选）
                InspHost.IsEnabled = !locked;        // 实例属性（参数、文本、模板）
                foreach (var b in _editButtons) b.IsEnabled = !locked;
            }
            catch (Exception ex)
            {
                // 联锁失败不该让运行本身失败，但要留痕
                AppLog.Warn("自动化：设置运行期编辑锁失败", ex);
            }
        }

        // ================================================================ 抽屉里的双击定位

        private void IssueList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (IssueList.SelectedItem is not ViewModels.AutomationViewModel.IssueRow row) return;
            if (row.NodeId <= 0) return;
            Vm.SelectedId = row.NodeId;     // VM 发视觉/检查器信号
            SetStatus("已定位到节点 #" + row.NodeId);
        }

        private void RecordList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (RecordList.SelectedItem is not ViewModels.AutomationViewModel.RecordRow row) return;
            Vm.OpenRecordDir(row.Dir);
        }

        // ================================================================ 图 / JSON / 示例 / 配方（对话框在视图，落盘在 VM）

        private void ShowJson()
        {
            string json = Vm.ExportJson();
            var win = new Window
            {
                Title = "节点图 JSON（可复制/保存，就是保存到文件的同一份）",
                Width = 760,
                Height = 620,
                Owner = Window.GetWindow(this),
            };
            win.SetResourceReference(Window.BackgroundProperty, "Bg");
            win.SetResourceReference(Window.ForegroundProperty, "Fg");
            var grid = new Grid { Margin = new Thickness(10) };
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var box = new TextBox
            {
                Text = json,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = (FontFamily)FindResource("MonoFont"),
            };
            grid.Children.Add(box);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            var copy = new Button { Content = "复制", Style = (Style)FindResource("FlatButton"), Width = 90 };
            copy.Click += (_, _) => { try { Clipboard.SetText(json); SetStatus("JSON 已复制到剪贴板"); } catch { } };
            var close = new Button { Content = "关闭", Style = (Style)FindResource("PrimaryButton"), Width = 90, Margin = new Thickness(8, 0, 0, 0) };
            close.Click += (_, _) => win.Close();
            bar.Children.Add(copy);
            bar.Children.Add(close);
            Grid.SetRow(bar, 1);
            grid.Children.Add(bar);
            win.Content = grid;
            win.ShowDialog();
        }

        private void SaveGraphFile()
        {
            var dlg = new SaveFileDialog
            {
                Title = "保存节点图",
                Filter = "节点图 (*.autograph.json)|*.autograph.json|JSON|*.json",
                FileName = "工作流.autograph.json",
            };
            if (dlg.ShowDialog() != true) return;
            Vm.SaveGraphTo(dlg.FileName);
        }

        private void LoadGraphFile()
        {
            var dlg = new OpenFileDialog
            {
                Title = "加载节点图",
                Filter = "节点图 (*.autograph.json)|*.autograph.json|JSON|*.json|所有文件|*.*",
            };
            if (dlg.ShowDialog() != true) return;
            Vm.LoadGraphFrom(dlg.FileName);
            FitGraphToView();
        }

        /// <summary>「示例」菜单：内置几个可直接载入的流程样本，免手搭节点图。</summary>
        private void SampleMenu()
        {
            var win = new Window
            {
                Title = "内置流程示例",
                Width = 480,
                Height = 380,
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            win.SetResourceReference(Window.BackgroundProperty, "Bg");
            win.SetResourceReference(Window.ForegroundProperty, "Fg");
            // 用 Grid 两行（说明 Auto + 列表 *）而不是 StackPanel：
            // StackPanel 在纵向上给子元素无限高度，里面的 ScrollViewer 会被撑到内容全高，
            // 于是既不出滚动条、也滚不动（窗口外那部分直接看不到）。Grid 的 * 行才有确定高度，滚动才生效。
            var grid = new Grid { Margin = new Thickness(16) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var intro = new TextBlock
            {
                Text = "选择一个内置示例载入画布（当前画布会被替换）。样本覆盖变量/表达式/条件/循环/规则，以及网页自动化与「USB 相机拍一张 → 上监视墙」的完整闭环，可直接运行或改造。",
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)FindResource("DimText"),
                Margin = new Thickness(0, 0, 0, 12),
            };
            Grid.SetRow(intro, 0);
            grid.Children.Add(intro);
            // 示例卡片列表包进滚动条：样本多时窗口高度放不下，可上下滚动查看（DPI 缩放也不裁）
            var listHost = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                // 焦点给到列表，鼠标滚轮落在卡片上也能滚；无焦点时 WPF 不会把滚轮转给 ScrollViewer
                Focusable = true,
            };
            Grid.SetRow(listHost, 1);
            grid.Children.Add(listHost);
            var listPanel = new StackPanel();
            foreach (var sample in AutomationSamples.Items)
            {
                var card = new Border
                {
                    Style = (Style)FindResource("Card"),
                    Margin = new Thickness(0, 0, 0, 8),
                };
                var sp = new StackPanel { Margin = new Thickness(10) };
                sp.Children.Add(new TextBlock { Text = sample.Title, Style = (Style)FindResource("CardTitle") });
                sp.Children.Add(new TextBlock
                {
                    Text = sample.Note,
                    Style = (Style)FindResource("CardSub"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0),
                });
                var load = new Button
                {
                    Content = "载入此示例",
                    Style = (Style)FindResource("FlatButton"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 6, 0, 0),
                };
                string json = sample.Json;
                load.Click += (_, _) => { Vm.ImportJson(json, sample.Title); win.Close(); FitGraphToView(); };
                sp.Children.Add(load);
                card.Child = sp;
                listPanel.Children.Add(card);
            }
            listHost.Content = listPanel;
            win.Content = grid;
            win.ShowDialog();
        }

        private void RecipeMenu()
        {
            var win = new Window
            {
                Title = "配方（参数预设）",
                Width = 420,
                Height = 260,
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            win.SetResourceReference(Window.BackgroundProperty, "Bg");
            win.SetResourceReference(Window.ForegroundProperty, "Fg");
            var panel = new StackPanel { Margin = new Thickness(14) };
            panel.Children.Add(new TextBlock
            {
                Text = "配方 = 把所有节点的参数与输入内容存成一份预设，换产品时一键套用。",
                Style = (Style)FindResource("DimText"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
            });
            var save = new Button { Content = "保存当前为配方…", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(0, 0, 0, 8) };
            save.Click += (_, _) => { SaveRecipe(); win.Close(); };
            var load = new Button { Content = "套用已有配方…", Style = (Style)FindResource("FlatButton") };
            load.Click += (_, _) => { ApplyRecipe(); win.Close(); };
            panel.Children.Add(save);
            panel.Children.Add(load);
            win.Content = panel;
            win.ShowDialog();
        }

        private void SaveRecipe()
        {
            var dlg = new SaveFileDialog
            {
                Title = "保存配方",
                Filter = "配方 (*.recipe.json)|*.recipe.json|JSON|*.json",
                FileName = "配方.recipe.json",
            };
            if (dlg.ShowDialog() != true) return;
            Vm.SaveRecipeTo(dlg.FileName);
        }

        private void ApplyRecipe()
        {
            var dlg = new OpenFileDialog { Title = "套用配方", Filter = "配方 (*.recipe.json)|*.recipe.json|JSON|*.json|所有文件|*.*" };
            if (dlg.ShowDialog() != true) return;
            Vm.ApplyRecipeFrom(dlg.FileName);   // 工程师权限闸门在 VM 里
        }

        private void Error(string message)
        {
            SetStatus("出错：" + message);
            Ui.Notice(message, "出错了", true);
        }

        /// <summary>顶栏主题色点点击：应用主题并刷新本页色点（全软件风格统一）</summary>
        private void ThemeDot_Click(object sender, MouseButtonEventArgs e)
        {
            ThemeUi.ApplyFromClick(sender as Border, ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);
        }
    }
}
