using System;
using System.Threading;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// MQTT 读取：从采集页已连接的 MQTT 订阅中取某主题最近一条报文，写进全局变量。
    ///
    /// - 主题 = 节点字符串槽 0（留空 = 取最近收到的任意一条；可填通配主题，如 车间/+/温度）
    /// - 结果变量名 = 节点字符串槽 1（留空写「MQTT结果」）
    /// - 参数：等待超时（毫秒）—— 产线上报文可能比图像晚到，给一段等待窗口，
    ///   等到就写变量；超时仍没有则**显性失败**（不能把"没数据"当 0 往下游算）。
    /// </summary>
    public class MqttReadTask : IVisionTask, INodeStringSource, IResultReporter
    {
        public string TaskName => "MQTT读取";

        public string LastSummary { get; private set; } = "";

        public Func<int, string> NodeStringProvider { get; set; }

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                ParamName = "等待超时（毫秒）",
                Min = 100,
                Max = 60000,
                DefaultValue = 3000,
                DisplayFormat = "超时:{0}ms",
                Tip = "等报文的最长时间；0 不建议。产线联动一般 1000~5000ms，超过说明对方没发或主题配错",
            },
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            int timeoutMs = paramValues.Length > 0 ? Math.Clamp(paramValues[0], 100, 60000) : 3000;

            string topic = AutomationContext.ExpandVariables((NodeStringProvider?.Invoke(0) ?? "").Trim());
            string varName = AutomationContext.ExpandVariables((NodeStringProvider?.Invoke(1) ?? "").Trim());
            if (varName.Length == 0) varName = "MQTT结果";

            if (CommHub.CommDryRun)
            {
                LastSummary = string.Format("MQTT读取: 干跑不执行（{0}）", varName);
                return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
            }

            long deadline = Environment.TickCount64 + timeoutMs;
            string payload = null;
            string err;
            while (true)
            {
                err = CommHub.ReadMqtt(topic, out payload, out DateTime timeUtc);
                if (err == null)
                {
                    AutomationContext.SetVariable(varName, payload);
                    string shown = payload.Length > 60 ? payload.Substring(0, 60) + "…" : payload;
                    LocalLastTime = timeUtc;
                    LastSummary = string.Format("MQTT读取: {0} ← {1} = {2}", varName,
                        topic.Length == 0 ? "最近一条" : topic, shown);
                    return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
                }

                // 只有"还没收到"值得继续等；未连接/主题错这类立刻失败，别空转超时
                if (!err.Contains("尚未收到", StringComparison.Ordinal))
                {
                    LastSummary = "MQTT读取: 失败 —— " + err;
                    AutomationContext.SetVariable(varName, "读失败:" + err);
                    throw new InvalidOperationException("MQTT读取失败：" + err);
                }
                if (Environment.TickCount64 >= deadline) break;
                Thread.Sleep(50);
            }

            LastSummary = "MQTT读取: 失败 —— " + err;
            AutomationContext.SetVariable(varName, "读失败:" + err);
            throw new InvalidOperationException("MQTT读取失败（等待 " + timeoutMs + "ms）：" + err);
        }

        /// <summary>本次取到报文的服务端时间（UTC），供明细展示</summary>
        public DateTime LocalLastTime { get; private set; }
    }
}

