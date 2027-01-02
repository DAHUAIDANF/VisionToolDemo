using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>HSV 颜色提取算子：按 H/S/V 范围框选颜色区域，输出该颜色的原图内容。
    /// 参数：H/S/V 各自的高低位。常用于按颜色挑目标（如红色喷码）。</summary>
    public class HsvRangeTask : IVisionTask, IResultReporter
    {
        public string TaskName => "HSV颜色提取";

        /// <summary>最近一次 Execute 的结果摘要（范围内像素占比）</summary>
        public string LastSummary { get; private set; } = "";

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                ParamName = "色相下限",
                Min = 0,
                Max = 179,
                DefaultValue = 0,
                DisplayFormat = "H低:{0}",
                Tip = "H 通道下限（OpenCV 色相范围 0~179，不是 0~360）。红色跨 0 时需分两段（0~10 与 170~179）。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "色相上限",
                Min = 0,
                Max = 179,
                DefaultValue = 30,
                DisplayFormat = "H高:{0}",
                Tip = "H 通道上限。下限大于上限表示跨 0 的环绕区间（如 170→10）。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "饱和度下限",
                Min = 0,
                Max = 255,
                DefaultValue = 120,
                DisplayFormat = "S低:{0}",
                Tip = "S 通道下限。灰白/反光区域的 S 很低，抬高它可先排除掉这些干扰。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "饱和度上限",
                Min = 0,
                Max = 255,
                DefaultValue = 255,
                DisplayFormat = "S高:{0}",
                Tip = "S 通道上限。要排除高饱和的异色干扰时降低它。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "明度下限",
                Min = 0,
                Max = 255,
                DefaultValue = 100,
                DisplayFormat = "V低:{0}",
                Tip = "V 通道下限。压掉暗背景与阴影区。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "明度上限",
                Min = 0,
                Max = 255,
                DefaultValue = 255,
                DisplayFormat = "V高:{0}",
                Tip = "V 通道上限。金属反光区 V 接近 255，压低它可把这些亮斑从目标里剔除。",
                ForceOdd = false
            }
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            if (srcMat == null || srcMat.Empty())
                return new Mat();
            LastSummary = "";
            Mat dst = new();
            // HSV 转换要求 8U / 32F，且输入必须是 3 通道 BGR。
            // 16 位 RAW 或单通道灰度直接进来都会抛异常，这里统一规整。
            using Mat bgr = VisionHelper.ToBgrCopy(srcMat);
            using (Mat hsv = new())
            using (Mat mask = new())
            {
                Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
                Cv2.InRange(hsv, new Scalar(paramValues[0], paramValues[2], paramValues[4]),
                                 new Scalar(paramValues[1], paramValues[3], paramValues[5]), mask);
                Cv2.BitwiseAnd(bgr, bgr, dst, mask);

                int total = mask.Rows * mask.Cols;
                int kept = Cv2.CountNonZero(mask);
                LastSummary = $"HSV提取: 范围内 {100.0 * kept / total:F1}% ({kept} px)";
            }
            return dst;
        }
    }
}