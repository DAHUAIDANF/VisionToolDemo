namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「定位算子」的强类型参数，字段顺序与 <c>LocateTask.ParamDescriptions</c> 的 10 个槽位一一对应：
    /// 0 搜索范围 / 1 角度下限 / 2 角度上限 / 3 角度步长 / 4 最小分数 / 5 亚像素 /
    /// 6 粗定位降采样 / 7 精修轮数 / 8 输出单位 / 9 良品分数线。
    /// 角度上下限的"反了就互换"是算子自身的业务规则，留在算子内部（编解码只做区间夹取）。
    /// </summary>
    public sealed record LocateParams(
        int SearchPercent,
        int AngleLow,
        int AngleHigh,
        int AngleStep,
        int MinScore,
        int SubPixel,
        int CoarseDownsample,
        int RefineRounds,
        int OutputUnit,
        int PassPercent) : ITaskParams;
}
