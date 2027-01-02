using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.External;
using VisionToolDemo.Wpf.Mvvm;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 采集与通信页 ViewModel：相机（USB/海康/大恒）、PLC/工控（Modbus TCP/RTU、S7、MC）、
    /// 通用通信（TCP/UDP/串口）、MQTT、OPC UA 的连接管理与收发测试全部状态与命令都在这里。
    ///
    /// 为什么搬到这里：原来这些逻辑全部长在 <c>CapturePage.xaml.cs</c>（1042 行）里，
    /// 每个按钮先读控件、再连设备、再直接写状态控件——界面一改绑定的地方就漏、也没法单测。
    /// 现在的边界：
    ///  - ViewModel：配置读写（CaptureConfig）、权限闸门、连接/断开、读写测试、收发解析、状态文本、刷新定时器；
    ///  - View（code-behind）：只留 DataContext 装配、主题色点、PasswordBox 的密码同步、页面 Loaded/Unloaded 的刷新启停。
    ///
    /// 权限约定不变：连接/断开设备、写设备、改通信配置属工程师操作；操作员只能看画面、取一帧、只读点位。
    /// 连接状态全局共享（CommHub），本页只做"展示 + 操作入口"，不改变共享语义。
    /// </summary>
    public sealed class CaptureViewModel : ViewModelBase
    {
        // ==================== 绑定契约（XAML 里用到的全部公开成员） ====================
        // 相机：CamTypeIndex / CameraIndexOptions / CamIndexIndex / CamBackendIndex / CamWidthText /
        //       CamHeightText / CamFpsText / UsbRowVisible / PreviewSource / PreviewHintText / CamStatusText /
        //       IsCamBusy / CanConnectCamera
        // PLC ：PlcTypeIndex / TcpRowVisible / RtuRowVisible / S7RowVisible / McRowVisible / PlcIp / PlcPortText /
        //       PlcUnitText / PlcCom / PlcBaudIndex / PlcDataIndex / PlcParityIndex / PlcStopIndex / PlcSlaveText /
        //       S7Ip / S7PortText / S7RackText / S7SlotText / McIp / McPortText / PlcAddr / PlcVal /
        //       PlcAddrHintText / PlcTestText / PlcStatusText
        // 通用：GenTypeIndex / GenTcpRowVisible / GenUdpRowVisible / GenSerialRowVisible / GenTcpIp / GenTcpPortText /
        //       GenUdpIp / GenUdpPortText / GenCom / GenBaudIndex / GenDataIndex / GenParityIndex / GenStopIndex /
        //       GenHex / GenSendText / GenRecvHintText / GenRecvText / GenStatusText
        // MQTT：MqttHost / MqttPortText / MqttClientId / MqttUser / MqttPassword / MqttTopic / MqttQosIndex /
        //       MqttTls / MqttPubTopic / MqttPubPayload / MqttTestText / MqttStatusText
        // OPC ：OpcUrl / OpcUser / OpcPassword / OpcNode / OpcWriteVal / OpcTestText / OpcStatusText
        // 参数：TimeoutText / RetryText / CfgStatusText / CommLogText
        // 命令：ConnectCameraCommand / DisconnectCameraCommand / GrabFrameCommand / ConnectPlcCommand /
        //       DisconnectPlcCommand / TestPlcReadCommand / TestPlcWriteCommand / ConnectGenericCommand /
        //       DisconnectGenericCommand / SendGenericCommand / ConnectMqttCommand / DisconnectMqttCommand /
        //       PublishMqttCommand / ReadMqttCommand / ConnectOpcCommand / DisconnectOpcCommand /
        //       ReadOpcCommand / WriteOpcCommand / SaveConfigCommand / ResetConfigCommand /
        //       ShowCommLogCommand / ClearCommLogCommand

        private CaptureConfig _cfg;

        // 连接失败原因（没连上时状态栏要显示原因，而不是干巴巴"未连接"）
        private string _camError;
        private string _plcError;
        private string _mqttError;
        private string _opcError;

        public CaptureViewModel()
        {
            CameraIndexOptions = new[] { "0", "1", "2", "3", "4", "5", "6", "7" };

            // 不在 CaptureConfig 里的界面项（只作本次运行的即时参数，不持久化）
            PlcAddr = "0";
            PlcVal = "0";
            GenSendText = "Hello";
            MqttPubTopic = "vision/line1/result";
            MqttPubPayload = "OK";
            OpcWriteVal = "0";
            PlcTestText = "（未测试）";
            MqttTestText = "（未测试）";
            OpcTestText = "（未测试）";
            GenRecvHintText = "未接收";
            GenRecvText = "（接收区：发送后显示对方响应，HEX 显示，UTF-8 可读部分同时标注）";
            PreviewHintText = "点击「取一帧预览」查看相机画面";
            CamStatusText = "相机未连接";
            PlcStatusText = "PLC 未连接";
            GenStatusText = "通用通信未连接";
            MqttStatusText = "MQTT 未连接";
            OpcStatusText = "OPC UA 未连接";
            CfgStatusText = string.Empty;
            CommLogText = string.Empty;

            LoadConfig(new CaptureConfig());
            UpdateRowVisibility();

            _connectCamera = new RelayCommand(ConnectCamera, () => CanConnectCamera);
            _disconnectCamera = new RelayCommand(DisconnectCamera, () => CanConnectCamera);
            _grabFrame = new RelayCommand(GrabFrame);
            _connectPlc = new RelayCommand(ConnectPlc, () => !IsPlcBusy);
            _disconnectPlc = new RelayCommand(DisconnectPlc, () => !IsPlcBusy);
            _testPlcRead = new RelayCommand(TestPlcRead);
            _startModbusSlave = new RelayCommand(StartModbusSlave);
            _stopModbusSlave = new RelayCommand(StopModbusSlave);
            _startOpcServer = new RelayCommand(StartOpcServer);
            _stopOpcServer = new RelayCommand(StopOpcServer);
            _testPlcWrite = new RelayCommand(TestPlcWrite);
            _connectGen = new RelayCommand(ConnectGeneric, () => !IsGenBusy);
            _disconnectGen = new RelayCommand(DisconnectGeneric, () => !IsGenBusy);
            _sendGeneric = new RelayCommand(SendGeneric);
            _connectMqtt = new RelayCommand(ConnectMqtt, () => !IsMqttBusy);
            _disconnectMqtt = new RelayCommand(DisconnectMqtt, () => !IsMqttBusy);
            _publishMqtt = new RelayCommand(PublishMqtt);
            _readMqtt = new RelayCommand(ReadMqtt);
            _connectOpc = new RelayCommand(ConnectOpc, () => !IsOpcBusy);
            _disconnectOpc = new RelayCommand(DisconnectOpc, () => !IsOpcBusy);
            _readOpc = new RelayCommand(ReadOpc);
            _writeOpc = new RelayCommand(WriteOpc);
            _saveConfig = new RelayCommand(SaveConfig);
            _resetConfig = new RelayCommand(ResetConfig);
            _showCommLog = new RelayCommand(ShowCommLog);
            _clearCommLog = new RelayCommand(ClearCommLog);
        }

        /// <summary>把后台线程的结果贴回界面（命令入口在 UI 线程，Task.Run 里必须回投）</summary>
        private static void OnUi(Action action)
        {
            Dispatcher d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) action();
            else d.Invoke(action);
        }

        // ==================== 相机 ====================

        private int _camTypeIndex;
        /// <summary>0=USB/内置 1=海康 MVS 2=大恒 Galaxy</summary>
        public int CamTypeIndex
        {
            get => _camTypeIndex;
            set { if (Set(ref _camTypeIndex, value)) UpdateRowVisibility(); }
        }

        /// <summary>USB 相机索引候选（0~7）</summary>
        public string[] CameraIndexOptions { get; }

        private int _camIndexIndex;
        public int CamIndexIndex { get => _camIndexIndex; set => Set(ref _camIndexIndex, value); }

        private int _camBackendIndex;
        /// <summary>0=DSHOW 1=MSMF 2=ANY（仅 USB）</summary>
        public int CamBackendIndex { get => _camBackendIndex; set => Set(ref _camBackendIndex, value); }

        private string _camWidthText = "0";
        public string CamWidthText { get => _camWidthText; set => Set(ref _camWidthText, value); }

        private string _camHeightText = "0";
        public string CamHeightText { get => _camHeightText; set => Set(ref _camHeightText, value); }

        private string _camFpsText = "0";
        public string CamFpsText { get => _camFpsText; set => Set(ref _camFpsText, value); }

        private bool _usbRowVisible = true;
        public bool UsbRowVisible { get => _usbRowVisible; private set => Set(ref _usbRowVisible, value); }

        private ImageSource _previewSource;
        /// <summary>取一帧预览的画面（后台线程转好位图后回投 UI 线程赋值）</summary>
        public ImageSource PreviewSource { get => _previewSource; private set => Set(ref _previewSource, value); }

        private string _previewHintText = "";
        public string PreviewHintText { get => _previewHintText; private set => Set(ref _previewHintText, value); }

        private string _camStatusText = "";
        public string CamStatusText { get => _camStatusText; private set => Set(ref _camStatusText, value); }

        private bool _isCamBusy;
        public bool IsCamBusy
        {
            get => _isCamBusy;
            private set
            {
                if (!Set(ref _isCamBusy, value)) return;
                OnPropertyChanged(nameof(CanConnectCamera));
                RefreshCommands();
            }
        }

        /// <summary>连接按钮可用性（连接/断开期间禁用，避免重复点）</summary>
        public bool CanConnectCamera => !_isCamBusy;

        /// <summary>
        /// 连接相机：先在 UI 线程收集配置并套到 CommHub，再后台建链、开流，
        /// 成功后自动取一帧做预览（取帧与转位图都在后台，避免 OpenCV 阻塞界面）。
        /// </summary>
        private void ConnectCamera()
        {
            if (!NeedEngineer("连接相机", out string blocked)) { CamStatusText = blocked; return; }
            CaptureConfig cfg = CollectConfig();
            cfg.ApplyToHub();
            CamStatusText = "正在连接相机…";
            IsCamBusy = true;
            RunBackground(() =>
            {
                try
                {
                    lock (CommHub.Sync)
                    {
                        CommHub.Camera?.Dispose();
                        CommHub.Camera = null;
                    }
                    ICameraSource cam = cfg.CreateCamera();
                    string err = cam.Open();
                    if (err != null)
                    {
                        cam.Dispose();
                        _camError = err;
                        OnUi(() => { CamStatusText = err; IsCamBusy = false; });
                        return;
                    }
                    lock (CommHub.Sync) CommHub.Camera = cam;
                    _camError = null;

                    using var frame = CommHub.TryGrabCamera();
                    bool ok = frame != null && !frame.Empty();
                    BitmapSource bmp = ok ? MatImage.ToBitmapSource(frame) : null;
                    string sizeTxt = ok ? string.Format("预览 {0}x{1}", frame.Cols, frame.Rows) : null;
                    string statusTxt;
                    lock (CommHub.Sync) statusTxt = CommHub.Camera?.Status ?? "已取帧";
                    OnUi(() =>
                    {
                        IsCamBusy = false;
                        CamStatusText = statusTxt;
                        if (bmp != null)
                        {
                            PreviewSource = bmp;
                            PreviewHintText = sizeTxt;
                        }
                    });
                }
                catch (Exception ex)
                {
                    _camError = "连接异常：" + ex.Message;
                    OnUi(() => { CamStatusText = _camError; IsCamBusy = false; });
                }
            });
        }

        private void DisconnectCamera()
        {
            if (!NeedEngineer("断开相机", out string blocked)) { CamStatusText = blocked; return; }
            CamStatusText = "正在断开…";
            IsCamBusy = true;
            RunBackground(() =>
            {
                lock (CommHub.Sync)
                {
                    CommHub.Camera?.Dispose();
                    CommHub.Camera = null;
                }
                _camError = null;
                OnUi(() =>
                {
                    IsCamBusy = false;
                    PreviewSource = null;
                    PreviewHintText = "点击「取一帧预览」查看相机画面";
                    CamStatusText = "相机未连接";
                });
            });
        }

        private void GrabFrame()
        {
            CamStatusText = "正在取帧…";
            RunBackground(() =>
            {
                using var frame = CommHub.TryGrabCamera();
                bool ok = frame != null && !frame.Empty();
                BitmapSource bmp = ok ? MatImage.ToBitmapSource(frame) : null;
                string sizeTxt = ok ? string.Format("预览 {0}x{1}", frame.Cols, frame.Rows) : null;
                string statusTxt;
                lock (CommHub.Sync) statusTxt = CommHub.Camera?.Status ?? "相机未连接";
                OnUi(() =>
                {
                    if (bmp != null)
                    {
                        PreviewSource = bmp;
                        PreviewHintText = sizeTxt;
                        CamStatusText = statusTxt ?? "已取帧";
                    }
                    else CamStatusText = statusTxt ?? "相机未连接";
                });
            });
        }

        // ==================== PLC / 工控 ====================

        private int _plcTypeIndex;
        /// <summary>0=Modbus TCP 1=Modbus RTU 2=西门子 S7 3=三菱 MC</summary>
        public int PlcTypeIndex
        {
            get => _plcTypeIndex;
            set { if (Set(ref _plcTypeIndex, value)) UpdateRowVisibility(); }
        }

        private bool _tcpRowVisible = true;
        public bool TcpRowVisible { get => _tcpRowVisible; private set => Set(ref _tcpRowVisible, value); }

        private bool _rtuRowVisible;
        public bool RtuRowVisible { get => _rtuRowVisible; private set => Set(ref _rtuRowVisible, value); }

        private bool _s7RowVisible;
        public bool S7RowVisible { get => _s7RowVisible; private set => Set(ref _s7RowVisible, value); }

        private bool _mcRowVisible;
        public bool McRowVisible { get => _mcRowVisible; private set => Set(ref _mcRowVisible, value); }

        private string _plcIp = "";
        public string PlcIp { get => _plcIp; set => Set(ref _plcIp, value); }

        private string _plcPortText = "";
        public string PlcPortText { get => _plcPortText; set => Set(ref _plcPortText, value); }

        private string _plcUnitText = "";
        public string PlcUnitText { get => _plcUnitText; set => Set(ref _plcUnitText, value); }

        private string _plcCom = "";
        public string PlcCom { get => _plcCom; set => Set(ref _plcCom, value); }

        private int _plcBaudIndex;
        public int PlcBaudIndex { get => _plcBaudIndex; set => Set(ref _plcBaudIndex, value); }

        private int _plcDataIndex = 1;
        public int PlcDataIndex { get => _plcDataIndex; set => Set(ref _plcDataIndex, value); }

        private int _plcParityIndex;
        public int PlcParityIndex { get => _plcParityIndex; set => Set(ref _plcParityIndex, value); }

        private int _plcStopIndex;
        public int PlcStopIndex { get => _plcStopIndex; set => Set(ref _plcStopIndex, value); }

        private string _plcSlaveText = "";
        public string PlcSlaveText { get => _plcSlaveText; set => Set(ref _plcSlaveText, value); }

        private string _s7Ip = "";
        public string S7Ip { get => _s7Ip; set => Set(ref _s7Ip, value); }

        private string _s7PortText = "";
        public string S7PortText { get => _s7PortText; set => Set(ref _s7PortText, value); }

        private string _s7RackText = "";
        public string S7RackText { get => _s7RackText; set => Set(ref _s7RackText, value); }

        private string _s7SlotText = "";
        public string S7SlotText { get => _s7SlotText; set => Set(ref _s7SlotText, value); }

        private string _mcIp = "";
        public string McIp { get => _mcIp; set => Set(ref _mcIp, value); }

        private string _mcPortText = "";
        public string McPortText { get => _mcPortText; set => Set(ref _mcPortText, value); }

        private string _plcAddr = "";
        /// <summary>读/写测试的地址（S7 用 DB1.DBW0 这类文本，Modbus/MC 也接受文本）</summary>
        public string PlcAddr { get => _plcAddr; set => Set(ref _plcAddr, value); }

        private string _plcVal = "";
        public string PlcVal { get => _plcVal; set => Set(ref _plcVal, value); }

        private string _plcAddrHintText = "";
        public string PlcAddrHintText { get => _plcAddrHintText; private set => Set(ref _plcAddrHintText, value); }

        private string _plcTestText = "";
        public string PlcTestText { get => _plcTestText; private set => Set(ref _plcTestText, value); }

        private string _plcStatusText = "";
        public string PlcStatusText { get => _plcStatusText; private set => Set(ref _plcStatusText, value); }

        private bool _isPlcBusy;
        public bool IsPlcBusy
        {
            get => _isPlcBusy;
            private set { if (Set(ref _isPlcBusy, value)) RefreshCommands(); }
        }

        private void ConnectPlc()
        {
            if (!NeedEngineer("连接 PLC/工控", out string blocked)) { PlcStatusText = blocked; return; }
            CaptureConfig cfg = CollectConfig();
            cfg.ApplyToHub();
            PlcStatusText = "正在连接 PLC…";
            IsPlcBusy = true;
            RunBackground(() =>
            {
                try
                {
                    lock (CommHub.Sync)
                    {
                        (CommHub.PlcAny as IDisposable)?.Dispose();
                        CommHub.PlcAny = null;
                        CommHub.Plc = null;
                    }
                    object client = cfg.CreatePlcAny();
                    string err = client switch
                    {
                        IPlcClient plc => plc.Connect(),
                        ICommClient comm => comm.Connect(),
                        _ => "未知客户端类型",
                    };
                    if (err != null)
                    {
                        (client as IDisposable)?.Dispose();
                        _plcError = err;
                        OnUi(() => { PlcStatusText = err; IsPlcBusy = false; });
                        return;
                    }
                    lock (CommHub.Sync)
                    {
                        CommHub.PlcAny = client;
                        if (client is IPlcClient p) CommHub.Plc = p;   // Modbus 同时挂到 Plc（节点用）
                    }
                    _plcError = null;
                    string st = StatusOf(client);
                    OnUi(() => { PlcStatusText = st; IsPlcBusy = false; });
                }
                catch (Exception ex)
                {
                    _plcError = "连接异常：" + ex.Message;
                    OnUi(() => { PlcStatusText = _plcError; IsPlcBusy = false; });
                }
            });
        }

        private void DisconnectPlc()
        {
            if (!NeedEngineer("断开 PLC/工控", out string blocked)) { PlcStatusText = blocked; return; }
            PlcStatusText = "正在断开…";
            IsPlcBusy = true;
            RunBackground(() =>
            {
                lock (CommHub.Sync)
                {
                    (CommHub.PlcAny as IDisposable)?.Dispose();
                    CommHub.PlcAny = null;
                    CommHub.Plc = null;
                }
                _plcError = null;
                OnUi(() =>
                {
                    IsPlcBusy = false;
                    PlcStatusText = "PLC 未连接";
                    PlcTestText = "（未测试）";
                });
            });
        }

        /// <summary>启动 Modbus TCP 从站：让注塑机/贴标机/上位机来读走结果</summary>
        private void StartModbusSlave()
        {
            try
            {
                int port = ParseInt(ModbusSlavePortText, 1502);
                if (port < 1 || port > 65535)
                {
                    ModbusSlaveStatus = "端口非法（1~65535）：" + ModbusSlavePortText;
                    return;
                }
                if (CommHub.ModbusServer != null && CommHub.ModbusServer.Running
                    && CommHub.ModbusServer.Port != port)
                {
                    CommHub.ModbusServer.Stop();
                    CommHub.ModbusServer = null;
                }
                CommHub.ModbusServer ??= new ModbusTcpServer(port);
                string err = CommHub.ModbusServer.Start();
                ModbusSlaveStatus = err ?? ("已启动，监听端口 " + port + "（0 区线圈 / 4 区保持寄存器均可读写）");
            }
            catch (Exception ex)
            {
                ModbusSlaveStatus = "启动失败：" + ex.Message;
                AppLog.Warn("Modbus 从站启动失败", ex);
            }
        }

        private void StopModbusSlave()
        {
            try
            {
                CommHub.ModbusServer?.Stop();
                ModbusSlaveStatus = "已停止（端口 " + (CommHub.ModbusServer?.Port ?? 0) + " 已释放）";
            }
            catch (Exception ex)
            {
                ModbusSlaveStatus = "停止失败：" + ex.Message;
                AppLog.Warn("Modbus 从站停止失败", ex);
            }
        }

        /// <summary>启动 OPC UA 服务端：上位机/MES 用标准 OPC UA 客户端读走结果</summary>
        private void StartOpcServer()
        {
            try
            {
                int port = ParseInt(OpcServerPortText, 4841);
                if (port < 1 || port > 65535)
                {
                    OpcServerStatus = "端口非法（1~65535）：" + OpcServerPortText;
                    return;
                }
                if (CommHub.OpcServer != null && CommHub.OpcServer.Running && CommHub.OpcServer.Port != port)
                {
                    CommHub.OpcServer.Stop();
                    CommHub.OpcServer = null;
                }
                CommHub.OpcServer ??= new OpcUaServer(port);
                string err = CommHub.OpcServer.Start();
                OpcServerStatus = err ?? ("已启动，端点 " + CommHub.OpcServer.EndpointUrl +
                    "（节点：判定/结果1~8/说明/时间，安全策略 None + 匿名）");
            }
            catch (Exception ex)
            {
                OpcServerStatus = "启动失败：" + ex.Message;
                AppLog.Warn("OPC UA 服务端启动失败", ex);
            }
        }

        private void StopOpcServer()
        {
            try
            {
                int port = CommHub.OpcServer?.Port ?? 0;
                CommHub.OpcServer?.Stop();
                OpcServerStatus = "已停止（端口 " + port + " 已释放）";
            }
            catch (Exception ex)
            {
                OpcServerStatus = "停止失败：" + ex.Message;
                AppLog.Warn("OPC UA 服务端停止失败", ex);
            }
        }

        private void TestPlcRead()
        {
            CaptureConfig cfg = CollectConfig();
            cfg.ApplyToHub();
            object client = CurrentPlc();
            if (client == null) { PlcTestText = "请先连接 PLC"; return; }

            // 先在 UI 线程取值，后台线程只做网络读写
            string addrText = (PlcAddr ?? "").Trim();
            int addrVal = ParseInt(PlcAddr);
            bool mcWord = addrText.StartsWith("D", StringComparison.OrdinalIgnoreCase)
                       || addrText.StartsWith("R", StringComparison.OrdinalIgnoreCase)
                       || addrText.StartsWith("W", StringComparison.OrdinalIgnoreCase);
            PlcTestText = "正在读取…";
            RunBackground(() =>
            {
                string result;
                try
                {
                    switch (client)
                    {
                        case IPlcClient:
                        {
                            string err = CommHub.ReadPlc(addrVal, false, 1, out object[] vals);
                            result = err != null
                                ? "读取失败：" + err
                                : string.Format("读取 OK：寄存器[{0}] = {1}", addrVal, vals.Length > 0 ? vals[0] : "?");
                            break;
                        }
                        case S7Client s7:
                        {
                            string err = s7.ReadValue(addrText, out byte[] bytes);
                            result = err != null
                                ? "S7 读取失败：" + err
                                : string.Format("S7 读取 OK：{0} = {1}", addrText, PayloadCodec.FormatS7(bytes, addrText));
                            break;
                        }
                        case McClient mc:
                        {
                            if (mcWord)
                            {
                                string err = mc.ReadWord(addrText, out ushort v1);
                                result = err != null ? "MC 读取失败：" + err : $"MC 读取 OK：{addrText} = {v1}";
                            }
                            else
                            {
                                string err = mc.ReadBit(addrText, out bool v2);
                                result = err != null ? "MC 读取失败：" + err : $"MC 读取 OK：{addrText} = {(v2 ? "ON" : "OFF")}";
                            }
                            break;
                        }
                        default:
                            result = "当前协议不支持读取测试";
                            break;
                    }
                    string st = StatusOf(client);
                    OnUi(() => { PlcTestText = result; PlcStatusText = st; });
                }
                catch (Exception ex)
                {
                    OnUi(() => PlcTestText = "读取异常：" + ex.Message);
                }
            });
        }

        private void TestPlcWrite()
        {
            if (!NeedEngineer("写 PLC 点位", out string blocked)) { PlcTestText = blocked; return; }
            CaptureConfig cfg = CollectConfig();
            cfg.ApplyToHub();
            object client = CurrentPlc();
            if (client == null) { PlcTestText = "请先连接 PLC"; return; }

            string addrText = (PlcAddr ?? "").Trim();
            string valText = (PlcVal ?? "").Trim();
            int addrVal = ParseInt(PlcAddr);
            ushort wordVal = (ushort)Math.Clamp(ParseInt(PlcVal), 0, 65535);
            bool mcWord = addrText.StartsWith("D", StringComparison.OrdinalIgnoreCase)
                       || addrText.StartsWith("R", StringComparison.OrdinalIgnoreCase)
                       || addrText.StartsWith("W", StringComparison.OrdinalIgnoreCase);
            PlcTestText = "正在写入…";
            RunBackground(() =>
            {
                string result;
                try
                {
                    switch (client)
                    {
                        case IPlcClient:
                        {
                            string err = CommHub.WritePlc(addrVal, false, wordVal);
                            result = err != null ? "写入失败：" + err : $"写入 OK：寄存器[{addrVal}] = {wordVal}";
                            break;
                        }
                        case S7Client s7:
                        {
                            byte[] v = PayloadCodec.S7Bytes(addrText, valText);
                            if (v == null) { result = "值无法解析（按 S7 类型给十进制值）"; break; }
                            string err = s7.WriteValue(addrText, v);
                            result = err != null ? "S7 写入失败：" + err : $"S7 写入 OK：{addrText} = {valText}";
                            break;
                        }
                        case McClient mc:
                        {
                            string err = mcWord
                                ? mc.WriteWord(addrText, wordVal)
                                : mc.WriteBit(addrText, valText != "0" && !string.Equals(valText, "OFF", StringComparison.OrdinalIgnoreCase));
                            result = err != null ? "MC 写入失败：" + err : $"MC 写入 OK：{addrText} = {valText}";
                            break;
                        }
                        default:
                            result = "当前协议不支持写入测试";
                            break;
                    }
                    string st = StatusOf(client);
                    OnUi(() => { PlcTestText = result; PlcStatusText = st; });
                }
                catch (Exception ex)
                {
                    OnUi(() => PlcTestText = "写入异常：" + ex.Message);
                }
            });
        }

        private static string StatusOf(object client) => client switch
        {
            IPlcClient p => p.Status,
            ICommClient c => c.Status,
            _ => "已连接",
        };

        /// <summary>当前连接的任意协议客户端（未连接返回 null）</summary>
        private static object CurrentPlc()
        {
            lock (CommHub.Sync) return CommHub.PlcAny;
        }

        // ==================== 通用通信（TCP/UDP/串口） ====================

        private int _genTypeIndex;
        /// <summary>0=TCP 1=UDP 2=串口</summary>
        public int GenTypeIndex
        {
            get => _genTypeIndex;
            set { if (Set(ref _genTypeIndex, value)) UpdateRowVisibility(); }
        }

        private bool _genTcpRowVisible = true;
        public bool GenTcpRowVisible { get => _genTcpRowVisible; private set => Set(ref _genTcpRowVisible, value); }

        private bool _genUdpRowVisible;
        public bool GenUdpRowVisible { get => _genUdpRowVisible; private set => Set(ref _genUdpRowVisible, value); }

        private bool _genSerialRowVisible;
        public bool GenSerialRowVisible { get => _genSerialRowVisible; private set => Set(ref _genSerialRowVisible, value); }

        private string _genTcpIp = "";
        public string GenTcpIp { get => _genTcpIp; set => Set(ref _genTcpIp, value); }

        private string _genTcpPortText = "";
        public string GenTcpPortText { get => _genTcpPortText; set => Set(ref _genTcpPortText, value); }

        // ---- Modbus 从站（把结果交给外部设备读走）----
        private string _modbusSlavePortText = "1502";

        /// <summary>从站监听端口（文本输入，保存时解析；非法值回落到 1502）</summary>
        public string ModbusSlavePortText { get => _modbusSlavePortText; set => Set(ref _modbusSlavePortText, value); }

        private string _modbusSlaveStatus = "未启动";

        /// <summary>从站状态说明（含端口/连接数/错误数，粘贴给电气工程师就能定位问题）</summary>
        public string ModbusSlaveStatus { get => _modbusSlaveStatus; set => Set(ref _modbusSlaveStatus, value); }

        // ---- OPC UA 服务端（上位机/MES 来读，带节点名与类型）----
        private string _opcServerPortText = "4841";

        /// <summary>OPC UA 服务端监听端口（文本输入，保存时解析；非法值回落到 4841）</summary>
        public string OpcServerPortText { get => _opcServerPortText; set => Set(ref _opcServerPortText, value); }

        private string _opcServerStatus = "未启动";

        /// <summary>OPC UA 服务端状态（含端点地址，直接粘给上位机工程师就能连）</summary>
        public string OpcServerStatus { get => _opcServerStatus; set => Set(ref _opcServerStatus, value); }

        private string _genUdpIp = "";
        public string GenUdpIp { get => _genUdpIp; set => Set(ref _genUdpIp, value); }

        private string _genUdpPortText = "";
        public string GenUdpPortText { get => _genUdpPortText; set => Set(ref _genUdpPortText, value); }

        private string _genCom = "";
        public string GenCom { get => _genCom; set => Set(ref _genCom, value); }

        private int _genBaudIndex;
        public int GenBaudIndex { get => _genBaudIndex; set => Set(ref _genBaudIndex, value); }

        private int _genDataIndex = 1;
        public int GenDataIndex { get => _genDataIndex; set => Set(ref _genDataIndex, value); }

        private int _genParityIndex;
        public int GenParityIndex { get => _genParityIndex; set => Set(ref _genParityIndex, value); }

        private int _genStopIndex;
        public int GenStopIndex { get => _genStopIndex; set => Set(ref _genStopIndex, value); }

        private bool _genHex;
        /// <summary>勾选 = 按空格分隔的十六进制发送</summary>
        public bool GenHex { get => _genHex; set => Set(ref _genHex, value); }

        private string _genSendText = "";
        public string GenSendText { get => _genSendText; set => Set(ref _genSendText, value); }

        private string _genRecvHintText = "";
        public string GenRecvHintText { get => _genRecvHintText; private set => Set(ref _genRecvHintText, value); }

        private string _genRecvText = "";
        public string GenRecvText { get => _genRecvText; private set => Set(ref _genRecvText, value); }

        private string _genStatusText = "";
        public string GenStatusText { get => _genStatusText; private set => Set(ref _genStatusText, value); }

        private bool _isGenBusy;
        public bool IsGenBusy
        {
            get => _isGenBusy;
            private set { if (Set(ref _isGenBusy, value)) RefreshCommands(); }
        }

        private void ConnectGeneric()
        {
            if (!NeedEngineer("连接 TCP/UDP/串口", out string blocked)) { GenStatusText = blocked; return; }
            CaptureConfig cfg = CollectConfig();
            cfg.ApplyToHub();
            int gt = GenTypeIndex;
            GenStatusText = "正在连接…";
            IsGenBusy = true;
            RunBackground(() =>
            {
                try
                {
                    lock (CommHub.Sync)
                    {
                        CommHub.TcpClient?.Dispose(); CommHub.TcpClient = null;
                        CommHub.UdpClient?.Dispose(); CommHub.UdpClient = null;
                        CommHub.SerialClient?.Dispose(); CommHub.SerialClient = null;
                    }
                    string statusTxt;
                    switch (gt)
                    {
                        case 0:
                        {
                            var tcp = cfg.CreateTcp();
                            string e1 = tcp.Connect();
                            if (e1 != null) { tcp.Dispose(); statusTxt = e1; break; }
                            lock (CommHub.Sync) CommHub.TcpClient = tcp;
                            statusTxt = tcp.Status;
                            break;
                        }
                        case 1:
                        {
                            var udp = cfg.CreateUdp();
                            string e2 = udp.Connect();
                            if (e2 != null) { udp.Dispose(); statusTxt = e2; break; }
                            lock (CommHub.Sync) CommHub.UdpClient = udp;
                            statusTxt = udp.Status;
                            break;
                        }
                        default:
                        {
                            var sp = cfg.CreateSerial();
                            string e3 = sp.Open();
                            if (e3 != null) { sp.Dispose(); statusTxt = e3; break; }
                            lock (CommHub.Sync) CommHub.SerialClient = sp;
                            statusTxt = "串口已打开 " + cfg.SerialCom;
                            break;
                        }
                    }
                    OnUi(() => { GenStatusText = statusTxt; IsGenBusy = false; });
                }
                catch (Exception ex)
                {
                    OnUi(() => { GenStatusText = "连接异常：" + ex.Message; IsGenBusy = false; });
                }
            });
        }

        private void DisconnectGeneric()
        {
            if (!NeedEngineer("断开 TCP/UDP/串口", out string blocked)) { GenStatusText = blocked; return; }
            GenStatusText = "正在断开…";
            IsGenBusy = true;
            RunBackground(() =>
            {
                lock (CommHub.Sync)
                {
                    CommHub.TcpClient?.Dispose(); CommHub.TcpClient = null;
                    CommHub.UdpClient?.Dispose(); CommHub.UdpClient = null;
                    CommHub.SerialClient?.Dispose(); CommHub.SerialClient = null;
                }
                OnUi(() =>
                {
                    IsGenBusy = false;
                    GenStatusText = "通用通信未连接";
                    GenRecvHintText = "未接收";
                });
            });
        }

        private void SendGeneric()
        {
            if (!NeedEngineer("向下位机发送指令", out string blocked)) { GenStatusText = blocked; return; }
            byte[] payload = PayloadCodec.ParsePayload(GenSendText, GenHex);
            if (payload == null)
            {
                GenStatusText = "发送内容无法解析：HEX 模式请输入空格分隔的十六进制，如 01 03 00 00 00 01";
                return;
            }
            int gt = GenTypeIndex;
            GenStatusText = "正在发送…";
            RunBackground(() =>
            {
                string statusTxt = null;
                byte[] recv = null;
                try
                {
                    lock (CommHub.Sync)
                    {
                        switch (gt)
                        {
                            case 0:
                            {
                                var tcp = CommHub.TcpClient;
                                if (tcp == null || !tcp.IsConnected) { statusTxt = "TCP 未连接"; break; }
                                string e1 = tcp.SendReceive(payload, out byte[] r1);
                                statusTxt = e1 ?? tcp.Status;
                                recv = e1 == null ? r1 : null;
                                break;
                            }
                            case 1:
                            {
                                var udp = CommHub.UdpClient;
                                if (udp == null || !udp.IsConnected) { statusTxt = "UDP 未连接"; break; }
                                string e2 = udp.SendReceive(payload, out byte[] r2);
                                statusTxt = e2 ?? udp.Status;
                                recv = e2 == null ? r2 : null;
                                break;
                            }
                            default:
                            {
                                var sp = CommHub.SerialClient;
                                if (sp == null || !sp.IsOpen) { statusTxt = "串口未打开"; break; }
                                string e3 = sp.Write(payload);
                                if (e3 != null) { statusTxt = e3; break; }
                                // 串口发送后尝试读回显（超时内）
                                byte[] buf = new byte[4096];
                                System.Threading.Thread.Sleep(60);
                                int n = sp.Read(buf, buf.Length);
                                statusTxt = n > 0 ? string.Format("串口发送 OK，收到 {0} 字节", n) : "串口发送 OK（无回显）";
                                if (n > 0)
                                {
                                    byte[] r = new byte[n];
                                    Array.Copy(buf, r, n);
                                    recv = r;
                                }
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    statusTxt = "发送异常：" + ex.Message;
                }
                byte[] recvCopy = recv;
                string statusCopy = statusTxt;
                OnUi(() =>
                {
                    GenStatusText = statusCopy;
                    if (recvCopy != null) ShowReceived(recvCopy);
                });
            });
        }

        private void ShowReceived(byte[] data)
        {
            if (data == null || data.Length == 0) { GenRecvHintText = "空响应"; return; }
            GenRecvText = PayloadCodec.DescribeReceived(data);
            GenRecvHintText = data.Length + " 字节";
        }

        // ==================== MQTT ====================

        private string _mqttHost = "";
        public string MqttHost { get => _mqttHost; set => Set(ref _mqttHost, value); }

        private string _mqttPortText = "";
        public string MqttPortText { get => _mqttPortText; set => Set(ref _mqttPortText, value); }

        private string _mqttClientId = "";
        public string MqttClientId { get => _mqttClientId; set => Set(ref _mqttClientId, value); }

        private string _mqttUser = "";
        public string MqttUser { get => _mqttUser; set => Set(ref _mqttUser, value); }

        private string _mqttPassword = "";
        /// <summary>MQTT 密码：PasswordBox 不支持绑定，由 View 的 PasswordChanged 同步进来</summary>
        public string MqttPassword { get => _mqttPassword; set => Set(ref _mqttPassword, value); }

        private string _mqttTopic = "";
        public string MqttTopic { get => _mqttTopic; set => Set(ref _mqttTopic, value); }

        private int _mqttQosIndex;
        public int MqttQosIndex { get => _mqttQosIndex; set => Set(ref _mqttQosIndex, value); }

        private bool _mqttTls;
        public bool MqttTls { get => _mqttTls; set => Set(ref _mqttTls, value); }

        private string _mqttPubTopic = "";
        public string MqttPubTopic { get => _mqttPubTopic; set => Set(ref _mqttPubTopic, value); }

        private string _mqttPubPayload = "";
        public string MqttPubPayload { get => _mqttPubPayload; set => Set(ref _mqttPubPayload, value); }

        private string _mqttTestText = "";
        public string MqttTestText { get => _mqttTestText; private set => Set(ref _mqttTestText, value); }

        private string _mqttStatusText = "";
        public string MqttStatusText { get => _mqttStatusText; private set => Set(ref _mqttStatusText, value); }

        private bool _isMqttBusy;
        public bool IsMqttBusy
        {
            get => _isMqttBusy;
            private set { if (Set(ref _isMqttBusy, value)) RefreshCommands(); }
        }

        private void ConnectMqtt()
        {
            if (!NeedEngineer("连接 MQTT", out string blocked)) { MqttStatusText = blocked; return; }
            CaptureConfig cfg = CollectConfig();
            cfg.ApplyToHub();
            MqttStatusText = "正在连接 MQTT…";
            IsMqttBusy = true;
            RunBackground(() =>
            {
                try
                {
                    lock (CommHub.Sync)
                    {
                        CommHub.Mqtt?.Dispose();
                        CommHub.Mqtt = null;
                    }
                    MqttCommClient client = cfg.CreateMqtt();
                    string err = client.Connect();
                    if (err != null)
                    {
                        client.Dispose();
                        _mqttError = err;
                        OnUi(() => { MqttStatusText = err; IsMqttBusy = false; });
                        return;
                    }
                    lock (CommHub.Sync) CommHub.Mqtt = client;
                    _mqttError = null;
                    string st = "已连接：" + client.Status;
                    OnUi(() => { MqttStatusText = st; IsMqttBusy = false; });
                }
                catch (Exception ex)
                {
                    _mqttError = "连接异常：" + ex.Message;
                    OnUi(() => { MqttStatusText = _mqttError; IsMqttBusy = false; });
                }
            });
        }

        private void DisconnectMqtt()
        {
            if (!NeedEngineer("断开 MQTT", out string blocked)) { MqttStatusText = blocked; return; }
            MqttStatusText = "正在断开…";
            IsMqttBusy = true;
            RunBackground(() =>
            {
                lock (CommHub.Sync)
                {
                    CommHub.Mqtt?.Dispose();
                    CommHub.Mqtt = null;
                }
                _mqttError = null;
                OnUi(() =>
                {
                    IsMqttBusy = false;
                    MqttStatusText = "MQTT 未连接";
                    MqttTestText = "（未测试）";
                });
            });
        }

        private void PublishMqtt()
        {
            if (!NeedEngineer("MQTT 发布消息", out string blocked)) { MqttTestText = blocked; return; }
            string topic = (MqttPubTopic ?? "").Trim();
            string payload = MqttPubPayload ?? "";
            int qos = Math.Clamp(MqttQosIndex, 0, 1);
            MqttTestText = "正在发布…";
            RunBackground(() =>
            {
                string err = CommHub.PublishMqtt(topic, payload, qos, false);
                OnUi(() => MqttTestText = err == null
                    ? "发布成功：" + topic + " = " + payload + "（QoS" + qos + "）"
                    : "发布失败：" + err);
            });
        }

        private void ReadMqtt()
        {
            string topic = (MqttTopic ?? "").Trim();
            MqttTestText = "正在读取…";
            RunBackground(() =>
            {
                string err = CommHub.ReadMqtt(topic, out string payload, out DateTime t);
                OnUi(() => MqttTestText = err == null
                    ? "收到：" + topic + " = " + payload + "（" + t.ToLocalTime().ToString("HH:mm:ss.fff") + "）"
                    : "读取失败：" + err);
            });
        }

        // ==================== OPC UA ====================

        private string _opcUrl = "";
        public string OpcUrl { get => _opcUrl; set => Set(ref _opcUrl, value); }

        private string _opcUser = "";
        public string OpcUser { get => _opcUser; set => Set(ref _opcUser, value); }

        private string _opcPassword = "";
        /// <summary>OPC UA 密码：同样由 View 的 PasswordChanged 同步进来</summary>
        public string OpcPassword { get => _opcPassword; set => Set(ref _opcPassword, value); }

        private string _opcNode = "";
        public string OpcNode { get => _opcNode; set => Set(ref _opcNode, value); }

        private string _opcWriteVal = "";
        public string OpcWriteVal { get => _opcWriteVal; set => Set(ref _opcWriteVal, value); }

        private string _opcTestText = "";
        public string OpcTestText { get => _opcTestText; private set => Set(ref _opcTestText, value); }

        private string _opcStatusText = "";
        public string OpcStatusText { get => _opcStatusText; private set => Set(ref _opcStatusText, value); }

        private bool _isOpcBusy;
        public bool IsOpcBusy
        {
            get => _isOpcBusy;
            private set { if (Set(ref _isOpcBusy, value)) RefreshCommands(); }
        }

        private void ConnectOpc()
        {
            if (!NeedEngineer("连接 OPC UA", out string blocked)) { OpcStatusText = blocked; return; }
            CaptureConfig cfg = CollectConfig();
            cfg.ApplyToHub();
            OpcStatusText = "正在连接 OPC UA…";
            IsOpcBusy = true;
            RunBackground(() =>
            {
                try
                {
                    lock (CommHub.Sync)
                    {
                        CommHub.Opc?.Dispose();
                        CommHub.Opc = null;
                    }
                    OpcUaCommClient client = cfg.CreateOpc();
                    string err = client.Connect();
                    if (err != null)
                    {
                        client.Dispose();
                        _opcError = err;
                        OnUi(() => { OpcStatusText = err; IsOpcBusy = false; });
                        return;
                    }
                    lock (CommHub.Sync) CommHub.Opc = client;
                    _opcError = null;
                    string st = "已连接：" + client.Status;
                    OnUi(() => { OpcStatusText = st; IsOpcBusy = false; });
                }
                catch (Exception ex)
                {
                    _opcError = "连接异常：" + ex.Message;
                    OnUi(() => { OpcStatusText = _opcError; IsOpcBusy = false; });
                }
            });
        }

        private void DisconnectOpc()
        {
            if (!NeedEngineer("断开 OPC UA", out string blocked)) { OpcStatusText = blocked; return; }
            OpcStatusText = "正在断开…";
            IsOpcBusy = true;
            RunBackground(() =>
            {
                lock (CommHub.Sync)
                {
                    CommHub.Opc?.Dispose();
                    CommHub.Opc = null;
                }
                _opcError = null;
                OnUi(() =>
                {
                    IsOpcBusy = false;
                    OpcStatusText = "OPC UA 未连接";
                    OpcTestText = "（未测试）";
                });
            });
        }

        private void ReadOpc()
        {
            string node = (OpcNode ?? "").Trim();
            OpcTestText = "正在读取…";
            RunBackground(() =>
            {
                string err = CommHub.ReadOpc(node, out string value, out string typeName);
                OnUi(() => OpcTestText = err == null
                    ? "读到：" + node + " = " + value + "（类型 " + typeName + "）"
                    : "读取失败：" + err);
            });
        }

        private void WriteOpc()
        {
            if (!NeedEngineer("写 OPC UA 节点", out string blocked)) { OpcTestText = blocked; return; }
            string node = (OpcNode ?? "").Trim();
            string val = OpcWriteVal ?? "";
            OpcTestText = "正在写入…";
            RunBackground(() =>
            {
                string err = CommHub.WriteOpc(node, val);
                if (err != null)
                {
                    OnUi(() => OpcTestText = "写入失败：" + err);
                    return;
                }
                string revErr = CommHub.ReadOpc(node, out string back, out string typeName);
                OnUi(() => OpcTestText = revErr == null
                    ? "写入成功并读回：" + node + " = " + back + "（类型 " + typeName + "）"
                    : "写入成功，但读回失败：" + revErr);
            });
        }

        // ==================== 通信参数 / 配置 ====================

        private string _timeoutText = "";
        public string TimeoutText { get => _timeoutText; set => Set(ref _timeoutText, value); }

        private string _retryText = "";
        public string RetryText { get => _retryText; set => Set(ref _retryText, value); }

        private string _cfgStatusText = "";
        public string CfgStatusText { get => _cfgStatusText; private set => Set(ref _cfgStatusText, value); }

        private string _commLogText = "";
        public string CommLogText { get => _commLogText; private set => Set(ref _commLogText, value); }

        private void SaveConfig()
        {
            if (!NeedEngineer("保存通信配置", out string blocked)) { CfgStatusText = blocked; return; }
            CaptureConfig cfg = CollectConfig();
            string err = cfg.Save();
            CfgStatusText = err ?? "已保存到 %APPDATA%\\VisionToolDemo\\capture.json";
            _cfg = cfg;
        }

        private void ResetConfig()
        {
            if (!NeedEngineer("恢复默认通信配置", out string blocked)) { CfgStatusText = blocked; return; }
            LoadConfig(new CaptureConfig());
            CfgStatusText = "已恢复默认（未保存，点「保存配置」生效）";
        }

        /// <summary>
        /// 显示最近的通信事件（连接/断开/超时/CRC 失败/自动重连）。
        /// 生产现场"为什么没读到 PLC"必须能自己查，不能只靠界面上那一行状态。
        /// </summary>
        private void ShowCommLog()
        {
            string[] lines = CommLog.Tail(20);
            CommLogText = lines.Length == 0
                ? "（暂无通信日志：连接相机/PLC 后这里会记录超时、掉线、自动重连等事件）"
                : string.Join(Environment.NewLine, lines);
            CfgStatusText = "日志文件：" + CommLog.FilePath();
        }

        private void ClearCommLog()
        {
            CommLog.Clear();
            CommLogText = "（已清空内存日志，磁盘文件保留）";
        }

        // ==================== 配置 ↔ 属性 ====================

        /// <summary>把配置回填到界面属性（构造、恢复默认时调用）</summary>
        private void LoadConfig(CaptureConfig cfg)
        {
            _cfg = cfg;
            CamTypeIndex = Math.Clamp(cfg.CameraType, 0, 2);
            CamIndexIndex = Math.Clamp(cfg.CameraIndex, 0, 7);
            CamBackendIndex = Math.Clamp(cfg.CameraBackend, 0, 2);
            CamWidthText = cfg.CameraWidth.ToString(CultureInfo.InvariantCulture);
            CamHeightText = cfg.CameraHeight.ToString(CultureInfo.InvariantCulture);
            CamFpsText = cfg.CameraFps.ToString(CultureInfo.InvariantCulture);

            PlcTypeIndex = Math.Clamp(cfg.PlcType, 0, 3);
            PlcIp = cfg.PlcIp;
            PlcPortText = cfg.PlcPort.ToString(CultureInfo.InvariantCulture);
            PlcUnitText = cfg.PlcUnit.ToString(CultureInfo.InvariantCulture);
            PlcCom = cfg.PlcCom;
            PlcBaudIndex = BaudIndex(cfg.PlcBaud);
            PlcDataIndex = cfg.PlcDataBits == 7 ? 0 : 1;
            PlcParityIndex = Math.Clamp(cfg.PlcParity, 0, 2);
            PlcStopIndex = cfg.PlcStopBits >= 2 ? 1 : 0;
            PlcSlaveText = cfg.PlcSlaveId.ToString(CultureInfo.InvariantCulture);
            S7Ip = cfg.S7Ip;
            S7PortText = cfg.S7Port.ToString(CultureInfo.InvariantCulture);
            S7RackText = cfg.S7Rack.ToString(CultureInfo.InvariantCulture);
            S7SlotText = cfg.S7Slot.ToString(CultureInfo.InvariantCulture);
            McIp = cfg.McIp;
            McPortText = cfg.McPort.ToString(CultureInfo.InvariantCulture);

            GenTypeIndex = 0;
            GenTcpIp = cfg.TcpIp;
            GenTcpPortText = cfg.TcpPort.ToString(CultureInfo.InvariantCulture);
            ModbusSlavePortText = (cfg.ModbusPort > 0 ? cfg.ModbusPort : 1502).ToString(CultureInfo.InvariantCulture);
            OpcServerPortText = (cfg.OpcServerPort > 0 ? cfg.OpcServerPort : 4841).ToString(CultureInfo.InvariantCulture);
            GenUdpIp = cfg.UdpIp;
            GenUdpPortText = cfg.UdpPort.ToString(CultureInfo.InvariantCulture);
            GenCom = cfg.SerialCom;
            GenBaudIndex = BaudIndex(cfg.SerialBaud);
            GenDataIndex = cfg.SerialDataBits == 7 ? 0 : 1;
            GenParityIndex = Math.Clamp(cfg.SerialParity, 0, 2);
            GenStopIndex = cfg.SerialStopBits >= 2 ? 1 : 0;

            TimeoutText = cfg.TimeoutMs.ToString(CultureInfo.InvariantCulture);
            RetryText = cfg.RetryCount.ToString(CultureInfo.InvariantCulture);

            MqttHost = cfg.MqttHost;
            MqttPortText = cfg.MqttPort.ToString(CultureInfo.InvariantCulture);
            MqttClientId = cfg.MqttClientId;
            MqttUser = cfg.MqttUser;
            MqttPassword = cfg.MqttPassword ?? "";
            MqttTopic = cfg.MqttTopic;
            MqttQosIndex = Math.Clamp(cfg.MqttQos, 0, 1);
            MqttTls = cfg.MqttTls;

            OpcUrl = cfg.OpcUrl;
            OpcUser = cfg.OpcUser;
            OpcPassword = cfg.OpcPassword ?? "";
            OpcNode = cfg.OpcNode;
        }

        /// <summary>从界面属性收集当前配置（连接前、保存前调用）</summary>
        private CaptureConfig CollectConfig()
        {
            CaptureConfig cfg = _cfg ?? new CaptureConfig();
            cfg.CameraType = CamTypeIndex;
            cfg.CameraIndex = CamIndexIndex < 0 ? 0 : CamIndexIndex;
            cfg.CameraBackend = CamBackendIndex;
            cfg.CameraWidth = ParseInt(CamWidthText);
            cfg.CameraHeight = ParseInt(CamHeightText);
            cfg.CameraFps = ParseInt(CamFpsText);

            cfg.PlcType = PlcTypeIndex;
            cfg.PlcIp = (PlcIp ?? "").Trim();
            cfg.PlcPort = ParseInt(PlcPortText, 502);
            cfg.PlcUnit = ParseInt(PlcUnitText, 1);
            cfg.PlcCom = (PlcCom ?? "").Trim();
            cfg.PlcBaud = BaudFromIndex(PlcBaudIndex);
            cfg.PlcDataBits = PlcDataIndex == 0 ? 7 : 8;
            cfg.PlcParity = Math.Clamp(PlcParityIndex, 0, 2);
            cfg.PlcStopBits = PlcStopIndex == 0 ? 1 : 2;
            cfg.PlcSlaveId = ParseInt(PlcSlaveText, 1);
            cfg.S7Ip = (S7Ip ?? "").Trim();
            cfg.S7Port = ParseInt(S7PortText, 102);
            cfg.S7Rack = ParseInt(S7RackText);
            cfg.S7Slot = ParseInt(S7SlotText, 1);
            cfg.McIp = (McIp ?? "").Trim();
            cfg.McPort = ParseInt(McPortText, 6000);

            cfg.TcpIp = (GenTcpIp ?? "").Trim();
            cfg.TcpPort = ParseInt(GenTcpPortText, 1024);
            cfg.ModbusPort = ParseInt(ModbusSlavePortText, 1502);
            cfg.OpcServerPort = ParseInt(OpcServerPortText, 4841);
            cfg.UdpIp = (GenUdpIp ?? "").Trim();
            cfg.UdpPort = ParseInt(GenUdpPortText, 5000);
            cfg.SerialCom = (GenCom ?? "").Trim();
            cfg.SerialBaud = BaudFromIndex(GenBaudIndex);
            cfg.SerialDataBits = GenDataIndex == 0 ? 7 : 8;
            cfg.SerialParity = Math.Clamp(GenParityIndex, 0, 2);
            cfg.SerialStopBits = GenStopIndex == 0 ? 1 : 2;

            cfg.TimeoutMs = ParseInt(TimeoutText, 1500);
            cfg.RetryCount = ParseInt(RetryText, 1);

            cfg.MqttHost = (MqttHost ?? "").Trim();
            cfg.MqttPort = ParseInt(MqttPortText, 1883);
            cfg.MqttClientId = (MqttClientId ?? "").Trim();
            cfg.MqttUser = (MqttUser ?? "").Trim();
            cfg.MqttPassword = MqttPassword ?? "";
            cfg.MqttTopic = (MqttTopic ?? "").Trim();
            cfg.MqttQos = Math.Clamp(MqttQosIndex, 0, 1);
            cfg.MqttTls = MqttTls;

            cfg.OpcUrl = (OpcUrl ?? "").Trim();
            cfg.OpcUser = (OpcUser ?? "").Trim();
            cfg.OpcPassword = OpcPassword ?? "";
            cfg.OpcNode = (OpcNode ?? "").Trim();
            return cfg;
        }

        /// <summary>按所选协议/相机类型/通信类型切换参数行可见性与地址提示</summary>
        private void UpdateRowVisibility()
        {
            UsbRowVisible = CamTypeIndex == 0;
            int pt = PlcTypeIndex;
            TcpRowVisible = pt == 0;
            RtuRowVisible = pt == 1;
            S7RowVisible = pt == 2;
            McRowVisible = pt == 3;
            PlcAddrHintText = pt switch
            {
                2 => "S7 地址：DB1.DBW0 / DB1.DBD4 / MW20 / M0.0 / QB2 / VB10",
                3 => "MC 地址：D100（字）/ M10 / X10 / Y10（位）",
                _ => "Modbus 地址：0~65535（读保持寄存器 / 线圈）",
            };

            int gt = GenTypeIndex;
            GenTcpRowVisible = gt == 0;
            GenUdpRowVisible = gt == 1;
            GenSerialRowVisible = gt == 2;
        }

        // ==================== 权限闸门 ====================

        /// <summary>
        /// 能力闸门：连接/断开设备、写设备、改通信配置属工程师操作。
        /// 操作员能看画面、取一帧、只读点位（这些不改产线状态），碰不到设备与配置。
        /// 被拦截时写审计日志并返回 false，同时给出应显示在状态栏的文案。
        /// </summary>
        private static bool NeedEngineer(string what, out string blockedText)
        {
            blockedText = null;
            if (VisionToolDemo.Vision.Production.AccessControl.IsEngineer) return true;
            VisionToolDemo.Vision.Production.AuditLog.Write("操作员被拦截", what);
            blockedText = "操作员角色不允许" + what;
            Ui.Notice(
                "当前是「操作员」角色：" + what + " 需要工程师权限。\n到「设置」页 → 操作权限，输入口令切换成工程师。",
                "权限不足", true);
            return false;
        }

        // ==================== 共享连接状态刷新 ====================

        private DispatcherTimer _liveTimer;

        /// <summary>开始每秒把 CommHub 的真实连接状态刷到界面（只读状态，不碰设备）</summary>
        public void StartLiveRefresh()
        {
            if (_liveTimer == null)
            {
                _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _liveTimer.Tick += (_, _) => RefreshLiveStatus();
            }
            _liveTimer.Start();
            RefreshLiveStatus();
        }

        /// <summary>页面被换出时只停 UI 定时器；**不**断开任何连接（连接是全软件共享的生产链路）</summary>
        public void StopLiveRefresh() => _liveTimer?.Stop();

        /// <summary>把 CommHub 里的真实连接状态刷到界面（相机掉线/PLC 自动重连都能立刻看见）</summary>
        public void RefreshLiveStatus()
        {
            // 正在连接/断开时不要用旧状态覆盖过程提示
            if (IsCamBusy || IsPlcBusy || IsMqttBusy || IsOpcBusy) return;

            ICameraSource cam;
            IPlcClient plc;
            object any;
            MqttCommClient mqtt;
            OpcUaCommClient opc;
            lock (CommHub.Sync)
            {
                cam = CommHub.Camera;
                plc = CommHub.Plc;
                any = CommHub.PlcAny;
                mqtt = CommHub.Mqtt;
                opc = CommHub.Opc;
            }

            CamStatusText = cam == null
                ? (_camError ?? "相机未连接")
                : (cam.IsOpen ? "已连接：" + cam.Status : "已断开：" + cam.Status);
            if (plc != null)
                PlcStatusText = (plc.IsConnected ? "已连接：" : "已断开（等待自动重连）：") + plc.Status;
            else if (any != null)
                PlcStatusText = "已连接：" + StatusOf(any);
            else
                PlcStatusText = _plcError ?? "PLC 未连接";

            MqttStatusText = mqtt == null
                ? (_mqttError ?? "MQTT 未连接")
                : (mqtt.IsConnected
                    ? "已连接：" + mqtt.Status + "，累计收到 " + mqtt.ReceivedCount + " 条"
                    : "已断开（等待自动重连）：" + mqtt.Status);
            OpcStatusText = opc == null
                ? (_opcError ?? "OPC UA 未连接")
                : (opc.IsConnected ? "已连接：" + opc.Status : "已断开（等待自动重连）：" + opc.Status);
        }

        // ==================== 命令 ====================

        private readonly RelayCommand _connectCamera;
        private readonly RelayCommand _disconnectCamera;
        private readonly RelayCommand _grabFrame;
        private readonly RelayCommand _connectPlc;
        private readonly RelayCommand _disconnectPlc;
        private readonly RelayCommand _testPlcRead;
        private readonly RelayCommand _startModbusSlave;
        private readonly RelayCommand _stopModbusSlave;
        private readonly RelayCommand _startOpcServer;
        private readonly RelayCommand _stopOpcServer;
        private readonly RelayCommand _testPlcWrite;
        private readonly RelayCommand _connectGen;
        private readonly RelayCommand _disconnectGen;
        private readonly RelayCommand _sendGeneric;
        private readonly RelayCommand _connectMqtt;
        private readonly RelayCommand _disconnectMqtt;
        private readonly RelayCommand _publishMqtt;
        private readonly RelayCommand _readMqtt;
        private readonly RelayCommand _connectOpc;
        private readonly RelayCommand _disconnectOpc;
        private readonly RelayCommand _readOpc;
        private readonly RelayCommand _writeOpc;
        private readonly RelayCommand _saveConfig;
        private readonly RelayCommand _resetConfig;
        private readonly RelayCommand _showCommLog;
        private readonly RelayCommand _clearCommLog;

        // 命令（构造里创建一次，属性只暴露同一个实例；CanExecute 由 RefreshCommands 显式刷新）
        public System.Windows.Input.ICommand ConnectCameraCommand => _connectCamera;
        public System.Windows.Input.ICommand DisconnectCameraCommand => _disconnectCamera;
        public System.Windows.Input.ICommand GrabFrameCommand => _grabFrame;
        public System.Windows.Input.ICommand ConnectPlcCommand => _connectPlc;
        public System.Windows.Input.ICommand DisconnectPlcCommand => _disconnectPlc;
        public System.Windows.Input.ICommand TestPlcReadCommand => _testPlcRead;

        public System.Windows.Input.ICommand StartModbusSlaveCommand => _startModbusSlave;

        public System.Windows.Input.ICommand StopModbusSlaveCommand => _stopModbusSlave;

        /// <summary>启动 OPC UA 服务端（上位机/MES 来读）</summary>
        public System.Windows.Input.ICommand StartOpcServerCommand => _startOpcServer;

        /// <summary>停止 OPC UA 服务端</summary>
        public System.Windows.Input.ICommand StopOpcServerCommand => _stopOpcServer;
        public System.Windows.Input.ICommand TestPlcWriteCommand => _testPlcWrite;
        public System.Windows.Input.ICommand ConnectGenericCommand => _connectGen;
        public System.Windows.Input.ICommand DisconnectGenericCommand => _disconnectGen;
        public System.Windows.Input.ICommand SendGenericCommand => _sendGeneric;
        public System.Windows.Input.ICommand ConnectMqttCommand => _connectMqtt;
        public System.Windows.Input.ICommand DisconnectMqttCommand => _disconnectMqtt;
        public System.Windows.Input.ICommand PublishMqttCommand => _publishMqtt;
        public System.Windows.Input.ICommand ReadMqttCommand => _readMqtt;
        public System.Windows.Input.ICommand ConnectOpcCommand => _connectOpc;
        public System.Windows.Input.ICommand DisconnectOpcCommand => _disconnectOpc;
        public System.Windows.Input.ICommand ReadOpcCommand => _readOpc;
        public System.Windows.Input.ICommand WriteOpcCommand => _writeOpc;
        public System.Windows.Input.ICommand SaveConfigCommand => _saveConfig;
        public System.Windows.Input.ICommand ResetConfigCommand => _resetConfig;
        public System.Windows.Input.ICommand ShowCommLogCommand => _showCommLog;
        public System.Windows.Input.ICommand ClearCommLogCommand => _clearCommLog;

        /// <summary>忙碌标志变化后刷新"连接/断开"类命令的可用性</summary>
        private void RefreshCommands()
        {
            // 构造期间（字段还没赋值）也会走到这里，统一用 ?. 防 NRE
            _connectCamera?.RaiseCanExecuteChanged();
            _disconnectCamera?.RaiseCanExecuteChanged();
            _connectPlc?.RaiseCanExecuteChanged();
            _disconnectPlc?.RaiseCanExecuteChanged();
            _connectGen?.RaiseCanExecuteChanged();
            _disconnectGen?.RaiseCanExecuteChanged();
            _connectMqtt?.RaiseCanExecuteChanged();
            _disconnectMqtt?.RaiseCanExecuteChanged();
            _connectOpc?.RaiseCanExecuteChanged();
            _disconnectOpc?.RaiseCanExecuteChanged();
        }

        // ==================== 小工具 ====================

        private static int ParseInt(string s, int def = 0)
            => int.TryParse((s ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;

        private static int BaudIndex(int baud) => baud switch
        {
            19200 => 1,
            38400 => 2,
            57600 => 3,
            115200 => 4,
            _ => 0,
        };

        private static int BaudFromIndex(int idx) => idx switch
        {
            1 => 19200,
            2 => 38400,
            3 => 57600,
            4 => 115200,
            _ => 9600,
        };

        /// <summary>后台执行（设备连接/收发都是阻塞 IO，不能在 UI 线程跑）</summary>
        private static void RunBackground(Action action) => System.Threading.Tasks.Task.Run(action);
    }
}
