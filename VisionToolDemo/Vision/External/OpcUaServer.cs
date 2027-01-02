using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// OPC UA **服务端**：让上位机 / MES / 别人的 PLC 直接用标准 OPC UA 客户端读走本机结果。
    ///
    /// 为什么需要它（和已有的 OPC UA 客户端是两件事）：
    /// 已有的是"本软件当客户端去读别人的服务器"（OpcUaCommClient）。
    /// 但产线上更常见的是反过来 —— 上位机是 OPC UA 客户端，我们是数据源。
    /// 各家上位机对"读什么"的要求不一致，Modbus 从站只能表达数字寄存器，
    /// 而 OPC UA 能带节点名、类型、时间戳，是 MES 一侧最愿意对接的方式。
    ///
    /// 安全策略：默认 None + 匿名（内网产线常规做法）。要点是"能把值读走"，
    /// 不是给公网做服务；需要加密时在采集页换成加密端点需要另外配证书信任，不在本版范围。
    ///
    /// 节点结构（固定 10 个，名字固定便于上位机一次配好、以后不用改）：
    ///   Objects/VisionToolDemo
    ///     ├ 判定      Int32   1=OK 0=NG
    ///     ├ 结果1..8  Double  测量值/坐标等
    ///     ├ 说明      String  本轮摘要（人看的）
    ///     └ 时间      String  最后一次更新时间
    /// </summary>
    public sealed class OpcUaServer : IDisposable
    {
        public const string NamespaceUri = "urn:VisionToolDemo:Server";

        /// <summary>结果槽位数量（结果1..结果8）</summary>
        public const int SlotCount = 8;

        private readonly int _port;
        private readonly Action<string> _log;
        private VisionServer _server;
        private ApplicationConfiguration _config;
        private readonly Dictionary<string, object> _values = new();
        private readonly object _lock = new();

        public OpcUaServer(int port, Action<string> log = null)
        {
            _port = port > 0 && port <= 65535 ? port : 4841;
            _log = log ?? (_ => { });
            lock (_lock)
            {
                _values["判定"] = 0;
                for (int i = 1; i <= SlotCount; i++) _values["结果" + i] = 0.0;
                _values["说明"] = "";
                _values["时间"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            }
        }

        public int Port => _port;

        public string EndpointUrl => "opc.tcp://0.0.0.0:" + _port;

        public bool Running { get; private set; }

        public string Status { get; private set; } = "未启动";

        /// <summary>最后一次写入时间（现场判断"本机到底有没有在更新数据"）</summary>
        public DateTime LastWriteTime { get; private set; } = DateTime.MinValue;

        /// <summary>
        /// 启动服务端。成功返回 null，失败返回原因（端口被占用、证书创建失败是最常见的两种）。
        /// </summary>
        public string Start()
        {
            if (Running) return null;
            try
            {
                string pki = Path.Combine(AppContext.BaseDirectory, "PKI");
                Directory.CreateDirectory(pki);
                foreach (string sub in new[] { "own", "trusted", "issuers", "rejected" })
                    Directory.CreateDirectory(Path.Combine(pki, sub));

                var config = new ApplicationConfiguration
                {
                    ApplicationName = "VisionToolDemoOPC",
                    ApplicationUri = NamespaceUri,
                    ApplicationType = ApplicationType.Server,
                    ProductUri = "urn:VisionToolDemo",
                    SecurityConfiguration = new SecurityConfiguration
                    {
                        ApplicationCertificate = new CertificateIdentifier
                        {
                            StoreType = CertificateStoreType.Directory,
                            StorePath = Path.Combine(pki, "own"),
                            SubjectName = "CN=VisionToolDemo, O=VisionToolDemo",
                        },
                        TrustedPeerCertificates = new CertificateTrustList
                        {
                            StoreType = CertificateStoreType.Directory,
                            StorePath = Path.Combine(pki, "trusted"),
                        },
                        TrustedIssuerCertificates = new CertificateTrustList
                        {
                            StoreType = CertificateStoreType.Directory,
                            StorePath = Path.Combine(pki, "issuers"),
                        },
                        RejectedCertificateStore = new CertificateTrustList
                        {
                            StoreType = CertificateStoreType.Directory,
                            StorePath = Path.Combine(pki, "rejected"),
                        },
                        AutoAcceptUntrustedCertificates = true,
                        AddAppCertToTrustedStore = true,
                    },
                    TransportConfigurations = new TransportConfigurationCollection(),
                    TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
                    ServerConfiguration = new ServerConfiguration
                    {
                        BaseAddresses = new StringCollection { EndpointUrl },
                        SecurityPolicies = new ServerSecurityPolicyCollection
                        {
                            new ServerSecurityPolicy
                            {
                                SecurityMode = MessageSecurityMode.None,
                                SecurityPolicyUri = SecurityPolicies.None,
                            },
                        },
                        UserTokenPolicies = new UserTokenPolicyCollection
                        {
                            new UserTokenPolicy(UserTokenType.Anonymous),
                        },
                        DiagnosticsEnabled = false,
                        MaxSessionCount = 20,
                        MinSessionTimeout = 10000,
                        MaxSessionTimeout = 3600000,
                    },
                    TraceConfiguration = new TraceConfiguration
                    {
                        TraceMasks = Utils.TraceMasks.Error,
                    },
                };

                config.Validate(ApplicationType.Server).GetAwaiter().GetResult();

                var instance = new ApplicationInstance(config);
                // 自签证书：首次启动生成，之后复用（证书有效期默认 12 个月，长期部署要替换）
                instance.CheckApplicationInstanceCertificate(false, 2048).GetAwaiter().GetResult();

                _config = config;
                _server = new VisionServer(this);
                instance.Start(_server).GetAwaiter().GetResult();

                Running = true;
                Status = "已启动，端点 " + EndpointUrl;
                _log(Status);
                CommLog.Write("OPC服务端", Status);
                return null;
            }
            catch (Exception ex)
            {
                Running = false;
                Status = "启动失败：" + ex.Message;
                CommLog.Write("OPC服务端", Status);
                try { _server?.Dispose(); } catch { }
                _server = null;
                return Status;
            }
        }

        public void Stop()
        {
            Running = false;
            try
            {
                if (_server != null)
                {
                    _server.Stop();
                    _server.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("OPC 服务端停止异常", ex);
            }
            _server = null;
            Status = "已停止";
            CommLog.Write("OPC服务端", Status);
        }

        public void Dispose() => Stop();

        // ---------------------------------------------------------------- 值写入（本机 → 外部可读）

        /// <summary>写一个槽位的值（本机侧）。外部客户端读到的就是这个。</summary>
        public void SetValue(string name, object value)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            lock (_lock) _values[name] = value;
            LastWriteTime = DateTime.Now;
            _server?.Publish(name, value);
        }

        /// <summary>写一次"本轮结果"：判定 + 前 8 个数值 + 说明。现场一条调用把整批结果交出去。</summary>
        public void PublishResult(bool ok, IList<double> values, string note)
        {
            SetValue("判定", ok ? 1 : 0);
            for (int i = 1; i <= SlotCount; i++)
                SetValue("结果" + i, values != null && i - 1 < values.Count ? values[i - 1] : 0.0);
            SetValue("说明", note ?? "");
            SetValue("时间", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        }

        /// <summary>读当前槽位值（诊断/测试用；外部客户端读的是同一份数据）</summary>
        public object GetValue(string name)
        {
            lock (_lock)
                return _values.TryGetValue(name, out object v) ? v : null;
        }

        /// <summary>全部槽位名（建节点用，顺序不保证）</summary>
        public IEnumerable<string> Names
        {
            get { lock (_lock) return _values.Keys.ToArray(); }
        }

        // ---------------------------------------------------------------- 内部 Server / NodeManager

        /// <summary>把服务端栽进 OPC UA 协议栈：只换掉节点管理器，其它（会话/订阅/传输）都用标准实现。</summary>
        private sealed class VisionServer : StandardServer
        {
            private readonly OpcUaServer _owner;
            private VisionNodeManager _nodeManager;
            private readonly object _lock = new();

            public VisionServer(OpcUaServer owner) => _owner = owner;

            public void Publish(string name, object value)
            {
                lock (_lock) _nodeManager?.UpdateValue(name, value);
            }

            protected override MasterNodeManager CreateMasterNodeManager(IServerInternal server, ApplicationConfiguration configuration)
            {
                var manager = new VisionNodeManager(server, configuration, _owner);
                lock (_lock) _nodeManager = manager;
                return new MasterNodeManager(server, configuration, null, new INodeManager[] { manager });
            }

            protected override void OnServerStarted(IServerInternal server)
            {
                base.OnServerStarted(server);
                _owner._log("OPC UA 服务端节点已建立：" + (_owner.Names.Count()));
            }
        }

        /// <summary>
        /// 节点管理器：在 Objects 下建一个 VisionToolDemo 文件夹，挂 10 个变量节点。
        /// 值更新走 <see cref="UpdateValue"/>（改 Value 后 ClearChangeMasks，订阅方能收到变化）。
        /// </summary>
        private sealed class VisionNodeManager : CustomNodeManager2
        {
            private readonly OpcUaServer _owner;
            private readonly Dictionary<string, BaseDataVariableState> _nodes = new();
            private readonly object _lock = new();

            public VisionNodeManager(IServerInternal server, ApplicationConfiguration configuration, OpcUaServer owner)
                : base(server, configuration, NamespaceUri)
            {
                _owner = owner;
                SystemContext.NodeIdFactory = this;
            }

            public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
            {
                lock (Lock)
                {
                    if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out IList<IReference> references))
                        externalReferences[ObjectIds.ObjectsFolder] = references = new List<IReference>();

                    // 手工建文件夹节点（不用 stack 的 CreateFolder 辅助，版本间签名不一致）
                    var root = new FolderState(null)
                    {
                        NodeId = new NodeId("VisionToolDemo", NamespaceIndex),
                        BrowseName = new QualifiedName("VisionToolDemo", NamespaceIndex),
                        DisplayName = new LocalizedText("VisionToolDemo"),
                        TypeDefinitionId = ObjectTypeIds.FolderType,
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        WriteMask = AttributeWriteMask.None,
                        UserWriteMask = AttributeWriteMask.None,
                    };
                    root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                    references.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, root.NodeId));
                    root.EventNotifier = EventNotifiers.None;
                    AddPredefinedNode(SystemContext, root);

                    foreach (string name in _owner.Names)
                    {
                        object value = _owner.GetValue(name);
                        NodeId nodeId = new(name, NamespaceIndex);
                        var node = new BaseDataVariableState(root)
                        {
                            NodeId = nodeId,
                            BrowseName = new QualifiedName(name, NamespaceIndex),
                            DisplayName = new LocalizedText(name),
                            ReferenceTypeId = ReferenceTypeIds.HasComponent,
                            TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                            DataType = DataTypeOf(value),
                            ValueRank = ValueRanks.Scalar,
                            AccessLevel = AccessLevels.CurrentRead,
                            UserAccessLevel = AccessLevels.CurrentRead,
                            Value = value,
                            StatusCode = StatusCodes.Good,
                            Timestamp = DateTime.UtcNow,
                        };
                        node.Historizing = false;
                        root.AddChild(node);
                        AddPredefinedNode(SystemContext, node);
                        lock (_lock) _nodes[name] = node;
                    }
                }
            }

            private static NodeId DataTypeOf(object value) => value switch
            {
                int => DataTypeIds.Int32,
                long => DataTypeIds.Int64,
                double or float => DataTypeIds.Double,
                bool => DataTypeIds.Boolean,
                _ => DataTypeIds.String,
            };

            /// <summary>更新某个槽位的值（外部订阅者会收到变化通知）</summary>
            public void UpdateValue(string name, object value)
            {
                BaseDataVariableState node;
                lock (_lock) _nodes.TryGetValue(name, out node);
                if (node == null) return;
                lock (Lock)
                {
                    node.Value = value;
                    node.Timestamp = DateTime.UtcNow;
                    node.ClearChangeMasks(SystemContext, false);
                }
            }
        }
    }
}
