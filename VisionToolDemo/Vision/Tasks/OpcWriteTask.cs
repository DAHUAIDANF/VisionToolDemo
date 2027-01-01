using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// OPC UA 写入：向采集页已连接的 OPC UA 会话写一个节点值（下发给 PLC/上位机做联动）。
    ///
    /// - 节点标识 = 节点字符串槽 0（如 ns=2;s=通道1.设定值）
    /// - 值 = 节点字符串槽 1（支持 {变量}；按节点真实数据类型自动转换，OPC UA 服务端不做隐式转换）
    /// - 参数：写后读回校验 0=关 1=开 —— 生产上写成功不等于写对了，默认校验。
    /// 写失败/校验不符都必须让本步失败。
    /// </summary>
    public class OpcWriteTask : IVisionTask, INodeStringSource, IResultReporter
    {
        public string TaskName => "OPC写入";

        public string LastSummary { get; private set; } = "";

        public Func<int, string> NodeStringProvider { get; set; }

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                ParamName = "写后读回校验 0关1开",
                Min = 0,
                Max = 1,
                DefaultValue = 1,
                DisplayFormat = "校验:{0}",
                Tip = "1=写完立刻读回并比对（产线下发设定值建议开）；0=只按服务端返回的状态码判定",
            },
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            bool verify = paramValues.Length == 0 || paramValues[0] != 0;

            string nodeText = AutomationContext.ExpandVariables((NodeStringProvider?.Invoke(0) ?? "").Trim());
            string value = AutomationContext.ExpandVariables((NodeStringProvider?.Invoke(1) ?? "").Trim());

            if (CommHub.CommDryRun)
            {
                LastSummary = "OPC写入: 干跑不执行（" + (nodeText.Length == 0 ? "节点未填" : nodeText) + " = " + value + "）";
                return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
            }

            if (nodeText.Length == 0)
            {
                LastSummary = "OPC写入: 失败 —— 节点标识为空";
                throw new InvalidOperationException("OPC写入失败：节点标识为空（如 ns=2;s=通道1.设定值）");
            }

            string err = CommHub.WriteOpc(nodeText, value);
            if (err != null)
            {
                LastSummary = "OPC写入: 失败 —— " + err;
                throw new InvalidOperationException("OPC写入失败：" + err);
            }

            if (verify)
            {
                // 写后读回：把"接受了但没生效"（服务端缓冲/映射错）挡在产线之前
                string revErr = CommHub.ReadOpc(nodeText, out string back, out string typeName);
                if (revErr != null)
                {
                    LastSummary = "OPC写入: 失败 —— 写后读回失败：" + revErr;
                    throw new InvalidOperationException("OPC写入后读回失败：" + revErr);
                }
                string normWant = Normalize(value);
                string normGot = Normalize(back);
                if (!string.Equals(normWant, normGot, StringComparison.Ordinal))
                {
                    string t = string.Format("写后读回不一致（写入 {0}，读回 {1}，类型 {2}）", value, back, typeName);
                    LastSummary = "OPC写入: 失败 —— " + t;
                    throw new InvalidOperationException("OPC写入失败：" + t);
                }
                LastSummary = string.Format("OPC写入: {0} = {1}（读回校验通过，类型 {2}）", nodeText, back, typeName);
            }
            else
            {
                LastSummary = string.Format("OPC写入: {0} = {1}（未做读回校验）", nodeText, value);
            }

            return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
        }

        /// <summary>比对前的归一化：数值文本 "1" 与 "1.0"、"真" 与 "true" 视为同一值</summary>
        public static string Normalize(string s)
        {
            string t = (s ?? "").Trim();
            if (t.Length == 0) return "";
            if (t == "真") return "true";
            if (t == "假") return "false";
            if (double.TryParse(t, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double d))
                return d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            if (bool.TryParse(t, out bool b)) return b ? "true" : "false";
            return t;
        }
    }
}


