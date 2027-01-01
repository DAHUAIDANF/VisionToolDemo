using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// MQTT 客户端（生产用）：连接 / 订阅 / 发布 / 最近一条报文缓存 / 断线重连 / 通信日志。
    ///
    /// 生产口径：
    /// 1) 订阅一个主题过滤器（可含 + / # 通配），收到的报文按"具体主题"缓存最近一条，
    ///    「MQTT读取」算子取的就是这条；缓存不落盘（MQTT 本身不保证历史），未收到就是显性报错；
    /// 2) 失败显性化：方法返回 null=成功、非 null=可读中文错误，同时写 CommLog；
    /// 3) 断线由 CommHub 触发 TryReconnect（1 秒退避），不在后台无脑重连刷日志；
    /// 4) TLS 仅在勾选时启用（生产内网常见明文，勾选需服务端证书链可用）。
    /// </summary>
    public sealed class MqttCommClient : IDisposable, IAutoReconnect
    {
        private readonly string _host;
        private readonly int _port;
        private readonly string _clientId;
        private readonly string _user;
        private readonly string _password;
        private readonly string _topicFilter;
        private readonly int _qos;
        private readonly bool _useTls;
        private readonly int _timeoutMs;

        private readonly object _sync = new();
        private IMqttClient _client;
        private long _lastReconnectTick;
        private int _reconnectFailStreak;
        private long _receivedCount;

        /// <summary>是否处于"我们认定的已连接"状态。
        /// 断开事件只在此时改写 Status：否则连接失败时底层 client 也会抛 Disconnected，
        /// 会把"连接失败：xxx"覆盖成"已断开：UnspecifiedError"，现场看不到真实原因。</summary>
        private bool _expectConnected;

        /// <summary>各主题最近一条报文（key = 具体主题）</summary>
        private readonly ConcurrentDictionary<string, (string Payload, DateTime TimeUtc)> _lastByTopic = new();

        public MqttCommClient(string host, int port, string clientId, string user, string password,
            string topicFilter, int qos, bool useTls, int timeoutMs)
        {
            _host = (host ?? "").Trim();
            _port = port > 0 ? port : 1883;
            _clientId = string.IsNullOrWhiteSpace(clientId)
                ? "VisionToolDemo-" + Environment.MachineName + "-" + Environment.ProcessId
                : clientId.Trim();
            _user = user ?? "";
            _password = password ?? "";
            _topicFilter = (topicFilter ?? "").Trim();
            _qos = Math.Clamp(qos, 0, 1);            // 只支持 QoS0/QoS1：QoS2 在产线采集里没有实际收益，避免误配
            _useTls = useTls;
            _timeoutMs = timeoutMs > 0 ? timeoutMs : 3000;
        }

        /// <summary>协议名</summary>
        public string Name => "MQTT";

        /// <summary>最近状态描述（界面直接显示）</summary>
        public string Status { get; private set; } = "未连接";

        /// <summary>是否已连接</summary>
        public bool IsConnected => _client != null && _client.IsConnected;

        /// <summary>订阅的主题过滤器</summary>
        public string TopicFilter => _topicFilter;

        /// <summary>已收到的报文条数（界面/测试用）</summary>
        public long ReceivedCount => Interlocked.Read(ref _receivedCount);

        /// <summary>连接并订阅主题过滤器；成功返回 null，失败返回可读错误文本</summary>
        public string Connect()
        {
            lock (_sync)
            {
                if (_host.Length == 0)
                {
                    Status = "服务器地址为空";
                    CommLog.Write("MQTT", Status);
                    return Status;
                }
                if (_topicFilter.Length == 0)
                {
                    Status = "订阅主题为空（读取/订阅需要主题，发布可临时指定）";
                    CommLog.Write("MQTT", Status);
                    return Status;
                }

                CloseClient();
                try
                {
                    var factory = new MqttFactory();
                    var client = factory.CreateMqttClient();
                    client.ApplicationMessageReceivedAsync += OnMessageAsync;
                    client.DisconnectedAsync += OnDisconnectedAsync;

                    var builder = new MqttClientOptionsBuilder()
                        .WithTcpServer(_host, _port)
                        .WithClientId(_clientId)
                        .WithCleanSession(true)
                        .WithTimeout(TimeSpan.FromMilliseconds(_timeoutMs));

                    if (!string.IsNullOrEmpty(_user)) builder = builder.WithCredentials(_user, _password);
                    if (_useTls) builder = builder.WithTlsOptions(o => o.UseTls());

                    var options = builder.Build();
                    var result = client.ConnectAsync(options, CancellationToken.None).GetAwaiter().GetResult();
                    if (result.ResultCode != MqttClientConnectResultCode.Success)
                    {
                        Status = "连接被服务端拒绝：" + result.ResultCode;
                        CommLog.Write("MQTT", Status);
                        try { client.Dispose(); } catch { }
                        return Status;
                    }

                    var sub = client.SubscribeAsync(_topicFilter, QosLevel(_qos), CancellationToken.None)
                        .GetAwaiter().GetResult();
                    var bad = sub.Items.FirstOrDefault(x => x.ResultCode != MqttClientSubscribeResultCode.GrantedQoS0
                                                        && x.ResultCode != MqttClientSubscribeResultCode.GrantedQoS1
                                                        && x.ResultCode != MqttClientSubscribeResultCode.GrantedQoS2);
                    if (bad != null)
                    {
                        Status = "订阅失败：" + bad.ResultCode + "（主题 " + _topicFilter + "）";
                        CommLog.Write("MQTT", Status);
                        try { client.DisconnectAsync().GetAwaiter().GetResult(); } catch { }
                        try { client.Dispose(); } catch { }
                        return Status;
                    }

                    _client = client;
                    _expectConnected = true;
                    _reconnectFailStreak = 0;
                    Status = "已连接 " + _host + ":" + _port + "（订阅 " + _topicFilter + "，QoS" + _qos + (_useTls ? "，TLS" : "") + "）";
                    CommLog.Write("MQTT", Status);
                    return null;
                }
                catch (Exception ex)
                {
                    _expectConnected = false;
                    Status = "连接异常：" + Describe(ex);
                    CommLog.Write("MQTT", Status);
                    return Status;
                }
            }
        }

        /// <summary>断开（幂等）</summary>
        public void Disconnect()
        {
            lock (_sync)
            {
                CloseClient();
                Status = "已断开";
            }
        }

        /// <summary>发布一条报文；成功返回 null，失败返回可读错误文本</summary>
        public string Publish(string topic, string payload, int qos, bool retain)
        {
            var client = _client;
            if (client == null || !client.IsConnected) return "MQTT 未连接（先在“采集”页连接 MQTT）";
            string t = (topic ?? "").Trim();
            if (t.Length == 0) return "发布主题为空";

            try
            {
                using var cts = new CancellationTokenSource(_timeoutMs);
                var r = client.PublishStringAsync(t, payload ?? "", QosLevel(qos), retain, cts.Token)
                    .GetAwaiter().GetResult();
                if (r.ReasonCode != MqttClientPublishReasonCode.Success)
                {
                    string e = "发布被拒：" + r.ReasonCode + "（主题 " + t + "）";
                    CommLog.Write("MQTT", e);
                    return e;
                }
                return null;
            }
            catch (OperationCanceledException)
            {
                CommLog.Write("MQTT", "发布超时（" + _timeoutMs + "ms）：" + t);
                return "发布超时（" + _timeoutMs + "ms，主题 " + t + "）";
            }
            catch (Exception ex)
            {
                CommLog.Write("MQTT", "发布异常：" + ex.Message);
                return "发布异常：" + ex.Message;
            }
        }

        /// <summary>
        /// 取主题的最近一条报文。topic 可为空 = 取最近收到的任意一条。
        /// 成功返回 null；未收到过报文返回显性错误（生产里"没数据"不能当 0 处理）。
        /// </summary>
        public string TryGetLast(string topic, out string payload, out DateTime timeUtc)
        {
            payload = null;
            timeUtc = default;
            string t = (topic ?? "").Trim();

            if (_lastByTopic.IsEmpty) return "尚未收到任何报文（检查主题过滤器与对方是否已发布）";

            if (t.Length > 0)
            {
                if (_lastByTopic.TryGetValue(t, out var exact))
                {
                    payload = exact.Payload;
                    timeUtc = exact.TimeUtc;
                    return null;
                }
                // 主题带通配时按 MQTT 规则匹配（如 车间/+/温度 命中 车间/1号线/温度）
                foreach (var kv in _lastByTopic)
                {
                    if (MqttTopicFilterComparer.Compare(kv.Key, t) == MqttTopicFilterCompareResult.IsMatch)
                    {
                        payload = kv.Value.Payload;
                        timeUtc = kv.Value.TimeUtc;
                        return null;
                    }
                }
                return "尚未收到主题 " + t + " 的报文（已收到 " + _lastByTopic.Count + " 个主题）";
            }

            var latest = _lastByTopic.OrderByDescending(kv => kv.Value.TimeUtc).First();
            payload = latest.Value.Payload;
            timeUtc = latest.Value.TimeUtc;
            return null;
        }

        /// <summary>已缓存的主题列表（排障用）</summary>
        public string[] CachedTopics() => _lastByTopic.Keys.OrderBy(k => k).ToArray();

        /// <summary>未连接则尝试重连（1 秒退避）</summary>
        public string TryReconnect()
        {
            lock (_sync)
            {
                if (IsConnected) return null;
                long now = Environment.TickCount64;
                if (now - _lastReconnectTick < 1000) return "MQTT 正在重连中（" + Status + "）";
                _lastReconnectTick = now;
                _reconnectFailStreak++;
                CommLog.Write("MQTT", "检测到断线，第 " + _reconnectFailStreak + " 次尝试重连");
                return Connect();
            }
        }

        public void Dispose() => Disconnect();

        // ==================== 内部实现 ====================

        private static MqttQualityOfServiceLevel QosLevel(int qos)
            => qos >= 1 ? MqttQualityOfServiceLevel.AtLeastOnce : MqttQualityOfServiceLevel.AtMostOnce;

        private void CloseClient()
        {
            _expectConnected = false;
            if (_client == null) return;
            try { _client.DisconnectAsync().GetAwaiter().GetResult(); } catch { }
            try { _client.Dispose(); } catch { }
            _client = null;
        }

        private System.Threading.Tasks.Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e)
        {
            try
            {
                string topic = e.ApplicationMessage.Topic ?? "";
                string payload = e.ApplicationMessage.ConvertPayloadToString() ?? "";
                _lastByTopic[topic] = (payload, DateTime.UtcNow);
                Interlocked.Increment(ref _receivedCount);
            }
            catch (Exception ex)
            {
                CommLog.Write("MQTT", "报文解析失败：" + ex.Message);
            }
            return System.Threading.Tasks.Task.CompletedTask;
        }

        private System.Threading.Tasks.Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs e)
        {
            // 只记录，不在这里自动重连：重连由 CommHub 在下一次读写时触发，避免后台刷日志
            string detail = e.Reason + (e.Exception != null ? "（" + Describe(e.Exception) + "）" : "");
            CommLog.Write("MQTT", "连接断开：" + detail);
            // 只有"本来连着"才把状态改成已断开；连接过程中失败的原因由 Connect 自己写，不能被覆盖
            if (_expectConnected)
            {
                _expectConnected = false;
                Status = "已断开：" + detail;
            }
            return System.Threading.Tasks.Task.CompletedTask;
        }

        /// <summary>把异常压成一句可读中文（含内层原因，现场排障要看得到）</summary>
        private static string Describe(Exception ex)
        {
            if (ex == null) return "未知错误";
            string inner = ex.InnerException?.Message;
            return string.IsNullOrWhiteSpace(inner) ? ex.Message : ex.Message + "（" + inner + "）";
        }

        /// <summary>报文按文本解码（UTF-8），非法字节用替换字符而不是抛异常</summary>
        public static string DecodePayload(byte[] data)
            => data == null ? "" : Encoding.UTF8.GetString(data.Select(b => b).ToArray());
    }
}


