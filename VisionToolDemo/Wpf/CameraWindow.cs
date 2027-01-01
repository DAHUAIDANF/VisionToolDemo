using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
// 不能 using OpenCvSharp; —— 它有 Window/Point/Size/Rect，会和 System.Windows 的同名类型撞（CS0104）
using Mat = OpenCvSharp.Mat;
using VideoCapture = OpenCvSharp.VideoCapture;
using VideoCaptureAPIs = OpenCvSharp.VideoCaptureAPIs;
using VideoCaptureProperties = OpenCvSharp.VideoCaptureProperties;

namespace VisionToolDemo.Wpf
{
    /// <summary>
    /// 相机取帧（WPF 版，**新功能**：旧界面只有"相机 RAW 文件解码"，没有实时采集）。
    ///
    /// 用法：选设备号与后端 → 「打开预览」→ 对准目标 → 「采一帧」把它送进视觉页当输入图。
    /// 后端说明：DSHOW 兼容性最好；MSMF 在部分 USB3 工业相机上更快，但有的驱动会打不开。
    ///
    /// 线程模型（**本轮优化**）：<c>VideoCapture.Read</c> 是阻塞的（一帧几十毫秒），放在 UI 线程会让
    /// 整个窗口一顿一顿、拖动基本别想。现在读帧由后台线程做（相机句柄也归它独占并释放），
    /// UI 定时器只做"取最新一帧 → 贴进 WriteableBitmap"（一次像素拷贝，约 1~3ms）。
    /// </summary>
    public sealed class CameraWindow : Window
    {
        /// <summary>采到的那一帧（调用方持有；取消则为 null）</summary>
        public Mat CapturedMat { get; private set; }

        private readonly ComboBox _device, _backend;
        private readonly Image _view;
        private readonly TextBlock _status;
        private readonly DispatcherTimer _timer;

        /// <summary>取帧线程（null=没有打开的相机）；相机句柄由它独占并负责释放</summary>
        private Thread _grabThread;
        /// <summary>停止取帧</summary>
        private volatile bool _grabStop;

        private readonly object _lock = new object();
        private Mat _latest;            // 后台线程写、UI 读的最新帧（锁保护）
        private Mat _display;           // UI 侧副本：出锁后再做位图转换，不在锁里耗时间
        private long _seq, _shownSeq;   // 帧序号：UI 只在新帧时重绘

        private WriteableBitmap _wb;    // 复用的显示位图：不再每帧新建 BitmapSource
        private byte[] _scratch;        // 复用的像素缓冲

        public CameraWindow()
        {
            Ui.ApplyTheme(this);
            Title = "相机取帧";
            Width = 760;
            Height = 620;

            _device = Ui.Combo(new[] { "0", "1", "2", "3", "4", "5" }, 0);
            _backend = Ui.Combo(new[] { "DSHOW（兼容性最好）", "MSMF（部分相机更快）", "自动" }, 0);
            _view = new Image { Stretch = System.Windows.Media.Stretch.Uniform };
            _status = Ui.Dim("还没有打开相机。");

            var panel = new DockPanel { Margin = new Thickness(12) };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            top.Children.Add(Ui.Dim("设备号"));
            top.Children.Add(_device);
            top.Children.Add(new Border { Width = 12 });
            top.Children.Add(Ui.Dim("后端"));
            top.Children.Add(_backend);
            top.Children.Add(new Border { Width = 12 });
            top.Children.Add(Ui.Btn("打开预览", Open));
            top.Children.Add(Ui.Btn("关闭预览", CloseCamera));
            DockPanel.SetDock(top, Dock.Top);
            panel.Children.Add(top);

            var bottom = new StackPanel();
            var bar = Ui.Bar(Ui.Btn("采一帧并返回", Capture, true), Ui.Btn("取消", () => { DialogResult = false; }));
            bar.HorizontalAlignment = HorizontalAlignment.Left;
            bottom.Children.Add(bar);
            bottom.Children.Add(_status);
            DockPanel.SetDock(bottom, Dock.Bottom);
            panel.Children.Add(bottom);

            panel.Children.Add(new Border
            {
                Background = Ui.Brush("InputBg", "#10151B"),
                CornerRadius = new CornerRadius(6),
                Child = _view,
            });
            Content = panel;

            // UI 定时器只负责贴图：读帧在后台线程，这里不再调 Read
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _timer.Tick += (_, _) => RefreshPreview();
            Closed += (_, _) => CloseCamera();
        }

        private VideoCaptureAPIs Api => _backend.SelectedIndex switch
        {
            1 => VideoCaptureAPIs.MSMF,
            2 => VideoCaptureAPIs.ANY,
            _ => VideoCaptureAPIs.DSHOW,
        };

        /// <summary>预览是否在跑（线程还在且没被要求停）</summary>
        private bool IsPreviewing => _grabThread != null && !_grabStop;

        private void Open()
        {
            CloseCamera();
            int index = _device.SelectedIndex < 0 ? 0 : _device.SelectedIndex;
            VideoCapture cap = null;
            try
            {
                cap = new VideoCapture(index, Api);
                if (!cap.IsOpened())
                {
                    cap.Dispose();
                    Ui.Warn(string.Format(CultureInfo.InvariantCulture,
                        "打不开设备 {0}（后端 {1}）。\n\n" +
                        "可试：换设备号、换后端（DSHOW/MSMF）、确认相机没被其它程序（相机软件/微信/浏览器）占用。",
                        index, _backend.SelectedItem));
                    return;
                }
            }
            catch (Exception ex)
            {
                try { cap?.Dispose(); } catch { }
                Ui.Error(ex.Message);
                return;
            }

            lock (_lock)
            {
                _latest?.Dispose();
                _latest = new Mat();
                _display?.Dispose();
                _display = new Mat();
                _seq = 0;
                _shownSeq = 0;
            }

            _grabStop = false;
            var th = new Thread(() => GrabLoop(cap))
            {
                IsBackground = true,
                Name = "相机取帧",
            };
            _grabThread = th;
            th.Start();
            _timer.Start();
            _status.Text = string.Format(CultureInfo.InvariantCulture,
                "已打开设备 {0}（{1}）：画面 {2}x{3}（读帧在后台线程）",
                index, _backend.SelectedItem,
                (int)cap.Get(VideoCaptureProperties.FrameWidth),
                (int)cap.Get(VideoCaptureProperties.FrameHeight));
        }

        /// <summary>后台取帧：cap.Read 阻塞在这里，不再阻塞 UI；句柄由本线程释放</summary>
        private void GrabLoop(VideoCapture cap)
        {
            try
            {
                using var frame = new Mat();
                while (!_grabStop)
                {
                    if (!cap.Read(frame) || frame.Empty())
                    {
                        Thread.Sleep(10);      // 相机偶尔丢帧：短暂让出，别忙等烧 CPU
                        continue;
                    }
                    lock (_lock)
                    {
                        if (_grabStop) break;
                        frame.CopyTo(_latest);     // 复用同一块内存（尺寸变化时 CopyTo 自行重分配）
                        _seq++;
                    }
                }
            }
            catch { /* 相机被拔掉/驱动报错：退出循环，句柄照常释放 */ }
            finally
            {
                try { cap.Release(); cap.Dispose(); } catch { }
            }
        }

        /// <summary>UI 定时器：有新帧才重绘（位图转换仍在 UI 线程，但只有一次像素拷贝的量级）</summary>
        private void RefreshPreview()
        {
            Mat src;
            lock (_lock)
            {
                if (_latest == null || _seq == _shownSeq) return;
                _shownSeq = _seq;
                try { _latest.CopyTo(_display); } catch { return; }   // 出锁后用副本，锁内不做事
                src = _display;
            }
            try
            {
                if (src == null || src.Empty()) return;
                // 复用同一个 WriteableBitmap：尺寸变了才重建，之后每帧只 WritePixels
                if (_wb == null || _wb.PixelWidth != src.Cols || _wb.PixelHeight != src.Rows)
                {
                    _wb = new WriteableBitmap(src.Cols, src.Rows, 96, 96, PixelFormats.Bgra32, null);
                    _scratch = null;
                    _view.Source = _wb;
                }
                if (!MatImage.WriteIntoBitmap(_wb, src, ref _scratch))
                    _view.Source = MatImage.ToBitmapSource(src);
            }
            catch { /* 单帧失败就跳过，下个 tick 再试 */ }
        }

        private void CloseCamera()
        {
            try { _timer.Stop(); } catch { }
            _grabStop = true;
            var t = _grabThread;
            _grabThread = null;
            if (t != null)
            {
                try { t.Join(1000); } catch { }     // 等不到就让它自己退出（线程会自行 Release/Dispose 相机）
            }
            lock (_lock)
            {
                // 保留 _latest 的最后画面：用户可能刚要"采一帧"
                _display?.Dispose();
                _display = null;
            }
        }

        private void Capture()
        {
            // 没画面时先开预览，等后台线程真正取到帧（不再用 Thread.Sleep 硬等，改成有上限的轮询等待）
            if (!HasFrame())
            {
                if (!IsPreviewing) Open();
                WaitForFrameAsync();
                return;
            }
            TakeSnapshot();
        }

        /// <summary>等后台线程取到第一帧再执行"采一帧"（最多等 3 秒，超时给明确提示）</summary>
        private async void WaitForFrameAsync()
        {
            _status.Text = "等待相机出图…";
            for (int i = 0; i < 60 && !HasFrame(); i++)
                await Task.Delay(50);
            if (!HasFrame())
            {
                _status.Text = "还没取到画面：先「打开预览」确认能看到相机画面";
                Ui.Warn("还没有取到画面：先「打开预览」确认能看到相机画面，再「采一帧并返回」。");
                return;
            }
            TakeSnapshot();
        }

        private bool HasFrame()
        {
            lock (_lock) return _latest != null && !_latest.Empty();
        }

        private void TakeSnapshot()
        {
            Mat snap;
            lock (_lock)
            {
                if (_latest == null || _latest.Empty()) return;
                snap = _latest.Clone();      // 交出去的是**副本**：_latest 还要留给预览复用
            }
            CapturedMat = snap;
            CloseCamera();
            DialogResult = true;
        }
    }
}
