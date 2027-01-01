using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 相机/PLC 通信链路回归（无需真机：Modbus TCP 用本地假从站，其余用精简测试替身）。
    ///
    /// 覆盖的生产缺陷：
    /// 1) Modbus TCP 响应按 PDU 解析（旧代码把 PDU 首字节当功能码二次判断，读/写一律报"响应异常"）；
    /// 2) 读线圈/寄存器数量必须等于请求数量（旧代码把整字节 x8 全交出去）；
    /// 3) 写操作校验回显；异常码有标准文案；
    /// 4) 断线后能自动重连（旧代码把 _tcp 置空后再没恢复过）；
    /// 5) CommHub 取帧不再用全局锁挡住 PLC 读写；
    /// 6) 相机取图 / PLC 读写失败必须让本步失败（不能拿旧图/脏变量继续判 OK）。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class DeviceCommTests
    {
        // ================================================================ 假 Modbus TCP 从站

        /// <summary>本地假 Modbus TCP 从站：把请求 PDU 交给 handler，handler 返回响应 PDU（null=主动断链）</summary>
        private sealed class FakeModbusSlave : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly Func<byte[], byte[]> _handler;
            private volatile bool _stop;
            private readonly List<byte[]> _received = new();

            public int Port { get; }
            public int RequestCount { get; private set; }

            public byte[][] Received
            {
                get { lock (_received) return _received.ToArray(); }
            }

            public FakeModbusSlave(Func<byte[], byte[]> handler)
            {
                _handler = handler;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = Task.Run(AcceptLoop);
            }

            private async Task AcceptLoop()
            {
                while (!_stop)
                {
                    TcpClient c;
                    try { c = await _listener.AcceptTcpClientAsync(); }
                    catch { return; }
                    _ = Task.Run(() => Serve(c));
                }
            }

            private void Serve(TcpClient client)
            {
                using (client)
                {
                    var ns = client.GetStream();
                    try
                    {
                        while (!_stop)
                        {
                            byte[] head = new byte[7];
                            if (!ReadExact(ns, head, 7)) return;
                            int len = (head[4] << 8) | head[5];
                            if (len <= 1) return;
                            byte[] pdu = new byte[len - 1];
                            if (!ReadExact(ns, pdu, pdu.Length)) return;
                            lock (_received) _received.Add(pdu);
                            RequestCount++;

                            byte[] resp;
                            try { resp = _handler(pdu); }
                            catch { return; }
                            if (resp == null) return;   // 模拟拔网线/从站重启

                            byte[] mbap = new byte[7];
                            mbap[0] = head[0];
                            mbap[1] = head[1];
                            mbap[2] = 0; mbap[3] = 0;
                            mbap[4] = (byte)((resp.Length + 1) >> 8);
                            mbap[5] = (byte)((resp.Length + 1) & 0xFF);
                            mbap[6] = head[6];
                            ns.Write(mbap, 0, mbap.Length);
                            ns.Write(resp, 0, resp.Length);
                            ns.Flush();
                        }
                    }
                    catch { }
                }
            }

            private static bool ReadExact(NetworkStream ns, byte[] buf, int count)
            {
                int off = 0;
                while (off < count)
                {
                    int n = ns.Read(buf, off, count - off);
                    if (n <= 0) return false;
                    off += n;
                }
                return true;
            }

            /// <summary>按请求数量回 FC03 响应，寄存器值从 start 递增</summary>
            public static byte[] ReadRegsReply(byte[] pdu, params ushort[] values)
            {
                var r = new byte[2 + values.Length * 2];
                r[0] = 3;
                r[1] = (byte)(values.Length * 2);
                for (int i = 0; i < values.Length; i++)
                {
                    r[2 + i * 2] = (byte)(values[i] >> 8);
                    r[3 + i * 2] = (byte)(values[i] & 0xFF);
                }
                return r;
            }

            public void Dispose()
            {
                _stop = true;
                try { _listener.Stop(); } catch { }
            }
        }

        private static ModbusTcpClient NewTcp(FakeModbusSlave slave, int unit = 1)
            => new("127.0.0.1", slave.Port, unit);

        // ================================================================ Modbus TCP

        [Fact]
        public void ModbusTcp_ReadRegisters_ParsesPduAndReturnsExactCount()
        {
            var seen = new List<byte[]>();
            using var slave = new FakeModbusSlave(pdu =>
            {
                seen.Add(pdu);
                return FakeModbusSlave.ReadRegsReply(pdu, 0x1234, 0x5678);
            });
            using var c = NewTcp(slave);
            Assert.Null(c.Connect());

            string e = c.ReadRegisters(0x10, 2, out ushort[] values);

            Assert.Null(e);
            Assert.Equal(new ushort[] { 0x1234, 0x5678 }, values);
            // 请求 PDU：功能码 03 + 起始地址 2 字节 + 数量 2 字节
            Assert.Single(seen);
            Assert.Equal(3, seen[0][0]);
            Assert.Equal(0x10, (seen[0][1] << 8) | seen[0][2]);
            Assert.Equal(2, (seen[0][3] << 8) | seen[0][4]);
        }

        [Fact]
        public void ModbusTcp_ReadRegisters_ReportsCountMismatch()
        {
            // 从站只回 1 个寄存器，但客户端请求 3 个：必须显性报错，不能把 1 个值当 3 个用
            using var slave = new FakeModbusSlave(_ => FakeModbusSlave.ReadRegsReply(null, 0x0007));
            using var c = NewTcp(slave);
            Assert.Null(c.Connect());

            string e = c.ReadRegisters(0, 3, out ushort[] values);

            Assert.NotNull(e);
            Assert.Null(values);
            Assert.Contains("数量不符", e);
            Assert.Contains("3", e);
        }

        [Fact]
        public void ModbusTcp_ReadCoils_ReturnsOnlyRequestedBits()
        {
            // 请求 3 个线圈，从站按整字节回 0b00000101（第 0、2 位为 1）
            using var slave = new FakeModbusSlave(_ => new byte[] { 1, 1, 0b0000_0101 });
            using var c = NewTcp(slave);
            Assert.Null(c.Connect());

            string e = c.ReadCoils(0, 3, out bool[] values);

            Assert.Null(e);
            Assert.Equal(3, values.Length);   // 旧代码会返回 8 个
            Assert.True(values[0]);
            Assert.False(values[1]);
            Assert.True(values[2]);
        }

        [Fact]
        public void ModbusTcp_WriteRegister_VerifiesEcho()
        {
            using var slave = new FakeModbusSlave(pdu =>
            {
                // 正常从站：FC06 原样回显 功能码+地址+值
                if (pdu[0] == 6) return new[] { pdu[0], pdu[1], pdu[2], pdu[3], pdu[4] };
                return null;
            });
            using var c = NewTcp(slave);
            Assert.Null(c.Connect());

            Assert.Null(c.WriteRegister(0x20, 0xBEEF));
        }

        [Fact]
        public void ModbusTcp_WriteRegister_ReportsEchoMismatch()
        {
            using var slave = new FakeModbusSlave(_ => new byte[] { 6, 0x00, 0x21, 0xBE, 0xEF });
            using var c = NewTcp(slave);
            Assert.Null(c.Connect());

            string e = c.WriteRegister(0x20, 0xBEEF);

            Assert.NotNull(e);
            Assert.Contains("回显", e);
        }

        [Fact]
        public void ModbusTcp_ExceptionResponse_UsesStandardText()
        {
            using var slave = new FakeModbusSlave(_ => new byte[] { 0x83, 0x02 });   // 03|0x80 + 异常码 2
            using var c = NewTcp(slave);
            Assert.Null(c.Connect());

            string e = c.ReadRegisters(0, 1, out _);

            Assert.NotNull(e);
            Assert.Contains("非法数据地址", e);
        }

        [Fact]
        public void ModbusTcp_PeerDropThenAutoReconnect_Recovers()
        {
            int n = 0;
            // 第 2 笔请求直接断链（模拟从站重启/网线抖动），之后恢复正常
            using var slave = new FakeModbusSlave(_ =>
            {
                n++;
                if (n == 2) return null;
                return FakeModbusSlave.ReadRegsReply(null, 0x0101);
            });
            using var c = NewTcp(slave);
            Assert.Null(c.Connect());

            Assert.Null(c.ReadRegisters(0, 1, out ushort[] v1));
            Assert.Equal((ushort)0x0101, v1[0]);

            string e2 = c.ReadRegisters(0, 1, out _);
            Assert.NotNull(e2);                 // 断链这一笔必须显性失败
            Assert.False(c.IsConnected);        // 且不再谎报"已连接"

            Assert.Null(c.TryReconnect());      // 自动重连（旧版本没有这条路，只能人工去点"连接"）
            Assert.True(c.IsConnected);
            Assert.Null(c.ReadRegisters(0, 1, out ushort[] v3));
            Assert.Equal((ushort)0x0101, v3[0]);
        }

        [Fact]
        public void ModbusTcp_ConnectFailure_ReportsError()
        {
            // 127.0.0.1 上一个必定没人监听的端口
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            using var c = new ModbusTcpClient("127.0.0.1", freePort, 1);
            int old = CommHub.TimeoutMs;
            CommHub.TimeoutMs = 400;
            try
            {
                string e = c.Connect();
                Assert.NotNull(e);
                Assert.False(c.IsConnected);
            }
            finally
            {
                CommHub.TimeoutMs = old;
            }
        }

        // ================================================================ Modbus RTU / CRC

        [Fact]
        public void ModbusRtu_Crc16_MatchesSpecVector()
        {
            // 标准样例：01 03 00 00 00 01 → CRC 84 0A（低位在前）
            byte[] frame = { 0x01, 0x03, 0x00, 0x00, 0x00, 0x01 };
            ushort crc = ModbusRtuClient.Crc16(frame, 0, frame.Length);
            Assert.Equal(0x0A84, crc);
            Assert.Equal(0x84, (byte)(crc & 0xFF));
            Assert.Equal(0x0A, (byte)(crc >> 8));
        }

        [Fact]
        public void ModbusRtu_Crc16_IsSensitiveToAnyByteChange()
        {
            byte[] a = { 0x01, 0x03, 0x00, 0x00, 0x00, 0x01 };
            byte[] b = { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02 };
            Assert.NotEqual(ModbusRtuClient.Crc16(a, 0, 6), ModbusRtuClient.Crc16(b, 0, 6));
        }

        // ================================================================ CommHub 并发语义

        /// <summary>慢相机替身：Grab 故意耗时，用来验证"取帧不挡 PLC"</summary>
        private sealed class SlowCamera : ICameraSource
        {
            private readonly int _grabMs;
            public SlowCamera(int grabMs) => _grabMs = grabMs;
            public string Name => "慢相机";
            public string Status { get; private set; } = "已连接";
            public bool IsOpen => true;
            public string Open() => null;
            public void Close() { }
            public Mat Grab()
            {
                Thread.Sleep(_grabMs);
                return new Mat(8, 8, MatType.CV_8UC1, Scalar.All(128));
            }
            public void Dispose() { }
        }

        /// <summary>最小 PLC 替身：写永远成功，记录调用</summary>
        private sealed class StubPlc : IPlcClient
        {
            public int Writes;
            public string Name => "测试PLC";
            public string Status => "已连接";
            public bool IsConnected => true;
            public string Connect() => null;
            public void Disconnect() { }
            public string ReadRegisters(int start, int count, out ushort[] values)
            {
                values = new ushort[count];
                for (int i = 0; i < count; i++) values[i] = (ushort)(start + i);
                return null;
            }
            public string ReadCoils(int start, int count, out bool[] values)
            {
                values = new bool[count];
                return null;
            }
            public string WriteRegister(int addr, ushort value) { Writes++; return null; }
            public string WriteCoil(int addr, bool value) { Writes++; return null; }
            public void Dispose() { }
        }

        [Fact]
        public async Task CommHub_CameraGrab_DoesNotBlockPlcWrite()
        {
            var cam = new SlowCamera(150);
            var plc = new StubPlc();
            lock (CommHub.Sync)
            {
                CommHub.Camera = cam;
                CommHub.Plc = plc;
            }
            try
            {
                Mat grabbed = null;
                var grabTask = Task.Run(() => { grabbed = CommHub.TryGrabCamera(); });
                await Task.Delay(20);   // 让取帧先进入

                var sw = Stopwatch.StartNew();
                string e = CommHub.WritePlc(0, false, 1);
                sw.Stop();

                Assert.Null(e);
                Assert.True(sw.ElapsedMilliseconds < 60,
                    "相机取帧期间 PLC 写被阻塞了 " + sw.ElapsedMilliseconds + "ms（全局锁内做阻塞 IO）");
                // 取帧任务必须带超时等待：没有超时的话，线程池一旦饥饿就会让整轮测试静默挂死
                // （进程一直 running、CPU 不再增长、没有任何失败信息 —— 现场最难查的一种"测试假死"）
                await grabTask.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.NotNull(grabbed);
                grabbed.Dispose();
            }
            finally
            {
                lock (CommHub.Sync)
                {
                    CommHub.Camera = null;
                    CommHub.Plc = null;
                }
            }
        }

        // ================================================================ 算子失败语义

        [Fact]
        public void CameraGrabTask_WithoutCamera_Throws()
        {
            lock (CommHub.Sync) CommHub.Camera = null;
            var t = new CameraGrabTask();
            using var src = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(1));

            using var _ = NonDryRunScope();
            var ex = Assert.Throws<InvalidOperationException>(() => t.Execute(src, Array.Empty<int>()));
            Assert.Contains("相机", ex.Message);
            Assert.Contains("失败", t.LastSummary);
        }

        [Fact]
        public void PlcReadTask_WithoutPlc_Throws()
        {
            lock (CommHub.Sync) CommHub.Plc = null;
            var t = new PlcReadTask { NodeStringProvider = _ => "测试_PLC读" };
            using var src = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(1));

            using var _ = NonDryRunScope();
            var ex = Assert.Throws<InvalidOperationException>(() => t.Execute(src, new[] { 0, 0, 1 }));
            Assert.Contains("PLC", ex.Message);
            Assert.Contains("失败", t.LastSummary);
            // 变量里也要留下失败痕迹（供结果面板展示原因）
            Assert.True(AutomationContext.TryResolveVariable("测试_PLC读", out string v));
            Assert.Contains("读失败", v);
        }

        [Fact]
        public void PlcWriteTask_WithoutPlc_Throws()
        {
            lock (CommHub.Sync) CommHub.Plc = null;
            var t = new PlcWriteTask { NodeStringProvider = _ => "测试_PLC写" };
            using var src = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(1));

            using var _ = NonDryRunScope();
            var ex = Assert.Throws<InvalidOperationException>(() => t.Execute(src, new[] { 0, 10, 0, 7 }));
            Assert.Contains("PLC", ex.Message);
            Assert.Contains("失败", t.LastSummary);
        }

        [Fact]
        public void PlcWriteTask_VariableWithoutNumber_Throws()
        {
            var plc = new StubPlc();
            lock (CommHub.Sync) CommHub.Plc = plc;
            try
            {
                AutomationContext.SetVariable("测试_写源", "NG");
                var t = new PlcWriteTask { NodeStringProvider = _ => "测试_写源" };
                using var src = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(1));

                using var _ = NonDryRunScope();
                var ex = Assert.Throws<InvalidOperationException>(() => t.Execute(src, new[] { 0, 10, 1, 0 }));
                Assert.Contains("没有有效数值", ex.Message);
                Assert.Equal(0, plc.Writes);   // 值非法时绝不能把 0 写进 PLC
            }
            finally
            {
                lock (CommHub.Sync) CommHub.Plc = null;
            }
        }

        [Fact]
        public void PlcReadWriteTask_WithStubPlc_Succeeds()
        {
            var plc = new StubPlc();
            lock (CommHub.Sync) CommHub.Plc = plc;
            try
            {
                using var src = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(1));
                var read = new PlcReadTask { NodeStringProvider = _ => "测试_寄存器" };
                using var _ = NonDryRunScope();

                using var outMat = read.Execute(src, new[] { 0, 5, 3 });
                Assert.Contains("测试_寄存器", read.LastSummary);
                Assert.True(AutomationContext.TryResolveVariable("测试_寄存器", out string v));
                Assert.Equal("5,6,7", v);   // 3 个值对应地址 5,6,7，数量口径正确

                var write = new PlcWriteTask { NodeStringProvider = _ => "测试_写源2" };
                using var outMat2 = write.Execute(src, new[] { 0, 11, 0, 42 });
                Assert.Equal(1, plc.Writes);
                Assert.Contains("42", write.LastSummary);
            }
            finally
            {
                lock (CommHub.Sync) CommHub.Plc = null;
            }
        }

        /// <summary>临时把干跑关掉（结束时恢复），因为别的测试类会把它置 true 且不恢复</summary>
        private static IDisposable NonDryRunScope()
        {
            bool old = AutomationContext.DryRun;
            AutomationContext.DryRun = false;
            return new Restore(() => AutomationContext.DryRun = old);
        }

        private sealed class Restore : IDisposable
        {
            private readonly Action _act;
            public Restore(Action act) => _act = act;
            public void Dispose() => _act();
        }
    }
}
