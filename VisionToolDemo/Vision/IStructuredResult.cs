using System;
using System.Collections.Generic;
using System.Globalization;

namespace VisionToolDemo.Vision
{
    /// <summary>结果项的状态（用于表格着色与 NG 统计）</summary>
    public enum ResultState
    {
        /// <summary>正常/合格</summary>
        Ok,
        /// <summary>不合格（超差、未命中、判 NG）</summary>
        Ng,
        /// <summary>仅提示信息，不参与判定</summary>
        Info
    }

    /// <summary>
    /// 一条结构化结果（"名称 + 值 + 单位 + 状态"）。
    ///
    /// 为什么需要：原来每个算子只给一句中文摘要（LastSummary），
    /// 界面上是一行行文字，既不能排序、不能汇总，也没法被下游节点或报表直接取用。
    /// 商业视觉软件（凌云光 VisionWARE、海康 VisionMaster 这一类）的结果区都是
    /// "工具 → 一行行名称/值/单位/状态"，点一下还能定位到画面上的位置。
    /// 这里先把最小可用的那部分做出来：结构化数值 + 判定状态。
    ///
    /// 注意：属性而不是字段——WPF 的 DataGrid/绑定只认属性。
    /// </summary>
    public sealed class ResultItem
    {
        /// <summary>结果项名称，例如"匹配分数""中心X""条码内容"</summary>
        public string Name { get; set; } = "";

        /// <summary>显示值（已按算子给出的精度格式化，避免界面各自决定小数位）</summary>
        public string Value { get; set; } = "";

        /// <summary>单位（px、mm、%…），无量纲留空</summary>
        public string Unit { get; set; } = "";

        /// <summary>判定状态</summary>
        public ResultState State { get; set; } = ResultState.Ok;

        /// <summary>该结果在图上的位置（可选，后续"点击结果定位到画面"用）</summary>
        public double? X { get; set; }

        public double? Y { get; set; }

        public ResultItem() { }

        public ResultItem(string name, string value, string unit = "", ResultState state = ResultState.Ok)
        {
            Name = name ?? "";
            Value = value ?? "";
            Unit = unit ?? "";
            State = state;
        }

        public override string ToString() => string.IsNullOrEmpty(Unit) ? Name + "=" + Value : Name + "=" + Value + " " + Unit;
    }

    /// <summary>
    /// 能给出结构化结果的算子实现此接口（可选，不做强制）。
    ///
    /// 设计取舍：**不要求**算子维护一个内部列表，而是允许用"计算属性"从已有状态现算。
    /// 原因是多数算子（模板匹配、条码识别）本来就把最近一次结果存在字段上，
    /// 再维护一份列表就多了一处"忘记 Clear 导致上一张图的结果残留"的坑。
    /// 计算属性天然不会残留。
    /// </summary>
    public interface IStructuredResult
    {
        /// <summary>最近一次 Execute 的结构化结果（无结果时返回空列表，不返回 null）</summary>
        IReadOnlyList<ResultItem> LastResultItems { get; }
    }

    /// <summary>构造结果项的简写工具，避免各算子重复写 string.Format 与精度处理</summary>
    public static class R
    {
        public static ResultItem Num(string name, double value, string unit = "", int digits = 2, ResultState state = ResultState.Ok)
        {
            // 显式按"四舍五入（远离零）"取整再格式化：
            // 默认的 string.Format 用的是银行家舍入（.NET Core 起），640.25 会显示成 640.2，
            // 测量值少 0.05 会被现场当成"软件算错了"；这里统一成工程上习惯的四舍五入。
            string text = double.IsNaN(value) ? "—"
                : double.IsInfinity(value) ? "∞"
                : Math.Round(value, digits, MidpointRounding.AwayFromZero)
                    .ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            return new ResultItem(name, text, unit, state);
        }

        public static ResultItem Int(string name, long value, string unit = "", ResultState state = ResultState.Ok)
            => new ResultItem(name, value.ToString(CultureInfo.InvariantCulture), unit, state);

        public static ResultItem Text(string name, string value, ResultState state = ResultState.Ok)
            => new ResultItem(name, value ?? "", "", state);

        public static ResultItem Flag(string name, bool ok, string okText = "OK", string ngText = "NG")
            => new ResultItem(name, ok ? okText : ngText, "", ok ? ResultState.Ok : ResultState.Ng);

        /// <summary>带画面坐标的结果项（供"点结果跳画面"使用）</summary>
        public static ResultItem At(string name, double value, double x, double y, string unit = "", int digits = 2,
            ResultState state = ResultState.Ok)
        {
            var item = Num(name, value, unit, digits, state);
            item.X = x;
            item.Y = y;
            return item;
        }
    }
}
