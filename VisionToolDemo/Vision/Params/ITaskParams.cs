using System;

namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 强类型参数的标记接口。
    ///
    /// 为什么要有它、而**不是**把 <c>IVisionTask.Execute(Mat, int[])</c> 直接改成 record：
    /// 现有全部配方与工作流都按"槽位整数数组"持久化（<c>ChainStepData.Values</c>、<c>graph.json</c>），
    /// 改签名等于让现场所有 <c>.chain.json</c> 打不开。所以 int[] 继续做"持久化通道"，
    /// record 只做"新代码的书写方式"，两者由 <see cref="ParamCodec"/> 双向映射。
    /// </summary>
    public interface ITaskParams
    {
    }

    /// <summary>
    /// 通用参数袋：形状无关，任何算子都能用。
    ///
    /// 用途有两个：
    ///   · P1 阶段还没有任何具体 record 时，用它把 int[] 原样穿过 codec（等价性自检）；
    ///   · 外部集成方（MES、脚本）不需要为 199 个算子各写一个 record 时的兜底形态。
    /// </summary>
    public sealed class ArrayParams : ITaskParams
    {
        public int[] Values { get; set; } = Array.Empty<int>();

        /// <summary>文本参数值（与槽位一一对应；非文本槽位为 null）。旧调用可传 null。</summary>
        public string[] Texts { get; set; }

        public ArrayParams() { }

        public ArrayParams(int[] values, string[] texts = null)
        {
            Values = values ?? Array.Empty<int>();
            Texts = texts;
        }
    }

    /// <summary>
    /// 一个参数槽位的布局（从算子的 <c>ParamDescriptions</c> 读出）。
    /// P2 写具体 record 时以此为准：字段顺序 = 槽位顺序，文本槽位必须是 string 字段。
    /// </summary>
    public sealed class ParamSlot
    {
        public int Index { get; init; }

        public string Name { get; init; } = "";

        /// <summary>是否文本参数（<c>TaskParamDesc.TextDefault != null</c>）</summary>
        public bool IsText { get; init; }

        public int Min { get; init; }

        public int Max { get; init; }

        public int DefaultValue { get; init; }

        public bool ForceOdd { get; init; }

        public override string ToString() =>
            string.Format("#{0} {1}{2} [{3}~{4}] 默认 {5}{6}", Index, Name,
                IsText ? "(文本)" : "", Min, Max, DefaultValue, ForceOdd ? " 取奇" : "");
    }
}
