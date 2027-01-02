using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Calib;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 手眼标定：相机坐标 → 机械手坐标的固定变换（旋转 + 平移 + 单一缩放，4 参数）。
    ///
    /// 与九点标定的区别（现场最容易混的地方）：
    ///   · 九点标定解决"图像像素 → 台面/世界坐标"（相机固定看台面）；
    ///   · 手眼标定解决"相机坐标系 → 机械手坐标系"（相机装在手上随动，或固定在旁边）。
    ///   两个都做完，定位结果才能直接下发抓取：机械点 = 手眼(九点(像素))。
    ///
    /// 约束：只解刚体。物理上"相机相对机械手只可能转个角度、缩一点点"，
    /// 多给的自由度只会去拟合示教噪声，抓取位置反而飘。
    /// </summary>
    public class HandEyeCalibTask : CalibTaskBase
    {
        public override string TaskName => "手眼标定";

        protected override string Kind => "hand-eye";

        public override TaskParamDesc[] ParamDescriptions =>
        [
            LimitParam(),
            UnitParam(),
            MinPairsParam(),
            WriteFileParam(),
            PairFileParam(),
        ];

        protected override Mat ExecuteCore(Mat srcMat, int[] paramValues)
        {
            int i = 0;
            int limitUm = paramValues != null && paramValues.Length > i++ ? Math.Max(0, paramValues[0]) : 0;
            int unitMode = paramValues != null && paramValues.Length > i++ ? Math.Clamp(paramValues[1], 0, 1) : 0;
            int minPairs = paramValues != null && paramValues.Length > i++ ? Math.Max(3, paramValues[2]) : 3;
            bool writeFile = (paramValues != null && paramValues.Length > i++ ? paramValues[3] : 1) != 0;
            string slot = NodeText;

            if (AutomationContext.DryRun) writeFile = false;

            var pairs = LoadPairs(slot, minPairs);
            if (pairs == null)
            {
                Affine = null;
                Passed = false;
                return srcMat != null && !srcMat.IsDisposed && !srcMat.Empty() ? srcMat.Clone() : new Mat();
            }

            var sol = PointPairCalib.SolveRigid(pairs);
            return Report(srcMat, sol, ResolvePairPath(slot), unitMode, limitUm, writeFile);
        }
    }
}
