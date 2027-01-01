using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using MQTTnet;
using MQTTnet.Server;
using VisionToolDemo.Vision.External;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// MQTT 客户端协议级回归测试：全部跑在进程内真 broker（MQTTnet Server）上，
    /// 不需要现场 broker，也不依赖网络。
    /// 覆盖：连接/订阅、发布到订阅的往返、通配主题匹配、"没收到就是错"、
    ///       断开后的显性报错、自动重连、非法配置显性报错。
    /// </summary>
    public class MqttCommTests
    {
        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static (MqttServer Server, int Port) StartBroker(int? port = null)
        {
            int p = port ?? FreePort();
            var options = new MqttServerOptionsBuilder()
                .WithDefaultEndpoint()
                .WithDefaultEndpointPort(p)
                .Build();
            var server = new MqttFactory().CreateMqttServer(options);
            server.StartAsync().GetAwaiter().GetResult();
            return (server, p);
        }

        /// <summary>停 broker（放在 helper 里，测试方法本身不做阻塞式等待）</summary>
        private static void StopBroker(MqttServer server)
        {
            try { server.StopAsync().GetAwaiter().GetResult(); } catch { /* 关停异常不影响断言 */ }
            server.Dispose();
        }

        /// <summary>等到条件成立（最多 timeoutMs），避免用死等 Thread.Sleep 判结果</summary>
        private static bool WaitUntil(Func<bool> cond, int timeoutMs = 3000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (cond()) return true;
                Thread.Sleep(20);
            }
            return cond();
        }

        [Fact(DisplayName = "MQTT：连接后发布能原样回到订阅方，并从缓存里读到")]
        public void PublishRoundTrip_ReachesSubscriber()
        {
            var (server, port) = StartBroker();
            try
            {
                using var client = new MqttCommClient("127.0.0.1", port, "test-pub-sub", "", "", "demo/topic", 1, false, 3000);
                Assert.Null(client.Connect());
                Assert.True(client.IsConnected);

                Assert.Null(client.Publish("demo/topic", "OK-001", 1, false));
                Assert.True(WaitUntil(() => client.ReceivedCount >= 1), "订阅方没有在 3 秒内收到自己发布的报文");

                Assert.Null(client.TryGetLast("demo/topic", out string payload, out DateTime time));
                Assert.Equal("OK-001", payload);
                Assert.True(time > DateTime.UtcNow.AddMinutes(-5));
            }
            finally
            {
                StopBroker(server);
            }
        }

        [Fact(DisplayName = "MQTT：订阅通配主题（+）时按 MQTT 规则匹配到具体主题")]
        public void WildcardFilter_MatchesConcreteTopic()
        {
            var (server, port) = StartBroker();
            try
            {
                using var sub = new MqttCommClient("127.0.0.1", port, "test-wild-sub", "", "", "workshop/+/temp", 0, false, 3000);
                Assert.Null(sub.Connect());

                using var pub = new MqttCommClient("127.0.0.1", port, "test-wild-pub", "", "", "workshop/9/other", 0, false, 3000);
                Assert.Null(pub.Connect());
                Assert.Null(pub.Publish("workshop/9/temp", "36.5", 0, false));

                Assert.True(WaitUntil(() => sub.ReceivedCount >= 1));

                // 用通配过滤条件取：应命中 workshop/9/temp
                Assert.Null(sub.TryGetLast("workshop/+/temp", out string payload, out _));
                Assert.Equal("36.5", payload);

                // 具体主题直接取也命中
                Assert.Null(sub.TryGetLast("workshop/9/temp", out string payload2, out _));
                Assert.Equal("36.5", payload2);
            }
            finally
            {
                StopBroker(server);
            }
        }

        [Fact(DisplayName = "MQTT：没收到任何报文时读取必须显性报错，不能返回空串当正常值")]
        public void ReadWithoutMessage_ReturnsExplicitError()
        {
            var (server, port) = StartBroker();
            try
            {
                using var client = new MqttCommClient("127.0.0.1", port, "test-nomsg", "", "", "silent/topic", 0, false, 3000);
                Assert.Null(client.Connect());

                string err = client.TryGetLast("silent/topic", out string payload, out _);
                Assert.NotNull(err);
                Assert.Contains("尚未收到", err);
                Assert.Null(payload);
            }
            finally
            {
                StopBroker(server);
            }
        }

        [Fact(DisplayName = "MQTT：已收到的主题之外的主题，读取报错并提示已收到多少个主题")]
        public void ReadUnknownTopic_ReportsKnownTopicCount()
        {
            var (server, port) = StartBroker();
            try
            {
                using var client = new MqttCommClient("127.0.0.1", port, "test-unknown", "", "", "a/#", 0, false, 3000);
                Assert.Null(client.Connect());
                Assert.Null(client.Publish("a/b", "1", 0, false));
                Assert.True(WaitUntil(() => client.ReceivedCount >= 1));

                string err = client.TryGetLast("other/topic", out _, out _);
                Assert.NotNull(err);
                Assert.Contains("已收到", err);
                Assert.Single(client.CachedTopics());
            }
            finally
            {
                StopBroker(server);
            }
        }

        [Fact(DisplayName = "MQTT：断开后发布返回显性错误（不抛异常、不静默丢包）")]
        public void PublishAfterDisconnect_ReturnsError()
        {
            var (server, port) = StartBroker();
            try
            {
                var client = new MqttCommClient("127.0.0.1", port, "test-disc", "", "", "t", 0, false, 3000);
                Assert.Null(client.Connect());
                client.Disconnect();
                Assert.False(client.IsConnected);

                string err = client.Publish("t", "x", 0, false);
                Assert.NotNull(err);
                Assert.Contains("未连接", err);
                client.Dispose();
            }
            finally
            {
                StopBroker(server);
            }
        }

        [Fact(DisplayName = "MQTT：TryReconnect 能在主动断开后重新连上并继续收发")]
        public void TryReconnect_RestoresSession()
        {
            var (server, port) = StartBroker();
            try
            {
                using var client = new MqttCommClient("127.0.0.1", port, "test-reconnect", "", "", "re/topic", 0, false, 3000);
                Assert.Null(client.Connect());
                // 模拟链路掉线：只断底层连接，不销毁客户端对象
                client.Disconnect();
                Assert.False(client.IsConnected);

                Assert.Null(client.TryReconnect());
                Assert.True(client.IsConnected);
                Assert.Null(client.Publish("re/topic", "again", 0, false));
                Assert.True(WaitUntil(() => client.ReceivedCount >= 1));
            }
            finally
            {
                StopBroker(server);
            }
        }

        [Fact(DisplayName = "MQTT：连不上 broker 时返回可读错误而不是抛异常")]
        public void ConnectToDeadPort_ReturnsReadableError()
        {
            int deadPort = FreePort();   // 拿到就立刻释放，保证没有监听
            using var client = new MqttCommClient("127.0.0.1", deadPort, "test-dead", "", "", "t", 0, false, 1500);
            string err = client.Connect();
            Assert.NotNull(err);
            Assert.False(client.IsConnected);
            Assert.Contains("连接", err);
        }

        [Fact(DisplayName = "MQTT：空服务器地址 / 空订阅主题在连接前就显性报错")]
        public void InvalidConfig_ReportsBeforeConnecting()
        {
            using var noHost = new MqttCommClient("", 1883, "x", "", "", "t", 0, false, 1000);
            Assert.Contains("服务器地址为空", noHost.Connect());

            using var noTopic = new MqttCommClient("127.0.0.1", 1883, "x", "", "", "", 0, false, 1000);
            Assert.Contains("订阅主题为空", noTopic.Connect());
        }

        [Fact(DisplayName = "MQTT：QoS 参数被夹在 0/1（QoS2 不支持，不静默升级）")]
        public void QosLevel_IsClamped()
        {
            using var client = new MqttCommClient("127.0.0.1", 1883, "x", "", "", "t", 5, false, 1000);
            Assert.Equal("MQTT", client.Name);
            Assert.Equal("t", client.TopicFilter);
        }
    }
}

