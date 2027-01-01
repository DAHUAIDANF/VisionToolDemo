using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// OPC UA 读取：从采集页已连接的 OPC UA 会话读一个节点值，写进全局变量。
    ///
    /// - 节点标识 = 节点字符串槽 0（如 ns=2;s=通道1.温度 / ns=2;i=1001）
    /// - 结果变量名 = 节点字符串槽 1（留空写「OPC结果」）
    /// - 参数：写变量内容 0=仅值 1=值+数据类型（产线记录里能追溯到类型更安全）
    /// 读失败（未连接/节点不存在/质量码坏）必须让本步失败。
    /// </summary>
    public class OpcReadTask : IVisionTask, INodeStringSource, IResultReporter
    {
        public string TaskName => "OPC读取";

        public string LastSummary { get; private set; } = "";

        public Func<int, string> NodeStringProvider { get; set; }

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                ParamName = "写入格式 0仅值1值加类型",
                Min = 0,
                Max = 1,
                DefaultValue = 0,
                DisplayFormat = "格式:{0}",
                Tip = "0=变量里只有值（如 36.5）1=变量里是 值|类型（如 36.5|Double），便于下游按类型处理",
            },
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            bool withType = paramValues.Length > 0 && paramValues[0] == 1;

            string nodeText = AutomationContext.ExpandVariables((NodeStringProvider?.Invoke(0) ?? "").Trim());
            string varName = AutomationContext.ExpandVariables((NodeStringProvider?.Invoke(1) ?? "").Trim());
            if (varName.Length == 0) varName = "OPC结果";

            if (CommHub.CommDryRun)
            {
                LastSummary = string.Format("OPC读取: 干跑不执行（{0}）", varName);
                return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
            }

            if (nodeText.Length == 0)
            {
                LastSummary = "OPC读取: 失败 —— 节点标识为空";
                throw new InvalidOperationException("OPC读取失败：节点标识为空（如 ns=2;s=通道1.温度）");
            }

            string err = CommHub.ReadOpc(nodeText, out string value, out string typeName);
            if (err != null)
            {
                LastSummary = "OPC读取: 失败 —— " + err;
                AutomationContext.SetVariable(varName, "读失败:" + err);
                throw new InvalidOperationException("OPC读取失败：" + err);
            }

            string text = withType ? value + "|" + typeName : value;
            AutomationContext.SetVariable(varName, text);
            LastSummary = string.Format("OPC读取: {0} ← {1} = {2}", varName, nodeText, value);
            return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
        }
    }
}

