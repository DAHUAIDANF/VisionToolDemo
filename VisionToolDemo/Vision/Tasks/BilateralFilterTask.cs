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
                Tip = "邻域直径 d（像素），越大越平滑也越慢。5~9 适合轻降噪；d 越大 sigma 参数的影响越弱。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "颜色容差",
                Min = 1,
                Max = 150,
                DefaultValue = 75,
                DisplayFormat = "sigmaC:{0}",
                Tip = "sigmaColor：允许多大的灰度/颜色差参与平均。加大=连差异大的像素也平均（边缘变糊），减小=只平滑相近像素（保边强、降噪弱）。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "空间容差",
                Min = 1,
                Max = 150,
                DefaultValue = 75,
                DisplayFormat = "sigmaS:{0}",
                Tip = "sigmaSpace：空间权重的衰减半径。加大=远处像素也参与（更强平滑），减小=只用近邻（保留细节）。",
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