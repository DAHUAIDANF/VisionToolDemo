namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「鼠标点击」的强类型参数，字段顺序与 <c>MouseClickTask.ParamDescriptions</c> 的 11 个槽位一一对应：
    /// 0 目标来源 / 1 横坐标 / 2 纵坐标 / 3 偏移横坐标 / 4 偏移纵坐标 / 5 按键 / 6 方式 /
    /// 7 动作后等待（毫秒）/ 8 坐标变量模式 / 9 随机偏移 / 10 随机半径（像素）。
    /// 后 3 项是后来追加的槽位：老配方只有 8 项，编解码按槽位默认值补齐（0/0/5），
    /// 与原先「paramValues.Length > N ? … : 常量」逐项一致。
    /// </summary>
    public sealed record MouseClickParams(
        int Source,
        int X,
        int Y,
        int OffsetX,
        int OffsetY,
        int Button,
        int ClickMode,
        int WaitMs,
        int VarMode,
        int RandomMode,
        int RandomRadius) : ITaskParams;
}
