using System;
using System.Collections.Generic;

namespace VisionToolDemo.Vision
{
    /// <summary>结果项状态：OK=合格、Ng=不合格、Info=仅信息（无数值判定含义）</summary>
    public enum ResultState
    {
        Ok = 0,
        Ng = 1,
        Info = 2,
    }

    /// <summary>
    /// 一条结构化结果。全是属性（不用字段），因为结果面板用 DataGrid 直接绑定，
    /// 字段不参与 WPF 绑定，加了也没用。
    /// </summary>
    public sealed class ResultItem
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public string Unit { get; set; } = "";
        public ResultState State { get; set; } = ResultState.Info;

        /// <summary>图像坐标（归一化 0~1）。NaN 表示这一项没有位置，不画十字线</summary>
        public double X { get; set; } = double.NaN;
        public double Y { get; set; } = double.NaN;

        public ResultItem() { }

        public ResultItem(string name, string value, string unit, ResultState state)
        {
            Name = name ?? "";
            Value = value ?? "";
            Unit = unit ?? "";
            State = state;
        }

        /// <summary>状态文字：结果面板直接显示，避免每处再写一遍三元表达式</summary>
        public string StateText => State == ResultState.Ok ? "OK" : (State == ResultState.Ng ? "NG" : "—");

        public override string ToString() => $"{Name}={Value}{Unit}({StateText})";
    }

    /// <summary>
    /// 算子可选实现：把"这次算出了什么"以结构化结果吐出来，供结果面板显示、
    /// 供下游步骤用参数绑定直接引用（不用再靠人看文字摘要抄数字）。
    ///
    /// 实现要点（写错过，记下来）：
    /// 1. 必须用**计算属性**从算子现有字段现算，不要在 Execute 里维护一份列表 ——
    ///    忘记 Clear 就会残留上一张图的结果，在连续跑图时表现为"值和图对不上"。
    /// 2. 未命中/失败时**也要**给出可用的诊断项（最高分、边缘点数等），
    ///    只报"没找到"在现场无法排查。
    /// 3. 不能抛异常：结果整理失败不该把整批判成失败（调用方已有兜底，但别指望它）。
    /// </summary>
    public interface IStructuredResult
    {
        IReadOnlyList<ResultItem> LastResultItems { get; }
    }

    /// <summary>结果项构造器：统一格式与舍入，避免各算子各写一套字符串格式。</summary>
    public static class R
    {
        /// <summary>
        /// 数值项。
        /// 必须显式 AwayFromZero 舍入：.NET Core 的 ToString("F1") 走银行家舍入，
        /// 640.25 会显示成 640.2，现场看到这种"末位少 1"会直接判定算法算错。
        /// </summary>
        public static ResultItem Num(string name, double value, string unit, int decimals, ResultState state = ResultState.Info)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return new ResultItem(name, "—", unit, ResultState.Info);
            double r = Math.Round(value, decimals, MidpointRounding.AwayFromZero);
            return new ResultItem(name, r.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture), unit, state);
        }

        public static ResultItem Int(string name, long value, string unit, ResultState state = ResultState.Info)
            => new ResultItem(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture), unit, state);

        public static ResultItem Text(string name, string text, ResultState state = ResultState.Info)
            => new ResultItem(name, text ?? "", "", state);

        public static ResultItem Flag(string name, bool ok)
            => new ResultItem(name, ok ? "OK" : "NG", "", ok ? ResultState.Ok : ResultState.Ng);

        /// <summary>带图像位置的数值项（像素坐标，供结果面板画十字线定位）</summary>
        public static ResultItem At(string name, double value, double x, double y, string unit, int decimals,
            ResultState state = ResultState.Info)
        {
            var item = Num(name, value, unit, decimals, state);
            item.X = x;
            item.Y = y;
            return item;
        }
    }
}
