using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using VisionToolDemo.Wpf.ViewModels;
using VisionToolDemo.Wpf.Views;

namespace VisionToolDemo.Wpf
{
    /// <summary>
    /// 主窗口（MVVM）：状态与命令在 MainWindowViewModel，
    /// 本文件只保留纯视图职责：
    ///   · 自绘窗口边框（WindowChrome 代码设置，绕开 XAML 前向引用）；
    ///   · 按工作区开窗 / 更新状态栏 DPI 数字（PresentationSource 是视图操作）；
    ///   · 页面实例懒加载缓存与 PageHost 装配（页面是 View 类型，装配是视图行为）；
    ///   · 标题栏拖动 / 双击最大化 / 右键系统菜单 / 边缘吸附（交给系统 HTCAPTION，见构造函数里的 WindowChrome）。
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly MainWindowViewModel _vm = new();

        // 页面实例缓存：切到的页面才创建（懒加载）
        private PipelinePage _pipelinePage;
        private AutomationPage _automationPage;
        private CatalogPage _catalogPage;
        private HistoryPage _historyPage;
        private SettingsPage _settingsPage;
        private TrainPage _trainPage;
        private HelpPage _helpPage;
        private CapturePage _capturePage;
        private MontagePage _montagePage;

        public MainWindow()
        {
            InitializeComponent();
            DataContext = _vm;

            // 自绘窗口边框（代码设置）：四边可缩放，顶部标题栏由应用绘制并跟随主题。
            // 不用 XAML 附加属性——Window 元素上的属性在 Window.Resources 解析之前求值，
            // StaticResource 前向引用自身资源会抛"无法找到资源 Wc"，且设计器会误报 XDG0045。
            //
            // CaptionHeight 从 0 改成 40（= 标题栏 Border 的实际高度，XAML 里已固定 Height="40"）：
            // 0 表示"标题栏区域也归客户区"，于是拖动只能靠 DragMove()——它把 UI 线程塞进窗口移动的
            // 消息循环里，窗口带大图（位图缓存）时拖着明显跟不上鼠标，双击最大化也得自己判 ClickCount。
            // 给 40 之后 Windows 的 WM_NCHITTEST 直接返回 HTCAPTION：拖动、双击最大化/还原、右键
            // 系统菜单全由系统处理，不占 UI 线程；标题栏里的按钮靠 WindowChrome.IsHitTestVisibleInChrome
            // 单独放行（见 Styles.xaml 的 WinButton）。
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 40,
                ResizeBorderThickness = new Thickness(6), // 四边 6px 边缘可拖拽缩放
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false,            // 系统按钮一个都不要（我们自绘了）
            });

            // 按工作区开窗（工作区已排除任务栏）。尺寸/居中策略是产品口径，在 VM 里算（可单测），
            // 这里只把结果套到窗口上——小屏、大屏、超宽屏都只改 VM 那一处。
            var wa = SystemParameters.WorkArea;
            var rect = MainWindowViewModel.PreferredWindowRect(
                wa.Left, wa.Top, wa.Width, wa.Height, MinWidth, MinHeight);
            Width = rect.Width;
            Height = rect.Height;
            Left = rect.Left;
            Top = rect.Top;

            // ViewModel 事件 → 视图装配/窗口动作
            _vm.PageRequested += key => ShowPage(key);
            _vm.WindowAction += action => DoWindowAction(action);
            _vm.IsMaximized = WindowState == WindowState.Maximized;

            Loaded += (_, _) => { UpdateScreenInfo(); ShowPage(_vm.CurrentPageKey); };
            SizeChanged += (_, _) => UpdateScreenInfo();
            DpiChanged += (_, _) => UpdateScreenInfo();
            StateChanged += OnWindowStateChanged;

            // 程序退出时才断开相机/PLC/MQTT/OPC 等外部连接（切页签不断开：它们是产线共享连接）。
            // 断开 + 审计日志是业务收尾，在 VM.Shutdown 里（幂等）。
            Closed += (_, _) => _vm.Shutdown();

            // 最大化时把窗口限制在工作区内（排除任务栏）。
            // WindowStyle=None + WindowChrome 的窗口默认最大化会扩展到整个屏幕矩形（含任务栏），
            // 底部被任务栏遮住——用 WM_GETMINMAXINFO 修正最大尺寸/位置。
            SourceInitialized += (_, _) =>
            {
                if (PresentationSource.FromVisual(this) is HwndSource src)
                    src.AddHook(WndProc);
            };
        }

        // ===================== 最大化不遮任务栏（WM_GETMINMAXINFO） =====================

        private const int WM_GETMINMAXINFO = 0x0024;
        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFO
        {
            public uint cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        /// <summary>最大化/还原状态切换：保存并显式恢复窗口原始矩形。
        /// WindowChrome 自绘窗口在 WM_GETMINMAXINFO 修改最大尺寸后，最大化→还原可能不恢复
        /// 最大化前的窗口大小（表现为"还原后窗口还是很大/贴满工作区"），这里手动恢复。</summary>
        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Maximized)
            {
                _restoreBounds = RestoreBounds;
                _vm.IsMaximized = true;
            }
            else if (WindowState == WindowState.Normal && _restoreBounds != Rect.Empty)
            {
                Left = _restoreBounds.Left;
                Top = _restoreBounds.Top;
                Width = _restoreBounds.Width;
                Height = _restoreBounds.Height;
                _restoreBounds = Rect.Empty;
                _vm.IsMaximized = false;
            }
            else
            {
                _vm.IsMaximized = false;
            }
        }

        /// <summary>最大化前窗口矩形（还原时恢复用）</summary>
        private Rect _restoreBounds = Rect.Empty;

        /// <summary>最大化时把窗口最大尺寸/位置钳制到所在显示器的工作区（任务栏上方）</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    // 最大尺寸 = 工作区尺寸，最大位置 = 工作区原点（Windows 像素，自动匹配当前 DPI）
                    mmi.ptMaxSize.X = mi.rcWork.Right - mi.rcWork.Left;
                    mmi.ptMaxSize.Y = mi.rcWork.Bottom - mi.rcWork.Top;
                    mmi.ptMaxPosition.X = mi.rcWork.Left;
                    mmi.ptMaxPosition.Y = mi.rcWork.Top;
                    Marshal.StructureToPtr(mmi, lParam, true);
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }

        /// <summary>状态栏右侧：屏幕/DPI/缩放的客观数字（现场排查"看到的不对"时先看这里）</summary>
        /// <summary>状态栏右侧的客观数字：这里只量（DPI/工作区/窗口尺寸），文案由 VM 拼。</summary>
        private void UpdateScreenInfo()
        {
            try
            {
                double dpi = 96.0;
                var src = PresentationSource.FromVisual(this);
                if (src != null && src.CompositionTarget != null)
                    dpi = 96.0 * src.CompositionTarget.TransformToDevice.M11;
                var wa = SystemParameters.WorkArea;
                _vm.SetScreenMetrics(dpi, wa.Width, wa.Height, Width, Height);
            }
            catch { _vm.ClearScreenInfo(); }
        }

        /// <summary>页面装配：懒加载缓存实例 → 放进 PageHost → 通知页面显示 → 注册主题同步</summary>
        private void ShowPage(string key)
        {
            object page;
            switch (key)
            {
                case "pipeline": page = _pipelinePage ??= new PipelinePage(); break;
                case "capture": page = _capturePage ??= new CapturePage(); break;
                case "catalog": page = _catalogPage ??= new CatalogPage(); break;
                case "history": page = _historyPage ??= new HistoryPage(); break;
                case "montage": page = _montagePage ??= new MontagePage(); break;
                case "help": page = _helpPage ??= new HelpPage(); break;
                case "train": page = _trainPage ??= new TrainPage(); break;
                case "settings": page = _settingsPage ??= new SettingsPage(); break;
                default: page = _automationPage ??= new AutomationPage(this); break;   // automation（默认）
            }
            // 先让旧页面收尾（监视墙的定时刷新要停掉），再装新页面
            (PageHost.Content as IPageLeaving)?.OnHidden();
            PageHost.Content = page;
            // 页面自己的工具条：切页时先清空再装（"视觉"页要的是"打开图片"，"工作流"页要的是"运行/校验"）。
            // 不先清空的话，算子/记录/说明等不装工具条的页面会残留上一页（视觉页）的按钮。
            ToolHost.Children.Clear();
            (page as IShellPage)?.OnShown(this);
            _vm.Status = "已切换到：" + _vm.Title;
            ThemeManager.RegisterPage(this);
            SyncNavHighlight(key);
        }

        /// <summary>
        /// 导航高亮与实际页面同步：软件刚打开时默认页面是「视觉」（pipeline），
        /// XAML 里若写死某个按钮 IsChecked 会高亮错位。
        ///
        /// 不维护"key → 按钮"字典：那份字典等于在 View 里再抄一份页面清单，
        /// VM 增删页面时容易漏改。直接按 XAML 里每个导航按钮自己的 CommandParameter 比对，
        /// 页面清单的唯一来源就是 VM 的 PageTitles（RadioButton 互斥，天然只有一个高亮）。
        /// </summary>
        private void SyncNavHighlight(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            foreach (var child in NavHost.Children)
                if (child is RadioButton rb && rb.CommandParameter is string k
                    && string.Equals(k, key, StringComparison.Ordinal))
                    rb.IsChecked = true;
        }

        /// <summary>窗口动作：最小化 / 最大化还原 / 关闭（标题栏系统按钮）</summary>
        private void DoWindowAction(string action)
        {
            switch (action)
            {
                case "min":
                    WindowState = WindowState.Minimized;
                    break;
                case "max":
                    WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    break;
                case "close":
                    Close();
                    break;
            }
        }

        // 标题栏拖动 / 双击最大化 / 右键系统菜单由 WindowChrome 的 CaptionHeight 交给系统处理，
        // 这里不再有 DragMove 路径（DragMove 会阻塞 UI 线程，大图窗口拖动时跟不上鼠标）。

        /// <summary>状态栏文字：页面经此更新（转发到 ViewModel.Status，绑定自动刷新）</summary>
        public void SetStatus(string text) => _vm.Status = text ?? "";

        /// <summary>兼容旧接口调用：把工具按钮接到当前页面的命令上（页面自己提供按钮）</summary>
        public void SetToolbar(System.Collections.Generic.IEnumerable<UIElement> items)
        {
            ToolHost.Children.Clear();
            if (items == null) return;
            foreach (var it in items) ToolHost.Children.Add(it);
        }
    }
}
