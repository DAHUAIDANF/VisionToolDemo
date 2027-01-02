namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「点到点距离」的强类型参数，字段顺序与 <c>PointToPointTask.ParamDescriptions</c> 的 8 个槽位一一对应：
    /// 0 阈值 / 1 极性 0亮1暗 / 2 特征点 0质心1圆心2外接圆心 / 3 分割位置% /
    /// 4 最小面积% / 5 像素当量（微米） / 6 公差上限（像素） / 7 公差上限（微米）。
    /// 手动点模式只用 5~7（当量与公差），0~4 是自动取点的分割参数。
    /// </summary>
    public sealed record PointToPointParams(
        int Threshold,
        int Polarity,
        int FeaturePoint,
        double SplitPercent,
        double MinAreaPercent,
        int MicronPerPixel,
        int TolerancePx,
        int ToleranceMicron) : ITaskParams;
}
