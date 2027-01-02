using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// TCP 发送：把一串报文发给采集页已连接的 TCP 设备，可选等它的应答。
    /// 字符串槽 0 = 要发送的内容；槽 1 = 写进哪个全局变量（空 =「TCP结果」）。
    /// </summary>
    public class TcpSendTask : CommNodeTaskBase
    {
        public override string TaskName => "TCP发送";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "内容格式 0十六进制1文本", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "格式:{0}", Group = "发送",
                Tip = "0 = 按十六进制解析（用空格/逗号分隔，如 01 03 00 00 00 0A）；\n" +
                      "1 = 按 UTF-8 文本发送。\n" +
                      "十六进制里出现非法字符时直接报错，绝不把半截报文发出去。" },
            new TaskParamDesc { ParamName = "追加回车换行 0不加1加", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "结尾:{0}", Group = "发送",
                Tip = "很多文本协议（AT 指令、老测试仪）以 \\r\\n 作为一帧结束；\n" +
                      "十六进制模式下一般不加（报文自带长度或结束符）。" },
            new TaskParamDesc { ParamName = "等待响应 0不等1等", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "响应:{0}", Group = "接收",
                Tip = "1 = 发完立即读应答，把应答写进变量（一条指令一个应答的协议用这个）；\n" +
                      "0 = 只发不等（广播、触发信号、日志上报这类没有应答的）。" },
            new TaskParamDesc { ParamName = "响应格式 0十六进制1文本", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "响应:{0}", Group = "接收",
                Tip = "把应答写进变量时的形式。二进制协议选十六进制，文本协议选文本；\n" +
                      "含不可打印字符时会自动改写成十六进制并在摘要里提示。" },
            new TaskParamDesc { ParamName = "超时(毫秒)", Min = 10, Max = 60000, DefaultValue = 1500,
                DisplayFormat = "超时:{0}ms", Group = "接收",
                Tip = "等应答的最长时间。条码枪通常 50ms 内回来，老网关可能 1~2 秒；\n" +
                      "设太短会把「设备慢」误报成「通信失败」，设太长会在设备掉线时卡住整条流程。" },
        };

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            ClearItems();
            bool hex = p.Length > 0 && p[0] == 0;
            bool addCrLf = p.Length > 1 && p[1] == 1;
            bool waitResp = p.Length > 2 && p[2] == 1;
            bool respHex = p.Length > 3 && p[3] == 0;
            int timeout = p.Length > 4 ? Math.Max(10, p[4]) : 1500;

            string content = Slot(0);
            string varName = Slot(1);
            if (varName.Length == 0) varName = "TCP结果";

            byte[] payload = PayloadCodec.ParsePayload(content, hex);
            if (payload == null)
            {
                SetSummary("TCP发送: 内容不是合法十六进制 —— " + content);
                Add(R.Text("通道", "TCP"));
                Add(R.Text("判定", "—（发送前就失败了）"));
                throw new InvalidOperationException("TCP发送：内容不是合法十六进制（" + content + "）");
            }
            string text = addCrLf && !hex ? content + "\r\n" : content;
            if (addCrLf && !hex) payload = PayloadCodec.ParsePayload(text, false);

            Add(R.Text("通道", "TCP"));
            Add(R.Text("变量名", varName));
            Add(R.Int("发送字节", payload.Length, "字节"));

            if (DryRun)
            {
                string preview = hex ? ToHex(payload) : text;
                SetSummary("TCP发送: 干跑不发送 —— " + preview.Length + " 字符");
                Add(R.Text("报文", preview));
                Finish(true, false, "干跑模式：没有真实发送，只验证报文构造");
                return PassThrough(srcMat);
            }

            var client = CommHub.TcpClient;
            if (client == null || !client.IsConnected)
            {
                SetSummary("TCP发送: 失败 —— TCP 通道未连接");
                Add(R.Text("判定", "—（通道未连接，未发送）"));
                throw new InvalidOperationException("TCP发送：TCP 通道未连接（先在采集页连接 TCP 设备）");
            }

            string err;
            if (waitResp)
            {
                err = client.SendReceive(payload, out byte[] resp, timeout);
                if (err != null)
                {
                    SetSummary("TCP发送: 失败 —— " + err);
                    Add(R.Text("判定", "—（" + err + "）"));
                    throw new InvalidOperationException("TCP发送失败：" + err);
                }
                int n = resp?.Length ?? 0;
                string shown = FormatBytes(resp, respHex);
                AutomationContext.SetVariable(varName, shown);
                SetSummary(string.Format("TCP发送: 发 {0} 字节，收 {1} 字节 → {2} = {3}",
                    payload.Length, n, varName, Shorten(shown)));
                Add(R.Int("接收字节", n, "字节"));
                Add(R.Text("应答", Shorten(shown)));
                Add(R.Text("应答原文", shown.Length > 400 ? shown.Substring(0, 400) + "…" : shown));
                Finish(true, false, "收发成功；应答已写入全局变量 " + varName);
            }
            else
            {
                err = client.Send(payload);
                if (err != null)
                {
                    SetSummary("TCP发送: 失败 —— " + err);
                    Add(R.Text("判定", "—（" + err + "）"));
                    throw new InvalidOperationException("TCP发送失败：" + err);
                }
                AutomationContext.SetVariable(varName, "已发送");
                SetSummary(string.Format("TCP发送: 已发 {0} 字节（不等应答）", payload.Length));
                Finish(true, false, "发送成功；未等待应答");
            }
            return PassThrough(srcMat);
        }

        private static string Shorten(string s)
        {
            if (string.IsNullOrEmpty(s)) return "（空）";
            s = s.Replace("\r", "\\r").Replace("\n", "\\n");
            return s.Length <= 60 ? s : s.Substring(0, 60) + "…";
        }
    }
}
