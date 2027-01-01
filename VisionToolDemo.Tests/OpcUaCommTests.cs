using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using VisionToolDemo.Vision.External;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>测试用最小 OPC UA 节点管理器：暴露两个变量（Int32 与 String），读写都走真实服务端逻辑</summary>
    public class MiniNodeManager : CustomNodeManager2
    {
        public const string NsUri = "http://visiontooldemo/moq";

        public MiniNodeManager(IServerInternal server, ApplicationConfiguration configuration)
            : base(server, configuration, NsUri) { }

        /// <summary>本节点管理器实际拿到的命名空间索引（创建地址空间时才确定）</summary>
        public ushort NsIndex { get; private set; } = 2;

        public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            lock (Lock)
            {
                NsIndex = NamespaceIndex;

                var root = new FolderState(null)
                {
                    NodeId = new NodeId("Mini", NamespaceIndex),
                    BrowseName = new QualifiedName("Mini", NamespaceIndex),
                    DisplayName = "Mini",
                    TypeDefinitionId = ObjectTypeIds.FolderType,
                    EventNotifier = 0,
                };
                root.ReferenceTypeId = ReferenceTypeIds.Organizes;
                if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out var refs))
                {
                    refs = new List<IReference>();
                    externalReferences[ObjectIds.ObjectsFolder] = refs;
                }
                refs.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, root.NodeId));
                root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                AddPredefinedNode(SystemContext, root);

                var v1 = Variable(root, "Value", DataTypeIds.Int32, 1234);
                var v2 = Variable(root, "Text", DataTypeIds.String, "初始文本");
                var v3 = Variable(root, "Flag", DataTypeIds.Boolean, true);
                root.AddChild(v1);
                root.AddChild(v2);
                root.AddChild(v3);
                AddPredefinedNode(SystemContext, v1);
                AddPredefinedNode(SystemContext, v2);
                AddPredefinedNode(SystemContext, v3);
                AddPredefinedNode(SystemContext, root);
            }
        }

        private BaseDataVariableState Variable(NodeState parent, string name, NodeId dataType, object value)
            => new BaseDataVariableState(parent)
            {
                NodeId = new NodeId("Mini." + name, NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = name,
                DataType = dataType,
                ValueRank = ValueRanks.Scalar,
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Value = value,
                StatusCode = StatusCodes.Good,
                Timestamp = DateTime.UtcNow,
            };
    }

    /// <summary>测试用最小 OPC UA 服务端（真实会话、真实地址空间）</summary>
    public class MiniOpcServer : StandardServer
    {
        public MiniNodeManager Manager { get; private set; }

        protected override MasterNodeManager CreateMasterNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        {
            Manager = new MiniNodeManager(server, configuration);
            return new MasterNodeManager(server, configuration, null, Manager);
        }
    }

    /// <summary>
    /// 进程内 OPC UA 服务端夹具：给整类测试共用一台真服务端，
    /// 证书/应用实例都在临时目录，不污染用户环境。
    /// </summary>
    public sealed class OpcServerFixture : IDisposable
    {
        private readonly MiniOpcServer _server;
        private readonly string _pki;

        public int Port { get; }
        public string Url { get; }
        public string ValueNode { get; private set; } = "ns=2;s=Mini.Value";
        public string TextNode { get; private set; } = "ns=2;s=Mini.Text";
        public string FlagNode { get; private set; } = "ns=2;s=Mini.Flag";

        public OpcServerFixture()
        {
            Port = FreePort();
            Url = "opc.tcp://127.0.0.1:" + Port;
            _pki = Path.Combine(Path.GetTempPath(), "vtd-opc-pki-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            _server = new MiniOpcServer();
            Start();
        }

        private void Start()
        {
            var cfg = new ApplicationConfiguration
            {
                ApplicationName = "VtdTestOpcServer",
                ApplicationUri = "urn:localhost:VtdTestOpcServer",
                ApplicationType = ApplicationType.Server,
                ServerConfiguration = new ServerConfiguration
                {
                    BaseAddresses = new StringCollection { Url },
                    SecurityPolicies = new ServerSecurityPolicyCollection
                    {
                        new ServerSecurityPolicy
                        {
                            SecurityMode = MessageSecurityMode.None,
                            SecurityPolicyUri = SecurityPolicies.None,
                        },
                    },
                    UserTokenPolicies = new UserTokenPolicyCollection { new UserTokenPolicy(UserTokenType.Anonymous) },
                    DiagnosticsEnabled = false,
                    MaxSessionCount = 20,
                    MinSessionTimeout = 10000,
                    MaxSessionTimeout = 120000,
                    MaxBrowseContinuationPoints = 10,
                    MaxQueryContinuationPoints = 10,
                    MaxHistoryContinuationPoints = 10,
                },
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = "Directory",
                        StorePath = _pki,
                        SubjectName = "CN=VtdTestOpcServer",
                    },
                    TrustedPeerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(_pki, "trusted") },
                    TrustedIssuerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(_pki, "issuers") },
                    RejectedCertificateStore = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(_pki, "rejected") },
                    AutoAcceptUntrustedCertificates = true,
                    AddAppCertToTrustedStore = true,
                },
                TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
                TraceConfiguration = new TraceConfiguration(),
            };
            cfg.Validate(ApplicationType.Server).GetAwaiter().GetResult();

            var app = new ApplicationInstance
            {
                ApplicationName = "VtdTestOpcServer",
                ApplicationType = ApplicationType.Server,
                ApplicationConfiguration = cfg,
            };
            // 服务端必须有实例证书（哪怕端点用 None），否则 Start 直接抛
            app.CheckApplicationInstanceCertificate(true, 0).GetAwaiter().GetResult();
            _server.Start(cfg);

            ushort ns = _server.Manager?.NsIndex ?? 2;
            ValueNode = "ns=" + ns + ";s=Mini.Value";
            TextNode = "ns=" + ns + ";s=Mini.Text";
            FlagNode = "ns=" + ns + ";s=Mini.Flag";
        }

        public static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int p = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return p;
        }

        public void Dispose()
        {
            try { _server.Stop(); } catch { }
        }
    }

    /// <summary>
    /// OPC UA 客户端协议级回归测试：跑在进程内真服务端上，验证会话、读、写、
    /// 类型不匹配、节点不存在、地址非法、断线重连等真实行为。
    /// </summary>
    public class OpcUaCommTests : IClassFixture<OpcServerFixture>
    {
        private readonly OpcServerFixture _fx;

        public OpcUaCommTests(OpcServerFixture fx) => _fx = fx;

        private OpcUaCommClient NewClient() => new(_fx.Url, "", "", 5000);

        [Fact(DisplayName = "OPC UA：能连上真服务端并读到 Int32 节点值")]
        public void ConnectAndRead_ReturnsValue()
        {
            using var client = NewClient();
            Assert.Null(client.Connect());
            Assert.True(client.IsConnected);

            Assert.Null(client.ReadNode(_fx.ValueNode, out string value, out string type));
            Assert.Equal("1234", value);
            Assert.Equal("Int32", type);
        }

        [Fact(DisplayName = "OPC UA：写入按节点真实类型转换，写后能读回")]
        public void Write_ThenReadBack()
        {
            using var client = NewClient();
            Assert.Null(client.Connect());

            Assert.Null(client.WriteNode(_fx.ValueNode, "4321"));
            Assert.Null(client.ReadNode(_fx.ValueNode, out string back, out _));
            Assert.Equal("4321", back);

            // 写回初值，避免影响同类其他用例
            Assert.Null(client.WriteNode(_fx.ValueNode, "1234"));
        }

        [Fact(DisplayName = "OPC UA：字符串节点读写往返")]
        public void StringNode_RoundTrip()
        {
            using var client = NewClient();
            Assert.Null(client.Connect());

            Assert.Null(client.WriteNode(_fx.TextNode, "视觉检测 OK"));
            Assert.Null(client.ReadNode(_fx.TextNode, out string back, out string type));
            Assert.Equal("视觉检测 OK", back);
            Assert.Equal("字符串", type);

            Assert.Null(client.WriteNode(_fx.TextNode, "初始文本"));
        }

        [Fact(DisplayName = "OPC UA：布尔节点用 真/假 写入也能被接受（读到真再写回不报错）")]
        public void BoolNode_AcceptsChineseTrueFalse()
        {
            using var client = NewClient();
            Assert.Null(client.Connect());

            Assert.Null(client.ReadNode(_fx.FlagNode, out string before, out string type));
            Assert.Equal("真", before);
            Assert.Equal("布尔", type);

            Assert.Null(client.WriteNode(_fx.FlagNode, "假"));
            Assert.Null(client.ReadNode(_fx.FlagNode, out string after, out _));
            Assert.Equal("假", after);

            // 把读到的文本原样写回（产线上"值搬运"最常见的用法）
            Assert.Null(client.WriteNode(_fx.FlagNode, after));
        }

        [Fact(DisplayName = "OPC UA：值类型与节点不符时给出中文类型提示（不让服务端只回一个状态码）")]
        public void WriteWrongType_ReportsExpectedType()
        {
            using var client = NewClient();
            Assert.Null(client.Connect());

            string err = client.WriteNode(_fx.ValueNode, "abc");
            Assert.NotNull(err);
            Assert.Contains("应为 32 位整数", err);
        }

        [Fact(DisplayName = "OPC UA：节点标识格式错误在本地就被指出")]
        public void MalformedNodeId_ReportsBeforeNetwork()
        {
            using var client = NewClient();
            Assert.Null(client.Connect());

            string err = client.ReadNode("这不是节点", out _, out _);
            Assert.NotNull(err);
            Assert.Contains("格式错误", err);

            string err2 = client.WriteNode("", "1");
            Assert.NotNull(err2);
            Assert.Contains("节点标识为空", err2);
        }

        [Fact(DisplayName = "OPC UA：读不存在的节点返回读取失败（不静默返回空值）")]
        public void ReadMissingNode_ReturnsFailure()
        {
            using var client = NewClient();
            Assert.Null(client.Connect());

            string err = client.ReadNode("ns=2;s=No.Such.Node", out string value, out _);
            Assert.NotNull(err);
            Assert.Contains("读取失败", err);
            Assert.Null(value);
        }

        [Fact(DisplayName = "OPC UA：未连接时读写都返回显性错误")]
        public void NotConnected_ReturnsError()
        {
            using var client = NewClient();
            Assert.False(client.IsConnected);

            string err = client.ReadNode(_fx.ValueNode, out _, out _);
            Assert.Contains("未连接", err);
            Assert.Contains("未连接", client.WriteNode(_fx.ValueNode, "1"));
        }

        [Fact(DisplayName = "OPC UA：端点地址不是 opc.tcp:// 时连接前就报错")]
        public void InvalidUrl_ReportsBeforeConnecting()
        {
            using var client = new OpcUaCommClient("http://127.0.0.1:4840", "", "", 2000);
            string err = client.Connect();
            Assert.NotNull(err);
            Assert.Contains("opc.tcp://", err);

            using var client2 = new OpcUaCommClient("", "", "", 2000);
            Assert.Contains("端点地址为空", client2.Connect());
        }

        [Fact(DisplayName = "OPC UA：服务端不在线时返回可读错误而不是抛异常")]
        public void ConnectToDeadPort_ReturnsReadableError()
        {
            int deadPort = OpcServerFixture.FreePort();
            using var client = new OpcUaCommClient("opc.tcp://127.0.0.1:" + deadPort, "", "", 1500);
            string err = client.Connect();
            Assert.NotNull(err);
            Assert.Contains("连接", err);
            Assert.False(client.IsConnected);
        }

        [Fact(DisplayName = "OPC UA：断开后 TryReconnect 能重新建立会话")]
        public void TryReconnect_AfterDisconnect()
        {
            using var client = NewClient();
            Assert.Null(client.Connect());
            client.Disconnect();
            Assert.False(client.IsConnected);

            Assert.Null(client.TryReconnect());
            Assert.True(client.IsConnected);
            Assert.Null(client.ReadNode(_fx.ValueNode, out string v, out _));
            Assert.Equal("1234", v);
        }

        [Fact(DisplayName = "OPC UA：节点标识解析支持 s= 与 i= 两种写法")]
        public void ParseNodeId_SupportsStringAndNumeric()
        {
            Assert.Null(OpcUaCommClient.TryParseNodeId("ns=2;s=通道1.温度", out NodeId a));
            Assert.Equal(2, a.NamespaceIndex);
            Assert.IsType<string>(a.Identifier);

            Assert.Null(OpcUaCommClient.TryParseNodeId("ns=2;i=1001", out NodeId b));
            Assert.Equal(2, b.NamespaceIndex);
            Assert.IsType<uint>(b.Identifier);

            Assert.NotNull(OpcUaCommClient.TryParseNodeId("   ", out _));
        }

        [Fact(DisplayName = "OPC UA：文本值转换覆盖常用类型，类型不符时给中文提示")]
        public void ConvertToType_CoversCommonTypes()
        {
            Assert.Null(OpcUaCommClient.ConvertToType("42", 0, out object i));
            Assert.IsType<int>(i);
            Assert.Equal(42, i);

            Assert.Null(OpcUaCommClient.ConvertToType("3.5", 0.0, out object d));
            Assert.IsType<double>(d);

            Assert.Null(OpcUaCommClient.ConvertToType("真", true, out object b));
            Assert.Equal(true, b);

            Assert.Null(OpcUaCommClient.ConvertToType("关", false, out object b2));
            Assert.Equal(false, b2);

            Assert.Contains("0~255", OpcUaCommClient.ConvertToType("300", (byte)1, out _));
            Assert.Contains("32 位整数", OpcUaCommClient.ConvertToType("1.5", 1, out _));
            Assert.Contains("小数", OpcUaCommClient.ConvertToType("x", 1.0, out _));
        }

        [Fact(DisplayName = "OPC UA：布尔/时间等值的中文可读格式化")]
        public void FormatValue_IsReadable()
        {
            Assert.Equal("真", OpcUaCommClient.FormatValue(true));
            Assert.Equal("假", OpcUaCommClient.FormatValue(false));
            Assert.Equal("12.5", OpcUaCommClient.FormatValue(12.5));
            Assert.Equal("空", OpcUaCommClient.FormatValue(null));
        }

        [Fact(DisplayName = "OPC UA：写后读回比对把 1 与 1.0 / 真 与 true 视为同一值")]
        public void Normalize_TreatsEquivalentTextsAsEqual()
        {
            Assert.Equal(OpcWriteTask.Normalize("1"), OpcWriteTask.Normalize("1.0"));
            Assert.Equal(OpcWriteTask.Normalize("真"), OpcWriteTask.Normalize("true"));
            Assert.Equal(OpcWriteTask.Normalize("假"), OpcWriteTask.Normalize("False"));
            Assert.NotEqual(OpcWriteTask.Normalize("1"), OpcWriteTask.Normalize("2"));
        }
    }
}


