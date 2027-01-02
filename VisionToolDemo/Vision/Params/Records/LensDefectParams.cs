namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「Lens缺陷检测」的强类型参数，字段顺序与 <c>LensDefectTask.ParamDescriptions</c> 的 10 个槽位一一对应：
    /// 0 二值阈值 / 1 极性 / 2 有效区收缩% / 3 背景核大小 / 4 缺陷对比度门限 /
    /// 5 检出 0暗于周围1亮于周围2两者 / 6 最小面积 / 7 最大面积 / 8 缺陷数上限 / 9 面积占比上限（×1000）。
    /// 背景核强制奇数（偶数 +1、小于 3 提到 3）留在算子内部。
    /// </summary>
    public sealed record LensDefectParams(
        int Threshold,
        int Polarity,
        int ShrinkPercent,
        int BackgroundKernel,
        int DiffThresh,
        int Kind,
        int MinArea,
        int MaxArea,
        int CountLimit,
        int AreaLimitX1000) : ITaskParams;
}
