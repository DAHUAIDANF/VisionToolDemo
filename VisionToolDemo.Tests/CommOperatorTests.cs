using System;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;
using VisionToolDemo.Vision.Tasks;
using VisionToolDemo.Wpf;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// OPC UA / MQTT 算子的"生产失败语义"回归测试：
    /// 未连接时必须让本步失败（抛异常并把原因写进摘要），不能静默写个假值继续往下游算；
    /// 干跑模式不碰设备；算子注册与节点库分组正确。
    ///
    /// 这些用例会读写 CommHub 的进程级静态字段，必须挂在串行集合里（见 AutomationGlobals）。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class CommOperatorTests : IDisposable
    {
        private static Mat Sample() => new Mat(16, 16, MatType.CV_8UC3, Scalar.All(0));

        /// <summary>切到"通信真实执行"作用域（<c>CommHub.CommDryRun=false</c>）</summary>
        private static RealExecution Real() => new RealExecution();

        private sealed class RealExecution : IDisposable
        {
            private readonly bool _old = CommHub.CommDryRun;
            public RealExecution() { CommHub.CommDryRun = false; }
            public void Dispose() { CommHub.CommDryRun = _old; }
        }

        private sealed class CommDryScope : IDisposable
        {
            private readonly bool _old = CommHub.CommDryRun;
            public CommDryScope(bool dry) { CommHub.CommDryRun = dry; }
            public void Dispose() { CommHub.CommDryRun = _old; }
        }

        private static void ClearHub()
        {
            lock (CommHub.Sync)
            {
                CommHub.Mqtt = null;
                CommHub.Opc = null;
            }
        }

        [Fact(DisplayName = "算子：MQTT/OPC 四个算子都已注册，且归到「采集」分组")]
        public void Operators_AreRegisteredAndClassified()
        {
            var names = VisionTaskRegistry.GetAllTaskNames();
            Assert.Contains("MQTT发布", names);
            Assert.Contains("MQTT读取", names);
            Assert.Contains("OPC读取", names);
            Assert.Contains("OPC写入", names);

            foreach (var n in new[] { "MQTT发布", "MQTT读取", "OPC读取", "OPC写入" })
            {
                Assert.Equal("采集", NodeCatalog.Classify(n));
                // 必须出现在视觉流水线的算子下拉里（不是自动化专用算子）
                Assert.Contains(n, VisionTaskRegistry.GetVisionToolNames());
                Assert.False(VisionTaskRegistry.IsAutomationOnly(n));
            }
        }

        [Fact(DisplayName = "算子：所有参数都是中文名并带提示")]
        public void OperatorParams_AreChineseWithTip()
        {
            foreach (var n in new[] { "MQTT发布", "MQTT读取", "OPC读取", "OPC写入" })
            {
                var task = VisionTaskRegistry.CreateTask(n);
                var descs = task.ParamDescriptions;
                Assert.NotNull(descs);
                Assert.NotEmpty(descs);
                foreach (var d in descs)
                {
                    Assert.False(string.IsNullOrWhiteSpace(d.ParamName), n + " 有空参数名");
                    Assert.False(string.IsNullOrWhiteSpace(d.Tip), n + " 参数「" + d.ParamName + "」缺提示");
                    // 参数名必须是中文（允许数字与标点，但不允许以英文单词为主）
                    Assert.Matches("[\\u4e00-\\u9fa5]", d.ParamName);
                }
            }
        }

        [Fact(DisplayName = "算子：MQTT 未连接时发布必须抛异常（不许静默继续）")]
        public void MqttPublish_WithoutConnection_Throws()
        {
            ClearHub();
            using var real = Real();
            using var img = Sample();
            var task = new MqttPublishTask { NodeStringProvider = slot => slot == 0 ? "vision/line1/result" : "OK" };

            var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(img, new[] { 0, 0 }));
            Assert.Contains("MQTT", ex.Message);
            Assert.Contains("未连接", ex.Message);
            Assert.Contains("失败", task.LastSummary);
        }

        [Fact(DisplayName = "算子：MQTT 发布主题为空时本地就报错（不靠 broker 拒）")]
        public void MqttPublish_EmptyTopic_FailsLocally()
        {
            ClearHub();
            using var real = Real();
            using var img = Sample();
            var task = new MqttPublishTask { NodeStringProvider = slot => "" };

            var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(img, new[] { 0, 0 }));
            Assert.Contains("主题为空", ex.Message);
        }

        [Fact(DisplayName = "算子：MQTT 读取未连接时抛异常，不留空值给下游")]
        public void MqttRead_WithoutConnection_Throws()
        {
            ClearHub();
            using var real = Real();
            using var img = Sample();
            var task = new MqttReadTask { NodeStringProvider = slot => slot == 0 ? "vision/line1/data" : "MQTT结果" };

            var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(img, new[] { 200 }));
            Assert.Contains("未连接", ex.Message);
        }

        [Fact(DisplayName = "算子：OPC 读取未连接时抛异常")]
        public void OpcRead_WithoutConnection_Throws()
        {
            ClearHub();
            using var real = Real();
            using var img = Sample();
            var task = new OpcReadTask { NodeStringProvider = slot => slot == 0 ? "ns=2;s=通道1.温度" : "OPC结果" };

            var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(img, new[] { 0 }));
            Assert.Contains("未连接", ex.Message);
        }

        [Fact(DisplayName = "算子：OPC 读取节点为空时本地就报错")]
        public void OpcRead_EmptyNode_FailsLocally()
        {
            ClearHub();
            using var real = Real();
            using var img = Sample();
            var task = new OpcReadTask { NodeStringProvider = slot => "" };

            var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(img, new[] { 0 }));
            Assert.Contains("节点标识为空", ex.Message);
        }

        [Fact(DisplayName = "算子：OPC 写入未连接时抛异常（不会出现“写成功”的假 OK）")]
        public void OpcWrite_WithoutConnection_Throws()
        {
            ClearHub();
            using var real = Real();
            using var img = Sample();
            var task = new OpcWriteTask { NodeStringProvider = slot => slot == 0 ? "ns=2;s=通道1.设定值" : "36.5" };

            var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(img, new[] { 1 }));
            Assert.Contains("未连接", ex.Message);
            Assert.Contains("失败", task.LastSummary);
        }

        [Fact(DisplayName = "算子：视觉页默认状态必须真发真写（不能被自动化的干跑开关吃掉）")]
        public void VisionPageDefaults_ActuallySendAndWrite()
        {
            // 视觉页从不碰 AutomationContext.DryRun（默认 true，管的是鼠标键盘），
            // 通信算子若跟着它走就会"链 OK 但一条报文没发"——这是产线上最危险的假成功。
            ClearHub();
            bool oldAuto = AutomationContext.DryRun;
            AutomationContext.DryRun = true;      // 保持视觉页的真实默认值
            using var commDry = new CommDryScope(false);
            try
            {
                using var img = Sample();
                var publish = new MqttPublishTask { NodeStringProvider = slot => slot == 0 ? "t/1" : "x" };
                var opcWrite = new OpcWriteTask { NodeStringProvider = slot => slot == 0 ? "ns=2;s=a" : "1" };

                // 没连设备 → 必须显性失败，而不是"干跑，静默 OK"
                Assert.Throws<InvalidOperationException>(() => publish.Execute(img, new[] { 1, 0 }));
                Assert.Throws<InvalidOperationException>(() => opcWrite.Execute(img, new[] { 1 }));
                Assert.Contains("未连接", publish.LastSummary);
                Assert.Contains("未连接", opcWrite.LastSummary);
            }
            finally
            {
                AutomationContext.DryRun = oldAuto;
            }
        }

        [Fact(DisplayName = "算子：通信干跑模式下四个算子都不碰设备、也不抛异常")]
        public void DryRun_DoesNotTouchDevices()
        {
            ClearHub();
            using var commDry = new CommDryScope(true);
            try
            {
                using var img = Sample();
                var publish = new MqttPublishTask { NodeStringProvider = slot => slot == 0 ? "t" : "x" };
                var read = new MqttReadTask { NodeStringProvider = slot => "t" };
                var opcRead = new OpcReadTask { NodeStringProvider = slot => slot == 0 ? "ns=2;s=a" : "v" };
                var opcWrite = new OpcWriteTask { NodeStringProvider = slot => slot == 0 ? "ns=2;s=a" : "1" };

                using var m1 = publish.Execute(img, new[] { 1, 0 });
                using var m2 = read.Execute(img, new[] { 500 });
                using var m3 = opcRead.Execute(img, new[] { 0 });
                using var m4 = opcWrite.Execute(img, new[] { 1 });

                Assert.Contains("干跑", publish.LastSummary);
                Assert.Contains("干跑", read.LastSummary);
                Assert.Contains("干跑", opcRead.LastSummary);
                Assert.Contains("干跑", opcWrite.LastSummary);
            }
            finally
            {
                // 作用域结束时恢复
            }
        }

        [Fact(DisplayName = "采集配置：MQTT/OPC 字段能存能读，且 create 出来的客户端参数正确")]
        public void CaptureConfig_MqttAndOpc_RoundTrip()
        {
            var cfg = new CaptureConfig
            {
                MqttHost = "192.168.1.20",
                MqttPort = 1884,
                MqttTopic = "line/+/result",
                MqttQos = 1,
                MqttTls = true,
                OpcUrl = "opc.tcp://192.168.1.30:4840",
                OpcNode = "ns=3;s=DB1.Value",
                TimeoutMs = 2000,
            };

            // 走 JSON 序列化往返（与落盘同一套 Newtonsoft 配置）
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(cfg);
            var back = Newtonsoft.Json.JsonConvert.DeserializeObject<CaptureConfig>(json);

            Assert.Equal("192.168.1.20", back.MqttHost);
            Assert.Equal(1884, back.MqttPort);
            Assert.Equal("line/+/result", back.MqttTopic);
            Assert.Equal(1, back.MqttQos);
            Assert.True(back.MqttTls);
            Assert.Equal("opc.tcp://192.168.1.30:4840", back.OpcUrl);
            Assert.Equal("ns=3;s=DB1.Value", back.OpcNode);

            using var mqtt = back.CreateMqtt();
            Assert.Equal("MQTT", mqtt.Name);
            Assert.Equal("line/+/result", mqtt.TopicFilter);

            using var opc = back.CreateOpc();
            Assert.Equal("OPC UA", opc.Name);
            Assert.Equal("opc.tcp://192.168.1.30:4840", opc.EndpointUrl);
        }

        // ================================================================ 工作流节点

        private static readonly AutoNodeKind[] CommKinds =
        [
            AutoNodeKind.OpcRead, AutoNodeKind.OpcWrite, AutoNodeKind.MqttRead, AutoNodeKind.MqttPublish,
        ];

        private static readonly string[] CommKindTitles = ["OPC读取", "OPC写入", "MQTT读取", "MQTT发布"];

        [Fact(DisplayName = "工作流：OPC/MQTT 四种节点已进节点库「采集」分组，标题与算子一一对应")]
        public void WorkflowKinds_AreInCatalogAndMapToOperators()
        {
            for (int i = 0; i < CommKinds.Length; i++)
            {
                var kind = CommKinds[i];
                string title = CommKindTitles[i];

                Assert.Equal(title, AutoNodeInfo.Title(kind));
                Assert.Equal(title, AutoNodeInfo.TaskName(kind));
                Assert.NotNull(VisionTaskRegistry.GetTask(title));

                var item = NodeCatalog.All.FirstOrDefault(c => c.Kind == kind);
                Assert.True(item != null, title + " 没进节点库：工作流页左栏里找不到它");
                Assert.Equal("采集", item!.Category);
                Assert.Equal(title, item.Title);
                Assert.False(string.IsNullOrWhiteSpace(item.Sub), title + " 缺少一句话说明");
            }
        }

        [Fact(DisplayName = "工作流：OPC/MQTT 节点的字符串槽与参数默认值齐全（参数名全中文并带提示）")]
        public void WorkflowKinds_HaveSlotsAndParams()
        {
            foreach (var kind in CommKinds)
            {
                var slots = AutoNodeInfo.StringSlots(kind);
                Assert.True(slots.Length >= 2, AutoNodeInfo.Title(kind) + " 至少要两个槽：地址/主题 + 变量名");
                foreach (var s in slots)
                {
                    Assert.Matches("[\u4e00-\u9fa5]", s.Name);
                    Assert.False(string.IsNullOrWhiteSpace(s.Tip), s.Name + " 缺提示");
                }

                // 参数定义来自对应算子，默认值与定义等长（新建节点就能直接跑）
                var node = new AutoNode { Id = 1, Kind = kind };
                var defs = AutoNodeInfo.Params(node);
                Assert.NotNull(defs);
                Assert.Equal(defs!.Length, AutoNodeInfo.DefaultParams(node).Length);
                foreach (var d in defs)
                {
                    Assert.Matches("[\u4e00-\u9fa5]", d.ParamName);
                    Assert.False(string.IsNullOrWhiteSpace(d.Tip));
                }
            }
        }

        [Fact(DisplayName = "工作流：OPC/MQTT 节点存盘再读回，种类/参数/节点标识/主题都不丢")]
        public void WorkflowKinds_SurviveGraphRoundTrip()
        {
            var g = new AutomationGraph();
            var start = g.Add(AutoNodeKind.Start, 0, 0);
            var opcRead = g.Add(AutoNodeKind.OpcRead, 200, 0);
            var opcWrite = g.Add(AutoNodeKind.OpcWrite, 400, 0);
            var mqttPublish = g.Add(AutoNodeKind.MqttPublish, 600, 0);
            var mqttRead = g.Add(AutoNodeKind.MqttRead, 800, 0);

            opcRead.Params = new[] { 1 };                       // 值加类型
            opcWrite.Params = new[] { 1 };                      // 写后读回校验
            mqttPublish.Params = new[] { 1, 0 };                // QoS1，不保留
            mqttRead.Params = new[] { 1500 };

            g.SetNodeString(opcRead.Id, 0, "ns=2;s=通道1.温度");
            g.SetNodeString(opcRead.Id, 1, "温度");
            g.SetNodeString(opcWrite.Id, 0, "ns=2;s=通道1.设定值");
            g.SetNodeString(opcWrite.Id, 1, "{温度}");
            g.SetNodeString(mqttPublish.Id, 0, "vision/line1/result");
            g.SetNodeString(mqttPublish.Id, 1, "{\"结果\":\"{总判定}\"}");
            g.SetNodeString(mqttRead.Id, 0, "vision/line1/command");
            g.SetNodeString(mqttRead.Id, 1, "上位指令");

            start.NextId = opcRead.Id;

            string json = AutomationGraphIO.Export(g);
            var back = new AutomationGraph();
            AutomationGraphIO.Import(back, json);

            Assert.Equal(5, back.Nodes.Count);
            Assert.Equal(AutoNodeKind.OpcRead, back.Nodes.First(n => n.Kind == AutoNodeKind.OpcRead).Kind);
            Assert.Equal("OPC读取", AutoNodeInfo.Title(back.Nodes.First(n => n.Kind == AutoNodeKind.OpcRead).Kind));

            var r2 = back.Nodes.First(n => n.Kind == AutoNodeKind.OpcRead);
            Assert.Equal("ns=2;s=通道1.温度", back.GetNodeString(r2.Id, 0));
            Assert.Equal("温度", back.GetNodeString(r2.Id, 1));
            Assert.Equal(1, r2.Params[0]);

            var p2 = back.Nodes.First(n => n.Kind == AutoNodeKind.MqttPublish);
            Assert.Equal("vision/line1/result", back.GetNodeString(p2.Id, 0));
            Assert.Equal("{\"结果\":\"{总判定}\"}", back.GetNodeString(p2.Id, 1));
            Assert.Equal(1, p2.Params[0]);

            var mr = back.Nodes.First(n => n.Kind == AutoNodeKind.MqttRead);
            Assert.Equal(1500, mr.Params[0]);
            Assert.Equal("vision/line1/command", back.GetNodeString(mr.Id, 0));

            var ow = back.Nodes.First(n => n.Kind == AutoNodeKind.OpcWrite);
            Assert.Equal("ns=2;s=通道1.设定值", back.GetNodeString(ow.Id, 0));
            Assert.Equal("{温度}", back.GetNodeString(ow.Id, 1));
        }
    
        /// <summary>用例结束复位干跑开关：它是进程级静态，只开不关会污染同集合里的后续类
        /// （典型表现：标定不写变换文件、批量续跑判为失败，单独跑这些用例却是好的）。</summary>
        public void Dispose()
        {
            AutomationContext.DryRun = false;
            AutomationContext.BeginRound();
        }
}
}


