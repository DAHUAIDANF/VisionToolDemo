using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using OpenCvSharp;
using OpenCvSharp.Tracking;

namespace VisionToolDemo.Wpf
{
    /// <summary>
    /// 实时目标跟踪预览窗口：打开视频文件或摄像头，逐帧读取画面，
    /// 在画面上按住左键拖框框住目标（松开即初始化追踪器），之后逐帧自动跟踪并画框。
    ///
    /// 追踪器与「目标跟踪」算子同源（OpenCV KCF/CSRT/MIL）。
    /// 想让跟踪结果进算子链/批量/记录，用视觉页「目标跟踪」算子的「框选目标」。
    ///
    /// 线程模型（**本轮优化**）：
    ///  · 取帧线程：读帧 → 镜像 → 初始化/重置追踪器 → tracker.Update → 把"帧 + 目标框"放进 1 槽信箱；
    ///  · UI 定时器：只做"位图贴图 + 画框 + 状态文本"，即把字节拷进 WriteableBitmap（约 1~3ms）；
    ///  · OpenCV 的 Tracker 全程**只在一个线程**（取帧线程）里创建/Init/Update/Dispose，不做跨线程调用；
    ///  · 信箱只有 1 槽：UI 取不过来就丢新帧，绝不积压（旧实现把 Read + Update 放在 UI 线程，
    ///    1080p@30fps 时每帧 20~60ms 直接卡住整个窗口）。
    /// </summary>
    public partial class TrackPreviewWindow : System.Windows.Window
    {
        /// <summary>取帧线程（null=没有打开的源）；捕获器由该线程独占并负责释放</summary>
        private Thread _grabThread;

        /// <summary>停止取帧（置 true 后循环退出）</summary>
        private volatile bool _stop;

        /// <summary>暂停（UI 置位，取帧线程检查）</summary>
        private volatile bool _paused;

        /// <summary>目标框（图像像素坐标；写只在取帧线程）</summary>
        private OpenCvSharp.Rect _target;

        /// <summary>UI 侧贴图定时器（约 33ms：只贴图不读帧）</summary>
        private readonly DispatcherTimer _timer;

        /// <summary>显示位图（复用缓冲）</summary>
        private WriteableBitmap _wb;

        /// <summary>显示区域尺寸（缩放用）</summary>
        private int _viewW, _viewH;

        /// <summary>鼠标拖框状态</summary>
        private System.Windows.Point _dragStart;
        private System.Windows.Shapes.Rectangle _dragRect;
        private bool _dragging;

        /// <summary>帧统计（取帧线程内累计）</summary>
        private int _frameCount;
        private DateTime _t0 = DateTime.MinValue;

        /// <summary>是否暂停（只读镜像用，见 _vm）</summary>
        private bool _mirrorCached;

        /// <summary>当前源说明（状态栏）</summary>
        private string _sourceLabel = "";

        // ---------------- 线程交界：1 槽信箱（取帧线程放，UI 定时器取） ----------------
        private readonly object _frameLock = new object();
        private Mat _readyFrame;                       // 待显示帧（BGR，所有权暂时交给 UI）
        private Mat _recycle;                          // UI 贴完还回来的空壳，线程复用它装下一帧
        private OpenCvSharp.Rect _readyRect;
        private bool _readyHasTrack, _readyOk;
        private string _readyStatus;
        private bool _readyNew;

        /// <summary>框选初始化请求（UI 置位 → 取帧线程执行 Init，保证 Tracker 不跨线程）</summary>
        private volatile bool _initRequested;
        private OpenCvSharp.Rect _initRect;
        private int _initType;

        /// <summary>重置追踪器请求（镜像切换/用户点重置）</summary>
        private volatile bool _resetRequested;

        /// <summary>是否已有追踪器（UI 只读，取帧线程写）</summary>
        private volatile bool _hasTracker;

        /// <summary>ViewModel：状态与命令（帧循环/框选等视图交互留在本类）</summary>
        private readonly ViewModels.TrackPreviewViewModel _vm = new();

        public TrackPreviewWindow()
        {
            InitializeComponent();
            DataContext = _vm;
            _vm.OpenVideoRequested += BtnOpenVideo_Click;
            _vm.OpenCamRequested += BtnOpenCam_Click;
            _vm.PlayPauseRequested += BtnPlayPause_Click;
            _vm.ResetRequested += BtnReset_Click;
            _vm.PropertyChanged += (_, e) =>
            {
                // 镜像开关变化：坐标系翻转，旧目标框失效 → 请求取帧线程重置追踪器；
                // 画面本身下一帧就按新状态翻转，无需再同步读一帧（旧实现会在 UI 线程读帧，正是卡顿源）
                if (e.PropertyName == nameof(ViewModels.TrackPreviewViewModel.IsMirrored)) OnMirrorChanged();
            };
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += (_, _) => PumpFrame();
            Closed += (_, _) => Shutdown();
            ThemeManager.RegisterPage(this);
        }

        // ============================== 打开源 ==============================

        private void BtnOpenVideo_Click()
        {
            var dlg = new OpenFileDialog
            {
                Title = "打开视频",
                Filter = "视频|*.mp4;*.avi;*.mov;*.mkv;*.wmv;*.flv;*.m4v;*.mpg;*.mpeg;*.ts|所有文件|*.*",
            };
            if (dlg.ShowDialog() != true) return;
            OpenSource(new VideoCapture(dlg.FileName), Path.GetFileName(dlg.FileName));
        }

        private void BtnOpenCam_Click()
        {
            // 摄像头设备号输入（0 通常是默认摄像头）
            var dlg = new CameraPickWindow { Owner = this };
            if (dlg.ShowDialog() != true) return;
            // 与「相机取帧」一致：显式指定后端（DSHOW → MSMF → ANY 依次尝试）。
            // 用默认后端（ANY）在 Windows 上经常打不开摄像头，这是之前"相机取帧能开、实时跟踪打不开"的根因。
            VideoCapture cap = null;
            string tried = "";
            foreach (var api in new[] { VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF, VideoCaptureAPIs.ANY })
            {
                try
                {
                    var c = new VideoCapture(dlg.DeviceIndex, api);
                    if (c.IsOpened()) { cap = c; break; }
                    c.Dispose();
                }
                catch (Exception ex) { tried += api + ":" + ex.Message + " "; }
                tried += api + " ";
            }
            if (cap == null)
            {
                MessageBox.Show(this, "打不开摄像头 " + dlg.DeviceIndex + "。\n\n" +
                    "已尝试后端：" + tried + "\n可试：换设备号（0~5）、确认相机没被其它程序占用。",
                    "摄像头", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            OpenSource(cap, "摄像头 " + dlg.DeviceIndex);
        }

        /// <summary>镜像开关变化：旧目标框的坐标系作废，请求线程重置追踪器</summary>
        private void OnMirrorChanged()
        {
            _mirrorCached = _vm.IsMirrored;      // 快照给取帧线程读（别在线程里反复读 VM 属性）
            if (_hasTracker)
            {
                _resetRequested = true;
                _hasTracker = false;
                OverlayCanvas.Children.Clear();
                _vm.StatusText = "已切镜像：目标框已失效，请重新拖框框住目标";
            }
        }

        /// <summary>切换视频/摄像头源：先彻底停掉旧线程（旧源由旧线程自己释放），再起新线程</summary>
        private void OpenSource(VideoCapture cap, string label)
        {
            Shutdown();

            _stop = false;
            _sourceLabel = label ?? "";
            // 摄像头画面多为镜像输出：摄像头源默认开镜像，视频文件默认关，可随时切换
            _vm.IsMirrored = _sourceLabel.StartsWith("摄像头");
            _mirrorCached = _vm.IsMirrored;
            _frameCount = 0;
            _t0 = DateTime.MinValue;
            _paused = false;
            _vm.PlayPauseText = "暂停";
            _vm.IsSourceOpen = true;
            _vm.StatusText = "已打开 " + _sourceLabel + "：按住左键拖框框住目标";
            _hasTracker = false;
            _initRequested = false;
            _resetRequested = false;
            OverlayCanvas.Children.Clear();

            var th = new Thread(() => GrabLoop(cap))
            {
                IsBackground = true,
                Name = "跟踪取帧",
            };
            _grabThread = th;
            th.Start();
            _timer.Start();
        }

        /// <summary>停掉取帧线程与界面定时器（幂等；可重复调用）</summary>
        private void Shutdown()
        {
            _stop = true;
            // 预览窗口是"开一次建一次"的：不从主题页表里注销，关掉的窗口会被静态表钉住（每开一次泄漏一份）
            try { ThemeManager.UnregisterPage(this); } catch { }
            try { _timer.Stop(); } catch { }
            var t = _grabThread;
            _grabThread = null;
            if (t != null)
            {
                try { t.Join(1200); } catch { }     // 读一帧阻塞一般 <1s；等不到就让它自己退出（线程会自行释放 cap）
            }
            lock (_frameLock)
            {
                _readyFrame?.Dispose(); _readyFrame = null;
                _recycle?.Dispose(); _recycle = null;
                _readyNew = false;
            }
            _hasTracker = false;
            _initRequested = false;
            _resetRequested = false;
        }

        // ============================== 取帧线程 ==============================

        /// <summary>
        /// 取帧线程主体：读帧 → 镜像 → （按请求）重置/初始化追踪器 → Update → 投递到信箱。
        /// 捕获器与 Tracker 都在本线程内创建/使用/释放，UI 线程完全不碰。
        /// </summary>
        private void GrabLoop(VideoCapture cap)
        {
            using var frame = new Mat();
            Tracker tracker = null;
            string stopNote = null;
            try
            {
                while (!_stop)
                {
                    if (_paused) { Thread.Sleep(15); continue; }

                    if (_resetRequested)
                    {
                        _resetRequested = false;
                        tracker?.Dispose();
                        tracker = null;
                        _hasTracker = false;
                        _frameCount = 0;
                        _t0 = DateTime.MinValue;
                    }

                    if (!cap.Read(frame) || frame.Empty())
                    {
                        stopNote = "读取结束（或摄像头断开）";
                        break;
                    }
                    if (_mirrorCached)
                        Cv2.Flip(frame, frame, FlipMode.Y);   // FlipMode.Y = 绕Y轴 = 左右镜像

                    // 框选初始化：用当前这一帧（与用户框选的画面最多差 1 帧 ~33ms，
                    // 旧实现是松开鼠标时"重新读一帧"，视频播放时会差几十帧，绿框明显错位）
                    if (_initRequested)
                    {
                        _initRequested = false;
                        tracker?.Dispose();
                        tracker = null;
                        try
                        {
                            tracker = CreateTracker(_initType);
                            _target = _initRect;
                            tracker.Init(frame, _initRect);
                            _hasTracker = true;
                            _frameCount = 0;
                            _t0 = DateTime.MinValue;
                        }
                        catch (Exception ex)
                        {
                            tracker?.Dispose();
                            tracker = null;
                            _hasTracker = false;
                            Publish(frame, _initRect, false, false, "初始化失败：" + ex.Message);
                            continue;
                        }
                    }

                    // 跟踪（同一帧上 Update：画出来的框必然落在这帧的目标上）
                    var r = _target;
                    bool hasTrack = tracker != null;
                    bool ok = false;
                    string status = null;
                    if (tracker != null)
                    {
                        ok = tracker.Update(frame, ref r);
                        if (ok) _target = r;
                        if (!ok)
                        {
                            status = "目标丢失！已保留上一位置（红框）";
                        }
                        else
                        {
                            _frameCount++;
                            if (_t0 == DateTime.MinValue) _t0 = DateTime.Now;
                            double fps = _frameCount / Math.Max(0.001, (DateTime.Now - _t0).TotalSeconds);
                            status = string.Format("{0} 帧 {1} | 目标 ({2},{3}) {4}x{5} | {6:F0}fps",
                                _sourceLabel, _frameCount, r.X, r.Y, r.Width, r.Height, fps);
                        }
                    }
                    Publish(frame, r, hasTrack, ok, status);
                }
            }
            catch (Exception ex) { stopNote = "取帧线程异常：" + ex.Message; }
            finally
            {
                tracker?.Dispose();
                try { cap.Release(); cap.Dispose(); } catch { }
                // 停掉后把信箱里没被取走的帧也清掉，别让 UI 贴一张过期画面
                lock (_frameLock)
                {
                    _readyFrame?.Dispose();
                    _readyFrame = null;
                    _readyNew = false;
                }
                _hasTracker = false;
                if (stopNote != null)
                {
                    try { Dispatcher.BeginInvoke(new Action(() => { _vm.StatusText = stopNote; _timer.Stop(); })); }
                    catch { }
                }
            }
        }

        /// <summary>把"帧 + 目标框 + 状态"放进 1 槽信箱（UI 没取走就丢掉新帧，绝不积压）</summary>
        private void Publish(Mat frame, OpenCvSharp.Rect rect, bool hasTrack, bool ok, string status)
        {
            Mat buf;
            lock (_frameLock)
            {
                buf = _recycle;                 // 复用 UI 贴完还回来的缓冲
                _recycle = null;
                if (buf == null) buf = new Mat();
            }
            try
            {
                frame.CopyTo(buf);              // 复制一份：frame 下一轮会被 Read 覆盖
            }
            catch
            {
                buf.Dispose();
                return;
            }
            lock (_frameLock)
            {
                if (_readyNew) { buf.Dispose(); return; }   // UI 还没取走上一帧：这帧直接丢
                _readyFrame = buf;
                _readyRect = rect;
                _readyHasTrack = hasTrack;
                _readyOk = ok;
                _readyStatus = status;
                _readyNew = true;
            }
        }

        // ============================== UI 贴图 ==============================

        /// <summary>UI 定时器：只把信箱里最新一帧贴到位图并画框（不做读帧/跟踪）</summary>
        private void PumpFrame()
        {
            Mat frame;
            OpenCvSharp.Rect r;
            bool hasTrack, ok;
            string status;
            lock (_frameLock)
            {
                if (!_readyNew || _readyFrame == null) return;
                frame = _readyFrame;
                _readyFrame = null;
                _readyNew = false;
                r = _readyRect;
                hasTrack = _readyHasTrack;
                ok = _readyOk;
                status = _readyStatus;
            }
            try
            {
                ShowFrame(frame);
                if (hasTrack) DrawOverlay(r, ok);
                if (status != null) _vm.StatusText = status;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("贴图失败：" + ex.Message);
            }
            finally
            {
                lock (_frameLock)
                {
                    _recycle?.Dispose();
                    _recycle = frame;        // 空壳还回去，线程下一帧直接复用，避免每帧 new Mat
                }
            }
        }

        /// <summary>把 Mat(BGR) 转成 BGRA 显示到 FrameImage（复用 WriteableBitmap）</summary>
        private unsafe void ShowFrame(Mat frame)
        {
            _viewW = frame.Cols; _viewH = frame.Rows;
            int w = frame.Cols, h = frame.Rows;
            if (_wb == null || _wb.PixelWidth != w || _wb.PixelHeight != h)
                _wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            using var rgba = new Mat();
            Cv2.CvtColor(frame, rgba, ColorConversionCodes.BGR2BGRA);
            _wb.Lock();
            try
            {
                // 每行拷入（处理步长差异）
                int stride = _wb.BackBufferStride;
                byte* src = (byte*)rgba.Data;
                int srcStep = (int)rgba.Step();
                byte* dst = (byte*)_wb.BackBuffer;
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(src + (long)y * srcStep, dst + (long)y * stride, (ulong)(w * 4), (ulong)(w * 4));
            }
            finally { _wb.AddDirtyRect(new Int32Rect(0, 0, w, h)); _wb.Unlock(); }
            FrameImage.Source = _wb;
        }

        // ============================== 框选交互 ==============================

        /// <summary>按下：记录起点，开始拖框</summary>
        private void Frame_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_grabThread == null) return;
            _dragStart = e.GetPosition(FrameImage);
            _dragging = true;
            _dragRect = new System.Windows.Shapes.Rectangle
            {
                Stroke = new SolidColorBrush(Colors.Lime),
                StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 4, 2 },
            };
            Canvas.SetLeft(_dragRect, _dragStart.X);
            Canvas.SetTop(_dragRect, _dragStart.Y);
            OverlayCanvas.Children.Add(_dragRect);
        }

        /// <summary>移动：更新拖框大小</summary>
        private void Frame_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging || _dragRect == null) return;
            var p = e.GetPosition(FrameImage);
            double x = Math.Min(_dragStart.X, p.X), y = Math.Min(_dragStart.Y, p.Y);
            Canvas.SetLeft(_dragRect, x);
            Canvas.SetTop(_dragRect, y);
            _dragRect.Width = Math.Abs(p.X - _dragStart.X);
            _dragRect.Height = Math.Abs(p.Y - _dragStart.Y);
        }

        /// <summary>松开：定框 → 转成图像坐标 → 请求取帧线程初始化追踪器</summary>
        private void Frame_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            OverlayCanvas.Children.Remove(_dragRect);
            _dragRect = null;
            if (_grabThread == null || _hasTracker) return;   // 已有目标需先重置再重框

            // 视图坐标 → 图像坐标（Stretch=Uniform 等比缩放 + 居中，扣留白）
            var p = e.GetPosition(FrameImage);
            if (!ViewToFrame(_dragStart, out int x0, out int y0)) return;
            if (!ViewToFrame(p, out int x1, out int y1)) return;
            int x = Math.Min(x0, x1), y = Math.Min(y0, y1);
            int w = Math.Abs(x1 - x0), h = Math.Abs(y1 - y0);
            if (w < 2) w = 2; if (h < 2) h = 2;
            if (x + w > _viewW) w = Math.Max(2, _viewW - x);
            if (y + h > _viewH) h = Math.Max(2, _viewH - y);

            if (_viewW < 2 || _viewH < 2)
            {
                _vm.StatusText = "还没有画面，请先打开视频/摄像头";
                return;
            }

            // 只把"框"交给取帧线程：Tracker 的创建/Init/Update 全在同一个线程里，绝不跨线程用
            _initType = TrackerTypeBox.SelectedIndex;
            _initRect = new OpenCvSharp.Rect(x, y, w, h);
            _hasTracker = true;          // 乐观置位：初始化失败时线程会改回 false 并报错
            _initRequested = true;
            _vm.StatusText = string.Format("已框选目标 ({0},{1}) {2}x{3}，正在初始化跟踪…", x, y, w, h);
            if (_paused) { _paused = false; _vm.PlayPauseText = "暂停"; _timer.Start(); }
        }

        // ============================== 控制 ==============================

        private void BtnPlayPause_Click()
        {
            _paused = !_paused;
            _vm.PlayPauseText = _paused ? "继续" : "暂停";
            if (_paused) _timer.Stop(); else _timer.Start();
        }

        private void BtnReset_Click()
        {
            ResetTracking();
            _vm.StatusText = "已重置，重新拖框框住目标";
        }

        /// <summary>重置追踪器与目标框（保留视频源；Tracker 的 Dispose 交给取帧线程做）</summary>
        private void ResetTracking()
        {
            _resetRequested = true;
            _hasTracker = false;
            OverlayCanvas.Children.Clear();
            _frameCount = 0;
            _t0 = DateTime.MinValue;
        }

        /// <summary>在叠加层画目标框（绿=跟踪成功 / 红=丢失）</summary>
        private void DrawOverlay(OpenCvSharp.Rect r, bool ok)
        {
            OverlayCanvas.Children.Clear();
            if (!FrameToView(r.X, r.Y, out double vx, out double vy)) return;
            if (!FrameToView(r.X + r.Width, r.Y + r.Height, out double vx2, out double vy2)) return;
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(1, vx2 - vx),
                Height = Math.Max(1, vy2 - vy),
                Stroke = new SolidColorBrush(ok ? Colors.Lime : Colors.Red),
                StrokeThickness = 3,
            };
            Canvas.SetLeft(rect, vx);
            Canvas.SetTop(rect, vy);
            OverlayCanvas.Children.Add(rect);
        }

        /// <summary>
        /// 视图控件坐标 → 视频图像坐标。
        /// FrameImage 是 Stretch=Uniform（等比缩放 + 居中留白），换算必须扣掉上下/左右留白，
        /// 否则框选位置与画面显示不符（和视觉页早期 ROI 偏移是同一个坑）。
        /// </summary>
        private bool ViewToFrame(System.Windows.Point p, out int x, out int y)
        {
            x = y = 0;
            double vw = FrameImage.ActualWidth, vh = FrameImage.ActualHeight;
            if (vw < 2 || vh < 2 || _viewW < 2 || _viewH < 2) return false;
            double scale = Math.Min(vw / _viewW, vh / _viewH);   // 显示倍率（等比）
            double dw = _viewW * scale, dh = _viewH * scale;
            double ox = (vw - dw) / 2, oy = (vh - dh) / 2;       // 居中留白
            x = (int)Math.Clamp((p.X - ox) / scale, 0, _viewW - 2);
            y = (int)Math.Clamp((p.Y - oy) / scale, 0, _viewH - 2);
            return true;
        }

        /// <summary>视频图像坐标 → 视图控件坐标（画目标框用，与框选换算互为逆运算）</summary>
        private bool FrameToView(int fx, int fy, out double vx, out double vy)
        {
            vx = vy = 0;
            double vw = FrameImage.ActualWidth, vh = FrameImage.ActualHeight;
            if (vw < 2 || vh < 2 || _viewW < 2 || _viewH < 2) return false;
            double scale = Math.Min(vw / _viewW, vh / _viewH);
            double dw = _viewW * scale, dh = _viewH * scale;
            double ox = (vw - dw) / 2, oy = (vh - dh) / 2;
            vx = fx * scale + ox;
            vy = fy * scale + oy;
            return true;
        }

        /// <summary>按类型创建追踪器</summary>
        private static Tracker CreateTracker(int type) => type switch
        {
            1 => TrackerCSRT.Create(),
            2 => TrackerMIL.Create(),
            _ => TrackerKCF.Create(),
        };
    }

    /// <summary>摄像头设备号选择小窗（0~5）</summary>
    public class CameraPickWindow : System.Windows.Window
    {
        public int DeviceIndex { get; private set; } = 0;

        private readonly TextBox _box;

        public CameraPickWindow()
        {
            Title = "选择摄像头";
            Width = 320;
            // 高度自适应内容（SizeToContent）：固定 Height 在 Windows 缩放（125%/150%）下会把
            // 底部按钮挤出客户区，出现"界面没显示完全"。WPF 高度含标题栏，固定值最易踩这个坑。
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var sp = new StackPanel { Margin = new Thickness(16) };
            sp.Children.Add(new TextBlock { Text = "摄像头设备号（0 通常是默认摄像头）：", Foreground = Brushes.White });
            _box = new TextBox { Text = "0", Margin = new Thickness(0, 8, 0, 12) };
            sp.Children.Add(_box);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var ok = new Button
            {
                Content = "打开",
                Width = 80,
                Padding = new Thickness(0, 4, 0, 4),
                Style = (Style)Application.Current.Resources["PrimaryButton"],
            };
            ok.Click += (_, _) =>
            {
                if (int.TryParse(_box.Text.Trim(), out int idx) && idx >= 0 && idx <= 5) { DeviceIndex = idx; DialogResult = true; }
                else MessageBox.Show(this, "设备号需为 0~5 的整数", "摄像头", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            var cancel = new Button
            {
                Content = "取消",
                Width = 80,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(0, 4, 0, 4),
                Style = (Style)Application.Current.Resources["FlatButton"],
            };
            cancel.Click += (_, _) => DialogResult = false;
            row.Children.Add(ok); row.Children.Add(cancel);
            sp.Children.Add(row);
            Content = sp;
            Background = Ui.Brush("PanelBg", "#14161A");
        }
    }
}
