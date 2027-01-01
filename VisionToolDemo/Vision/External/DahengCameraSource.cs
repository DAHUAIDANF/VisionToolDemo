using System;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// 大恒 Galaxy 工业相机源：P/Invoke 对接官方 C 接口（GxIAPI.dll + GxIAPI 依赖）。
    /// 装完大恒 Galaxy 相机 SDK（含驱动与运行库）后自动可用；未装时 Open() 给出明确提示。
    ///
    /// 生产要点（本文件负责）：
    /// 1) SDk 初始化/反初始化按进程引用计数配对：多相机源、反复 Open/Close 不会互相把库卸掉；
    /// 2) 连续取帧失败自动重开设备（拔线/掉电自恢复），重开失败时 IsOpen=false 且 Status 明说；
    /// 3) 支持按设备索引选机（多相机产线不必永远抢第 0 台）；
    /// 4) 关键状态变化写 CommLog。
    ///
    /// 注意：结构体按官方头文件（GxIAPI.h）定义；SDK 版本差异可能影响结构体布局，
    /// 如遇异常请升级 Galaxy SDK 到较新版本。
    /// </summary>
    public sealed class DahengCameraSource : ICameraSource
    {
        private const string Dll = "GxIAPI.dll";
        private const int GX_STATUS_SUCCESS = 0;
        private const int GX_OPEN_MODE_INDEX = 1;       // 按索引打开（0 起）
        private const int GX_ACCESS_READWRITE = 2;
        private const uint GX_PIXEL_MONO8 = 0x01080001;
        private const uint GX_PIXEL_BAYER_RG8 = 0x01080009;
        private const uint GX_PIXEL_RGB8_PACKED = 0x02180014;
        private const uint GX_PIXEL_BGR8_PACKED = 0x02180015;

        // ==================== 官方结构体 ====================

        [StructLayout(LayoutKind.Sequential)]
        private struct GX_DEVICE_IP_INFO
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] szDeviceIP;          // 设备 IP（字符串）
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
            public byte[] szDeviceMask;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] szSubNetMask;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] szGateway;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
            public byte[] szNicIP;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
            public byte[] szNicMAC;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
            public byte[] szDeviceMAC;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GX_OPEN_PARAM
        {
            public uint openMode;
            public uint accessMode;
            public IntPtr pszContent;           // 内容（索引时为索引值字符串）
            public uint pszSize;
            public IntPtr hDevice;              // 返回值：设备句柄
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GX_FRAME_BUFFER
        {
            public IntPtr pImgBuf;              // 图像数据指针
            public uint nWidth;
            public uint nHeight;
            public uint nPixelFormat;
            public uint nFrameID;
            public ulong nTimeStamp;
            public uint nStatus;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public uint[] nReserved;
        }

        // ==================== DllImport ====================

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int GXInitLib();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int GXUninitLib();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int GXUpdateDeviceList(IntPtr pDeviceIPInfo, ref uint pDeviceNum, uint nBufferSize);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int GXOpenDevice(ref GX_OPEN_PARAM pOpenParam, out IntPtr phDevice);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int GXStreamOn(IntPtr hDevice);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int GXGetImage(IntPtr hDevice, ref GX_FRAME_BUFFER pFrameBuffer, uint nTimeout);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int GXStreamOff(IntPtr hDevice);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int GXCloseDevice(IntPtr hDevice);

        // ==================== 库引用计数（多相机/反复开合用） ====================

        private static readonly object _libLock = new();
        private static int _libRefs;

        private static string AcquireLib()
        {
            lock (_libLock)
            {
                if (_libRefs > 0) { _libRefs++; return null; }
                int r = GXInitLib();
                if (r != GX_STATUS_SUCCESS) return "大恒SDK初始化失败，错误码 0x" + r.ToString("X8");
                _libRefs = 1;
                return null;
            }
        }

        private static void ReleaseLib()
        {
            lock (_libLock)
            {
                if (_libRefs <= 0) return;
                _libRefs--;
                if (_libRefs == 0)
                {
                    try { GXUninitLib(); } catch { }
                }
            }
        }

        // ==================== 实例 ====================

        private IntPtr _handle;
        private readonly object _lock = new();
        private bool _streaming;
        private readonly int _deviceIndex;

        private const int ReopenMinIntervalMs = 3000;

        /// <summary>掉线自愈策略（与海康/USB 同一实现，行为一致）</summary>
        private readonly CameraRecovery _recovery = new(CameraRecovery.DefaultFailThreshold, ReopenMinIntervalMs);

        /// <summary>人工断开标志：断开后 Grab 不许自动再打开设备</summary>
        private bool _userClosed;

        public string Name => "大恒Galaxy";
        public string Status { get; private set; } = "未连接";
        public bool IsOpen => _handle != IntPtr.Zero && _streaming;

        /// <summary>deviceIndex：设备列表里第几台（0 起）</summary>
        public DahengCameraSource(int deviceIndex = 0)
        {
            _deviceIndex = Math.Max(0, deviceIndex);
        }

        public string Open()
        {
            lock (_lock)
            {
                try
                {
                    Close();
                    // 这是"尝试打开"，不是人工断开：清掉标志，失败时 Grab 才能继续按间隔自愈
                    _userClosed = false;
                    string libErr = AcquireLib();
                    if (libErr != null)
                    {
                        Status = libErr;
                        CommLog.Write("CAM", Status);
                        return Status;
                    }

                    // 枚举设备
                    uint num = 0;
                    int r = GXUpdateDeviceList(IntPtr.Zero, ref num, 0);
                    if (r != GX_STATUS_SUCCESS)
                    {
                        Status = "大恒SDK枚举失败，错误码 0x" + r.ToString("X8");
                        CommLog.Write("CAM", Status);
                        ReleaseLib();
                        return Status;
                    }
                    if (num == 0)
                    {
                        Status = "未发现大恒相机（请确认已安装 Galaxy SDK/驱动且相机已连接）";
                        CommLog.Write("CAM", Status);
                        ReleaseLib();
                        return Status;
                    }
                    if (_deviceIndex >= num)
                    {
                        Status = "大恒相机台号超范围：配置第 " + (_deviceIndex + 1) + " 台，实际只发现 " + num + " 台";
                        CommLog.Write("CAM", Status);
                        ReleaseLib();
                        return Status;
                    }

                    // 按索引打开第 _deviceIndex 台
                    string idx = _deviceIndex.ToString();
                    IntPtr content = Marshal.StringToHGlobalAnsi(idx);
                    var openParam = new GX_OPEN_PARAM
                    {
                        openMode = GX_OPEN_MODE_INDEX,
                        accessMode = GX_ACCESS_READWRITE,
                        pszContent = content,
                        pszSize = (uint)idx.Length,
                    };
                    try
                    {
                        r = GXOpenDevice(ref openParam, out _handle);
                        if (r != GX_STATUS_SUCCESS)
                        {
                            _handle = IntPtr.Zero;
                            Status = "打开大恒设备失败，错误码 0x" + r.ToString("X8") + "（可能被其它软件占用）";
                            CommLog.Write("CAM", Status);
                            ReleaseLib();
                            return Status;
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(content);
                    }

                    r = GXStreamOn(_handle);
                    if (r != GX_STATUS_SUCCESS)
                    {
                        GXCloseDevice(_handle);
                        _handle = IntPtr.Zero;
                        Status = "大恒开始采集失败，错误码 0x" + r.ToString("X8");
                        CommLog.Write("CAM", Status);
                        ReleaseLib();
                        return Status;
                    }
                    _streaming = true;
                    _recovery.ReportSuccess();
                    Status = "大恒相机已连接（第 " + (_deviceIndex + 1) + " 台 / 共 " + num + " 台）";
                    CommLog.Write("CAM", Status);
                    return null;
                }
                catch (DllNotFoundException)
                {
                    Status = "未安装大恒 Galaxy SDK（缺少 GxIAPI.dll）——到大恒官网下载安装 Galaxy 相机驱动/SDK 后重启软件即可用";
                    CommLog.Write("CAM", Status);
                    return Status;
                }
                catch (Exception ex)
                {
                    Status = "大恒相机打开异常：" + ex.Message;
                    CommLog.Write("CAM", Status);
                    return Status;
                }
            }
        }

        public Mat Grab()
        {
            lock (_lock)
            {
                if (!IsOpen)
                {
                    if (_userClosed) { Status = "大恒相机未打开（已手动断开）"; return null; }
                    // 掉线自愈：设备没打开也按间隔持续重试（一次重开失败不再永久死态）
                    if (!TryReopenDevice(bypassThreshold: true))
                    {
                        Status = "大恒相机未打开，将每 " + (ReopenMinIntervalMs / 1000) + " 秒自动重试连接";
                        return null;
                    }
                }
                try
                {
                    var frame = new GX_FRAME_BUFFER { nReserved = new uint[16] };
                    int r = GXGetImage(_handle, ref frame, (uint)CommHub.TimeoutMs);
                    if (r != GX_STATUS_SUCCESS || frame.pImgBuf == IntPtr.Zero || frame.nWidth == 0)
                    {
                        Status = "大恒取帧失败，错误码 0x" + r.ToString("X8") + "（超时 " + CommHub.TimeoutMs + "ms）";
                        MarkFail();
                        return null;
                    }
                    int w = (int)frame.nWidth, h = (int)frame.nHeight;
                    Mat mat = PixelToMat(frame, w, h);
                    if (mat == null)
                    {
                        Status = "大恒不支持的像素格式 0x" + frame.nPixelFormat.ToString("X8");
                        CommLog.Write("CAM", Status);
                        return null;
                    }
                    if (_recovery.FailStreak > 0) CommLog.Write("CAM", "大恒取帧恢复");
                    _recovery.ReportSuccess();
                    Status = string.Format("大恒取帧 {0}x{1}", w, h);
                    return mat;
                }
                catch (Exception ex)
                {
                    Status = "大恒取帧异常：" + ex.Message;
                    MarkFail();
                    return null;
                }
            }
        }

        /// <summary>记一次失败；连续 3 次则重开设备（限速 3s，失败后按间隔继续重试）</summary>
        private void MarkFail()
        {
            int streak = _recovery.ReportFailure();
            CommLog.Write("CAM", "大恒取帧失败（连续 " + streak + " 次）：" + Status);
            if (streak < _recovery.FailThreshold) return;
            if (!TryReopenDevice())
                Status = "相机掉线，自动重开失败：" + _recovery.LastReopenError
                         + "（每 " + (ReopenMinIntervalMs / 1000) + " 秒自动重试）";
        }

        /// <summary>重开设备；返回 true = 这次确实重开且成功。限速由 CameraRecovery 统一管。</summary>
        private bool TryReopenDevice(bool bypassThreshold = false)
        {
            if (!_recovery.TryBeginReopen(Environment.TickCount64, bypassThreshold)) return false;
            CommLog.Write("CAM", "大恒相机连续失败，尝试重新打开设备");
            string e = Open();
            _recovery.RecordReopen(e == null, e);
            if (e == null)
            {
                CommLog.Write("CAM", "大恒相机已重开：" + Status);
                return true;
            }
            CommLog.Write("CAM", "大恒相机重开失败：" + e + "（后续按 "
                                 + (ReopenMinIntervalMs / 1000) + " 秒间隔继续重试）");
            Status = "相机掉线，自动重开失败：" + e;
            return false;
        }

        /// <summary>按像素格式把帧缓冲转成 8U BGR Mat（数据拷贝走 Marshal/Clone，不持有 SDK 缓冲）</summary>
        private static Mat PixelToMat(GX_FRAME_BUFFER frame, int w, int h)
        {
            switch (frame.nPixelFormat)
            {
                case GX_PIXEL_MONO8:
                    {
                        // 直接包装相机缓冲（不复制），转 BGR 后释放包装
                        using (Mat m = Mat.FromPixelData(h, w, MatType.CV_8UC1, frame.pImgBuf))
                        {
                            Mat bgr = new();
                            Cv2.CvtColor(m, bgr, ColorConversionCodes.GRAY2BGR);
                            return bgr;
                        }
                    }
                case GX_PIXEL_BAYER_RG8:
                    {
                        using (Mat m = Mat.FromPixelData(h, w, MatType.CV_8UC1, frame.pImgBuf))
                        {
                            Mat bgr = new();
                            Cv2.CvtColor(m, bgr, ColorConversionCodes.BayerRG2BGR);
                            return bgr;
                        }
                    }
                case GX_PIXEL_RGB8_PACKED:
                    {
                        using (Mat m = Mat.FromPixelData(h, w, MatType.CV_8UC3, frame.pImgBuf))
                        {
                            Mat bgr = new();
                            Cv2.CvtColor(m, bgr, ColorConversionCodes.RGB2BGR);
                            return bgr;
                        }
                    }
                case GX_PIXEL_BGR8_PACKED:
                    {
                        // 包装缓冲返回会悬垂（相机帧随后释放），必须克隆
                        using (Mat m = Mat.FromPixelData(h, w, MatType.CV_8UC3, frame.pImgBuf))
                            return m.Clone();
                    }
                default:
                    return null;
            }
        }

        public void Close()
        {
            lock (_lock)
            {
                bool hadLib = _streaming || _handle != IntPtr.Zero;
                try
                {
                    if (_streaming && _handle != IntPtr.Zero) GXStreamOff(_handle);
                    if (_handle != IntPtr.Zero) GXCloseDevice(_handle);
                }
                catch { }
                _handle = IntPtr.Zero;
                _streaming = false;
                if (hadLib) ReleaseLib();   // 与 Open 里的 AcquireLib 配对
                // 人工断开：置标志，之后 Grab 不再自动重开（掉线自愈只对"意外掉线"生效）
                _userClosed = true;
                _recovery.Reset();
                Status = "已关闭";
            }
        }

        public void Dispose() => Close();
    }
}
