using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// OPC UA 客户端（生产用）：连接 / 读节点 / 写节点 / 断线重连 / 通信日志。
    ///
    /// 生产口径：
    /// 1) 安全策略只做 None + None 模式（内网隔离的产线最常见；要签名/加密需要现场
    ///    证书管理，属于另一档工作，这里显性写清楚而不是"假装支持"）；
    /// 2) 失败必须显性：所有方法返回 null=成功、非 null=可读中文错误；同时写 CommLog；
    /// 3) 写值按"读出当前值的数据类型"做类型转换 —— OPC UA 服务端对类型很严格，
    ///    写错类型会 BadTypeMismatch，本地先转换能把错误说清楚（如"应为 Int32"）；
    /// 4) 断线由 CommHub 触发 TryReconnect（带退避），不在后台无脑重连刷日志。
    /// </summary>
    public sealed class OpcUaCommClient : IDisposable, IAutoReconnect
    {
        private readonly string _url;
        private readonly string _user;
        private readonly string _password;
        private readonly int _timeoutMs;

        private readonly object _sync = new();
        private ApplicationConfiguration _config;
        private Session _session;
        private long _lastReconnectTick;
        private int _reconnectFailStreak;

        public OpcUaCommClient(string url, string user, string password, int timeoutMs)
        {
            _url = (url ?? "").Trim();
            _user = user ?? "";
            _password = password ?? "";
            _timeoutMs = timeoutMs > 0 ? timeoutMs : 5000;
        }

        /// <summary>协议名</summary>
        public string Name => "OPC UA";

        /// <summary>最近状态描述（界面直接显示）</summary>
        public string Status { get; private set; } = "未连接";

        /// <summary>是否已连接（真实会话状态）</summary>
        public bool IsConnected
        {
            get
            {
                var s = _session;
                return s != null && s.Connected;
            }
        }

        /// <summary>端点地址（opc.tcp://…）</summary>
        public string EndpointUrl => _url;

        /// <summary>连接；成功返回 null，失败返回可读错误文本</summary>
        public string Connect()
        {
            lock (_sync)
            {
                if (string.IsNullOrWhiteSpace(_url))
                {
                    Status = "端点地址为空（应形如 opc.tcp://192.168.1.10:4840）";
                    CommLog.Write("OPC", Status);
                    return Status;
                }
                if (!_url.StartsWith("opc.tcp://", StringComparison.OrdinalIgnoreCase))
                {
                    Status = "端点地址必须以 opc.tcp:// 开头（当前：" + _url + "）";
                    CommLog.Write("OPC", Status);
                    return Status;
                }

                CloseSession();
                try
                {
                    if (_config == null) _config = BuildConfig();

                    EndpointDescription desc = CoreClientUtils.SelectEndpoint(_config, _url, false);
                    if (desc == null)
                    {
                        Status = "服务端没有返回任何端点（检查地址/端口与服务端是否在运行）";
                        CommLog.Write("OPC", Status);
                        return Status;
                    }
                    var endpointConfig = EndpointConfiguration.Create(_config);
                    var endpoint = new ConfiguredEndpoint(null, desc, endpointConfig);

                    IUserIdentity identity = string.IsNullOrEmpty(_user)
                        ? (IUserIdentity)new UserIdentity(new AnonymousIdentityToken())
                        : new UserIdentity(_user, _password);

                    var session = Session.Create(
                        _config,
                        endpoint,
                        false,                              // updateBeforeConnect：端点已由 SelectEndpoint 取到最新的
                        false,                              // checkDomain
                        "VisionToolDemo-" + Environment.MachineName,
                        (uint)Math.Max(10000, _timeoutMs * 4),
                        identity,
                        null).GetAwaiter().GetResult();

                    session.KeepAliveInterval = 5000;
                    _session = session;
                    _reconnectFailStreak = 0;
                    Status = "已连接 " + _url + "（" + (desc.SecurityMode == MessageSecurityMode.None ? "安全策略 None" : desc.SecurityMode.ToString()) + "）";
                    CommLog.Write("OPC", Status);
                    return null;
                }
                catch (ServiceResultException ex)
                {
                    Status = "连接失败：" + Describe(ex);
                    CommLog.Write("OPC", Status);
                    return Status;
                }
                catch (Exception ex)
                {
                    Status = "连接异常：" + ex.Message;
                    CommLog.Write("OPC", Status);
                    return Status;
                }
            }
        }

        /// <summary>断开（幂等）</summary>
        public void Disconnect()
        {
            lock (_sync)
            {
                CloseSession();
                Status = "已断开";
            }
        }

        /// <summary>
        /// 读单个节点值。成功返回 null，valueText 为可读文本，typeName 为服务端数据类型名。
        /// </summary>
        public string ReadNode(string nodeIdText, out string valueText, out string typeName)
        {
            valueText = null;
            typeName = null;
            var session = _session;
            if (session == null || !session.Connected) return "OPC UA 未连接（先在“采集”页连接 OPC UA）";

            string parseErr = TryParseNodeId(nodeIdText, out NodeId nodeId);
            if (parseErr != null) return parseErr;

            try
            {
                DataValue dv = session.ReadValue(nodeId);
                if (dv == null) return "读取失败：服务端没有返回数据（节点 " + nodeIdText + "）";
                if (StatusCode.IsBad(dv.StatusCode))
                    return "读取失败：" + StatusText(dv.StatusCode) + "（节点 " + nodeIdText + "）";
                valueText = FormatValue(dv.Value);
                typeName = dv.Value == null ? "空" : TypeNameOf(dv.Value);
                return null;
            }
            catch (ServiceResultException ex)
            {
                CommLog.Write("OPC", "读节点 " + nodeIdText + " 失败：" + Describe(ex));
                return "读取失败：" + Describe(ex);
            }
            catch (Exception ex)
            {
                CommLog.Write("OPC", "读节点 " + nodeIdText + " 异常：" + ex.Message);
                return "读取异常：" + ex.Message;
            }
        }

        /// <summary>
        /// 写单个节点值（valueText 按节点现有数据类型转换）。
        /// 成功返回 null，失败返回可读错误文本。
        /// </summary>
        public string WriteNode(string nodeIdText, string valueText)
        {
            var session = _session;
            if (session == null || !session.Connected) return "OPC UA 未连接（先在“采集”页连接 OPC UA）";

            string parseErr = TryParseNodeId(nodeIdText, out NodeId nodeId);
            if (parseErr != null) return parseErr;

            try
            {
                // 先读当前值：OPC UA 服务端不做隐式类型转换，必须按节点真实类型写
                DataValue cur = session.ReadValue(nodeId);
                if (cur == null || StatusCode.IsBad(cur.StatusCode))
                    return "写入前读取节点失败：" + (cur == null ? "服务端无返回" : StatusText(cur.StatusCode)) + "（节点 " + nodeIdText + "，需要先能读到才能判断数据类型）";

                object curValue = cur.Value;
                string convErr = ConvertToType(valueText, curValue, out object typed);
                if (convErr != null) return "值转换失败：" + convErr;

                var toWrite = new WriteValueCollection
                {
                    new WriteValue
                    {
                        NodeId = nodeId,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(typed)),
                    },
                };
                session.Write(null, toWrite, out StatusCodeCollection codes, out DiagnosticInfoCollection diags);
                if (codes != null && codes.Count > 0 && StatusCode.IsBad(codes[0]))
                {
                    string t = "写入被服务端拒绝：" + StatusText(codes[0]) + "（" + NodeHint(typed) + "）";
                    CommLog.Write("OPC", "写节点 " + nodeIdText + " = " + valueText + " 失败：" + t);
                    return t;
                }
                return null;
            }
            catch (ServiceResultException ex)
            {
                CommLog.Write("OPC", "写节点 " + nodeIdText + " 失败：" + Describe(ex));
                return "写入失败：" + Describe(ex);
            }
            catch (Exception ex)
            {
                CommLog.Write("OPC", "写节点 " + nodeIdText + " 异常：" + ex.Message);
                return "写入异常：" + ex.Message;
            }
        }

        /// <summary>未连接则尝试重连（带 1 秒退避，避免链路断开时每次调用都阻塞建链）。</summary>
        public string TryReconnect()
        {
            lock (_sync)
            {
                if (IsConnected) return null;
                long now = Environment.TickCount64;
                if (now - _lastReconnectTick < 1000) return "OPC UA 正在重连中（" + Status + "）";
                _lastReconnectTick = now;
                _reconnectFailStreak++;
                CommLog.Write("OPC", "检测到断线，第 " + _reconnectFailStreak + " 次尝试重连");
                return Connect();
            }
        }

        public void Dispose() => Disconnect();

        // ==================== 内部实现 ====================

        private void CloseSession()
        {
            try { _session?.Close(); } catch { }
            try { _session?.Dispose(); } catch { }
            _session = null;
        }

        /// <summary>
        /// 构造客户端 ApplicationConfiguration（不依赖 XML 配置文件）。
        /// SecurityPolicy=None 时不校验服务端证书，但证书存储目录仍要给出（栈内部会用到）。
        /// </summary>
        private ApplicationConfiguration BuildConfig()
        {
            string pki = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VisionToolDemo", "opcua-pki");

            var cfg = new ApplicationConfiguration
            {
                ApplicationName = "VisionToolDemo",
                ApplicationUri = "urn:" + Environment.MachineName + ":VisionToolDemo",
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = "Directory",
                        StorePath = pki,
                        SubjectName = "CN=VisionToolDemo",
                    },
                    TrustedPeerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(pki, "trusted") },
                    TrustedIssuerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(pki, "issuers") },
                    RejectedCertificateStore = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(pki, "rejected") },
                    AutoAcceptUntrustedCertificates = true,
                },
                TransportQuotas = new TransportQuotas
                {
                    OperationTimeout = Math.Max(1000, _timeoutMs),
                    MaxStringLength = 1024 * 1024,
                    MaxByteStringLength = 4 * 1024 * 1024,
                },
                ClientConfiguration = new ClientConfiguration
                {
                    DefaultSessionTimeout = Math.Max(10000, _timeoutMs * 4),
                },
                TraceConfiguration = new TraceConfiguration(),
            };
            cfg.Validate(ApplicationType.Client).GetAwaiter().GetResult();
            cfg.CertificateValidator = new CertificateValidator();
            cfg.CertificateValidator.Update(cfg).GetAwaiter().GetResult();
            return cfg;
        }

        /// <summary>节点标识解析（支持 ns=2;s=通道1.温度 / ns=2;i=1001 / i=85）</summary>
        public static string TryParseNodeId(string text, out NodeId nodeId)
        {
            nodeId = null;
            string t = (text ?? "").Trim();
            if (t.Length == 0) return "节点标识为空（应形如 ns=2;s=通道1.温度 或 ns=2;i=1001）";
            try
            {
                nodeId = NodeId.Parse(t);
                return null;
            }
            catch (Exception ex)
            {
                return "节点标识格式错误（应形如 ns=2;s=通道1.温度 或 ns=2;i=1001）：" + ex.Message;
            }
        }

        /// <summary>把界面输入的文本转换成节点的真实数据类型（OPC UA 不做隐式转换）</summary>
        public static string ConvertToType(string text, object current, out object typed)
        {
            typed = null;
            string t = (text ?? "").Trim();
            if (current == null)
            {
                typed = t;
                return null;
            }

            switch (current)
            {
                case bool:
                    // 接受 1/0、true/false、是/否、开/关，以及 FormatValue 输出的 真/假
                    // （读到"真"再原样写回是产线上常见的"值搬运"，这里必须认）
                    if (t == "1" || t.Equals("true", StringComparison.OrdinalIgnoreCase) || t == "是" || t == "开" || t == "真")
                    { typed = true; return null; }
                    if (t == "0" || t.Equals("false", StringComparison.OrdinalIgnoreCase) || t == "否" || t == "关" || t == "假")
                    { typed = false; return null; }
                    return "应为布尔值（true/false、1/0、是/否、真/假）";
                case sbyte:
                    if (!sbyte.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sb)) return "应为 -128~127 的整数";
                    typed = sb; return null;
                case byte:
                    if (!byte.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b)) return "应为 0~255 的整数";
                    typed = b; return null;
                case short:
                    if (!short.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return "应为 -32768~32767 的整数";
                    typed = s; return null;
                case ushort:
                    if (!ushort.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)) return "应为 0~65535 的整数";
                    typed = us; return null;
                case int:
                    if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return "应为 32 位整数";
                    typed = i; return null;
                case uint:
                    if (!uint.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ui)) return "应为 32 位无符号整数";
                    typed = ui; return null;
                case long:
                    if (!long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return "应为 64 位整数";
                    typed = l; return null;
                case ulong:
                    if (!ulong.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ul)) return "应为 64 位无符号整数";
                    typed = ul; return null;
                case float:
                    if (!float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) return "应为小数（float）";
                    typed = f; return null;
                case double:
                    if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return "应为小数（double）";
                    typed = d; return null;
                case string:
                    typed = text ?? "";
                    return null;
                case DateTime:
                    if (!DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return "应为时间（如 2027-01-01 08:30:00）";
                    typed = dt; return null;
                case NodeId _:
                    typed = current;   // NodeId 类型节点不在这里改写，按原值写回
                    return "该节点是 NodeId 类型，不支持按文本写入";
                default:
                    return "暂不支持写入该数据类型（" + TypeNameOf(current) + "）";
            }
        }

        /// <summary>值转可读文本（布尔显示"真/假"，时间用本地时间）</summary>
        public static string FormatValue(object v)
        {
            if (v == null) return "空";
            switch (v)
            {
                case bool b: return b ? "真" : "假";
                case DateTime dt: return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                case double d: return d.ToString("G", CultureInfo.InvariantCulture);
                case float f: return f.ToString("G", CultureInfo.InvariantCulture);
                case byte[] bytes: return "字节数组(" + bytes.Length + "字节)";
                default: return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
        }

        public static string TypeNameOf(object v) => v switch
        {
            bool => "布尔",
            sbyte => "Int8",
            byte => "Byte",
            short => "Int16",
            ushort => "UInt16",
            int => "Int32",
            uint => "UInt32",
            long => "Int64",
            ulong => "UInt64",
            float => "Float",
            double => "Double",
            string => "字符串",
            DateTime => "时间",
            byte[] => "字节数组",
            _ => v?.GetType().Name ?? "空",
        };

        private static string NodeHint(object typed) => "按 " + TypeNameOf(typed) + " 写入";

        private static string StatusText(StatusCode code)
            => "状态码 " + code.Code.ToString("X8") + "（" + code.ToString().Replace("Bad", "").Replace("Uncertain", "不确定") + "）";

        private static string Describe(ServiceResultException ex)
        {
            string inner = ex.InnerException?.Message;
            string msg = string.IsNullOrWhiteSpace(ex.Message) ? ex.StatusCode.ToString() : ex.Message;
            return string.IsNullOrWhiteSpace(inner) ? msg : msg + "（" + inner + "）";
        }
    }
}

