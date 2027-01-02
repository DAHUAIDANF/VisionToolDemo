namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「脏污坏点检测」的强类型参数，字段顺序与 <c>DirtDeadPixelTask.ParamDescriptions</c> 的 10 个槽位一一对应：
    /// 0 检测 0亮点1暗点2两者 / 1 形态学核 / 2 对比度门限 / 3 最小面积 / 4 最大面积 /
    /// 5 多帧判定σ倍数 / 6 输出 0标注1掩膜2统计图 / 7 重置累积 0否1是 / 8 缺陷数上限 / 9 面积占比上限（×1000）。
    /// 形态学核强制奇数（偶数 +1、小于 3 提到 3）和"最大面积不小于最小面积"留在算子内部，是算法硬要求。
    /// </summary>
    public sealed record DirtDeadPixelParams(
        int Kind,
        int KernelSize,
        int ContrastThresh,
        int MinArea,
        int MaxArea,
        double SigmaMultiple,
        int OutputMode,
        int ResetAccum,
        int CountLimit,
        int AreaLimitX1000) : ITaskParams;
}
