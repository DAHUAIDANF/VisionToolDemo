namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「平面度」的强类型参数，字段顺序与 <c>FlatnessTask.ParamDescriptions</c> 的 9 个槽位一一对应：
    /// 0 取样方式 0轮廓1边缘 / 1 阈值 / 2 极性 0亮1暗 / 3 扫描步长 / 4 最大轮廓数 /
    /// 5 最小面积% / 6 像素当量（微米） / 7 公差上限（像素） / 8 公差上限（微米）。
    /// 与圆度、直线度同一族参数表，差异只在判定量（平面度=拟合平面的最大偏差带）。
    /// </summary>
    public sealed record FlatnessParams(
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
