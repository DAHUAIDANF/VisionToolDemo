using System;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// 海康 MVS 工业相机源：P/Invoke 对接官方 C 接口（MvCameraControl.dll）。
    /// 装完海康机器视觉 SDK（MVS）后自动可用，无需在此项目里再引 SDK 的任何库；
    /// 未装 SDK 时 Open() 给出明确提示，不崩程序。
    ///
    /// 生产要点（本文件负责）：
    /// 1) 帧缓冲自适应并复用：按相机实际帧长分配（原来固定 4MB → 5MP/12MP 相机一律取帧失败），
    ///    长驻运行不再每帧 new 数 MB；
    /// 2) 连续取帧失败自动重开设备（拔线/掉电/被抢占后能自恢复），重开失败时 IsOpen=false 且 Status 明说；
    /// 3) 支持按设备索引选机（多相机产线不必永远抢第 0 台）；
    /// 4) 关键状态变化写 CommLog，现场可追溯。
    ///
    /// 注意：结构体按官方头文件（MvCameraControl.h）定义；SDK 主版本差异可能影响
    /// 个别结构体布局，如遇 GetOneFrame 异常请升级 SDK 到较新版本。
    /// </summary>
    public sealed class HikCameraSource : ICameraSource
    {
        private const string Dll = "MvCameraControl.dll";
        private const uint MV_OK = 0;
        private const uint MV_E_NOENOUGH_BUF = 0x8000000A;   // 缓冲不足：按 info.nFrameLen 扩容后重取
        private const uint MV_GIGE_DEVICE = 0x00000001;
        private const uint MV_USB_DEVICE = 0x00000004;
        // 常见像素格式（Gvsp）
        private const uint Pixel_Mono8 = 0x01080001;
        private const uint Pixel_BayerRG8 = 0x01080009;
        private const uint Pixel_RGB8_Packed = 0x02180014;
        private const uint Pixel_BGR8_Packed = 0x02180015;

        /// <summary>缓冲上限（128MB，覆盖 12MP 彩色 + 余量）</summary>
        private const int MaxBufferBytes = 128 * 1024 * 1024;

        // ==================== 官方结构体 ====================

        [StructLayout(LayoutKind.Sequential)]
        private struct MV_CC_DEVICE_INFO_LIST
        {
            public uint nDeviceNum;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public IntPtr[] pDeviceInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MV_FRAME_OUT_INFO_EX
        {
            public ushort nWidth;
            public ushort nHeight;
            public uint nEncodeType;
            public uint nFrameLen;
            public uint nFrameNum;
            public uint nTimeStamp;
            public uint nPixelType;
            public ushort nPadding;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
            public ushort[] nRes;
            public uint nBayerPixelType;
            public uint nHDRPixelType;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
            public uint[] nRes2;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
            public byte[] nRes3;
        }

        // ==================== DllImport ====================

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint MV_CC_EnumDevices(uint nTLayerType, ref MV_CC_DEVICE_INFO_LIST pstDevList);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint MV_CC_CreateHandle(out IntPtr handle, IntPtr pstDevInfo);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint MV_CC_OpenDevice(IntPtr handle);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint MV_CC_StartGrabbing(IntPtr handle);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint MV_CC_GetOneFrameTimeout(IntPtr handle, byte[] pData, uint nDataSize,
            ref MV_FRAME_OUT_INFO_EX pstFrameInfo, uint nMsec);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint MV_CC_StopGrabbing(IntPtr handle);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint MV_CC_CloseDevice(IntPtr handle);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint MV_CC_DestroyHandle(IntPtr handle);

        // ==================== 实例 ====================

        private IntPtr _handle;
        private readonly object _lock = new();
        private bool _grabbing;
        private readonly int _deviceIndex;

        /// <summary>当前帧缓冲（按实际帧长自动扩容，长驻复用）</summary>
        private byte[] _buf = new byte[1024 * 1024];

        private const int ReopenMinIntervalMs = 3000;

        /// <summary>掉线自愈策略（连续失败阈值 + 重开限速 + 失败后持续重试）</summary>
        private readonly CameraRecovery _recovery = new(CameraRecovery.DefaultFailThreshold, ReopenMinIntervalMs);

        /// <summary>
        /// 人工断开标志：操作员在采集页点"断开"后，Grab 不许偷偷再把相机打开
        /// （否则现场以为已经断开了，相机还在被抢，谁去调光都调不动）。
        /// </summary>
        private bool _userClosed;

        public string Name => "海康MVS";
        public string Status { get; private set; } = "未连接";
        public bool IsOpen => _handle != IntPtr.Zero && _grabbing;

        /// <summary>deviceIndex：设备列表里第几台（0 起），多相机产线可按顺序绑定</summary>
        public HikCameraSource(int deviceIndex = 0)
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
                    // 枚举 GIGE + USB 设备
                    var list = new MV_CC_DEVICE_INFO_LIST { pDeviceInfo = new IntPtr[256] };
                    uint r = MV_CC_EnumDevices(MV_GIGE_DEVICE | MV_USB_DEVICE, ref list);
                    if (r != MV_OK)
                    {
                        Status = "海康SDK枚举失败，错误码 0x" + r.ToString("X8");
                        CommLog.Write("CAM", Status);
                        return Status;
                    }
                    if (list.nDeviceNum == 0 || list.pDeviceInfo[0] == IntPtr.Zero)
                    {
                        Status = "未发现海康相机（请确认已安装 MVS SDK 且相机已连接/供电）";
                        CommLog.Write("CAM", Status);
                        return Status;
                    }
                    if (_deviceIndex >= list.nDeviceNum)
                    {
                        Status = "海康相机台号超范围：配置第 " + (_deviceIndex + 1) + " 台，实际只发现 "
                                 + list.nDeviceNum + " 台";
                        CommLog.Write("CAM", Status);
                        return Status;
                    }

                    r = MV_CC_CreateHandle(out _handle, list.pDeviceInfo[_deviceIndex]);
                    if (r != MV_OK)
                    {
                        _handle = IntPtr.Zero;
                        Status = "创建句柄失败，错误码 0x" + r.ToString("X8");
                        CommLog.Write("CAM", Status);
                        return Status;
                    }
                    r = MV_CC_OpenDevice(_handle);
                    if (r != MV_OK)
                    {
                        MV_CC_DestroyHandle(_handle);
                        _handle = IntPtr.Zero;
                        Status = "打开设备失败，错误码 0x" + r.ToString("X8") + "（可能被其它软件占用）";
                        CommLog.Write("CAM", Status);
                        return Status;
                    }
                    r = MV_CC_StartGrabbing(_handle);
                    if (r != MV_OK)
                    {
                        MV_CC_CloseDevice(_handle);
                        MV_CC_DestroyHandle(_handle);
                        _handle = IntPtr.Zero;
                        Status = "开始采集失败，错误码 0x" + r.ToString("X8");
                        CommLog.Write("CAM", Status);
                        return Status;
                    }
                    _grabbing = true;
                    _userClosed = false;
                    _recovery.ReportSuccess();
                    Status = "海康相机已连接（第 " + (_deviceIndex + 1) + " 台 / 共 " + list.nDeviceNum + " 台）";
                    CommLog.Write("CAM", Status);
                    return null;
                }
                catch (DllNotFoundException)
                {
                    Status = "未安装海康 MVS SDK（缺少 MvCameraControl.dll）——到海康官网下载安装 MVS 后重启软件即可用";
                    CommLog.Write("CAM", Status);
                    return Status;
                }
                catch (Exception ex)
                {
                    Status = "海康相机打开异常：" + ex.Message;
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
                    if (_userClosed) { Status = "海康相机未打开（已手动断开）"; return null; }
                    // 掉线自愈：设备没打开也按间隔持续尝试重开 —— 原来这里是直接 return，
                    // 一次重开失败（拔线/相机重启）就永久死态，必须人工去采集页点"连接"
                    if (!TryReopenDevice(bypassThreshold: true))
                    {
                        Status = "海康相机未打开，将每 " + (ReopenMinIntervalMs / 1000) + " 秒自动重试连接";
                        return null;
                    }
                }
                try
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        var info = NewInfo();
                        uint r = MV_CC_GetOneFrameTimeout(_handle, _buf, (uint)_buf.Length, ref info, (uint)CommHub.TimeoutMs);

                        // 缓冲不足：按相机实际帧长扩容后重取一帧（5MP/12MP 相机的关键路径）
                        if (r == MV_E_NOENOUGH_BUF || (r == MV_OK && info.nFrameLen > _buf.Length))
                        {
                            if (!GrowBuffer(info.nFrameLen))
                            {
                                Status = "帧缓冲已到上限 " + (_buf.Length / (1024 * 1024)) + "MB，仍不足（帧长 "
                                         + info.nFrameLen + " 字节）";
                                CommLog.Write("CAM", Status);
                                MarkFail();
                                return null;
                            }
                            continue;
                        }

                        if (r != MV_OK || info.nWidth == 0 || info.nHeight == 0 || info.nFrameLen == 0)
                        {
                            Status = "取帧失败，错误码 0x" + r.ToString("X8") + "（超时 " + CommHub.TimeoutMs + "ms）";
                            MarkFail();
                            return null;
                        }

                        Mat mat = PixelToMat(_buf, info);
                        if (mat == null)
                        {
                            Status = "不支持的像素格式 0x" + info.nPixelType.ToString("X8");
                            CommLog.Write("CAM", Status);
                            return null;
                        }
                        if (_recovery.FailStreak > 0) CommLog.Write("CAM", "海康取帧恢复");
                        _recovery.ReportSuccess();
                        Status = string.Format("海康取帧 {0}x{1}", info.nWidth, info.nHeight);
                        return mat;
                    }
                    Status = "取帧失败（扩容后仍未成功）";
                    MarkFail();
                    return null;
                }
                catch (Exception ex)
                {
                    Status = "海康取帧异常：" + ex.Message;
                    MarkFail();
                    return null;
                }
            }
        }

        private static MV_FRAME_OUT_INFO_EX NewInfo() => new()
        {
            nRes = new ushort[4],
            nRes2 = new uint[4],
            nRes3 = new byte[4],
        };

        /// <summary>按需要的帧长扩容（翻倍增长，上限 MaxBufferBytes）。返回是否满足。</summary>
        private bool GrowBuffer(uint frameLen)
        {
            long need = Math.Max(frameLen, (long)_buf.Length * 2);
            if (need > MaxBufferBytes) return false;
            _buf = new byte[Math.Min(need, MaxBufferBytes)];
            CommLog.Write("CAM", "海康帧缓冲扩容到 " + (_buf.Length / (1024 * 1024)) + "MB（帧长 " + frameLen + " 字节）");
            return true;
        }

        /// <summary>记一次失败；连续 3 次则重开设备（限速 3s，失败后按间隔继续重试）</summary>
        private void MarkFail()
        {
            int streak = _recovery.ReportFailure();
            CommLog.Write("CAM", "海康取帧失败（连续 " + streak + " 次）：" + Status);
            if (streak < _recovery.FailThreshold) return;
            if (!TryReopenDevice())
                Status = "相机掉线，自动重开失败：" + _recovery.LastReopenError
                         + "（每 " + (ReopenMinIntervalMs / 1000) + " 秒自动重试）";
        }

        /// <summary>
        /// 重开设备。返回 true = 这次确实重开且成功。
        /// 限速由 CameraRecovery 统一管：调用方不需要自己看时间戳。
        /// </summary>
        private bool TryReopenDevice(bool bypassThreshold = false)
        {
            if (!_recovery.TryBeginReopen(Environment.TickCount64, bypassThreshold)) return false;
            CommLog.Write("CAM", "海康相机连续失败，尝试重新打开设备");
            string e = Open();
            _recovery.RecordReopen(e == null, e);
            if (e == null)
            {
                CommLog.Write("CAM", "海康相机已重开：" + Status);
                return true;
            }
            CommLog.Write("CAM", "海康相机重开失败：" + e + "（后续按 "
                                 + (ReopenMinIntervalMs / 1000) + " 秒间隔继续重试）");
            Status = "相机掉线，自动重开失败：" + e;
            return false;
        }

        /// <summary>按像素格式把原始帧数据转成 8U BGR Mat</summary>
        private static Mat PixelToMat(byte[] buf, MV_FRAME_OUT_INFO_EX info)
        {
            int w = info.nWidth, h = info.nHeight;
            switch (info.nPixelType)
            {
                case Pixel_Mono8:
                    {
                        Mat m = new(h, w, MatType.CV_8UC1);
                        Marshal.Copy(buf, 0, m.Data, w * h);
                        Mat bgr = new();
                        Cv2.CvtColor(m, bgr, ColorConversionCodes.GRAY2BGR);
                        m.Dispose();
                        return bgr;
                    }
                case Pixel_BayerRG8:
                    {
                        Mat m = new(h, w, MatType.CV_8UC1);
                        Marshal.Copy(buf, 0, m.Data, w * h);
                        Mat bgr = new();
                        Cv2.CvtColor(m, bgr, ColorConversionCodes.BayerRG2BGR);
                        m.Dispose();
                        return bgr;
                    }
                case Pixel_RGB8_Packed:
                case Pixel_BGR8_Packed:
                    {
                        bool rgb = info.nPixelType == Pixel_RGB8_Packed;
                        Mat m = new(h, w, MatType.CV_8UC3);
                        Marshal.Copy(buf, 0, m.Data, w * h * 3);
                        if (rgb)
                        {
                            Mat bgr = new();
                            Cv2.CvtColor(m, bgr, ColorConversionCodes.RGB2BGR);
                            m.Dispose();
                            return bgr;
                        }
                        return m;
                    }
                default:
                    return null;
            }
        }

        public void Close()
        {
            lock (_lock)
            {
                try
                {
                    if (_grabbing && _handle != IntPtr.Zero) MV_CC_StopGrabbing(_handle);
                    if (_handle != IntPtr.Zero) MV_CC_CloseDevice(_handle);
                    if (_handle != IntPtr.Zero) MV_CC_DestroyHandle(_handle);
                }
                catch { }
                _handle = IntPtr.Zero;
                _grabbing = false;
                // 人工断开：置标志，之后 Grab 不再自动重开（掉线自愈只对"意外掉线"生效）
                _userClosed = true;
                _recovery.Reset();
                Status = "已关闭";
            }
        }

        public void Dispose() => Close();
    }
}
