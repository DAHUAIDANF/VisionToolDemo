using System;
using System.IO;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 串口发送：往采集页已连接的串口发一串报文，可选等应答。
    /// 串口现场最常见的是「发一条指令、等一条带 CRC 的应答」，
    /// 所以默认等响应；同一套报文手册（十六进制）在 TCP 与串口之间可以照抄。
    /// </summary>
    public class SerialSendTask : CommNodeTaskBase
    {
        public override string TaskName => "串口发送";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "内容格式 0十六进制1文本", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "格式:{0}", Group = "发送",
                Tip = "0 = 按十六进制解析（空格分隔，如 01 03 00 00 00 01 84 0A）；\n" +
                      "1 = 按 UTF-8 文本发送。串口设备九成是二进制协议，所以默认十六进制。" },
            new TaskParamDesc { ParamName = "追加回车换行 0不加1加", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "结尾:{0}", Group = "发送",
                Tip = "文本协议（称重表、老测试仪）常以 \\r\\n 结束一帧；二进制协议不要加。" },
            new TaskParamDesc { ParamName = "等待响应 0不等1等", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "响应:{0}", Group = "接收",
                Tip = "1 = 发完读应答并写入变量（指令-应答协议）；0 = 只发不等（触发信号）。" },
            new TaskParamDesc { ParamName = "响应格式 0十六进制1文本", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "响应:{0}", Group = "接收",
                Tip = "写进变量时的形式。串口二进制协议建议十六进制，避免 CRC 字节被当成乱码。" },
            new TaskParamDesc { ParamName = "超时(毫秒)", Min = 10, Max = 60000, DefaultValue = 800,
                DisplayFormat = "超时:{0}ms", Group = "接收",
                Tip = "等应答的最长时间。串口比 TCP 快，通常 200~500ms 足够；\n" +
                      "设太长会让设备掉线时整条流程卡住。" },
        };

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            ClearItems();
            bool hex = p.Length > 0 && p[0] == 0;
            bool addCrLf = p.Length > 1 && p[1] == 1;
            bool waitResp = p.Length > 2 && p[2] == 1;
            bool respHex = p.Length > 3 && p[3] == 0;
            int timeout = p.Length > 4 ? Math.Max(10, p[4]) : 800;

            string content = Slot(0);
            string varName = Slot(1);
            if (varName.Length == 0) varName = "串口结果";

            byte[] payload = PayloadCodec.ParsePayload(content, hex);
            if (payload == null)
            {
                SetSummary("串口发送: 内容不是合法十六进制 —— " + content);
                Add(R.Text("通道", "串口"));
                Add(R.Text("判定", "—（发送前就失败了）"));
                throw new InvalidOperationException("串口发送：内容不是合法十六进制（" + content + "）");
            }
            if (addCrLf && !hex) payload = PayloadCodec.ParsePayload(content + "\r\n", false);

            Add(R.Text("通道", "串口"));
            Add(R.Text("变量名", varName));
            Add(R.Int("发送字节", payload.Length, "字节"));

            if (DryRun)
            {
                SetSummary("串口发送: 干跑不发送 —— " + (hex ? ToHex(payload) : content));
                Add(R.Text("报文", hex ? ToHex(payload) : content));
                Finish(true, false, "干跑模式：没有真实发送，只验证报文构造");
                return PassThrough(srcMat);
            }

            var port = CommHub.SerialClient;
            if (port == null || !port.IsOpen)
            {
                SetSummary("串口发送: 失败 —— 串口未打开");
                Add(R.Text("判定", "—（串口未打开，未发送）"));
                throw new InvalidOperationException("串口发送：串口未打开（先在采集页连接串口）");
            }

            // 发之前清缓冲：上一笔超时留下的残帧会被当成本笔应答，之后所有应答永久错位
            port.Flush();
            string err = port.Write(payload);
            if (err != null)
            {
                SetSummary("串口发送: 失败 —— " + err);
                Add(R.Text("判定", "—（" + err + "）"));
                throw new InvalidOperationException("串口发送失败：" + err);
            }

            if (!waitResp)
            {
                AutomationContext.SetVariable(varName, "已发送");
                SetSummary(string.Format("串口发送: 已发 {0} 字节（不等应答）", payload.Length));
                Finish(true, false, "发送成功；未等待应答");
                return PassThrough(srcMat);
            }

            byte[] resp = ReadUntil(port, timeout, 4096);
            if (resp == null || resp.Length == 0)
            {
                SetSummary("串口发送: 失败 —— 应答超时（" + timeout + "ms 内没收到数据）");
                Add(R.Text("判定", "—（应答超时）"));
                throw new InvalidOperationException("串口发送：应答超时（" + timeout + "ms）");
            }
            string shown = FormatBytes(resp, respHex);
            AutomationContext.SetVariable(varName, shown);
            SetSummary(string.Format("串口发送: 发 {0} 字节，收 {1} 字节 → {2} = {3}",
                payload.Length, resp.Length, varName, shown.Length <= 60 ? shown : shown.Substring(0, 60) + "…"));
            Add(R.Int("接收字节", resp.Length, "字节"));
            Add(R.Text("应答", shown.Length <= 400 ? shown : shown.Substring(0, 400) + "…"));
            Finish(true, false, "收发成功；应答已写入全局变量 " + varName);
            return PassThrough(srcMat);
        }

        /// <summary>读到"有数据但暂时没有更多"或超时为止（与 TCP 侧同一口径）</summary>
        internal static byte[] ReadUntil(SerialPortNative port, int timeoutMs, int maxBytes)
        {
            using var ms = new MemoryStream();
            int deadline = Environment.TickCount + Math.Max(10, timeoutMs);
            byte[] buf = new byte[512];
            bool gotAny = false;
            while (Environment.TickCount < deadline && ms.Length < maxBytes)
            {
                int n = port.Read(buf, buf.Length);
                if (n > 0)
                {
                    ms.Write(buf, 0, n);
                    gotAny = true;
                    continue;
                }
                if (gotAny) break;
                System.Threading.Thread.Sleep(5);
            }
            return gotAny ? ms.ToArray() : Array.Empty<byte>();
        }
    }

    /// <summary>
    /// 串口接收：只读（不发送）。用于设备主动上报（称重表连续输出、扫码枪触发输出）。
    /// 字符串槽 0 = 写进哪个全局变量（空 =「串口结果」）。
    /// </summary>
    public class SerialReceiveTask : CommNodeTaskBase
    {
        public override string TaskName => "串口接收";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "超时(毫秒)", Min = 10, Max = 60000, DefaultValue = 800,
                DisplayFormat = "超时:{0}ms", Group = "接收",
                Tip = "等待数据的最长时间；超时按失败处理（不写空串）。" },
            new TaskParamDesc { ParamName = "最大字节", Min = 1, Max = 65535, DefaultValue = 1024,
                DisplayFormat = "上限:{0}", Group = "接收",
                Tip = "单次最多接收字节数，超过部分丢弃并记日志。" },
            new TaskParamDesc { ParamName = "清空缓冲 0不清1清", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "清缓冲:{0}", Group = "接收",
                Tip = "1 = 接收前先丢弃串口缓冲里的残留数据。\n" +
                      "设备连续输出（如称重表 10Hz）时不要清，会把正常数据丢掉。" },
            new TaskParamDesc { ParamName = "数据格式 0十六进制1文本", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "格式:{0}", Group = "接收",
                Tip = "写进变量的形式；文本设备（称重、扫码）选文本。" },
        };

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            ClearItems();
            int timeout = p.Length > 0 ? Math.Max(10, p[0]) : 800;
            int maxBytes = p.Length > 1 ? Math.Max(1, p[1]) : 1024;
            bool flushFirst = p.Length > 2 && p[2] == 1;
            bool hex = p.Length > 3 && p[3] == 0;

            string varName = Slot(0);
            if (varName.Length == 0) varName = "串口结果";

            Add(R.Text("通道", "串口"));
            Add(R.Text("变量名", varName));

            if (DryRun)
            {
                SetSummary("串口接收: 干跑不接收（超时 " + timeout + "ms）");
                Add(R.Text("判定", "—（干跑未接收）"));
                return PassThrough(srcMat);
            }

            var port = CommHub.SerialClient;
            if (port == null || !port.IsOpen)
            {
                SetSummary("串口接收: 失败 —— 串口未打开");
                Add(R.Text("判定", "—（串口未打开，未接收）"));
                throw new InvalidOperationException("串口接收：串口未打开（先在采集页连接串口）");
            }
            if (flushFirst) port.Flush();

            byte[] data = SerialSendTask.ReadUntil(port, timeout, maxBytes);
            if (data == null || data.Length == 0)
            {
                SetSummary("串口接收: 失败 —— 超时（" + timeout + "ms 内没收到数据）");
                Add(R.Text("判定", "—（超时）"));
                throw new InvalidOperationException("串口接收：超时（" + timeout + "ms）");
            }
            string shown = FormatBytes(data, hex);
            AutomationContext.SetVariable(varName, shown);
            SetSummary(string.Format("串口接收: {0} 字节 → {1} = {2}",
                data.Length, varName, shown.Length <= 60 ? shown : shown.Substring(0, 60) + "…"));
            Add(R.Int("接收字节", data.Length, "字节"));
            Add(R.Text("数据", shown.Length <= 400 ? shown : shown.Substring(0, 400) + "…"));
            Finish(true, false, "接收成功；数据已写入全局变量 " + varName);
            return PassThrough(srcMat);
        }
    }
}
