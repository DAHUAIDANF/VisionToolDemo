using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// Modbus TCP **从站**（零依赖，纯 Socket）。
    ///
    /// 为什么需要从站：本软件一直只能当"主站"去读 PLC（ModbusTcpClient）。
    /// 但产线上真正的关系常常反过来 —— 视觉系统算完，注塑机/贴标机/上位机
    /// 要主动来"读走"结果（OK/NG、坐标、条码）。这些设备只会当主站，
    /// 于是过去只能再加一台网关，或者让上位机去解析我们的日志文件。
    ///
    /// 支持的功能码（现场 99% 只用这六个）：
    ///   01 读线圈、03 读保持寄存器、05 写单线圈、06 写单寄存器、
    ///   15 写多线圈、16 写多寄存器。
    /// 不支持的功能码按 Modbus 规范回 01（非法功能），地址越界回 02，
    /// 数量/字节数不合法回 03 —— 主站能据此立刻定位问题，而不是干等超时。
    ///
    /// 线程模型：一个监听线程 + 每连接一个处理线程（最多 <see cref="MaxConnections"/> 条）。
    /// 数据区用两个数组 + 一把锁：从站要被"外部设备随时读、本机随时写"，
    /// 读写必然并发，无锁会出现读到半个坐标（X 新、Y 旧）的撕裂值。
    /// </summary>
    public sealed class ModbusTcpServer : IDisposable
    {
        private const int MaxConnections = 8;

        private readonly int _port;
        private TcpListener _listener;
        private readonly List<TcpClient> _clients = new();
        private readonly object _clientLock = new();
        private volatile bool _running;
        private Thread _acceptThread;

        // 数据区：全部 65536 个地址都能被访问（Modbus 地址空间就是 16 位）
        private readonly bool[] _coils = new bool[65536];
        private readonly ushort[] _registers = new ushort[65536];
        private readonly object _dataLock = new();

        private long _requests;
        private long _errors;

        public ModbusTcpServer(int port) => _port = port > 0 && port <= 65535 ? port : 502;

        /// <summary>监听端口（502 是标准端口，但 1024 以下在 Windows 需要管理员权限；现场常用 1502）</summary>
        public int Port => _port;

        public bool Running => _running;

        /// <summary>最近一次状态说明（连接数、错误数、最后错误原因）</summary>
        public string Status { get; private set; } = "未启动";

        public long RequestCount => Interlocked.Read(ref _requests);

        public long ErrorCount => Interlocked.Read(ref _errors);

        // ---------------------------------------------------------------- 启停

        /// <summary>启动监听。成功返回 null，失败返回原因（端口被占用是最常见的）。</summary>
        public string Start()
        {
            if (_running) return null;
            try
            {
                _listener = new TcpListener(IPAddress.Any, _port);
                _listener.Start();
                _running = true;
                _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "Modbus从站-" + _port };
                _acceptThread.Start();
                Status = "已监听 0.0.0.0:" + _port;
                CommLog.Write("Modbus从站", Status);
                return null;
            }
            catch (Exception ex)
            {
                _running = false;
                Status = "启动失败：" + ex.Message;
                CommLog.Write("Modbus从站", Status);
                try { _listener?.Stop(); } catch { }
                _listener = null;
                return Status;
            }
        }

        public void Stop()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            _listener = null;
            lock (_clientLock)
            {
                foreach (var c in _clients)
                {
                    try { c.Close(); } catch { }
                }
                _clients.Clear();
            }
            Status = "已停止";
            CommLog.Write("Modbus从站", Status);
        }

        public void Dispose() => Stop();

        // ---------------------------------------------------------------- 数据区（本机写 / 外部读）

        public void SetRegister(int address, ushort value)
        {
            if (address < 0 || address >= _registers.Length) return;
            lock (_dataLock) _registers[address] = value;
        }

        /// <summary>连续写寄存器（写结果块用：起始地址一次写 OK/NG + X + Y + 数量）</summary>
        public void SetRegisters(int address, ushort[] values)
        {
            if (values == null) return;
            lock (_dataLock)
            {
                for (int i = 0; i < values.Length; i++)
                {
                    int a = address + i;
                    if (a < 0 || a >= _registers.Length) break;
                    _registers[a] = values[i];
                }
            }
        }

        public ushort GetRegister(int address)
        {
            if (address < 0 || address >= _registers.Length) return 0;
            lock (_dataLock) return _registers[address];
        }

        public void SetCoil(int address, bool value)
        {
            if (address < 0 || address >= _coils.Length) return;
            lock (_dataLock) _coils[address] = value;
        }

        public bool GetCoil(int address)
        {
            if (address < 0 || address >= _coils.Length) return false;
            lock (_dataLock) return _coils[address];
        }

        /// <summary>清一块寄存器（换单/换产品时清掉上一条结果，避免外部读到旧值）</summary>
        public void ClearRegisters(int address, int count)
        {
            lock (_dataLock)
            {
                for (int i = 0; i < count; i++)
                {
                    int a = address + i;
                    if (a < 0 || a >= _registers.Length) break;
                    _registers[a] = 0;
                }
            }
        }

        // ---------------------------------------------------------------- 连接处理

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient c = null;
                try
                {
                    c = _listener.AcceptTcpClient();
                }
                catch
                {
                    if (!_running) return;
                    Thread.Sleep(50);
                    continue;
                }

                lock (_clientLock)
                {
                    if (_clients.Count >= MaxConnections)
                    {
                        // 连接数超限：直接拒绝并在状态里写明，避免"能连上但永远没响应"
                        try { c.Close(); } catch { }
                        Status = "连接数已达上限 " + MaxConnections + "，拒绝新连接";
                        CommLog.Write("Modbus从站", Status);
                        continue;
                    }
                    _clients.Add(c);
                }

                var th = new Thread(() => ServeClient(c)) { IsBackground = true, Name = "Modbus从站连接" };
                th.Start();
            }
        }

        private void ServeClient(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 0;   // 从站要长期等请求，不设读超时；靠 Stop 关闭连接退出
                var ns = client.GetStream();

                while (_running)
                {
                    // MBAP 7 字节头：事务号2 协议号2 长度2 单元1
                    byte[] head = new byte[7];
                    if (!ReadExact(ns, head, 7)) break;
                    int len = (head[4] << 8) | head[5];
                    if (len < 2 || len > 260)
                    {
                        Interlocked.Increment(ref _errors);
                        Status = "报文长度非法：" + len;
                        break;
                    }
                    byte[] pdu = new byte[len - 1];
                    if (!ReadExact(ns, pdu, pdu.Length)) break;

                    byte func = pdu[0];
                    byte[] respPdu = Handle(func, pdu);
                    if (respPdu == null) respPdu = new byte[] { (byte)(func | 0x80), 0x01 };

                    // 响应：事务号/协议号/单元 ID 原样回，长度 = PDU + 1
                    byte[] resp = new byte[7 + respPdu.Length];
                    resp[0] = head[0]; resp[1] = head[1];
                    resp[2] = head[2]; resp[3] = head[3];
                    int rl = respPdu.Length + 1;
                    resp[4] = (byte)(rl >> 8); resp[5] = (byte)(rl & 0xFF);
                    resp[6] = head[6];
                    Buffer.BlockCopy(respPdu, 0, resp, 7, respPdu.Length);
                    ns.Write(resp, 0, resp.Length);
                    ns.Flush();
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errors);
                Status = "连接异常：" + ex.Message;
                CommLog.Write("Modbus从站", Status);
            }
            finally
            {
                lock (_clientLock) _clients.Remove(client);
                try { client.Close(); } catch { }
            }
        }

        private static bool ReadExact(NetworkStream ns, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = ns.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        /// <summary>处理一帧 PDU；返回响应 PDU（不含 MBAP）。不支持/非法返回 null（调用方回异常码）。</summary>
        private byte[] Handle(byte func, byte[] pdu)
        {
            Interlocked.Increment(ref _requests);
            switch (func)
            {
                case 0x01:   // 读线圈
                case 0x02:   // 读离散输入（本实现与线圈共用一块区：现场多数设备不区分）
                {
                    if (pdu.Length < 5) return null;
                    int start = (pdu[1] << 8) | pdu[2];
                    int qty = (pdu[3] << 8) | pdu[4];
                    if (qty < 1 || qty > 2000) return Exception(func, 0x03);
                    int bytes = (qty + 7) / 8;
                    var resp = new byte[2 + bytes];
                    resp[0] = func;
                    resp[1] = (byte)bytes;
                    lock (_dataLock)
                    {
                        for (int i = 0; i < qty; i++)
                        {
                            int a = start + i;
                            if (a < 0 || a >= _coils.Length) { Interlocked.Increment(ref _errors); return Exception(func, 0x02); }
                            if (_coils[a]) resp[2 + i / 8] |= (byte)(1 << (i % 8));
                        }
                    }
                    return resp;
                }
                case 0x03:   // 读保持寄存器
                case 0x04:   // 读输入寄存器（同上，共用一块区）
                {
                    if (pdu.Length < 5) return null;
                    int start = (pdu[1] << 8) | pdu[2];
                    int qty = (pdu[3] << 8) | pdu[4];
                    if (qty < 1 || qty > 125) return Exception(func, 0x03);
                    if (start < 0 || start + qty > _registers.Length) { Interlocked.Increment(ref _errors); return Exception(func, 0x02); }
                    var resp = new byte[2 + qty * 2];
                    resp[0] = func;
                    resp[1] = (byte)(qty * 2);
                    lock (_dataLock)
                    {
                        for (int i = 0; i < qty; i++)
                        {
                            ushort v = _registers[start + i];
                            resp[2 + i * 2] = (byte)(v >> 8);
                            resp[3 + i * 2] = (byte)(v & 0xFF);
                        }
                    }
                    return resp;
                }
                case 0x05:   // 写单线圈
                {
                    if (pdu.Length < 5) return null;
                    int addr = (pdu[1] << 8) | pdu[2];
                    int val = (pdu[3] << 8) | pdu[4];
                    if (val != 0xFF00 && val != 0x0000) return Exception(func, 0x03);
                    if (addr < 0 || addr >= _coils.Length) { Interlocked.Increment(ref _errors); return Exception(func, 0x02); }
                    lock (_dataLock) _coils[addr] = val == 0xFF00;
                    byte[] echo = new byte[5];
                    Array.Copy(pdu, echo, 5);
                    return echo;
                }
                case 0x06:   // 写单寄存器
                {
                    if (pdu.Length < 5) return null;
                    int addr = (pdu[1] << 8) | pdu[2];
                    ushort val = (ushort)((pdu[3] << 8) | pdu[4]);
                    if (addr < 0 || addr >= _registers.Length) { Interlocked.Increment(ref _errors); return Exception(func, 0x02); }
                    lock (_dataLock) _registers[addr] = val;
                    byte[] echo = new byte[5];
                    Array.Copy(pdu, echo, 5);
                    return echo;
                }
                case 0x0F:   // 写多线圈
                {
                    if (pdu.Length < 6) return null;
                    int start = (pdu[1] << 8) | pdu[2];
                    int qty = (pdu[3] << 8) | pdu[4];
                    int bytes = pdu[5];
                    if (qty < 1 || qty > 1968 || bytes != (qty + 7) / 8 || pdu.Length < 6 + bytes) return Exception(func, 0x03);
                    if (start < 0 || start + qty > _coils.Length) { Interlocked.Increment(ref _errors); return Exception(func, 0x02); }
                    lock (_dataLock)
                    {
                        for (int i = 0; i < qty; i++)
                            _coils[start + i] = (pdu[6 + i / 8] & (1 << (i % 8))) != 0;
                    }
                    return new byte[] { func, pdu[1], pdu[2], pdu[3], pdu[4] };
                }
                case 0x10:   // 写多寄存器
                {
                    if (pdu.Length < 6) return null;
                    int start = (pdu[1] << 8) | pdu[2];
                    int qty = (pdu[3] << 8) | pdu[4];
                    int bytes = pdu[5];
                    if (qty < 1 || qty > 123 || bytes != qty * 2 || pdu.Length < 6 + bytes) return Exception(func, 0x03);
                    if (start < 0 || start + qty > _registers.Length) { Interlocked.Increment(ref _errors); return Exception(func, 0x02); }
                    lock (_dataLock)
                    {
                        for (int i = 0; i < qty; i++)
                            _registers[start + i] = (ushort)((pdu[6 + i * 2] << 8) | pdu[7 + i * 2]);
                    }
                    return new byte[] { func, pdu[1], pdu[2], pdu[3], pdu[4] };
                }
                default:
                    Interlocked.Increment(ref _errors);
                    Status = "收到不支持的功能码 0x" + func.ToString("X2");
                    CommLog.Write("Modbus从站", Status);
                    return Exception(func, 0x01);
            }
        }

        private static byte[] Exception(byte func, byte code)
            => new byte[] { (byte)(func | 0x80), code };
    }
}
