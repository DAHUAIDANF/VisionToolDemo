using System;
using System.Globalization;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// OPC UA 服务端写：把本轮结果放进**本机** OPC UA 服务端的节点里，
    /// 让上位机 / MES / 别人的 PLC 用标准 OPC UA 客户端读走。
    ///
    /// 和「OPC写入」的区别（现场最容易搞混，两个名字只差一个字）：
    ///   · OPC写入     = 本软件当**客户端**，往别人的 OPC UA 服务器写（下发设定值）；
    ///   · OPC服务端写 = 本软件当**服务端**，把值放到自己的节点里等别人来读（上报结果）。
    ///
    /// 节点固定为「判定 / 结果1..结果8 / 说明 / 时间」，名字固定上游一次配好就不用改。
    /// 写「判定」时会顺带刷新「时间」，上位机看时间就知道数据是不是新的 ——
    /// 这是现场判断"卡在旧值"最快的一招。
    /// </summary>
    public class OpcServerWriteTask : CommNodeTaskBase
    {
        public override string TaskName => "OPC服务端写";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "写入项 0判定1-8结果9说明", Min = 0, Max = 9, DefaultValue = 0,
                DisplayFormat = "项:{0}", Group = "上报",
                Tip = "0 = 判定（写 1=OK / 0=NG）；\n" +
                      "1~8 = 结果1~结果8（数值，按「常量值」÷100 写入；来源=变量时取变量里第一个数）；\n" +
                      "9 = 说明（字符串，取【节点属性 → 输入内容】里的文字，支持 {变量}）。" },
            new TaskParamDesc { ParamName = "值来源 0变量1常量", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "来源:{0}", Group = "上报",
                Tip = "0 = 取**全局变量**（变量名填在节点属性输入内容）；\n" +
                      "1 = 写下面这个常量（判定项：>=1 写 1、否则写 0；结果项：÷100 后写入）。" },
            new TaskParamDesc { ParamName = "常量值 ×100", Min = -1000000, Max = 1000000, DefaultValue = 0,
                DisplayFormat = "常量:{0}", Group = "上报",
                Tip = "来源=常量时用。结果项按 ÷100 解释（写 1250 → 上位机读到 12.5）；\n" +
                      "判定项只看是否 >=1，用作固定标志位（如常写 1 表示本机在线）。" },
        };

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            ClearItems();
            int which = p.Length > 0 ? Math.Clamp(p[0], 0, 9) : 0;
            bool fromVar = p.Length > 1 ? p[1] == 0 : true;
            int constant = p.Length > 2 ? p[2] : 0;

            string name = which == 0 ? "判定" : which == 9 ? "说明" : "结果" + which;
            string varName = Slot(0);
            string raw = "";
            if (fromVar && varName.Length > 0) AutomationContext.TryResolveVariable(varName, out raw);
            raw ??= "";

            Add(R.Text("通道", "OPC UA 服务端"));
            Add(R.Text("节点", name));
            Add(R.Text("服务状态", CommHub.OpcServer?.Status ?? "未启动"));

            object value;
            string shown;
            if (which == 9)
            {
                // 说明是纯文本：来源标记只影响"取变量还是取节点文字"
                value = fromVar ? raw : varName;
                shown = (string)value;
            }
            else if (which == 0)
            {
                bool ok;
                if (fromVar)
                    ok = IsOkText(raw);
                else
                    ok = constant >= 1;
                value = ok ? 1 : 0;
                shown = ok ? "1（OK）" : "0（NG）";
                if (fromVar && varName.Length == 0)
                {
                    // 没填变量名时不能猜 OK —— 猜错等于谎报良品
                    SetSummary("OPC服务端写: 失败 —— 来源=变量但没填变量名");
                    Add(R.Text("判定", "—（没填变量名）"));
                    throw new InvalidOperationException("OPC服务端写：来源=变量时必须填变量名（节点属性输入内容第一行）");
                }
            }
            else
            {
                double num;
                if (fromVar)
                {
                    if (varName.Length == 0)
                    {
                        SetSummary("OPC服务端写: 失败 —— 来源=变量但没填变量名");
                        Add(R.Text("判定", "—（没填变量名）"));
                        throw new InvalidOperationException("OPC服务端写：来源=变量时必须填变量名（节点属性输入内容第一行）");
                    }
                    if (!double.TryParse(FirstToken(raw), NumberStyles.Float, CultureInfo.InvariantCulture, out num))
                    {
                        SetSummary("OPC服务端写: 失败 —— 变量 " + varName + " 的值不是数字（" + raw + "）");
                        Add(R.Text("判定", "—（值不是数字）"));
                        throw new InvalidOperationException("OPC服务端写：变量里的值不是数字（" + raw + "）");
                    }
                }
                else num = constant / 100.0;
                value = num;
                shown = num.ToString("0.###", CultureInfo.InvariantCulture);
            }

            Add(R.Text("写入值", shown));

            if (DryRun)
            {
                SetSummary("OPC服务端写: 干跑不写 —— " + name + " = " + shown);
                Finish(true, false, "干跑模式：没有真实写入 OPC UA 服务端");
                return PassThrough(srcMat);
            }

            var srv = CommHub.OpcServer;
            if (srv == null || !srv.Running)
            {
                SetSummary("OPC服务端写: 失败 —— OPC UA 服务端未启动");
                Add(R.Text("判定", "—（服务端未启动）"));
                throw new InvalidOperationException("OPC服务端写：服务端未启动（采集页点「启动OPC服务」）");
            }

            srv.SetValue(name, value);
            if (which == 0) srv.SetValue("时间", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

            SetSummary("OPC服务端写: " + name + " = " + shown);
            Finish(true, true, "已写入 OPC UA 服务端；上位机可立即读到");
            return PassThrough(srcMat);
        }

        /// <summary>变量里可能是一串（"1,2,3"），结果项只取第一个数</summary>
        private static string FirstToken(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string[] parts = raw.Split(new[] { ',', '，', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0] : "";
        }

        /// <summary>
        /// 判定文本认这些：1/ok/true/yes/pass/合格/通过/良品（大小写不敏感）。
        /// 其余一律按 NG —— 现场宁可误报，也不要"看不懂就当 OK"。
        /// </summary>
        private static bool IsOkText(string raw)
        {
            string t = (raw ?? "").Trim().ToLowerInvariant();
            if (t.Length == 0) return false;
            if (t == "1" || t == "true" || t == "ok" || t == "yes" || t == "pass") return true;
            return t.Contains("合格") || t.Contains("通过") || t.Contains("良品") || t.Contains("ok");
        }
    }
}
