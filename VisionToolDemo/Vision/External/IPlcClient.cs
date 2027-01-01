using System;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// PLC 统一接口：Modbus TCP / Modbus RTU / 自定义 TCP 都实现同一组读写。
    /// 方法返回 null = 成功，非 null = 可读错误文本。
    /// </summary>
    public interface IPlcClient : IDisposable
    {
        /// <summary>协议名（ModbusTCP/ModbusRTU/自定义TCP）</summary>
        string Name { get; }

        /// <summary>最近状态描述</summary>
        string Status { get; }

        /// <summary>是否已连接（真实存活状态，不是 socket 的陈旧标志）</summary>
        bool IsConnected { get; }

        /// <summary>连接。成功返回 null，失败返回错误文本。</summary>
        string Connect();

        /// <summary>断开（幂等）</summary>
        void Disconnect();

        /// <summary>读保持寄存器（FC03）：start 起始地址，count 数量（返回值必须正好 count 个）。</summary>
        string ReadRegisters(int start, int count, out ushort[] values);

        /// <summary>读线圈（FC01）：返回值必须正好 count 个（不是字节数 x8）。</summary>
        string ReadCoils(int start, int count, out bool[] values);

        /// <summary>写单个保持寄存器（FC06）。</summary>
        string WriteRegister(int addr, ushort value);

        /// <summary>写单个线圈（FC05）。</summary>
        string WriteCoil(int addr, bool value);
    }

    /// <summary>
    /// 断线自动重连能力：通信失败后由调用方（CommHub）触发重连。
    /// 实现内部做失败限速，避免链路彻底断开时每次都去阻塞建链。
    /// </summary>
    public interface IAutoReconnect
    {
        /// <summary>未连接则尝试重连。返回 null = 当前已连接（或刚重连成功）；非 null = 失败原因。</summary>
        string TryReconnect();
    }

    /// <summary>Modbus 异常码标准文案（TCP/RTU 共用）</summary>
    internal static class ModbusCodes
    {
        public static string ExceptionText(byte code) => code switch
        {
            1 => "非法功能码（从站不支持该功能）",
            2 => "非法数据地址（地址超出从站数据区）",
            3 => "非法数据值（数量/数值超出从站允许范围）",
            4 => "从站设备故障",
            5 => "确认（从站正在处理，稍后重试）",
            6 => "从站忙（稍后重试）",
            8 => "存储奇偶校验错误",
            10 => "网关路径不可用",
            11 => "网关目标设备无响应",
            _ => "未知异常（码 " + code + "）",
        };
    }
}
