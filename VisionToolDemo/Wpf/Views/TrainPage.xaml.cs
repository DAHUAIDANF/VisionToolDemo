using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VisionToolDemo.Wpf.Views
{
    /// <summary>
    /// 文件路径 → 缩略图（标注图片列表用）。
    /// 只按 44px 高解码（不是解整张原图），并按"路径+修改时间"缓存最近 200 张：
    /// 列表开了虚拟化后，来回滚动会把同一个缩略图反复要一遍，没有缓存就等于每次都重解码。
    /// </summary>
    public sealed class FileToImageConverter : System.Windows.Data.IValueConverter
    {
        private const int ThumbHeight = 44;
        private const int CacheCapacity = 200;

        private static readonly Vision.Train.LruCache<string, System.Windows.Media.Imaging.BitmapImage> Cache
            = new(CacheCapacity);

        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var path = value as string;
            if (string.IsNullOrEmpty(path)) return null;
            string key = path;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return null;
                // 缓存键带修改时间：同名文件被覆盖后不会拿到旧缩略图
                key = path + "|" + fi.LastWriteTimeUtc.Ticks;
            }
            catch { return null; }

            if (Cache.TryGet(key, out var cached)) return cached;
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.DecodePixelHeight = ThumbHeight;
                using (var fs = File.OpenRead(path))
                {
                    bmp.StreamSource = fs;   // 用流读：不长期占用文件句柄
                    bmp.EndInit();
                }
                bmp.Freeze();
                Cache.Set(key, bmp);
                return bmp;
            }
            catch { return null; }
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// 训练页 View（MVVM 第 2 批：业务已整体下沉到 TrainViewModel）。
    ///
    /// 这里只保留"看得见的手"：
    ///  - 画布坐标换算（显示 ↔ 像素）与命中测试（框/四角手柄）；
    ///  - 鼠标三态（拖新框 / 移动 / 缩放）的进行时状态机，以及 Canvas 上画框、画标签、画手柄；
    ///  - 训练曲线与混淆矩阵的绘制（Canvas/Grid 元素构建）；
    ///  - 缩略图滚动、适应窗口切换、主题色点。
    ///
    /// 训练、标注数据、配置、命令、日志、断点全部在 TrainViewModel；View 通过
    /// 属性/命令读数据，通过 OverlayInvalidated / ChartsInvalidated / ConfusionInvalidated
    /// / ScrollSelectedIntoViewRequested 四个事件得到"请重画"的信号。
    /// </summary>
    public partial class TrainPage : UserControl
    {
        internal readonly ViewModels.TrainViewModel Vm = new();

        // ===== 画布拖拽状态（纯视图：鼠标在界面上的进行时状态，不落数据层） =====
        private enum AnnotEditMode { None, Draw, Move, Resize }
        private AnnotEditMode _annotEditMode = AnnotEditMode.None;
        private int _annotResizeCorner;
        private Point _annotEditStart;
        private OpenCvSharp.Rect _annotEditStartRect;
        private bool _annotDragging;
        private Point _annotDragStart;
        private Point _annotDragEnd;

        public TrainPage()
        {
            InitializeComponent();
            DataContext = Vm;

            // VM 说"该重画了"，View 只负责把像素画出来
            Vm.OverlayInvalidated += RedrawOverlay;
            Vm.ChartsInvalidated += DrawCharts;
            Vm.ConfusionInvalidated += () => BuildConfusion(Vm.Confusion, Vm.ConfusionLabels);
            Vm.ScrollSelectedIntoViewRequested += ScrollAnnotSelIntoView;

            // 日志每 200ms 合并写入一次，写完把末尾滚进来
            Vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ViewModels.TrainViewModel.LogText)) TrainLog.ScrollToEnd();
            };

            InitThemeDots();
            BuildConfusion(null, null);   // 空态提示（尚未训练）
            ThemeManager.RegisterPage(this);

            // 页面是导航宿主里的 UserControl：切走会 Unloaded、切回来会再次 Loaded。
            // 日志定时器必须在 Loaded 时重新起来（只在构造里 Start 的话，切一次页面日志就不刷了）。
            Loaded += (_, _) => Vm.OnPageLoaded();
            Unloaded += (_, _) => Vm.OnPageUnloaded();
        }

        /// <summary>顶栏主题色点：颜色取各主题强调色，当前主题用粗边框高亮（与全软件统一）</summary>
        private void InitThemeDots() => ThemeUi.RefreshDots(ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);

        /// <summary>主题色点点击：应用主题并刷新高亮（画布配色跟着主题走，重画一次）</summary>
        private void ThemeDot_Click(object sender, MouseButtonEventArgs e)
        {
            ThemeUi.ApplyFromClick(sender as Border, ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);
            RedrawOverlay();
            BuildConfusion(Vm.Confusion, Vm.ConfusionLabels);   // 混淆矩阵结构格颜色跟随主题
            DrawCharts();
        }

        // ============================== 画布交互（鼠标三态） ==============================

        /// <summary>当前图已入库标注框（与 VM 的选中下标同序）</summary>
        private IReadOnlyList<Vision.Train.AnnotBox> CurAnnotItems() => Vm.CurrentBoxes();

        /// <summary>标注框 → 像素矩形</summary>
        private static OpenCvSharp.Rect ItemRect(Vision.Train.AnnotBox a) => new(a.X, a.Y, a.W, a.H);

        /// <summary>WPF 矩形 → OpenCV 矩形（VM 用 WPF Rect 传草稿）</summary>
        private static OpenCvSharp.Rect ToCv(Rect r)
            => new((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);

        /// <summary>OpenCV 矩形 → WPF 矩形（交给 VM 存储/落定）</summary>
        private static Rect ToWpf(OpenCvSharp.Rect r) => new(r.X, r.Y, r.Width, r.Height);

        /// <summary>
        /// Overlay 按下（参考 labelimage 标注交互）：
        /// 1) 命中选中框角点 → 缩放；2) 命中已入库框 → 选中+移动；3) 空白 → 拖新框。
        /// </summary>
        private void AnnotOverlay_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (AnnotImg.Source == null) return;
            AnnotOverlay.Focus();
            Point pos = e.GetPosition(AnnotOverlay);
            var items = CurAnnotItems();
            // 1) 选中框的四角手柄 → 缩放
            if (Vm.AnnotSelectedIndex >= 0 && Vm.AnnotSelectedIndex < items.Count && HitResizeHandle(pos, out int corner))
            {
                _annotEditMode = AnnotEditMode.Resize;
                _annotResizeCorner = corner;
                _annotEditStart = pos;
                _annotEditStartRect = ItemRect(items[Vm.AnnotSelectedIndex]);
                AnnotOverlay.CaptureMouse();
                e.Handled = true;
                return;
            }
            // 2) 命中某个已入库框 → 选中并准备移动
            int hit = HitAnnotItem(pos);
            if (hit >= 0)
            {
                _annotEditMode = AnnotEditMode.Move;
                _annotEditStart = pos;
                _annotEditStartRect = ItemRect(items[hit]);
                Vm.ClearDraft("未框选");        // 开始移动选中框：未落定草稿不再显示
                Vm.SelectBox(hit);              // VM 里同步列表选中 + 重绘
                AnnotOverlay.CaptureMouse();
                e.Handled = true;
                return;
            }
            // 3) 空白处 → 拖新框（同时取消选中）
            Vm.SelectBox(-1);
            _annotEditMode = AnnotEditMode.Draw;
            _annotDragging = true;
            _annotDragStart = pos;
            _annotDragEnd = pos;
            Vm.ClearDraft("未框选");
            AnnotOverlay.CaptureMouse();
            e.Handled = true;
        }

        /// <summary>Overlay 拖动：按当前编辑状态更新（拖新框 / 移动 / 缩放）</summary>
        private void AnnotOverlay_MouseMove(object sender, MouseEventArgs e)
        {
            Point pos = e.GetPosition(AnnotOverlay);
            // 性能：MouseMove 每帧只更新动态层（1-2 个元素），不重建静态层（2n 个元素）
            if (_annotEditMode == AnnotEditMode.Draw && _annotDragging)
            {
                _annotDragEnd = pos;
                UpdateDynLayer();
                e.Handled = true;
                return;
            }
            if (_annotEditMode == AnnotEditMode.Move && Vm.AnnotSelectedIndex >= 0)
            {
                var items = CurAnnotItems();
                if (Vm.AnnotSelectedIndex >= items.Count) return;
                OpenCvSharp.Rect r = _annotEditStartRect;
                if (DisplayDeltaToPixel(pos.X - _annotEditStart.X, pos.Y - _annotEditStart.Y, out int dx, out int dy))
                {
                    OpenCvSharp.Rect nr = ClampRect(new OpenCvSharp.Rect(r.X + dx, r.Y + dy, r.Width, r.Height));
                    Vm.UpdateSelectedBox(ToWpf(nr));
                    UpdateDynLayer();
                }
                e.Handled = true;
                return;
            }
            if (_annotEditMode == AnnotEditMode.Resize && Vm.AnnotSelectedIndex >= 0)
            {
                var items = CurAnnotItems();
                if (Vm.AnnotSelectedIndex >= items.Count) return;
                OpenCvSharp.Rect r = _annotEditStartRect;
                if (DisplayDeltaToPixel(pos.X - _annotEditStart.X, pos.Y - _annotEditStart.Y, out int dx, out int dy))
                {
                    OpenCvSharp.Rect nr = ResizeRect(r, dx, dy, _annotResizeCorner);
                    if (nr.Width >= 4 && nr.Height >= 4)
                    {
                        Vm.UpdateSelectedBox(ToWpf(nr));
                        UpdateDynLayer();
                    }
                }
                e.Handled = true;
                return;
            }
        }

        /// <summary>Overlay 松手：按编辑状态收尾（拖框 → 生成草稿；移动/缩放 → 落定）</summary>
        private void AnnotOverlay_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_annotEditMode == AnnotEditMode.Draw && _annotDragging)
            {
                _annotEditMode = AnnotEditMode.None;
                _annotDragging = false;
                AnnotOverlay.ReleaseMouseCapture();
                _annotDragEnd = e.GetPosition(AnnotOverlay);
                RedrawOverlay();
                if (DisplayToPixel(_annotDragStart, out int x0, out int y0)
                    && DisplayToPixel(_annotDragEnd, out int x1, out int y1))
                {
                    int x = Math.Min(x0, x1), y = Math.Min(y0, y1);
                    int w = Math.Abs(x1 - x0), h = Math.Abs(y1 - y0);
                    if (w >= 4 && h >= 4) Vm.SetDraftPixelRect(new Rect(x, y, w, h));
                    else Vm.ClearDraft("框太小（至少 4x4px），重新拖");
                }
                else
                {
                    Vm.ClearDraft("框超出了图片范围，重新拖");
                }
                e.Handled = true;
                return;
            }
            if (_annotEditMode == AnnotEditMode.Move || _annotEditMode == AnnotEditMode.Resize)
            {
                _annotEditMode = AnnotEditMode.None;
                AnnotOverlay.ReleaseMouseCapture();
                int sel = Vm.AnnotSelectedIndex;
                RedrawOverlay();
                // 落定后把新位置/大小写回列表（列表项文本带坐标），选中保持
                Vm.SelectBox(sel);
                e.Handled = true;
            }
        }

        /// <summary>Overlay 键盘：Delete 删除选中框</summary>
        private void AnnotOverlay_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete && Vm.AnnotSelectedIndex >= 0)
            {
                Vm.DeleteSelected();
                e.Handled = true;
            }
        }

        // ============================== 坐标换算 / 命中测试 ==============================

        /// <summary>当前视图变换：适应窗口=Uniform 居中；1:1=左上角对齐（与 BtnViewFit 联动）</summary>
        private (double Scale, double Ox, double Oy) ViewTransform(BitmapSource bs)
        {
            double ow = AnnotOverlay.ActualWidth, oh = AnnotOverlay.ActualHeight;
            if (BtnViewFit.IsChecked == true)
            {
                double scale = Math.Min(ow / bs.PixelWidth, oh / bs.PixelHeight);
                return (scale, (ow - bs.PixelWidth * scale) / 2.0, (oh - bs.PixelHeight * scale) / 2.0);
            }
            return (1.0, 0.0, 0.0);
        }

        /// <summary>Overlay 显示坐标 → 图像像素坐标（适应当前视图：Uniform 或 1:1）</summary>
        private bool DisplayToPixel(Point d, out int px, out int py)
        {
            px = py = 0;
            if (AnnotImg.Source is not BitmapSource bs || bs.PixelWidth <= 0 || bs.PixelHeight <= 0) return false;
            if (AnnotOverlay.ActualWidth <= 1 || AnnotOverlay.ActualHeight <= 1) return false;
            var (scale, ox, oy) = ViewTransform(bs);
            if (scale <= 0) return false;
            double fx = (d.X - ox) / scale, fy = (d.Y - oy) / scale;
            if (fx < -2 || fy < -2 || fx > bs.PixelWidth + 2 || fy > bs.PixelHeight + 2) return false;
            px = (int)Math.Round(fx); py = (int)Math.Round(fy);
            return true;
        }

        /// <summary>图像像素坐标 → Overlay 显示坐标（与 DisplayToPixel 相反，画已入库框用）</summary>
        private bool PixelToDisplay(int px, int py, out double dx, out double dy)
        {
            dx = dy = 0;
            if (AnnotImg.Source is not BitmapSource bs || bs.PixelWidth <= 0 || bs.PixelHeight <= 0) return false;
            if (AnnotOverlay.ActualWidth <= 1 || AnnotOverlay.ActualHeight <= 1) return false;
            var (scale, ox, oy) = ViewTransform(bs);
            dx = ox + px * scale; dy = oy + py * scale;
            return true;
        }

        /// <summary>显示坐标位移 → 像素位移（按当前缩放换算）</summary>
        private bool DisplayDeltaToPixel(double dxD, double dyD, out int dx, out int dy)
        {
            dx = dy = 0;
            if (AnnotImg.Source is not BitmapSource bs || bs.PixelWidth <= 0) return false;
            var (scale, _, _) = ViewTransform(bs);
            if (scale <= 0) return false;
            dx = (int)Math.Round(dxD / scale); dy = (int)Math.Round(dyD / scale);
            return true;
        }

        /// <summary>把矩形限制在图像范围内</summary>
        private OpenCvSharp.Rect ClampRect(OpenCvSharp.Rect r)
        {
            if (AnnotImg.Source is not BitmapSource bs) return r;
            int pw = bs.PixelWidth, ph = bs.PixelHeight;
            int x = Math.Clamp(r.X, 0, Math.Max(0, pw - 1)), y = Math.Clamp(r.Y, 0, Math.Max(0, ph - 1));
            int w = Math.Min(r.Width, pw - x), h = Math.Min(r.Height, ph - y);
            return new OpenCvSharp.Rect(x, y, Math.Max(0, w), Math.Max(0, h));
        }

        /// <summary>按角点缩放矩形：0=左上 1=右上 2=左下 3=右下（拖拽位移 = 对角点位移）</summary>
        private static OpenCvSharp.Rect ResizeRect(OpenCvSharp.Rect r, int dx, int dy, int corner)
        {
            int x0 = r.X, y0 = r.Y, x1 = r.X + r.Width, y1 = r.Y + r.Height;
            switch (corner)
            {
                case 0: x0 += dx; y0 += dy; break;
                case 1: x1 += dx; y0 += dy; break;
                case 2: x0 += dx; y1 += dy; break;
                case 3: x1 += dx; y1 += dy; break;
            }
            int x = Math.Min(x0, x1), y = Math.Min(y0, y1);
            return new OpenCvSharp.Rect(x, y, Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        }

        /// <summary>命中测试：显示坐标点落在哪个已入库框内（返回当前图下标；-1=未命中）</summary>
        private int HitAnnotItem(Point pos)
        {
            if (!DisplayToPixel(pos, out int px, out int py)) return -1;
            var items = CurAnnotItems();
            for (int i = 0; i < items.Count; i++)
            {
                OpenCvSharp.Rect r = ItemRect(items[i]);
                if (px >= r.X && px <= r.X + r.Width && py >= r.Y && py <= r.Y + r.Height) return i;
            }
            return -1;
        }

        /// <summary>命中测试：显示坐标点是否落在选中框的角点手柄（8px）上</summary>
        private bool HitResizeHandle(Point pos, out int corner)
        {
            corner = -1;
            var items = CurAnnotItems();
            int sel = Vm.AnnotSelectedIndex;
            if (sel < 0 || sel >= items.Count) return false;
            OpenCvSharp.Rect r = ItemRect(items[sel]);
            if (!PixelToDisplay(r.X, r.Y, out double x0, out double y0)
                || !PixelToDisplay(r.X + r.Width, r.Y + r.Height, out double x1, out double y1)) return false;
            double h = 8;
            (double X, double Y)[] corners = [(x0, y0), (x1, y0), (x0, y1), (x1, y1)];
            for (int i = 0; i < corners.Length; i++)
                if (Math.Abs(pos.X - corners[i].X) <= h && Math.Abs(pos.Y - corners[i].Y) <= h) { corner = i; return true; }
            return false;
        }

        // ============================== 画布元素 ==============================

        /// <summary>黄框矩形（显示坐标）</summary>
        private static System.Windows.Shapes.Rectangle MakeAnnotRect(Point a, Point b)
        {
            double x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
            var r = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(1, Math.Abs(b.X - a.X)),
                Height = Math.Max(1, Math.Abs(b.Y - a.Y)),
                Stroke = Brushes.Yellow,
                StrokeThickness = 1.5,
            };
            Canvas.SetLeft(r, x);
            Canvas.SetTop(r, y);
            return r;
        }

        /// <summary>给选中框画四角缩放手柄（实心方块）</summary>
        private void AddResizeHandles(Vision.Train.AnnotBox a)
        {
            OpenCvSharp.Rect r = ItemRect(a);
            if (!PixelToDisplay(r.X, r.Y, out double x0, out double y0)
                || !PixelToDisplay(r.X + r.Width, r.Y + r.Height, out double x1, out double y1)) return;
            foreach (var (cx, cy) in new[] { (x0, y0), (x1, y0), (x0, y1), (x1, y1) })
            {
                var h = new System.Windows.Shapes.Rectangle
                {
                    Width = 8,
                    Height = 8,
                    Fill = FindResource("Accent") as Brush ?? Brushes.OrangeRed,
                    Stroke = Brushes.White,
                    StrokeThickness = 1,
                };
                Canvas.SetLeft(h, cx - 4);
                Canvas.SetTop(h, cy - 4);
                AnnotDynLayer.Children.Add(h);
            }
        }

        /// <summary>左上角标签文字（半透明黑底白字，参考 labelimage 框上标签）</summary>
        private Border MakeAnnotLabel(string label, OpenCvSharp.Rect r)
        {
            if (!PixelToDisplay(r.X, r.Y, out double x0, out double y0)) return null;
            var tb = new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(2, 0, 2, 0) };
            var b = new Border
            {
                Child = tb,
                Background = new SolidColorBrush(Color.FromArgb(170, 20, 20, 20)),
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 0, 2),
            };
            Canvas.SetLeft(b, x0);
            Canvas.SetTop(b, Math.Max(0, y0 - 18));
            return b;
        }

        /// <summary>像素矩形 → 覆盖层黄框（显示坐标，带透明度，预填框半透明可区分）</summary>
        private System.Windows.Shapes.Rectangle MakeAnnotRectPx(OpenCvSharp.Rect r, double opacity)
        {
            var rect = new System.Windows.Shapes.Rectangle
            {
                Stroke = Brushes.Yellow,
                StrokeThickness = 1.5,
                Opacity = opacity,
            };
            if (PixelToDisplay(r.X, r.Y, out double x0, out double y0)
                && PixelToDisplay(r.X + r.Width, r.Y + r.Height, out double x1, out double y1))
            {
                rect.Width = Math.Max(1, x1 - x0);
                rect.Height = Math.Max(1, y1 - y0);
                Canvas.SetLeft(rect, x0);
                Canvas.SetTop(rect, y0);
            }
            return rect;
        }

        // ============================== 重绘 ==============================

        /// <summary>
        /// 全量重绘标注覆盖层（性能：静态层=已入库框/标签/人脸预填，仅状态变化重建；
        /// 动态层=拖拽中的框/选中高亮/手柄，MouseMove 每帧只更新动态层）。
        /// </summary>
        private void RedrawOverlay()
        {
            RebuildStaticLayer();
            UpdateDynLayer();
        }

        /// <summary>重建静态层：已入库框（黄实线+左上角标签）+ 人脸预填框（半透明）。状态变化时调用。</summary>
        private void RebuildStaticLayer()
        {
            AnnotStaticLayer.Children.Clear();
            var items = CurAnnotItems();
            int sel = Vm.AnnotSelectedIndex;
            for (int i = 0; i < items.Count; i++)
            {
                // 选中框完全由动态层画（高亮+手柄）：静态层跳过，避免拖拽移动/缩放时旧位置黄框重影
                if (i == sel) continue;
                var a = items[i];
                OpenCvSharp.Rect r = ItemRect(a);
                AnnotStaticLayer.Children.Add(MakeAnnotRectPx(r, 0.85));
                Border tag = MakeAnnotLabel(a.Label, r);
                if (tag != null) AnnotStaticLayer.Children.Add(tag);
            }
            foreach (Rect fr in Vm.FaceDraftRects)
                AnnotStaticLayer.Children.Add(MakeAnnotRectPx(ToCv(fr), 0.45));
        }

        /// <summary>更新动态层：拖拽中的框/草稿 + 选中框高亮与四角手柄。MouseMove 每帧只调这个（1-2 个元素）。</summary>
        private void UpdateDynLayer()
        {
            AnnotDynLayer.Children.Clear();
            var items = CurAnnotItems();
            int sel = Vm.AnnotSelectedIndex;
            bool hasSel = sel >= 0 && sel < items.Count;
            // 1) 拖拽中的选中框（Move/Resize）：实时位置高亮框 + 标签 + 四角手柄（优先）
            if ((_annotEditMode == AnnotEditMode.Move || _annotEditMode == AnnotEditMode.Resize) && hasSel)
            {
                OpenCvSharp.Rect r = ItemRect(items[sel]);
                var hl = MakeAnnotRectPx(r, 1.0);
                hl.Stroke = FindResource("Accent") as Brush ?? Brushes.OrangeRed;
                hl.StrokeThickness = 2.2;
                AnnotDynLayer.Children.Add(hl);
                Border tag = MakeAnnotLabel(items[sel].Label, r);
                if (tag != null) AnnotDynLayer.Children.Add(tag);
                AddResizeHandles(items[sel]);
                return;
            }
            // 2) 拖框草稿（显示坐标，实时跟随）
            if (_annotEditMode == AnnotEditMode.Draw && _annotDragging)
            {
                AnnotDynLayer.Children.Add(MakeAnnotRect(_annotDragStart, _annotDragEnd));
                return;
            }
            // 3) 已落定的草稿（等待添加）
            Rect draft = Vm.DraftPixelRect;
            if (draft.Width > 0 && draft.Height > 0)
            {
                AnnotDynLayer.Children.Add(MakeAnnotRectPx(ToCv(draft), 0.9));
                return;
            }
            // 4) 空闲但选中了框：静态层已跳过该框，动态层补高亮框 + 标签 + 手柄
            if (hasSel)
            {
                OpenCvSharp.Rect r = ItemRect(items[sel]);
                var hl = MakeAnnotRectPx(r, 1.0);
                hl.Stroke = FindResource("Accent") as Brush ?? Brushes.OrangeRed;
                hl.StrokeThickness = 2.2;
                AnnotDynLayer.Children.Add(hl);
                Border tag = MakeAnnotLabel(items[sel].Label, r);
                if (tag != null) AnnotDynLayer.Children.Add(tag);
                AddResizeHandles(items[sel]);
            }
        }

        /// <summary>视图切换：适应窗口 ↔ 1:1 实际像素（Image 对齐与坐标换算联动）</summary>
        private void BtnViewFit_Changed(object sender, RoutedEventArgs e)
        {
            // XAML 加载期 IsChecked="True" 会先于 AnnotImg 创建触发 Checked，必须跳过
            if (AnnotImg == null) return;
            bool fit = BtnViewFit.IsChecked == true;
            AnnotImg.Stretch = fit ? Stretch.Uniform : Stretch.None;
            AnnotImg.HorizontalAlignment = fit ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            AnnotImg.VerticalAlignment = fit ? VerticalAlignment.Center : VerticalAlignment.Top;
            Vm.SelectBox(-1);   // 视图变化后命中坐标失效，取消选中
        }

        /// <summary>
        /// 把当前选中缩略图滚进可视区。缩略图条是虚拟化的（不虚拟化时上千张图会全部实例化+解码），
        /// 虚拟化之后不主动滚动，"上一张/下一张"翻到可视区外用户就看不到自己选的是哪张了。
        /// </summary>
        private void ScrollAnnotSelIntoView()
        {
            try
            {
                if (AnnotImgList.SelectedItem != null) AnnotImgList.ScrollIntoView(AnnotImgList.SelectedItem);
            }
            catch { }
        }

        // ============================== 曲线 / 混淆矩阵 ==============================

        /// <summary>重画两条训练曲线（VM 每轮回调一次；切换主题时也重画）</summary>
        private void DrawCharts()
        {
            DrawChart(ChartLoss, Vm.LossHistory, Color.FromRgb(255, 140, 90));
            DrawChart(ChartAcc, Vm.AccHistory, Color.FromRgb(82, 192, 138));
        }

        /// <summary>
        /// 在 Canvas 上画训练曲线：归一化折线 + 上界/下界/末值刻度文字。
        /// 点数超过上限时等间隔抽样（保留最后一个点）—— 曲线是每轮全量重画的，
        /// 不抽样的话跑 5000 轮时每轮都要串 5000 个点，越训越卡。
        /// </summary>
        private static void DrawChart(Canvas cv, IReadOnlyList<float> hist, Color line)
        {
            cv.Children.Clear();
            if (hist == null || hist.Count == 0) return;
            float w = (float)cv.ActualWidth, h = (float)cv.ActualHeight;
            if (w < 20 || h < 20) return;
            float mn = hist.Min(), mx = hist.Max();
            float span = Math.Max(1e-6f, mx - mn);
            int n = hist.Count;
            var pts = new PointCollection();
            foreach (int i in Vision.Train.ChartSampler.Indices(n))
            {
                double x = 8 + i * (w - 16) / Math.Max(1, n - 1);
                double y = h - 14 - (hist[i] - mn) / span * (h - 26);
                pts.Add(new Point(x, y));
            }
            cv.Children.Add(new System.Windows.Shapes.Polyline
            {
                Points = pts,
                Stroke = new SolidColorBrush(line),
                StrokeThickness = 2,
            });
            void Txt(string text, double x, double y)
            {
                var tb = new TextBlock { Text = text, FontSize = 10, Foreground = Brushes.Gray };
                Canvas.SetLeft(tb, x);
                Canvas.SetTop(tb, y);
                cv.Children.Add(tb);
            }
            Txt(mx.ToString(mx >= 10 ? "0.0" : "0.000"), 2, 0);
            Txt(mn.ToString(mn >= 10 ? "0.0" : "0.000"), 2, h - 13);
            string last = hist[hist.Count - 1].ToString(hist[hist.Count - 1] >= 10 ? "0.0" : "0.000");
            Txt(last, w - 46, 0);
        }

        /// <summary>构建混淆矩阵表格：corner + 类别表头 + NxN 色块格（对角绿/少量混淆黄/明显混淆橙红，色深按计数归一化）。
        /// 结构格（corner/表头/行标签/零值格）跟随主题背景与文字色；数据格保留语义色（对角绿/混淆黄/橙红）+ 白字。</summary>
        private void BuildConfusion(int[][] conf, IReadOnlyList<string> labels)
        {
            CmGrid.Children.Clear();
            CmGrid.RowDefinitions.Clear();
            CmGrid.ColumnDefinitions.Clear();
            int n = conf?.Length ?? 0;
            // 表头行与首列：corner + 类别名
            CmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            for (int c = 0; c < Math.Max(1, n); c++)
                CmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int r = 0; r <= n; r++)
                CmGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // 结构格背景/文字跟随当前主题（亮色主题=浅底黑字，深色主题=深底白字）
            Brush panelBg = FindResource("PanelBg") as Brush ?? Brushes.Transparent;
            Brush fg = FindResource("Fg") as Brush ?? Brushes.Black;

            void Cell(int row, int col, string text, Brush bg, Brush fgColor, bool diag = false)
            {
                var b = new Border
                {
                    Background = bg,
                    CornerRadius = new CornerRadius(3),
                    Margin = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = text,
                        FontSize = 12,
                        FontFamily = new FontFamily("Consolas"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = fgColor,
                        Margin = new Thickness(0, 6, 0, 6),
                        TextWrapping = TextWrapping.Wrap,          // 长标签/空态提示自动换行，防横向裁剪
                        TextAlignment = TextAlignment.Center,
                    },
                };
                if (diag) b.BorderBrush = new SolidColorBrush(Color.FromRgb(82, 192, 138));
                if (diag) b.BorderThickness = new Thickness(2);
                Grid.SetRow(b, row);
                Grid.SetColumn(b, col);
                CmGrid.Children.Add(b);
            }

            // 空态提示
            if (conf == null || labels == null || n == 0)
            {
                // 不能直接塞进上面那个 64px 的角落格：文字会被折成一条竖排窄条，
                // 实机截图里就只剩下一列竖字。这里清掉表格结构，改成整宽一格显示。
                CmGrid.ColumnDefinitions.Clear();
                CmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Cell(0, 0, "（尚未训练，训练完成后自动生成各类别混淆统计）", panelBg, fg);
                return;
            }

            // corner + 类别表头 + 行标签：结构格跟随主题
            Cell(0, 0, "真实 预测", panelBg, fg);
            for (int c = 0; c < n; c++)
                Cell(0, c + 1, labels[c], panelBg, fg);
            for (int r = 0; r < n; r++)
            {
                Cell(r + 1, 0, labels[r], panelBg, fg);
                int total = 0;
                for (int c = 0; c < n; c++) total += conf[r][c];
                for (int c = 0; c < n; c++)
                {
                    int v = conf[r][c];
                    Brush bg;
                    if (v == 0) { bg = panelBg; Cell(r + 1, c + 1, "0", bg, fg); continue; }
                    else if (r == c)
                    {
                        float k = Math.Clamp(0.30f + 0.60f * v / Math.Max(1, total), 0.30f, 1f);
                        bg = new SolidColorBrush(Color.FromRgb((byte)(70 * k + 40), (byte)(190 * k + 30), (byte)(130 * k + 40)));
                    }
                    else if (v <= 2)
                    {
                        float k = 0.30f + 0.30f * v;
                        bg = new SolidColorBrush(Color.FromRgb((byte)(210 * k + 40), (byte)(150 * k + 40), (byte)(50 * k + 30)));
                    }
                    else
                    {
                        float k = Math.Min(1f, 0.45f + 0.30f * v / 5f);
                        bg = new SolidColorBrush(Color.FromRgb((byte)(230 * k + 20), (byte)(80 * k + 30), (byte)(60 * k + 30)));
                    }
                    Cell(r + 1, c + 1, v.ToString(), bg, Brushes.White, r == c);
                }
            }
        }
    }
}
