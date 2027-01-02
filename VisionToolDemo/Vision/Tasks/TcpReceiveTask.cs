using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// TCP 接收：只读（不发送）采集页已连接 TCP 通道上的数据。
    /// 用于「设备自己按触发/定时主动上报」和「先发后收拆成两个节点」的协议。
    /// 字符串槽 0 = 写进哪个全局变量（空 =「TCP结果」）。
    /// </summary>
    public class TcpReceiveTask : CommNodeTaskBase
    {
        public override string TaskName => "TCP接收";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "超时(毫秒)", Min = 10, Max = 60000, DefaultValue = 1500,
                DisplayFormat = "超时:{0}ms", Group = "接收",
                Tip = "等待数据的最长时间。超时会明确报失败（不会静默写一个空串让下游继续算）。" },
            new TaskParamDesc { ParamName = "最大字节", Min = 1, Max = 65535, DefaultValue = 4096,
                DisplayFormat = "上限:{0}", Group = "接收",
                Tip = "本次最多接收多少字节。超过上限的部分会被下一条报文读到，\n" +
                      "所以长报文协议要把这里设够（配合设备手册里的最大帧长）。" },
            new TaskParamDesc { ParamName = "数据格式 0十六进制1文本", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "格式:{0}", Group = "接收",
                Tip = "写进变量时的形式：二进制协议选十六进制，文本协议选文本。" },
        };

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            ClearItems();
            int timeout = p.Length > 0 ? Math.Max(10, p[0]) : 1500;
            int maxBytes = p.Length > 1 ? Math.Max(1, p[1]) : 4096;
            bool hex = p.Length > 2 && p[2] == 0;

            string varName = Slot(0);
            if (varName.Length == 0) varName = "TCP结果";

            Add(R.Text("通道", "TCP"));
            Add(R.Text("变量名", varName));

            if (DryRun)
            {
                SetSummary("TCP接收: 干跑不接收（超时 " + timeout + "ms）");
                Add(R.Text("判定", "—（干跑未接收）"));
                return PassThrough(srcMat);
            }

            var client = CommHub.TcpClient;
            if (client == null || !client.IsConnected)
            {
                SetSummary("TCP接收: 失败 —— TCP 通道未连接");
                Add(R.Text("判定", "—（通道未连接，未接收）"));
                throw new InvalidOperationException("TCP接收：TCP 通道未连接（先在采集页连接 TCP 设备）");
            }

            string err = client.Receive(out byte[] data, timeout);
            if (err != null)
            {
                SetSummary("TCP接收: 失败 —— " + err);
                Add(R.Text("判定", "—（" + err + "）"));
                throw new InvalidOperationException("TCP接收失败：" + err);
            }
            if (data.Length > maxBytes)
            {
                var cut = new byte[maxBytes];
                Array.Copy(data, cut, maxBytes);
                data = cut;
                AppLog.Warn("TCP接收：收到 " + data.Length + " 字节，超过上限已截断");
            }
            string shown = FormatBytes(data, hex);
            AutomationContext.SetVariable(varName, shown);
            SetSummary(string.Format("TCP接收: {0} 字节 → {1} = {2}",
                data.Length, varName, shown.Length <= 60 ? shown : shown.Substring(0, 60) + "…"));
            Add(R.Int("接收字节", data.Length, "字节"));
            Add(R.Text("数据", shown.Length <= 400 ? shown : shown.Substring(0, 400) + "…"));
            Finish(true, false, "接收成功；数据已写入全局变量 " + varName);
            return PassThrough(srcMat);
        }
    }
}
