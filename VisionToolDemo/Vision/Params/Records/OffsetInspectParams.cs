namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「异物偏位检测」的强类型参数，字段顺序与 <c>OffsetInspectTask.ParamDescriptions</c> 的 10 个槽位一一对应：
    /// 0 模式 0参考图1基准位置 / 1 阈值 / 2 极性 / 3 差分门限 / 4 先配准 / 5 最小异物面积 /
    /// 6 最小异物长度 / 7 偏位公差（像素） / 8 异物面积公差% / 9 像素当量（微米）。
    /// 槽位 9 的 /1000 换算留在算子内部。
    /// </summary>
    public sealed record OffsetInspectParams(
        int Mode,
        int Threshold,
        int Polarity,
        int DiffThresh,
        int DoAlign,
        double MinForeignArea,
        double MinForeignLength,
        double OffsetTolerance,
        double AreaTolerancePercent,
        int MicronPerPixel) : ITaskParams;
}
