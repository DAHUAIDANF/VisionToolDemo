using System;
using System.Collections.Generic;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Calib;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 九点标定：把"图像像素坐标"换算成"机械/世界坐标"（6 参数仿射）。
    ///
    /// 现场为什么必须有这个：
    ///   现有「标定」算子只给一个 mm/px 比例尺，能报"这个孔 3.21mm"，
    ///   但给不出"这个孔在机械坐标系的哪个位置、件转了几度"。机械手抓取、PLC 补偿、
    ///   MES 记录位置全都要后者。所以这一步是"检测软件"变成"产线设备"的分界线。
    ///
    /// 用法（示教一次，换产品换表）：
    ///   1) 在机械坐标系里点 9 个位置（视野四角+中心，最好覆盖整个工作范围）；
    ///   2) 每个位置让相机看一下同一个特征（十字/圆点），记下两个坐标；
    ///   3) 写进 CSV：像素X,像素Y,机械X,机械Y（一行一组），路径填到「点对文件」；
    ///   4) 运行本算子：给出缩放/旋转/镜像/残差，并把 6 参数变换写成 JSON。
    ///
    /// 选仿射（默认）还是刚体：仿射能吸收"相机装歪 + 镜头非方像素 + 图像被拉伸过"；
    /// 但自由度多也会去拟合噪声。如果确认机械与相机只存在旋转+平移，用刚体更稳。
    /// </summary>
    public class NPointCalibTask : CalibTaskBase
    {
        public override string TaskName => "九点标定";

        protected override string Kind => "nine-point";

        public override TaskParamDesc[] ParamDescriptions =>
        [
            new TaskParamDesc
            {
                ParamName = "模型 0仿射 1刚体",
                Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "模型:{0}", Group = "标定",
                Tip = "0（默认）= 6 参数仿射：允许横纵不等比、允许斜切，能吸收相机装歪与镜头非方像素。\n" +
                      "1 = 4 参数刚体：只允许旋转+平移+单一缩放，自由度少、抗噪，但像素若是非方形会算出偏差。\n" +
                      "不确定就先用 0，看残差；残差明显偏大（>0.2mm）且点都示教得很准时再试 1 对比。",
            },
            LimitParam(),
            UnitParam(),
            MinPairsParam(),
            WriteFileParam(),
            PairFileParam(),
        ];

        protected override Mat ExecuteCore(Mat srcMat, int[] paramValues)
        {
            int i = 0;
            int model = paramValues != null && paramValues.Length > i++ ? Math.Clamp(paramValues[0], 0, 1) : 0;
            int limitUm = paramValues != null && paramValues.Length > i++ ? Math.Max(0, paramValues[1]) : 0;
            int unitMode = paramValues != null && paramValues.Length > i++ ? Math.Clamp(paramValues[2], 0, 1) : 0;
            int minPairs = paramValues != null && paramValues.Length > i++ ? Math.Max(3, paramValues[3]) : 3;
            bool writeFile = (paramValues != null && paramValues.Length > i++ ? paramValues[4] : 1) != 0;
            string slot = NodeText;

            if (AutomationContext.DryRun) writeFile = false;   // 干跑不落盘

            var pairs = LoadPairs(slot, minPairs);
            if (pairs == null)
            {
                // 读不到点对：结果照样要能看（点对数 0 + 原因），不抛异常
                Affine = null;
                Passed = false;
                return srcMat != null && !srcMat.IsDisposed && !srcMat.Empty() ? srcMat.Clone() : new Mat();
            }

            var sol = model == 1 ? PointPairCalib.SolveRigid(pairs) : PointPairCalib.SolveAffine(pairs);
            string pairPath = ResolvePairPath(slot);
            return Report(srcMat, sol, pairPath, unitMode, limitUm, writeFile);
        }
    }
}
