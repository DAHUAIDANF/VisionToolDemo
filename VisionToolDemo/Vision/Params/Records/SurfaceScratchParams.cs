namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「表面划伤检测」算子的强类型参数，字段顺序与 <c>SurfaceScratchTask.ParamDescriptions</c> 的 11 个槽位一一对应：
    /// 0 检测（0暗划伤1亮划伤）/ 1 结构元长度 / 2 对比度门限 / 3 方向数 / 4 最小长度 /
    /// 5 最小线性度（×100）/ 6 最大宽度 / 7 像素当量（微米）/ 8 输出叠加图 /
    /// 9 划伤数上限 / 10 面积占比上限（×1000）。
    /// 线性度与像素当量在界面上按 ×100 / 微米存整数，换算（/100、/1000）留在算子内部，避免口径漂移。
    /// </summary>
    public sealed record SurfaceScratchParams(
        int Dark,
        int LineLength,
        int Contrast,
        int Directions,
        int MinLength,
        int MinLinearityX100,
        int MaxWidth,
        int MicronPerPixel,
        int Overlay,
        int CountLimit,
        int AreaLimitX1000) : ITaskParams;
}
