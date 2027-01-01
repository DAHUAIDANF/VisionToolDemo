using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// MQTT 发布：向采集页已连接的 MQTT 服务端发布一条报文（产线上报结果/联动下游）。
    ///
    /// - 主题 = 节点字符串槽 0（未接节点图时为空 → 显性报错，不猜）
    /// - 内容 = 节点字符串槽 1（支持 {变量}，如 {检测结果}）
    /// - 参数：QoS（0/1）、保留标志（retain）
    /// 失败必须让本步失败（生产口径）：链路没连上/发布被拒都抛异常，链不会显示 OK。
    /// </summary>
    public class MqttPublishTask : IVisionTask, INodeStringSource, IResultReporter
    {
        public string TaskName => "MQTT发布";

        public string LastSummary { get; private set; } = "";

        public Func<int, string> NodeStringProvider { get; set; }

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                ParamName = "QoS 0最多一次1至少一次",
                Min = 0,
                Max = 1,
                DefaultValue = 0,
                DisplayFormat = "QoS:{0}",
                Tip = "0=最多一次（快，可能丢）1=至少一次（服务端确认，产线上报建议 1）；QoS2 在采集场景无收益，不支持",
            },
            new TaskParamDesc
            {
                ParamName = "保留标志 0否1是",
                Min = 0,
                Max = 1,
                DefaultValue = 0,
                DisplayFormat = "保留:{0}",
                Tip = "1=服务端保留该主题最后一条，新订阅者连上就能拿到；1 只用于状态类主题，不要用于逐件结果",
            },
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            int qos = paramValues.Length > 0 ? Math.Clamp(paramValues[0], 0, 1) : 0;
            bool retain = paramValues.Length > 1 && paramValues[1] == 1;

            string topic = AutomationContext.ExpandVariables((NodeStringProvider?.Invoke(0) ?? "").Trim());
            string payload = AutomationContext.ExpandVariables(NodeStringProvider?.Invoke(1) ?? "");

            if (CommHub.CommDryRun)
            {
                // 干跑模式：不实际发外部报文
                LastSummary = "MQTT发布: 干跑不执行（" + (topic.Length == 0 ? "主题未填" : topic) + "）";
                return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
            }

            if (topic.Length == 0)
            {
                LastSummary = "MQTT发布: 失败 —— 主题为空";
                throw new InvalidOperationException("MQTT发布失败：主题为空（在节点的字符串参数里填主题，如 vision/line1/result）");
            }

            string err = CommHub.PublishMqtt(topic, payload, qos, retain);
            if (err != null)
            {
                LastSummary = "MQTT发布: 失败 —— " + err;
                throw new InvalidOperationException("MQTT发布失败：" + err);
            }

            string shown = payload.Length > 60 ? payload.Substring(0, 60) + "…" : payload;
            LastSummary = string.Format("MQTT发布: {0} = {1}（QoS{2}{3}）", topic, shown, qos, retain ? "，保留" : "");
            return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
        }
    }
}

