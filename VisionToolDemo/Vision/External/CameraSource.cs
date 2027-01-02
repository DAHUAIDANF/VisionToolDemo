using System;
using System.Collections.Generic;
using OpenCvSharp;
using VideoCapture = OpenCvSharp.VideoCapture;
using VideoCaptureAPIs = OpenCvSharp.VideoCaptureAPIs;
using VideoCaptureProperties = OpenCvSharp.VideoCaptureProperties;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// 相机统一接口：无论 USB/内置相机、海康 MVS、大恒 Galaxy，都走
    /// Open → Grab → Close 三步。视觉算子、自动化节点、采集页面共用同一实现。
    /// </summary>
    public interface ICameraSource : IDisposable
    {
        /// <summary>相机类型名（USB相机/海康MVS/大恒Galaxy）</summary>
        string Name { get; }

        /// <summary>连接状态描述（最近一次操作结果）</summary>
        string Status { get; }

        /// <summary>是否已打开</summary>
        bool IsOpen { get; }

        /// <summary>打开相机。成功返回 null，失败返回可读错误文本。</summary>
        string Open();

        /// <summary>关闭相机（幂等）</summary>
        void Close();

        /// <summary>抓取一帧 8U BGR 图。失败返回 null（Status 里有原因）。</summary>
        Mat Grab();
    }

    /// <summary>
    /// 全局外部通信中枢：相机/PLC 的共享连接都挂在这里，
    /// 采集页面负责连接管理，视觉算子/自动化节点直接取用，互相同步。
    ///
    /// 生产要点（本文件负责）：
    /// 1) Sync 只保护"字段替换"，**绝不**在锁内做阻塞 IO —— 否则相机 1.5s 超时会连带把 PLC 写卡住；
    /// 2) PLC 通信失败后自动重连一次（IAutoReconnect），不把"一次抖动"变成"永久未连接"；
    /// 3) 失败必须显性化：返回值/Status/CommLog 三处都要留下痕迹。
    /// </summary>
    public static class CommHub
    {
        /// <summary>
        /// 通信干跑开关（**默认 false = 真发 / 真写**）。
        ///
        /// 与 <c>AutomationContext.DryRun</c>（默认 true，管的是鼠标键盘模拟）刻意分开：
        /// 视觉页跑整链时没人会去关自动化的干跑开关，若通信算子跟着它走，就会出现
        /// "链显示 OK、报文一条没发、PLC/OPC 一个值没写"——产线上最难查的一类假成功。
        /// 自动化页勾选"干跑"时会把它一并打开（那里本来就不该真动现场设备）。
        /// </summary>
        public static bool CommDryRun { get; set; }

        /// <summary>当前相机源（null = 未连接）。访问前先拿 Sync 锁。</summary>
        public static ICameraSource Camera;

        /// <summary>当前 PLC 客户端（null = 未连接）。访问前先拿 Sync 锁。</summary>
        public static IPlcClient Plc;

        /// <summary>当前任意协议 PLC/工控连接（IPlcClient / S7Client / McClient）。访问前先拿 Sync 锁。</summary>
        public static object PlcAny;

        /// <summary>通用 TCP 客户端（自定义协议）。访问前先拿 Sync 锁。</summary>
        public static GenericTcpClient TcpClient;

        /// <summary>通用 UDP 客户端。访问前先拿 Sync 锁。</summary>
        public static GenericUdpClient UdpClient;

        /// <summary>通用串口（裸收发，非 Modbus）。访问前先拿 Sync 锁。</summary>
        public static SerialPortNative SerialClient;

        /// <summary>MQTT 连接（null = 未连接）。访问前先拿 Sync 锁。</summary>
        public static MqttCommClient Mqtt;

        /// <summary>OPC UA 连接（null = 未连接）。访问前先拿 Sync 锁。</summary>
        public static OpcUaCommClient Opc;

        /// <summary>
        /// Modbus TCP 从站：本软件当"被读方"，让注塑机/贴标机/上位机主动来读走结果。
        /// 与 <see cref="Plc"/>（主站）是相反方向，两者可以同时存在。
        /// </summary>
        public static ModbusTcpServer ModbusServer;

        /// <summary>OPC UA 服务端（本软件当数据源，上位机/MES 来读；null = 未启动）</summary>
        public static OpcUaServer OpcServer;

        /// <summary>断开所有外部连接（窗口关闭时调用，避免残留句柄）</summary>
        public static void DisconnectAll()
        {
            lock (Sync)
            {
                try { Camera?.Dispose(); } catch { }
                Camera = null;
                try { Plc?.Dispose(); } catch { }
                Plc = null;
                try { (PlcAny as IDisposable)?.Dispose(); } catch { }
                PlcAny = null;
                try { TcpClient?.Dispose(); } catch { }
                TcpClient = null;
                try { UdpClient?.Dispose(); } catch { }
                UdpClient = null;
                try { SerialClient?.Dispose(); } catch { }
                SerialClient = null;
                try { Mqtt?.Dispose(); } catch { }
                Mqtt = null;
                try { Opc?.Dispose(); } catch { }
                Opc = null;
                try { OpcServer?.Dispose(); } catch { }
                OpcServer = null;
            }
            CommLog.Write("SYS", "已断开全部外部连接");
        }

        /// <summary>通信同步锁：只用于保护字段替换（换连接/取引用），不要在锁内做阻塞 IO。</summary>
        public static readonly object Sync = new();

        /// <summary>通信超时（毫秒）</summary>
        public static int TimeoutMs = 1500;

        /// <summary>失败自动重试次数</summary>
        public static int RetryCount = 1;

        /// <summary>当前相机（线程安全取引用）</summary>
        public static ICameraSource CurrentCamera()
        {
            lock (Sync) return Camera;
        }

        /// <summary>当前 PLC（线程安全取引用）</summary>
        public static IPlcClient CurrentPlc()
        {
            lock (Sync) return Plc;
        }

        /// <summary>
        /// 从已连接的相机抓一帧；未连接时返回 null（不抛异常）。
        /// 取帧在全局锁外进行：相机慢/超时不会阻塞 PLC 读写，反之亦然。
        /// </summary>
        public static Mat TryGrabCamera()
        {
            var cam = CurrentCamera();
            if (cam == null)
            {
                // "没连相机"和"相机取不到图"是两回事，日志里必须能分开：
                // 前者是操作员少点了一个按钮，后者是硬件/驱动问题。原来两种情况都只有一行 null，现场无从判断。
                AppLog.Warn("取帧失败：相机未连接（先在“采集”页连接相机）");
                return null;
            }
            for (int i = 0; i <= RetryCount; i++)
            {
                Mat m = cam.Grab();
                if (m != null && !m.Empty()) return m;
                m?.Dispose();
                if (i < RetryCount) System.Threading.Thread.Sleep(30);
            }
            CommLog.Write("CAM", "取帧失败：" + cam.Status);
            // AppLog 自带 1 秒同文本去重，高频取帧不会刷爆日志
            AppLog.Warn("相机取帧失败：" + cam.Status);
            return null;
        }

        /// <summary>写保持寄存器/线圈到已连接的 PLC；未连接返回错误文本，成功返回 null。</summary>
        public static string WritePlc(int addr, bool coil, ushort value)
        {
            var plc = CurrentPlc();
            if (plc == null) return "PLC 未连接（先在“采集”页连接 PLC）";
            string e = null;
            for (int i = 0; i <= RetryCount; i++)
            {
                string re = EnsureConnected(plc);
                if (re != null) return re;
                e = coil ? plc.WriteCoil(addr, value != 0) : plc.WriteRegister(addr, value);
                if (e == null) return null;
                CommLog.Write("PLC", "写" + (coil ? "线圈" : "寄存器") + " 地址" + addr + " 失败：" + e);
                if (i < RetryCount) System.Threading.Thread.Sleep(30);
            }
            return e;
        }

        /// <summary>从已连接的 PLC 读寄存器/线圈；失败返回错误文本，成功返回 null 且 values 有值。</summary>
        public static string ReadPlc(int addr, bool coil, int count, out object[] values)
        {
            values = null;
            var plc = CurrentPlc();
            if (plc == null) return "PLC 未连接（先在“采集”页连接 PLC）";
            int want = Math.Max(1, count);
            string e = null;
            for (int i = 0; i <= RetryCount; i++)
            {
                string re = EnsureConnected(plc);
                if (re != null) return re;
                if (coil)
                {
                    e = plc.ReadCoils(addr, want, out bool[] bits);
                    if (e == null)
                    {
                        if (bits == null || bits.Length != want) return "读线圈返回数量不符（请求 " + want + "，实际 " + (bits?.Length ?? 0) + "）";
                        values = new object[bits.Length];
                        for (int k = 0; k < bits.Length; k++) values[k] = bits[k] ? 1 : 0;
                        return null;
                    }
                }
                else
                {
                    e = plc.ReadRegisters(addr, want, out ushort[] regs);
                    if (e == null)
                    {
                        if (regs == null || regs.Length != want) return "读寄存器返回数量不符（请求 " + want + "，实际 " + (regs?.Length ?? 0) + "）";
                        values = new object[regs.Length];
                        for (int k = 0; k < regs.Length; k++) values[k] = regs[k];
                        return null;
                    }
                }
                CommLog.Write("PLC", "读" + (coil ? "线圈" : "寄存器") + " 地址" + addr + " 数量" + want + " 失败：" + e);
                if (i < RetryCount) System.Threading.Thread.Sleep(30);
            }
            return e;
        }

        /// <summary>当前 MQTT 连接（线程安全取引用）</summary>
        public static MqttCommClient CurrentMqtt()
        {
            lock (Sync) return Mqtt;
        }

        /// <summary>当前 OPC UA 连接（线程安全取引用）</summary>
        public static OpcUaCommClient CurrentOpc()
        {
            lock (Sync) return Opc;
        }

        /// <summary>发布 MQTT 报文；未连接返回错误文本，成功返回 null。</summary>
        public static string PublishMqtt(string topic, string payload, int qos, bool retain)
        {
            var mqtt = CurrentMqtt();
            if (mqtt == null) return "MQTT 未连接（先在“采集”页连接 MQTT）";
            string e = null;
            for (int i = 0; i <= RetryCount; i++)
            {
                string re = EnsureConnected(mqtt);
                if (re != null) return re;
                e = mqtt.Publish(topic, payload, qos, retain);
                if (e == null) return null;
                if (i < RetryCount) System.Threading.Thread.Sleep(30);
            }
            return e;
        }

        /// <summary>取 MQTT 主题最近一条报文；未连接/未收到返回错误文本，成功返回 null。</summary>
        public static string ReadMqtt(string topic, out string payload, out DateTime timeUtc)
        {
            payload = null;
            timeUtc = default;
            var mqtt = CurrentMqtt();
            if (mqtt == null) return "MQTT 未连接（先在“采集”页连接 MQTT）";
            string re = EnsureConnected(mqtt);
            if (re != null) return re;
            return mqtt.TryGetLast(topic, out payload, out timeUtc);
        }

        /// <summary>读 OPC UA 节点；未连接返回错误文本，成功返回 null。</summary>
        public static string ReadOpc(string nodeIdText, out string valueText, out string typeName)
        {
            valueText = null;
            typeName = null;
            var opc = CurrentOpc();
            if (opc == null) return "OPC UA 未连接（先在“采集”页连接 OPC UA）";
            string e = null;
            for (int i = 0; i <= RetryCount; i++)
            {
                string re = EnsureConnected(opc);
                if (re != null) return re;
                e = opc.ReadNode(nodeIdText, out valueText, out typeName);
                if (e == null) return null;
                if (i < RetryCount) System.Threading.Thread.Sleep(30);
            }
            return e;
        }

        /// <summary>写 OPC UA 节点；未连接返回错误文本，成功返回 null。</summary>
        public static string WriteOpc(string nodeIdText, string valueText)
        {
            var opc = CurrentOpc();
            if (opc == null) return "OPC UA 未连接（先在“采集”页连接 OPC UA）";
            string e = null;
            for (int i = 0; i <= RetryCount; i++)
            {
                string re = EnsureConnected(opc);
                if (re != null) return re;
                e = opc.WriteNode(nodeIdText, valueText);
                if (e == null) return null;
                if (i < RetryCount) System.Threading.Thread.Sleep(30);
            }
            return e;
        }

        /// <summary>确保 PLC 已连接；断开且实现 IAutoReconnect 时触发一次重连。返回 null=可用。</summary>
        private static string EnsureConnected(IPlcClient plc)
        {
            if (plc.IsConnected) return null;
            if (plc is IAutoReconnect ar) return ar.TryReconnect();
            return "PLC 未连接（" + plc.Status + "）";
        }

        /// <summary>确保 MQTT 已连接（断线自动重连一次）。返回 null=可用。</summary>
        private static string EnsureConnected(MqttCommClient mqtt)
        {
            if (mqtt.IsConnected) return null;
            if (mqtt is IAutoReconnect ar) return ar.TryReconnect();
            return "MQTT 未连接（" + mqtt.Status + "）";
        }

        /// <summary>确保 OPC UA 已连接（断线自动重连一次）。返回 null=可用。</summary>
        private static string EnsureConnected(OpcUaCommClient opc)
        {
            if (opc.IsConnected) return null;
            if (opc is IAutoReconnect ar) return ar.TryReconnect();
            return "OPC UA 未连接（" + opc.Status + "）";
        }
    }

    /// <summary>
    /// USB / 内置相机源：OpenCV VideoCapture 封装（DSHOW/MSMF/ANY 后端）。
    /// </summary>
    public sealed class UsbCameraSource : ICameraSource
    {
        private readonly int _index;
        private readonly VideoCaptureAPIs _api;
        private readonly int _width, _height, _fps;
        private VideoCapture _cap;
        private readonly object _lock = new();

        /// <summary>掉线自愈策略（阈值 3 次、重开限速 2s；与海康/大恒同一实现）</summary>
        private readonly CameraRecovery _recovery = new(CameraRecovery.DefaultFailThreshold, 2000);

        /// <summary>人工断开标志：断开后 Grab 不许自动再打开设备</summary>
        private bool _userClosed;

        public string Name => "USB相机";
        public string Status { get; private set; } = "未连接";
        public bool IsOpen => _cap != null && !_cap.IsDisposed && _cap.IsOpened();

        public UsbCameraSource(int index, VideoCaptureAPIs api, int width, int height, int fps)
        {
            _index = Math.Max(0, index);
            _api = api;
            _width = Math.Max(0, width);
            _height = Math.Max(0, height);
            _fps = Math.Max(0, fps);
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
                    var cap = new VideoCapture(_index, _api);
                    if (!cap.IsOpened())
                    {
                        cap.Dispose();
                        Status = "打开失败：相机 " + _index + " 不可用（未插好/被占用/后端不支持）";
                        return Status;
                    }
                    if (_width > 0) cap.Set(VideoCaptureProperties.FrameWidth, _width);
                    if (_height > 0) cap.Set(VideoCaptureProperties.FrameHeight, _height);
                    if (_fps > 0) cap.Set(VideoCaptureProperties.Fps, _fps);
                    _cap = cap;
                    _recovery.ReportSuccess();
                    Status = string.Format("已连接 {0}（后端 {1}）", _index, ApiName(_api));
                    return null;
                }
                catch (Exception ex)
                {
                    Status = "打开相机异常：" + ex.Message;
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
                    if (_userClosed) { Status = "相机未打开（已手动断开）"; return null; }
                    // 掉线自恢复：设备没打开也按间隔持续重试（限速 2s，避免每次取帧都去抢设备）
                    if (!TryReopen(bypassThreshold: true))
                    {
                        Status = "相机未打开，将每 2 秒自动重试连接";
                        return null;
                    }
                }
                try
                {
                    using Mat frame = new();
                    if (!_cap.Read(frame) || frame.Empty())
                    {
                        int streak = _recovery.ReportFailure();
                        Status = "取帧失败（相机可能被拔出或休眠）"
                                 + (streak >= _recovery.FailThreshold ? "，正在尝试重开" : "");
                        if (streak >= _recovery.FailThreshold) TryReopen();
                        return null;
                    }
                    if (_recovery.FailStreak > 0) CommLog.Write("CAM", "USB 相机取帧恢复");
                    _recovery.ReportSuccess();
                    Status = string.Format("取帧 {0}x{1}", frame.Cols, frame.Rows);
                    return frame.Clone();   // 独立拷贝：调用方负责释放
                }
                catch (Exception ex)
                {
                    _recovery.ReportFailure();
                    Status = "取帧异常：" + ex.Message;
                    return null;
                }
            }
        }

        /// <summary>
        /// 掉线后重开设备（限速 2s，失败后按间隔继续重试）。调用方已持锁。
        /// 返回 true = 这次确实重开且成功。
        /// </summary>
        private bool TryReopen(bool bypassThreshold = false)
        {
            if (!_recovery.TryBeginReopen(Environment.TickCount64, bypassThreshold)) return false;
            CommLog.Write("CAM", "USB 相机连续取帧失败，尝试重新打开 相机 " + _index);
            string e = Open();
            _recovery.RecordReopen(e == null, e);
            if (e != null)
            {
                CommLog.Write("CAM", "USB 相机重开失败：" + e + "（后续按 2 秒间隔继续重试）");
                Status = "相机掉线，自动重开失败：" + e;
                return false;
            }
            CommLog.Write("CAM", "USB 相机已重开（" + Status + "）");
            return true;
        }

        public void Close()
        {
            lock (_lock)
            {
                try { _cap?.Dispose(); } catch { }
                _cap = null;
                // 人工断开：置标志，之后 Grab 不再自动重开（掉线自愈只对"意外掉线"生效）
                _userClosed = true;
                _recovery.Reset();
                Status = "已关闭";
            }
        }

        public void Dispose() => Close();

        private static string ApiName(VideoCaptureAPIs api) => api switch
        {
            VideoCaptureAPIs.DSHOW => "DSHOW",
            VideoCaptureAPIs.MSMF => "MSMF",
            _ => "ANY",
        };

        /// <summary>可用的 USB 相机索引（探测 0~7，返回能打开的那些）</summary>
        public static List<int> Probe()
        {
            var found = new List<int>();
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    using var cap = new VideoCapture(i, VideoCaptureAPIs.ANY);
                    if (cap.IsOpened()) found.Add(i);
                }
                catch { }
            }
            return found;
        }
    }
}

