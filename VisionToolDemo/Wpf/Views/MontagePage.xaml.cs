using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VisionToolDemo.Wpf.ViewModels;

namespace VisionToolDemo.Wpf.Views
{
    /// <summary>
    /// 监视墙页（MVVM）：阵列数据/取图/配置在 <see cref="MontageViewModel"/>，
    /// 本文件只保留视图职责：
    ///   · 主题色点点击；
    ///   · 双击放大看原图（Image 控件与窗口是 View 元素）；
    ///   · 页面对主窗口的显示/离开钩子（离开要停掉定时刷新）。
    /// </summary>
    public partial class MontagePage : UserControl, IShellPage, IPageLeaving
    {
        private readonly MontageViewModel _vm = new();

        public MontagePage()
        {
            InitializeComponent();
            DataContext = _vm;
            ThemeUi.RefreshDots(ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);
            ThemeManager.RegisterPage(this);
            // 回车 = 提交：行/列/产品数都是 LostFocus 提交，填完直接敲回车没反应会让人以为软件没动
            PreviewKeyDown += Page_PreviewKeyDown;
        }

        /// <summary>
        /// 单行输入框里按回车：把焦点移到下一个控件，从而触发 LostFocus 提交。
        ///
        /// 为什么需要：行数/列数/产品数/筛选框都是 UpdateSourceTrigger=LostFocus，
        /// 现场操作员改完数字习惯直接回车，回车不提交的话右边的「N 行 × M 列 = K 格」和格子数都不动，
        /// 看上去就是"填了没用"（实机截图里出现过行数写着 5、说明还是 2 行 × 2 列）。
        /// </summary>
        private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            if (Keyboard.FocusedElement is not TextBox tb || tb.AcceptsReturn) return;
            tb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            e.Handled = true;
        }

        /// <summary>切到本页时：首次取图 + 按配置启动定时刷新</summary>
        public void OnShown(MainWindow shell) => _vm.OnShown();

        /// <summary>切走时：停掉定时器（否则在别的页面上还在偷读磁盘）</summary>
        public void OnHidden() => _vm.OnHidden();

        private void ThemeDot_Click(object sender, MouseButtonEventArgs e)
        {
            ThemeUi.ApplyFromClick(sender as Border, ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);
        }

        /// <summary>双击任一格 → 全尺寸预览（缩略图只有 640 像素，看细节必须按原图解码）</summary>
        private void Cell_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount != 2) return;
            if (sender is FrameworkElement fe && fe.Tag is MontageCell cell && cell.HasImage)
            {
                ShowPreview(cell);
                e.Handled = true;
            }
        }

        /// <summary>格子上「⤢」按钮：与双击等价，鼠标用户和触屏用户各有一条路</summary>
        private void CellZoom_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is MontageCell cell && cell.HasImage)
            {
                ShowPreview(cell);
                e.Handled = true;
            }
        }

        private void ShowPreview(MontageCell cell)
        {
            ImageSource source = LoadFullSize(cell.LastPath) ?? cell.Image;

            var image = new Image
            {
                Source = source,
                Stretch = Stretch.Uniform,
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            var scale = new ScaleTransform(1, 1);
            var move = new TranslateTransform(0, 0);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(move);
            image.RenderTransform = group;
            image.RenderTransformOrigin = new Point(0.5, 0.5);

            var host = new Grid { Background = Brushes.Black, ClipToBounds = true };
            host.Children.Add(image);

            // 滚轮缩放（0.1~12 倍）：看焊缝、字符、微小污点都靠这个
            host.MouseWheel += (_, e) =>
            {
                double factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
                double next = Math.Clamp(scale.ScaleX * factor, 0.1, 12.0);
                scale.ScaleX = next;
                scale.ScaleY = next;
                e.Handled = true;
            };

            // 左键拖动平移
            bool dragging = false;
            Point start = default;
            double baseX = 0, baseY = 0;
            host.MouseLeftButtonDown += (_, e) =>
            {
                dragging = true;
                start = e.GetPosition(host);
                baseX = move.X;
                baseY = move.Y;
                host.CaptureMouse();
            };
            host.MouseLeftButtonUp += (_, _) =>
            {
                dragging = false;
                host.ReleaseMouseCapture();
            };
            host.MouseMove += (_, e) =>
            {
                if (!dragging) return;
                Point p = e.GetPosition(host);
                move.X = baseX + (p.X - start.X);
                move.Y = baseY + (p.Y - start.Y);
            };

            var win = new Window
            {
                Title = "查看原图 · " + (cell.Label ?? "") + (cell.LastPath.Length > 0 ? " · " + System.IO.Path.GetFileName(cell.LastPath) : " · 相机实时帧"),
                Content = host,
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 1200,
                Height = 820,
                Background = Brushes.Black,
            };
            // Esc 关闭、双击复位缩放
            win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
            host.MouseRightButtonDown += (_, _) =>
            {
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                move.X = 0;
                move.Y = 0;
            };
            win.ShowDialog();
        }

        /// <summary>按原图解码（失败退回缩略图）</summary>
        private static ImageSource LoadFullSize(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                if (!System.IO.File.Exists(path)) return null;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                using (var fs = System.IO.File.OpenRead(path))
                {
                    bmp.StreamSource = fs;
                    bmp.EndInit();
                }
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }
    }
}
