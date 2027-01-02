using System;
using System.Collections.Generic;
using System.Globalization;

namespace VisionToolDemo.Vision
{
    /// <summary>结果面板的一行（把"某步的某个结果项"拍平成一行，供 DataGrid 直接绑定）</summary>
    public sealed class ResultRow
    {
        public int Step { get; set; }
        public string OpName { get; set; } = "";
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public string Unit { get; set; } = "";
        public ResultState State { get; set; } = ResultState.Info;
        public long StepMs { get; set; }

        /// <summary>公差文字（"≤5处"），空 = 这一项没有公差。面板"公差"列直接绑它</summary>
        public string LimitText { get; set; } = "";

        /// <summary>余量文字（"余 2处" / "超 1.50px"）。面板"余量"列直接绑它</summary>
        public string MarginText { get; set; } = "";

        /// <summary>余量的符号：true=已超差（和 NG 一样标红，不用再判断一次文字）</summary>
        public bool OverLimit => !string.IsNullOrEmpty(MarginText) && MarginText.StartsWith("超", StringComparison.Ordinal);

        /// <summary>面板显示用：OK / NG / —</summary>
        public string StateText => State == ResultState.Ok ? "OK" : (State == ResultState.Ng ? "NG" : "—");

        /// <summary>NG 行要标红。放在这里而不是 XAML 触发器里，是为了五套主题都走同一套判断</summary>
        public bool IsNg => State == ResultState.Ng;

        /// <summary>
        /// 原始结果项（可为 null）。界面点中这一行时要靠它拿到归一化坐标去图上打十字线；
        /// 面板显示的若干列都是它的字符串投影，别在这里再算一遍，否则两处判断迟早不一致。
        /// </summary>
        public ResultItem Item { get; set; }

        /// <summary>这一行是否带图像位置（带位置的行在图上点得出来，界面据此决定要不要响应）</summary>
        public bool HasPos => Item != null && !double.IsNaN(Item.X) && !double.IsNaN(Item.Y);

        /// <summary>步骤下标（0 基）。Step 是 1 基给人看的，绑定时要用 0 基</summary>
        public int StepIndex => Step - 1;

        /// <summary>
        /// 这一行的值能不能当参数用："1.23" 可以，"OK"/"12x5"/"—" 不行。
        /// 面板据此决定"⇦ 接参数"按钮亮不亮 —— 让接不上的行也亮着，点完只会得到一句报错。
        /// </summary>
        public bool IsNumeric =>
            double.TryParse((Value ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _);

        public string Where => $"{Step}. {OpName}";
    }

    /// <summary>
    /// 一次运行的结果汇总：逐项行 + OK/NG 计数 + 节拍（本次/平均）。
    ///
    /// 为什么要单独这一层：界面要的是"拍平的行"和"统计数字"，而链的结果是
    /// 按步骤嵌套的（每步一个 ChainStepResult，里面又有一组 ResultItem）。
    /// 直接在 XAML 里嵌套绑定 DataGrid 会很难维护，也不好测；放这里纯计算，能写单测。
    ///
    /// 判定口径（现场最关心的）：只要**任何一步失败或任何一项 NG**，整次就是 NG。
    /// 不能因为"最后一步成功"就判 OK —— 中间某步没定位到、后面照样能出图，是最典型的漏判。
    /// </summary>
    public sealed class ResultReport
    {
        public List<ResultRow> Rows { get; } = new();
        public int OkCount { get; private set; }
        public int NgCount { get; private set; }
        public int StepCount { get; private set; }
        public int FailedSteps { get; private set; }
        public long LastMs { get; private set; }
        public double AvgMs { get; private set; }
        public bool HasNg => NgCount > 0 || FailedSteps > 0;

        /// <summary>
        /// 判定文字。两种"不下结论"的情况返回 —：
        /// 1) 链是空的；2) 所有步骤都没有任何 OK/NG 结果项（只吐了文字摘要）。
        /// 第 2 种是实测发现的真实误判：模板匹配因为模板比图还大而根本没跑成，
        /// 只留下一句摘要，面板却显示 OK 0 / NG 0 且判定 OK —— 现场会把废品当合格。
        /// 没有结果项就别给结论，让人看摘要。
        /// </summary>
        public string VerdictText =>
            StepCount == 0 ? "—"
            : (HasNg ? "NG"
            : (OkCount + NgCount == 0 ? "—" : "OK"));

        /// <summary>
        /// 本次最紧余量率（余量/公差，百分数，负数=超差）。NaN = 整条链没有一项设了分数线。
        /// 单件运行时也想知道"这一件还差多少就要判废"，不用等批量跑完。
        /// </summary>
        public double TightestRatioPct { get; private set; } = double.NaN;

        /// <summary>最紧的那一项叫什么（供面板/报告标注）</summary>
        public string TightestName { get; private set; } = "";

        public string StatsText
        {
            get
            {
                var text = $"{VerdictText}  ·  {LastMs} ms  ·  平均 {AvgMs:F0} ms  ·  OK {OkCount} / NG {NgCount}";
                if (double.IsNaN(TightestRatioPct)) return text;
                string pct = Math.Round(TightestRatioPct, 1, MidpointRounding.AwayFromZero)
                    .ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                return text + $"  ·  最紧余量 {pct}%（{TightestName}）";
            }
        }

        /// <param name="lastMs">本次整条链耗时。传了就用它，否则退回"最后一步耗时"——
        /// 面板上的"本次"是节拍概念，整链耗时才对；只有最后一步的数会让人以为节拍只有几毫秒。</param>
        /// <summary>按字符数截断（面板窄，长摘要靠 ToolTip 看全文）</summary>
        private static string Cut(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
            return text.Substring(0, max) + "…";
        }

        public static ResultReport Build(IEnumerable<ChainStepResult> results, double avgMs = double.NaN, long? lastMs = null)
        {
            var rep = new ResultReport();
            if (results == null) return rep;

            var list = new List<ChainStepResult>();
            foreach (var r in results) if (r != null) list.Add(r);
            rep.StepCount = list.Count;

            long sum = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var st = list[i];
                sum += st.Ms;
                if (!st.Ok) rep.FailedSteps++;

                var items = st.Results;
                if (items == null || items.Count == 0)
                {
                    // 没有任何结果项也要留一行，否则界面上"某步消失了"，看不出是没跑还是没结果
                    rep.Rows.Add(new ResultRow
                    {
                        Step = i + 1,
                        OpName = st.OpName,
                        Name = "（无结果项）",
                        Value = Cut(st.Summary, 26),
                        State = st.Ok ? ResultState.Info : ResultState.Ng,
                        StepMs = st.Ms,
                    });
                    continue;
                }

                for (int k = 0; k < items.Count; k++)
                {
                    var it = items[k];
                    if (it == null) continue;
                    var state = it.State;
                    // 步骤失败时，它吐出的"OK"不能算 OK —— 整步已判失败
                    if (!st.Ok && state == ResultState.Ok) state = ResultState.Ng;

                    if (state == ResultState.Ok) rep.OkCount++;
                    else if (state == ResultState.Ng) rep.NgCount++;

                    rep.Rows.Add(new ResultRow
                    {
                        Step = i + 1,
                        OpName = st.OpName,
                        Name = it.Name,
                        Value = it.Value,
                        Unit = it.Unit,
                        State = state,
                        StepMs = st.Ms,
                        Item = it,
                        LimitText = it.LimitText,
                        MarginText = it.MarginText,
                    });

                    // 最紧余量：跨单位可比（px / % / 个 都化成"占公差的比例"），超差为负自然排最前
                    double ratio = it.MarginRatio;
                    if (!double.IsNaN(ratio))
                    {
                        double pct = ratio * 100.0;
                        if (double.IsNaN(rep.TightestRatioPct) || pct < rep.TightestRatioPct)
                        {
                            rep.TightestRatioPct = pct;
                            rep.TightestName = it.Name;
                        }
                    }
                }
            }

            var last = list.Count > 0 ? list[list.Count - 1] : null;
            rep.LastMs = lastMs ?? (last?.Ms ?? 0);
            rep.AvgMs = double.IsNaN(avgMs) ? (list.Count > 0 ? sum / (double)list.Count : 0) : avgMs;
            if (double.IsNaN(rep.AvgMs) || double.IsInfinity(rep.AvgMs)) rep.AvgMs = 0;
            return rep;
        }
    }
}
