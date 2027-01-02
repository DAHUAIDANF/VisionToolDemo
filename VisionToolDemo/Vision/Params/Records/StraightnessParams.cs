namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「直线度」的强类型参数，字段顺序与 <c>StraightnessTask.ParamDescriptions</c> 的 9 个槽位一一对应：
    /// 0 取样方式 0轮廓1边缘 / 1 阈值 / 2 极性 0亮1暗 / 3 扫描步长 / 4 最大轮廓数 /
    /// 5 最小面积% / 6 像素当量（微米） / 7 公差上限（像素） / 8 公差上限（微米）。
    /// 手动画点模式跳过 0~5 的取样槽位，但公差 7/8 与当量 6 照样生效；槽位 6 的 /1000 换算留在算子内部。
    /// </summary>
    public sealed record StraightnessParams(
        int SampleMode,
        int Threshold,
        int Polarity,
        int ScanStep,
        int MaxContours,
        double MinAreaPercent,
        int MicronPerPixel,
        int TolerancePx,
        int ToleranceMicron) : ITaskParams;
}
