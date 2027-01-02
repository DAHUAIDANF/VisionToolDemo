namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「畸变校正」算子的强类型参数，字段顺序与 <c>UndistortTask.ParamDescriptions</c> 的 12 个槽位一一对应：
    /// 0 参数来源 / 1 横向焦距 / 2 纵向焦距 / 3 主点横坐标 / 4 主点纵坐标 /
    /// 5 径向畸变一 / 6 径向畸变二 / 7 径向畸变三 / 8 切向畸变一 / 9 切向畸变二 /
    /// 10 保留比例 / 11 填充。
    /// 畸变量在界面上以「×1000000」存整数，这里保持整数，换算（/1e6）留在算子内部，避免边界口径漂移。
    /// </summary>
    public sealed record UndistortParams(
        int Source,
        int Fx,
        int Fy,
        int Cx,
        int Cy,
        int K1,
        int K2,
        int K3,
        int P1,
        int P2,
        int KeepPercent,
        int Fill) : ITaskParams;
}
