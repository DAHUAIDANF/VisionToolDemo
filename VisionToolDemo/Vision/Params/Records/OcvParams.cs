namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「字符校验OCV」算子的强类型参数，字段顺序与 <c>OcvTask.ParamDescriptions</c> 的 12 个槽位一一对应：
    /// 0 识别引擎 / 1 识别语言 / 2 阈值 / 3 极性 / 4 最小字高 / 5 最小字宽 / 6 最大字宽 /
    /// 7 合并间距 / 8 字库 / 9 比对方式 / 10 允许错字数 / 11 最小置信度。
    /// 老配方存的是短数组，编解码按槽位默认值补齐，与原先「p.Length > N ? p[N] : 常量」逐项等价。
    /// </summary>
    public sealed record OcvParams(
        int Engine,
        int Lang,
        int Threshold,
        int Polarity,
        int MinCharHeight,
        int MinCharWidth,
        int MaxCharWidth,
        int MergeGap,
        int CharSet,
        int CompareMode,
        int AllowDiff,
        int MinConfidence) : ITaskParams;
}
