using System;
using System.Threading;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// Modbus RTU 客户端（串口，Win32 P/Invoke 实现，零依赖）：
    /// 功能码 01/03/05/06，全程 CRC16 校验。地址=从站 ID。
    /// 仅 Windows 可用（串口）；Linux 上 Connect 返回明确错误。
    ///
    /// 生产要点（本文件负责）：
    /// 1) 每笔事务前清收发缓冲、响应逐帧校验 CRC —— 串口噪声/半帧不能被当成有效数据；
    /// 2) 超时/CRC 失败后清缓冲，避免"残帧错位"污染后续所有事务；
    /// 3) 读数量严格等于请求数量；写校验回显；
    /// 4) 掉线可自动重连（IAutoReconnect，失败限速）。
    /// </summary>
    public sealed class ModbusRtuClient : IPlcClient, IAutoReconnect
    {
        private readonly string _port;
        private readonly int _baud, _dataBits, _parity, _stopBits;
        private readonly byte _slaveId;
        private SerialPortNative _serial;
        private readonly object _lock = new();

        private long _lastReconnectFailTick;
        private const int ReconnectMinIntervalMs = 500;

        public string Name => "ModbusRTU";
        public string Status { get; private set; } = "未连接";
        public bool IsConnected => _serial != null && _serial.IsOpen;

        public ModbusRtuClient(string port, int baud, int dataBits, int parity, int stopBits, int slaveId)
        {
            _port = port;
            _baud = baud;
            _dataBits = dataBits;
            _parity = parity;
            _stopBits = stopBits;
            _slaveId = (byte)Math.Clamp(slaveId, 1, 247);
        }

        public string Connect()
        {
            lock (_lock)
            {
                try
                {
                    Disconnect();
                    var sp = new SerialPortNative(_port, _baud, _dataBits, _parity, _stopBits);
                    string e = sp.Open();
                    if (e != null)
                    {
                        Status = e;
                        sp.Dispose();
                        CommLog.Write("SER", "Modbus RTU 打开串口失败 " + _port + " —— " + e);
                        return e;
                    }
                    _serial = sp;
                    _lastReconnectFailTick = 0;
                    Status = "Modbus RTU 已连接 " + _port + "（从站 " + _slaveId + "，" + _baud + " 波特，超时 " + CommHub.TimeoutMs + "ms）";
                    CommLog.Write("SER", Status);
                    return null;
                }
                catch (Exception ex)
                {
                    Status = "串口打开异常：" + ex.Message;
                    CommLog.Write("SER", "Modbus RTU 打开串口异常 " + _port + " —— " + ex.Message);
                    return Status;
                }
            }
        }

        public void Disconnect()
        {
            lock (_lock)
            {
                try { _serial?.Dispose(); } catch { }
                _serial = null;
                Status = "已断开";
            }
        }

        /// <summary>串口掉线后重连（失败限速 500ms）</summary>
        public string TryReconnect()
        {
            lock (_lock)
            {
                if (IsConnected) return null;
                long now = Environment.TickCount64;
                if (_lastReconnectFailTick != 0 && now - _lastReconnectFailTick < ReconnectMinIntervalMs)
                    return Status;
                CommLog.Write("SER", "Modbus RTU 串口已断，尝试自动重连 " + _port);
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
            byte[] resp = Transact(3, start, want);
            if (resp == null) return Status;
            int n = resp[2] / 2;
            if (n != want)
                return Bad(3, "返回数量不符（请求 " + want + " 个，从站返回 " + n + " 个）");
            values = new ushort[n];
            for (int i = 0; i < n; i++)
                values[i] = (ushort)((resp[3 + i * 2] << 8) | resp[4 + i * 2]);
            return null;
        }

        public string ReadCoils(int start, int count, out bool[] values)
        {
            values = null;
            int want = Math.Clamp(count, 1, 2000);
            int needBytes = (want + 7) / 8;
            byte[] resp = Transact(1, start, want);
            if (resp == null) return Status;
            int bytes = resp[2];
            if (bytes < needBytes || resp.Length < 3 + bytes)
                return Bad(1, "响应长度不足（请求 " + want + " 位，从站返回 " + (bytes * 8) + " 位）");
            values = new bool[want];   // 只交付请求的位数
            for (int i = 0; i < want; i++)
                values[i] = (resp[3 + i / 8] & (1 << (i % 8))) != 0;
            return null;
        }

        public string WriteRegister(int addr, ushort value)
        {
            byte[] resp = Transact(6, addr, value);
            if (resp == null) return Status;
            return null;
        }

        public string WriteCoil(int addr, bool value)
        {
            byte[] resp = Transact(5, addr, value ? 0xFF00 : 0x0000);
            if (resp == null) return Status;
            return null;
        }

        // ---------------- 报文 ----------------

        /// <summary>
        /// 组 RTU 帧（从站+功能码+数据+CRC16），发送并读响应。
        /// 成功返回 [从站, 功能码, 计数, 数据...]（读）或 [从站, 功能码, 地址2, 值2]（写回显，CRC 已剥离校验）；
        /// 失败返回 null 且 Status 有原因。
        /// </summary>
        private byte[] Transact(byte fc, int addr, int value)
        {
            lock (_lock)
            {
                if (!IsConnected) { Status = "PLC 未连接"; return null; }
                try
                {
                    _serial.Flush();   // 清掉上一笔可能残留的字节，否则本笔必然错位
                    byte[] frame = new byte[8];
                    frame[0] = _slaveId;
                    frame[1] = fc;
                    frame[2] = (byte)(addr >> 8);
                    frame[3] = (byte)(addr & 0xFF);
                    frame[4] = (byte)(value >> 8);
                    frame[5] = (byte)(value & 0xFF);
                    ushort crc = Crc16(frame, 0, 6);
                    frame[6] = (byte)(crc & 0xFF);
                    frame[7] = (byte)(crc >> 8);

                    string e = _serial.Write(frame);
                    if (e != null) { Drop(e); return null; }

                    long deadline = Environment.TickCount64 + CommHub.TimeoutMs;

                    byte[] head = new byte[2];
                    if (ReadExact(head, 2, deadline) != 2) { Fail("响应超时（" + CommHub.TimeoutMs + "ms）"); return null; }
                    if (head[0] != _slaveId) { Fail("响应从站号不匹配（期望 " + _slaveId + "，收到 " + head[0] + "）"); return null; }

                    if ((head[1] & 0x80) != 0)
                    {
                        byte[] tail = new byte[3];
                        if (ReadExact(tail, 3, deadline) != 3) { Fail("异常响应不完整"); return null; }
                        byte[] ef = { head[0], head[1], tail[0], tail[1], tail[2] };
                        if (!CrcOkFrame(ef, 3))
                        {
                            Fail("异常响应 CRC 校验失败（链路干扰）");
                            return null;
                        }
                        Status = "Modbus 异常码 " + tail[0] + "：" + ModbusCodes.ExceptionText(tail[0]);
                        CommLog.Write("SER", Status + "（从站 " + _slaveId + "，功能码 " + fc + "，地址 " + addr + "）");
                        return null;
                    }
                    if (head[1] != fc) { Fail("响应功能码不匹配（期望 " + fc + "，收到 " + head[1] + "）"); return null; }

                    if (fc == 1 || fc == 3)
                    {
                        byte[] cnt = new byte[1];
                        if (ReadExact(cnt, 1, deadline) != 1) { Fail("响应超时（等待字节计数）"); return null; }
                        int n = cnt[0];
                        byte[] data = new byte[n + 2];      // 数据 + CRC
                        int got = ReadExact(data, n + 2, deadline);
                        if (got < n + 2) { Fail("响应不完整（应 " + (n + 2) + " 字节，实收 " + got + " 字节）"); return null; }
                        byte[] frameAll = new byte[3 + n + 2];
                        frameAll[0] = head[0]; frameAll[1] = head[1]; frameAll[2] = cnt[0];
                        Buffer.BlockCopy(data, 0, frameAll, 3, n);
                        frameAll[3 + n] = data[n]; frameAll[4 + n] = data[n + 1];
                        if (!CrcOkFrame(frameAll, 3 + n))
                        {
                            Fail("CRC 校验失败（数据帧，链路干扰/波特率不符）");
                            return null;
                        }
                        byte[] full = new byte[3 + n];
                        Buffer.BlockCopy(frameAll, 0, full, 0, 3 + n);
                        return full;
                    }

                    // 05/06：回显 8 字节（从站+功能码+地址2+值2+CRC2），已收 2，再收 6
                    byte[] rest = new byte[6];
                    int g = ReadExact(rest, 6, deadline);
                    if (g < 6) { Fail("响应不完整（写回显应 6 字节，实收 " + g + " 字节）"); return null; }
                    byte[] w = new byte[8];
                    w[0] = head[0]; w[1] = head[1];
                    Buffer.BlockCopy(rest, 0, w, 2, 6);
                    if (!CrcOkFrame(w, 6))
                    {
                        Fail("CRC 校验失败（写回显帧）");
                        return null;
                    }
                    int echoAddr = (w[2] << 8) | w[3];
                    int echoVal = (w[4] << 8) | w[5];
                    if (echoAddr != (addr & 0xFFFF) || echoVal != value)
                    {
                        Bad(fc, "回显与请求不一致（请求 地址" + addr + "=值" + value
                                + "，回显 地址" + echoAddr + "=值" + echoVal + "）");
                        return null;
                    }
                    return w;
                }
                catch (Exception ex)
                {
                    Drop("通信错误：" + ex.Message);
                    return null;
                }
            }
        }

        /// <summary>校验"数据(len 字节) + 末尾 2 字节 CRC"的整帧（低位在前）</summary>
        private static bool CrcOkFrame(byte[] frame, int len)
        {
            if (frame == null || frame.Length < len + 2) return false;
            ushort calc = Crc16(frame, 0, len);
            return (byte)(calc & 0xFF) == frame[len] && (byte)(calc >> 8) == frame[len + 1];
        }

        private int ReadExact(byte[] buf, int count, long deadline)
        {
            int off = 0;
            while (off < count && Environment.TickCount64 < deadline)
            {
                int n = _serial.Read(buf, off, count - off);
                if (n <= 0) { Thread.Sleep(2); continue; }
                off += n;
            }
            return off;
        }

        /// <summary>可恢复类失败（超时/CRC/不匹配）：清缓冲，保留串口，下一笔重新同步</summary>
        private void Fail(string msg)
        {
            Status = msg;
            CommLog.Write("SER", "Modbus RTU " + msg + "（已清缓冲待重试）");
            try { _serial?.Flush(); } catch { }
        }

        /// <summary>不可恢复类失败（写入异常/串口异常）：断开，等上层重连</summary>
        private void Drop(string msg)
        {
            Status = msg;
            CommLog.Write("SER", "Modbus RTU " + msg + "（已断开，等待自动重连）");
            try { _serial?.Dispose(); } catch { }
            _serial = null;
        }

        private string Bad(byte fc, string extra)
        {
            string msg = "响应异常（功能码 " + fc + "）：" + extra;
            Status = msg;
            CommLog.Write("SER", "Modbus RTU " + msg);
            return msg;
        }

        /// <summary>Modbus CRC16（多项式 0xA001）</summary>
        public static ushort Crc16(byte[] data, int offset, int len)
        {
            ushort crc = 0xFFFF;
            for (int i = offset; i < offset + len; i++)
            {
                crc ^= data[i];
                for (int b = 0; b < 8; b++)
                    crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
            }
            return crc;
        }

        public void Dispose() => Disconnect();
    }
}
