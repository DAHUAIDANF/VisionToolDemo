namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「涂抹」的强类型参数，字段顺序与 <c>PaintBrushTask.ParamDescriptions</c> 的 9 个槽位一一对应：
    /// 0 颜色类型 0灰度1彩色 / 1 灰度值 / 2 红色 / 3 绿色 / 4 蓝色 / 5 笔刷半径 /
    /// 6 涂抹方式 0鼠标1坐标 / 7 坐标横值 / 8 坐标纵值。
    /// 后 3 个槽位是后来追加的：老配方只有 6 项，编解码按槽位默认值补齐（0/0/0）。
    /// </summary>
    public sealed record PaintBrushParams(
        int ColorType,
        int GrayValue,
        int Red,
        int Green,
        int Blue,
        int Radius,
        int PaintMode,
        int CoordX,
        int CoordY) : ITaskParams;
}
