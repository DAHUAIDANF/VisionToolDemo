using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 相机取图：从采集页已连接的相机抓一帧，作为当前图像继续处理。
    ///
    /// 生产语义（重要）：取帧失败必须让本步失败。
    /// 早期版本失败时返回"上一张输入图"继续跑，产线上会拿陈旧帧判 OK（错判放行），已改为抛异常，
    /// 由链执行器标记该步 NG 并停止后续步骤。干跑模式（DryRun）不碰硬件。
    /// </summary>
    public class CameraGrabTask : IVisionTask, IResultReporter
    {
        public string TaskName => "相机取图";

        public string LastSummary { get; private set; } = "";

        public TaskParamDesc[] ParamDescriptions => Array.Empty<TaskParamDesc>();

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            if (AutomationContext.DryRun)
            {
                LastSummary = "相机取图: 干跑不执行（不访问相机）";
                return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
            }

            using var frame = CommHub.TryGrabCamera();
            if (frame == null || frame.Empty())
            {
                var cam = CommHub.CurrentCamera();
                string why = cam == null ? "相机未连接（先在“采集”页连接相机）" : cam.Status;
                LastSummary = "相机取图: 失败 —— " + why;
                throw new InvalidOperationException("相机取图失败：" + why);
            }
            LastSummary = string.Format("相机取图: {0}x{1}", frame.Cols, frame.Rows);
            return frame.Clone();   // 返回独立帧：调用方负责释放
        }
    }
}
