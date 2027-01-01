using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>双边滤波算子：去噪的同时保留边缘（同时考虑空间距离和像素值差）。
    /// 参数：d 直径、sigmaColor（颜色差权重大小）、sigmaSpace（空间距离权重）。</summary>
    public class BilateralFilterTask : IVisionTask
    {
        public string TaskName => "双边滤波";

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                SupportRoi = true,
                ParamName = "直径",
                Min = 1,
                Max = 15,
                DefaultValue = 5,
                DisplayFormat = "d:{0}",
                Tip = "取值范围 1~15，默认 5；先按默认值跑通，再按实测结果微调。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "颜色容差",
                Min = 1,
                Max = 150,
                DefaultValue = 75,
                DisplayFormat = "sigmaC:{0}",
                Tip = "取值范围 1~150，默认 75；先按默认值跑通，再按实测结果微调。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "空间容差",
                Min = 1,
                Max = 150,
                DefaultValue = 75,
                DisplayFormat = "sigmaS:{0}",
                Tip = "取值范围 1~150，默认 75；先按默认值跑通，再按实测结果微调。",
                ForceOdd = false
            }
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            if (srcMat == null || srcMat.Empty())
                return new Mat();
            int d = paramValues[0];
            int sigmaC = paramValues[1];
            int sigmaS = paramValues[2];

            // 双边滤波只支持 8U / 32F。16 位 RAW 直接进来会抛异常，
            // 先统一归一化到 8U（见 VisionHelper.ToU8 的位深说明）。
            using Mat src8 = VisionHelper.ToU8(srcMat);
            Mat dst = new();
            Cv2.BilateralFilter(src8, dst, d, sigmaC, sigmaS);
            return dst;
        }
    }
}