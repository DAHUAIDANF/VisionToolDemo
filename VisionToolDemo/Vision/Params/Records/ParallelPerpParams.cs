namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「平行垂直度」的强类型参数，字段顺序与 <c>ParallelPerpTask.ParamDescriptions</c> 的 10 个槽位一一对应：
    /// 0 判定 0平行1垂直 / 1 取样方式 0轮廓1边缘 / 2 阈值 / 3 极性 / 4 扫描步长 /
    /// 5 最大轮廓数 / 6 最小面积% / 7 区域分割轴 0上下1左右 / 8 像素当量（微米） / 9 角度公差（0.01度）。
    /// 手动画线分支与自动取样分支共用这一份参数；槽位 8 的 /1000 换算留在算子内部。
    /// </summary>
    public sealed record ParallelPerpParams(
        int VerdictMode,
        int SampleMode,
        int Threshold,
        int Polarity,
        int ScanStep,
        int MaxContours,
        int MinAreaPercent,
        int SplitAxis,
        int MicronPerPixel,
        int AngleToleranceX100) : ITaskParams;
}
