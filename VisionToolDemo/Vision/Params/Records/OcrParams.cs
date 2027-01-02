namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「字符识别OCR」算子的强类型参数，字段顺序与 <c>OcrTask.ParamDescriptions</c> 的 16 个槽位一一对应：
    /// 0 识别引擎 / 1 识别语言 / 2 阈值 / 3 极性 / 4 分割方式 / 5 最小字高 / 6 最小字宽 / 7 最大字宽 /
    /// 8 合并间距 / 9 字库 / 10 形态学核 / 11 显示 / 12 多行识别 / 13 发布检测目标 /
    /// 14 最低置信 / 15 二值化。
    /// 后 4 项是后续版本追加的槽位：老配方存的是短数组，编解码按槽位默认值补齐（多行=1、发布=0、最低置信=0、
    /// 二值化=0），与算子原先「长度不足就用这个常量」的行为逐项一致。
    /// </summary>
    public sealed record OcrParams(
        int Engine,
        int TessLang,
        int Threshold,
        int Polarity,
        int SplitMode,
        int MinCharHeight,
        int MinCharWidth,
        int MaxCharWidth,
        int MergeGap,
        int CharSet,
        int MorphKernel,
        int Display,
        int MultiLine,
        int PublishOn,
        int MinConfidence,
        int BinarizeMode) : ITaskParams;
}
