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

        /// <summary>
        /// 公差文字（"≤5处" / "≥10px" / "38~42px"）。空 = 这一项没有公差。
        /// 有了它，面板才能在同一行看到"实测值 / 公差 / 余量"，
        /// 不用再去结果里找另一行"××上限"自己比对。
        /// </summary>
        public string LimitText { get; set; } = "";

        /// <summary>余量文字（"余 2处" / "超 1.50px"）。空 = 没公差或没有实测值</summary>
        public string MarginText { get; set; } = "";

        /// <summary>公差数值（与 Value 同单位）。NaN = 这一项没设分数线</summary>
        public double LimitValue { get; set; } = double.NaN;

        /// <summary>余量数值（正 = 还差多少，负 = 超了多少，同单位）。NaN = 没设或没实测</summary>
        public double MarginValue { get; set; } = double.NaN;

        /// <summary>
        /// 余量率 = 余量 / 公差。px、%、mm 混在一起时，"还差 2 处"和"还差 0.5%"没法直接比大小，
        /// 化成百分比就能排序 —— 批量汇总的"最紧余量"靠它找最先撞线的那一件。
        /// </summary>
        public double MarginRatio =>
            double.IsNaN(MarginValue) || !(LimitValue > 0) ? double.NaN : MarginValue / LimitValue;

        public bool HasLimit => !string.IsNullOrEmpty(LimitText);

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

        // —————————————— 公差 / 余量 ——————————————
        // 面板有一列"公差"和一列"余量"。这两个文字由算子在这里一次算好，
        // 不在界面里再推一遍 —— 否则"判定用一套口径、显示用另一套"迟早对不上。

        private static string Fmt(double v, int decimals) =>
            Math.Round(v, decimals, MidpointRounding.AwayFromZero)
                .ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>单边上限的数值项：公差 ≤limit，余量 = limit - value（负数显示"超"）</summary>
        public static ResultItem NumMax(string name, double value, double limit, string unit, int decimals,
            ResultState state = ResultState.Info)
        {
            var item = Num(name, value, unit, decimals, state);
            if (double.IsNaN(value) || double.IsInfinity(value) || limit <= 0) return item;
            item.LimitText = "≤" + Fmt(limit, decimals) + unit;
            item.MarginText = Margin(value, limit, true, unit, decimals);
            item.LimitValue = limit;
            item.MarginValue = limit - value;
            return item;
        }

        /// <summary>单边下限的数值项：公差 ≥limit</summary>
        public static ResultItem NumMin(string name, double value, double limit, string unit, int decimals,
            ResultState state = ResultState.Info)
        {
            var item = Num(name, value, unit, decimals, state);
            if (double.IsNaN(value) || double.IsInfinity(value) || limit <= 0) return item;
            item.LimitText = "≥" + Fmt(limit, decimals) + unit;
            item.MarginText = Margin(value, limit, false, unit, decimals);
            item.LimitValue = limit;
            item.MarginValue = value - limit;
            return item;
        }

        /// <summary>双边公差的数值项：公差 lo~hi，余量取较紧的一侧（现场关心的是最先撞线的那头）</summary>
        public static ResultItem NumBand(string name, double value, double lo, double hi, string unit, int decimals,
            ResultState state = ResultState.Info)
        {
            var item = Num(name, value, unit, decimals, state);
            bool hasLo = lo > 0, hasHi = hi > 0;
            if (double.IsNaN(value) || double.IsInfinity(value)) return item;
            if (!hasLo && !hasHi) return item;
            if (hasLo && hasHi) item.LimitText = Fmt(lo, decimals) + "~" + Fmt(hi, decimals) + unit;
            else item.LimitText = (hasLo ? "≥" : "≤") + Fmt(hasLo ? lo : hi, decimals) + unit;

            double marginLo = hasLo ? value - lo : double.PositiveInfinity;
            double marginHi = hasHi ? hi - value : double.PositiveInfinity;
            double m = Math.Min(marginLo, marginHi);
            item.MarginText = (m >= 0 ? "余 " : "超 ") + Fmt(Math.Abs(m), decimals) + unit;
            item.MarginValue = m;
            // 余量率要用"决定余量的那一侧"的公差做分母，否则余量率会被放宽
            item.LimitValue = marginLo <= marginHi ? lo : hi;
            return item;
        }

        /// <summary>整数项（计数类）的上限公差</summary>
        public static ResultItem IntMax(string name, long value, long limit, string unit,
            ResultState state = ResultState.Info)
        {
            var item = Int(name, value, unit, state);
            if (limit <= 0) return item;
            item.LimitText = "≤" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture) + unit;
            long d = limit - value;
            item.MarginText = (d >= 0 ? "余 " : "超 ")
                + Math.Abs(d).ToString(System.Globalization.CultureInfo.InvariantCulture) + unit;
            item.LimitValue = limit;
            item.MarginValue = d;
            return item;
        }

        /// <summary>给已建好的项挂自定义公差文字（µm/px 混算这类没法统一格式的情况）</summary>
        public static ResultItem WithTol(ResultItem item, string limitText, string marginText)
        {
            if (item == null) return null;
            item.LimitText = limitText ?? "";
            item.MarginText = marginText ?? "";
            return item;
        }

        /// <summary>带数值的自定义公差（文字给现场看，数值给汇总算"最紧余量"）</summary>
        public static ResultItem WithTol(ResultItem item, string limitText, string marginText,
            double limitValue, double marginValue)
        {
            WithTol(item, limitText, marginText);
            if (item == null) return null;
            item.LimitValue = limitValue;
            item.MarginValue = marginValue;
            return item;
        }

        private static string Margin(double value, double limit, bool upperLimit, string unit, int decimals)
        {
            double d = upperLimit ? limit - value : value - limit;
            return (d >= 0 ? "余 " : "超 ") + Fmt(Math.Abs(d), decimals) + unit;
        }
    }
}
