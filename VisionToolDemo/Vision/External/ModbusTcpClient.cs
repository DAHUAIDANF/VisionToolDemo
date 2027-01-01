using System;
using System.Net.Sockets;
using System.Threading;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// Modbus TCP 客户端（零依赖，纯 Socket 实现）：
    /// 功能码 01 读线圈 / 03 读保持寄存器 / 05 写单线圈 / 06 写单寄存器。
    /// MBAP 报文头：事务号(2) + 协议号(2=0) + 长度(2) + 单元ID(1)，其后是 PDU（功能码 + 数据）。
    ///
    /// 生产要点（本文件负责）：
    /// 1) 响应按 PDU 解析（PDU[0]=功能码），读数量严格等于请求数量，写校验回显；
    /// 2) 收发都带超时（SendTimeout/ReceiveTimeout），对端不收包不会永久挂住线程；
    /// 3) 任何通信异常立即断开并把 IsConnected 置 false，由 CommHub/上层触发自动重连。
    /// </summary>
    public sealed class ModbusTcpClient : IPlcClient, IAutoReconnect
    {
        private readonly string _ip;
        private readonly int _port;
        private readonly byte _unit;
        private TcpClient _tcp;
        private readonly object _lock = new();
        private ushort _txId = 1;
        private bool _alive;

        /// <summary>上次自动重连失败的时刻（仅失败限速，成功后清零）</summary>
        private long _lastReconnectFailTick;
        private const int ReconnectMinIntervalMs = 200;

        public string Name => "ModbusTCP";
        public string Status { get; private set; } = "未连接";
        public bool IsConnected => _tcp != null && _alive && _tcp.Client != null;

        public ModbusTcpClient(string ip, int port, int unit)
        {
            _ip = string.IsNullOrWhiteSpace(ip) ? "192.168.1.1" : ip.Trim();
            _port = port > 0 ? port : 502;
            _unit = (byte)Math.Clamp(unit, 0, 255);
        }

        public string Connect()
        {
            lock (_lock)
            {
                try
                {
                    Disconnect();
                    var tcp = new TcpClient { NoDelay = true };
                    var ar = tcp.BeginConnect(_ip, _port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(CommHub.TimeoutMs) || !tcp.Connected)
                    {
                        try { tcp.Close(); } catch { }
                        Status = "连接超时：" + _ip + ":" + _port + "（" + CommHub.TimeoutMs + "ms）";
                        CommLog.Write("PLC", Status);
                        return Status;
                    }
                    tcp.EndConnect(ar);
                    // 生产必备：写超时。默认 0 = 无限等，对端不收包时会把执行线程永久挂住。
                    tcp.SendTimeout = CommHub.TimeoutMs;
                    tcp.ReceiveTimeout = CommHub.TimeoutMs;
                    _tcp = tcp;
                    _alive = true;
                    _lastReconnectFailTick = 0;
                    Status = "Modbus TCP 已连接 " + _ip + ":" + _port + "（单元 " + _unit + "，超时 " + CommHub.TimeoutMs + "ms）";
                    CommLog.Write("PLC", Status);
                    return null;
                }
                catch (Exception ex)
                {
                    Status = "连接失败：" + ex.Message;
                    CommLog.Write("PLC", "Modbus TCP 连接失败 " + _ip + ":" + _port + " —— " + ex.Message);
                    return Status;
                }
            }
        }

        public void Disconnect()
        {
            lock (_lock)
            {
                try { _tcp?.Close(); } catch { }
                _tcp = null;
                _alive = false;
                Status = "已断开";
            }
        }

        /// <summary>未连接则重连（失败限速 200ms，避免断链时每个周期都去阻塞建链）</summary>
        public string TryReconnect()
        {
            lock (_lock)
            {
                if (IsConnected) return null;
                long now = Environment.TickCount64;
                if (_lastReconnectFailTick != 0 && now - _lastReconnectFailTick < ReconnectMinIntervalMs)
                    return Status;
                CommLog.Write("PLC", "Modbus TCP 链路已断，尝试自动重连 " + _ip + ":" + _port);
                string e = Connect();
                _lastReconnectFailTick = e == null ? 0 : now;
                return e;
            }
        }

        // ---------------- 功能码 ----------------

        public string ReadRegisters(int start, int count, out ushort[] values)
        {
            values = null;
            int want = Math.Clamp(count, 1, 125);
            byte[] pdu = Request(3, start, want);
            if (pdu == null) return Status;
            if (pdu.Length < 2 || pdu[0] != 3) return Bad(3);
            int bytes = pdu[1];
            int n = bytes / 2;
            if (n != want)
                return Bad(3, "返回数量不符（请求 " + want + " 个，从站返回 " + n + " 个）");
            if (pdu.Length < 2 + bytes)
                return Bad(3, "响应长度不足（声明 " + bytes + " 字节，实收 " + (pdu.Length - 2) + " 字节）");
            values = new ushort[n];
            for (int i = 0; i < n; i++)
                values[i] = (ushort)((pdu[2 + i * 2] << 8) | pdu[3 + i * 2]);
            return null;
        }

        public string ReadCoils(int start, int count, out bool[] values)
        {
            values = null;
            int want = Math.Clamp(count, 1, 2000);
            int needBytes = (want + 7) / 8;
            byte[] pdu = Request(1, start, want);
            if (pdu == null) return Status;
            if (pdu.Length < 2 || pdu[0] != 1) return Bad(1);
            int bytes = pdu[1];
            if (bytes < needBytes || pdu.Length < 2 + bytes)
                return Bad(1, "响应长度不足（请求 " + want + " 位，从站返回 " + (bytes * 8) + " 位）");
            values = new bool[want];   // 只交付请求的位数，不把整字节补齐的位当成数据
            for (int i = 0; i < want; i++)
                values[i] = (pdu[2 + i / 8] & (1 << (i % 8))) != 0;
            return null;
        }

        public string WriteRegister(int addr, ushort value)
        {
            byte[] pdu = Request(6, addr, value);
            if (pdu == null) return Status;
            if (pdu.Length < 5 || pdu[0] != 6) return Bad(6);
            int echoAddr = (pdu[1] << 8) | pdu[2];
            int echoVal = (pdu[3] << 8) | pdu[4];
            if (echoAddr != (addr & 0xFFFF) || echoVal != value)
                return Bad(6, "回显与请求不一致（请求 地址" + addr + "=值" + value
                              + "，回显 地址" + echoAddr + "=值" + echoVal + "）");
            return null;
        }

        public string WriteCoil(int addr, bool value)
        {
            int raw = value ? 0xFF00 : 0x0000;
            byte[] pdu = Request(5, addr, raw);
            if (pdu == null) return Status;
            if (pdu.Length < 5 || pdu[0] != 5) return Bad(5);
            int echoAddr = (pdu[1] << 8) | pdu[2];
            int echoVal = (pdu[3] << 8) | pdu[4];
            if (echoAddr != (addr & 0xFFFF) || echoVal != raw)
                return Bad(5, "回显与请求不一致（请求 地址" + addr + "=" + (value ? "ON" : "OFF") + "）");
            return null;
        }

        // ---------------- 报文 ----------------

        /// <summary>发请求收响应（同步、带超时）。成功返回 PDU（首字节=功能码）；失败返回 null 且 Status 有原因。</summary>
        private byte[] Request(byte fc, int addr, int value)
        {
            lock (_lock)
            {
                if (!IsConnected) { Status = "PLC 未连接"; return null; }
                ushort tx = 0;
                try
                {
                    var ns = _tcp.GetStream();

                    // PDU：功能码 + 地址(2) + 值/数量(2)
                    byte[] pdu = new byte[5];
                    pdu[0] = fc;
                    pdu[1] = (byte)(addr >> 8);
                    pdu[2] = (byte)(addr & 0xFF);
                    pdu[3] = (byte)(value >> 8);
                    pdu[4] = (byte)(value & 0xFF);

                    tx = _txId++;
                    byte[] mbap = new byte[7];
                    mbap[0] = (byte)(tx >> 8);
                    mbap[1] = (byte)(tx & 0xFF);
                    mbap[2] = 0; mbap[3] = 0;                       // 协议号
                    mbap[4] = (byte)((pdu.Length + 1) >> 8);
                    mbap[5] = (byte)((pdu.Length + 1) & 0xFF);      // 长度 = 单元ID + PDU
                    mbap[6] = _unit;

                    ns.Write(mbap, 0, mbap.Length);
                    ns.Write(pdu, 0, pdu.Length);
                    ns.Flush();

                    byte[] head = new byte[7];
                    if (!ReadExact(ns, head, 7)) { Fail(Status); return null; }
                    if (head[0] != (byte)(tx >> 8) || head[1] != (byte)(tx & 0xFF))
                    {
                        Fail("响应事务号不匹配（期望 " + tx + "，收到 " + ((head[0] << 8) | head[1]) + "），连接已错位");
                        return null;
                    }
                    int len = (head[4] << 8) | head[5];
                    if (len <= 1)
                    {
                        Fail("响应长度异常（MBAP 长度 " + len + "）");
                        return null;
                    }
                    byte[] body = new byte[len - 1];
                    if (!ReadExact(ns, body, body.Length)) { Fail(Status); return null; }

                    // 异常响应：PDU[0]=功能码|0x80，PDU[1]=异常码
                    if (body.Length >= 2 && (body[0] & 0x80) != 0)
                    {
                        Status = "Modbus 异常码 " + body[1] + "：" + ModbusCodes.ExceptionText(body[1]);
                        CommLog.Write("PLC", Status + "（功能码 " + fc + "，地址 " + addr + "）");
                        return null;
                    }
                    return body;
                }
                catch (Exception ex)
                {
                    Fail("通信错误：" + ex.Message);
                    return null;
                }
            }
        }

        /// <summary>通信失败统一出口：状态置错 + 断开 + 记日志（连接已不可信，必须重建）</summary>
        private void Fail(string msg)
        {
            Status = msg;
            CommLog.Write("PLC", "Modbus TCP " + msg + "（已断开，等待自动重连）");
            try { _tcp?.Close(); } catch { }
            _tcp = null;
            _alive = false;
        }

        private string Bad(byte fc, string extra = null)
        {
            string msg = "响应异常（功能码 " + fc + "）" + (extra != null ? "：" + extra : "");
            Status = msg;
            CommLog.Write("PLC", "Modbus TCP " + msg);
            return msg;
        }

        private bool ReadExact(NetworkStream ns, byte[] buf, int count)
        {
            int off = 0;
            var deadline = Environment.TickCount64 + CommHub.TimeoutMs;
            while (off < count)
            {
                int remain = (int)(deadline - Environment.TickCount64);
                if (remain <= 0) { Status = "响应超时（" + CommHub.TimeoutMs + "ms）"; return false; }
                if (!ns.DataAvailable && !ns.Socket.Poll(remain * 1000, SelectMode.SelectRead))
                {
                    if (ns.Socket.Available == 0) { Status = "响应超时（" + CommHub.TimeoutMs + "ms）"; return false; }
                }
                int n = ns.Read(buf, off, count - off);
                if (n <= 0) { Status = "连接被从站关闭"; return false; }
                off += n;
            }
            return true;
        }

        public void Dispose() => Disconnect();
    }
}
