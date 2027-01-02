namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「椭圆拟合」的强类型参数，字段顺序与 <c>EllipseFitTask.ParamDescriptions</c> 的 10 个槽位一一对应：
    /// 0 取样方式 0轮廓1亚像素 / 1 阈值 / 2 极性 0亮1暗 / 3 扫描步长 / 4 最小面积% /
    /// 5 最大椭圆数 / 6 拟合方法 0代数1几何精修 / 7 精修迭代 / 8 边缘点上限 / 9 像素当量（微米）。
    /// 手动画点分支只用到 6/7/9 三个槽位，与自动取样分支共用这一份参数；槽位 9 的 /1000 换算留在算子内部。
    /// </summary>
    public sealed record EllipseFitParams(
        int SampleMode,
        int Threshold,
        int Polarity,
        int ScanStep,
        double MinAreaPercent,
        int MaxEllipses,
        int FitMethod,
        int RefineIterations,
        int MaxPoints,
        int MicronPerPixel) : ITaskParams;
}
