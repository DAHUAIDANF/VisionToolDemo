using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Fusion;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 多模态异常判定：把**多路信号一起**与良品基线比，判断这一件整体是否偏离正常状态。
    ///
    /// 为什么需要它（和现有算子的关系）：
    ///   现在每一路信号都有各自的判据 —— 模板匹配有分数阈值、平面度有上限、PLC 数值有上下限、
    ///   OCR 有比对结果。这些判据回答的是"这一路单独看合不合格"。
    ///   但产线上大量异常是**组合异常**：模温高一点、压力低一点，各自都在范围内，一起出现就说明
    ///   工艺没稳住；平面度略大 + 视觉分数正常，往往是装夹没到位而不是表面缺陷。
    ///   本算子把这些信号合成一个"离良品有多远"的距离，并给出**是哪个信号把它拉远的**。
    ///
    /// 无监督，只要良品，不需要标 NG 样本：
    ///   动作=1「采集基线」在良品件上跑（建议 ≥30 件，覆盖换班/换料），
    ///   动作=0「判定」跑产线，动作=2「清空基线」换产品前清掉。
    ///
    /// 输入写法（参数里唯一的文本框，一行一个）：
    ///   基线=1号线            可选，基线名（= 文件名），不写即「默认」
    ///   !变量=融合得分         可选，把综合距离写进这个全局变量（给下游条件判断/上报）
    ///   表面分数={视觉分数}    模态名=值；值可以是数字，也可以是 {变量}（取全局变量）
    ///   平面度=12.5
    ///   温度={PLC温度}
    ///
    /// 三条硬约定（沿用本项目"不假 OK"的口径）：
    ///   · 某一路没值 → 判「—」并说明缺哪个，**绝不填 0**（0 常在良品范围内，会把"没测到"伪装成合格）；
    ///   · 基线不足 / 全常量 / 文件损坏 → 判「—」或失败，不硬给分数；
    ///   · 采集失败（模态没登记、缺列、超上限）→ 本步失败并写明原因，不"看着采集成功其实没写"。
    /// </summary>
    public class FusionAnomalyTask : VisionTaskBase, IResultReporter, IStructuredResult, IStringParamTask, INodeStringSource
    {
        private static readonly List<ResultItem> Items = new();

        public override string TaskName => "多模态异常判定";

        public string NodeText { get; set; } = "";

        public string NodeKey { get; set; } = "";

        public Func<int, string> NodeStringProvider { get; set; }

        public IReadOnlyList<ResultItem> LastResultItems => Items;

        /// <summary>不吃图像：只读多路信号（工作流里通常接在其它算子后面，靠变量取它们的分数）</summary>
        protected override bool RequiresImage => false;

        /// <summary>最近一次判定的结果（供导出/上报直接取用，省得再解析结果项）</summary>
        public FusionOutcome LastOutcome { get; private set; }

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "动作 0判定1采集基线2清空基线", Min = 0, Max = 2, DefaultValue = 0,
                DisplayFormat = "动作:{0}", Group = "流程",
                Tip = "0 = 判定（产线正常跑）；\n" +
                      "1 = 采集基线（只在**确认是良品**的件上跑，建议 ≥30 件，覆盖换班/换料）；\n" +
                      "2 = 清空基线（换产品/换工装前做一次，避免新旧混算）。" },
            new TaskParamDesc { ParamName = "判定分位千分比", Min = 950, Max = 999, DefaultValue = 990,
                DisplayFormat = "分位:{0}/1000", Group = "判定",
                Tip = "良品距离分布的分位点作为异常阈值：990 = 99.0% 的良品件距离之内算正常。\n" +
                      "调高（如 995）= 少误报、可能漏报；调低（如 970）= 更敏感。\n" +
                      "现场先用 990 跑两天，统计误报再微调 —— 阈值太紧会被人直接关掉功能。" },
            new TaskParamDesc { ParamName = "预警带百分比", Min = 0, Max = 100, DefaultValue = 60,
                DisplayFormat = "预警带:{0}%", Group = "判定",
                Tip = "距离达到阈值的这个比例即标「可疑」（不判 NG，只提示趋势在变差）。\n" +
                      "0 = 不要预警带。建议 60~80：既能提前提醒，又不会天天刷。" },
            new TaskParamDesc { ParamName = "最少基线条数", Min = 5, Max = 2000, DefaultValue = 30,
                DisplayFormat = "基线≥{0} 件", Group = "基线",
                Tip = "少于这个件数不判定，只报已采集多少件。\n" +
                      "30 件是能估出尺度的下限；要估**模态之间相关性**，经验上需要模态数的 3 倍以上，\n" +
                      "不足时算子会自动降级成单变量并写明原因。" },
            new TaskParamDesc { ParamName = "归因前几名", Min = 1, Max = 5, DefaultValue = 3,
                DisplayFormat = "归因前{0}", Group = "结果",
                Tip = "判 NG 时列出贡献最大的前几个模态（含标准分与贡献占比）。\n" +
                      "这是马氏距离的标准分解（各模态贡献之和 = 总距离），不是事后编的解释。" },
            new TaskParamDesc { ParamName = "采集剔除飞点 0不剔1剔", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "剔除飞点:{0}", Group = "基线",
                Tip = "1（默认）= 估计中心与尺度时剔除 6 倍稳健离差之外的值。\n" +
                      "基线里总会混进几件「看着合格其实有问题」的件，剔掉它们基线才不被撑大。\n" +
                      "0 = 全部参与（数据很干净、需要完全可复现时用）。" },
            new TaskParamDesc { ParamName = "模态列表（每行 名称=值或变量）", TextDefault = "",
                DisplayFormat = "{0}", Group = "输入",
                Tip = "一行一个：模态名=值。值可以是数字，也可以是 {变量}（取全局变量）。\n" +
                      "可选行：基线=名称（基线名，不写即「默认」）；!变量=名字（把综合距离写进该全局变量）。\n" +
                      "示例：\n" +
                      "基线=1号线\n" +
                      "!变量=融合得分\n" +
                      "表面分数={视觉分数}\n" +
                      "平面度=12.5\n" +
                      "温度={PLC温度}" },
        };

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            Items.Clear();
            LastOutcome = null;
            int action = p.Length > 0 ? Math.Clamp(p[0], 0, 2) : 0;
            var options = new MultimodalFusion.Options
            {
                QuantilePermille = p.Length > 1 ? Math.Clamp(p[1], 950, 999) : 990,
                WarnBandPercent = p.Length > 2 ? Math.Clamp(p[2], 0, 100) : 60,
                MinSamples = p.Length > 3 ? Math.Clamp(p[3], 5, 2000) : 30,
                TrimOutliers = p.Length > 5 ? p[5] != 0 : true,
            };
            int topN = p.Length > 4 ? Math.Clamp(p[4], 1, 5) : 3;

            string spec = TakeSpec();
            var parsed = ParseSpec(spec);
            if (parsed.Modals.Count == 0)
            {
                Add(R.Text("判定", "—（没有模态）"));
                Add(R.Text("说明", "模态列表是空的：请在参数文本框里每行写一个「名称=值或变量」"));
                SetSummary("多模态异常判定: 未执行 —— 模态列表为空");
                return PassThrough(srcMat);
            }

            if (action == 2)
            {
                bool removed = MultimodalFusion.Clear(parsed.BaselineName);
                Add(R.Text("判定", "—（清空基线）"));
                Add(R.Text("基线名称", parsed.BaselineName));
                Add(R.Text("说明", removed ? "基线已删除，下次采集从第 1 件开始"
                                            : "本来就没有这个基线（无需清空）"));
                SetSummary("多模态异常判定: 已清空基线「{0}」", parsed.BaselineName);
                return PassThrough(srcMat);
            }

            if (action == 1)
            {
                string err = MultimodalFusion.Append(parsed.BaselineName, parsed.Modals, out FusionBaseline after);
                Add(R.Text("基线名称", parsed.BaselineName));
                if (err != null)
                {
                    Add(R.Text("判定", "—（采集失败）"));
                    Add(R.Text("说明", err));
                    SetSummary("多模态异常判定: 采集失败 —— {0}", err);
                    // 采集失败必须中止：静默失败会让人以为已经采了 30 件，其实一件没写进去
                    throw new InvalidOperationException("多模态异常判定（采集基线）失败：" + err);
                }
                int count = after?.Count ?? 0;
                Add(R.Text("判定", "—（只采集不判定）"));
                Add(R.Int("已采集件数", count, "件"));
                Add(R.Text("模态", string.Join("、", parsed.Modals.Select(m => m.Name))));
                Add(R.Text("说明", string.Format("本次已写入第 {0} 件；{1}", count,
                    count >= options.MinSamples ? "已达判定门槛，可切到「判定」" : "继续采到 " + options.MinSamples + " 件")));
                SetSummary("多模态异常判定: 采集基线「{0}」第 {1} 件", parsed.BaselineName, count);
                return PassThrough(srcMat);
            }

            // ---------------- 判定
            FusionBaseline baseline = MultimodalFusion.TryLoad(parsed.BaselineName, out string loadErr);
            if (loadErr != null)
            {
                Add(R.Text("判定", "—（基线读取失败）"));
                Add(R.Text("说明", loadErr));
                SetSummary("多模态异常判定: 基线读取失败 —— {0}", loadErr);
                throw new InvalidOperationException("多模态异常判定：基线文件损坏（" + loadErr + "）；请清空基线后重采");
            }

            FusionOutcome outcome = MultimodalFusion.Evaluate(baseline, parsed.Modals, options);
            LastOutcome = outcome;

            Add(R.Text("基线名称", parsed.BaselineName));
            if (!outcome.Judged)
            {
                Add(R.Text("判定", "—（" + outcome.Note + "）"));
                Add(R.Int("基线条数", outcome.BaselineCount, "件"));
                Add(R.Text("模态", string.Join("、", parsed.Modals.Select(m => m.Name))));
                SetSummary("多模态异常判定: 未判定 —— {0}", outcome.Note);
                return PassThrough(srcMat);
            }

            bool ok = outcome.Level != "异常";
            Add(R.Flag("判定", ok));
            Add(R.Text("等级", outcome.Level + (outcome.Level == "可疑"
                ? string.Format("（距离已达阈值的 {0}%）", options.WarnBandPercent) : "")));
            Add(R.NumMax("综合距离", outcome.Score, outcome.Threshold, "", 2));
            Add(R.Num("异常阈值", outcome.Threshold, "", 2));
            Add(R.Num("预警阈值", outcome.WarnThreshold, "", 2));
            Add(R.Text("模型", outcome.Mode));
            Add(R.Int("可用模态", outcome.UsedModals, "路"));
            Add(R.Int("常量模态", outcome.ConstantModals, "路"));
            Add(R.Int("基线条数", outcome.BaselineCount, "件"));

            var tops = outcome.Top(topN);
            if (tops.Count == 0)
            {
                Add(R.Text("归因", "（各模态贡献都不为正，没有单一主导项）"));
            }
            else
            {
                for (int i = 0; i < tops.Count; i++)
                {
                    ModalStat m = tops[i];
                    Add(R.Text("归因" + (i + 1),
                        string.Format("{0} 标准分 {1} 贡献 {2}%", m.Name,
                            m.Z.ToString("+0.00;-0.00;0", CultureInfo.InvariantCulture),
                            m.Share.ToString("0.#", CultureInfo.InvariantCulture))));
                }
            }

            // 常量模态单独报：现场会问"为什么这一路没参与"
            var constants = outcome.Modals.Where(m => m.Constant).Select(m => m.Name).ToArray();
            if (constants.Length > 0)
                Add(R.Text("常量模态名", string.Join("、", constants)));
            if (outcome.Note.Length > 0)
                Add(R.Text("说明", outcome.Note));

            // 可选：把综合距离写回全局变量（下游条件/上报直接用）
            if (parsed.OutVariable.Length > 0)
            {
                string scoreText = outcome.Score.ToString("0.####", CultureInfo.InvariantCulture);
                AutomationContext.SetVariable(parsed.OutVariable, scoreText);
                Add(R.Text("写回变量", parsed.OutVariable + " = " + scoreText));
            }

            string top1 = tops.Count > 0 ? tops[0].Name : "无";
            SetSummary("多模态异常判定: {0} · 距离 {1}/{2}（{3}，主要来自 {4}）",
                outcome.Level, outcome.Score.ToString("0.##", CultureInfo.InvariantCulture),
                outcome.Threshold.ToString("0.##", CultureInfo.InvariantCulture), outcome.Mode, top1);
            return PassThrough(srcMat);
        }

        // ------------------------------------------------------------------ 输入解析

        /// <summary>解析后的输入：基线名、可选写回变量、模态值列表（公开以便单测钉住解析口径）</summary>
        public sealed class Spec
        {
            public string BaselineName = "默认";
            public string OutVariable = "";
            public List<ModalValue> Modals = new();
        }

        private string TakeSpec()
        {
            string v = null;
            try { v = NodeStringProvider?.Invoke(0); } catch { }
            if (string.IsNullOrWhiteSpace(v)) v = NodeText;
            return (v ?? "").Trim();
        }

        /// <summary>
        /// 解析模态列表。行格式：`名称=值`，支持 `基线=名称` 与 `!变量=名字` 两个指令行。
        /// 值里的 {变量} 走全局变量池解析，解析不到按"没这个值"处理（不填 0）。
        /// </summary>
        public static Spec ParseSpec(string spec)
        {
            var result = new Spec();
            if (string.IsNullOrWhiteSpace(spec)) return result;

            foreach (string rawLine in spec.Replace("\r\n", "\n").Split('\n'))
            {
                string line = (rawLine ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                if (key.Length == 0) continue;

                if (key == "基线")
                {
                    if (val.Length > 0) result.BaselineName = val;
                    continue;
                }
                if (key == "!变量" || key.StartsWith("!"))
                {
                    result.OutVariable = val;
                    continue;
                }
                if (val.Length == 0) continue;

                // 值：{变量} → 取全局变量；否则直接当数字
                double num;
                if (val.StartsWith("{") && val.EndsWith("}"))
                {
                    string varName = val.Substring(1, val.Length - 2).Trim();
                    if (varName.Length == 0) continue;
                    if (!AutomationContext.TryResolveVariable(varName, out string raw)) continue;
                    if (!TryParseNumber(raw, out num)) continue;
                }
                else if (!TryParseNumber(val, out num))
                {
                    continue;      // 写错的模态整行忽略（会体现在"缺少模态"里，比猜一个 0 安全）
                }
                result.Modals.Add(new ModalValue(key, num));
            }
            return result;
        }

        /// <summary>数字解析：容忍千分位逗号、前后空白、百分号</summary>
        private static bool TryParseNumber(string raw, out double value)
        {
            value = 0;
            string t = (raw ?? "").Trim().TrimEnd('%').Replace(",", "");
            if (t.Length == 0) return false;
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                   && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        // ------------------------------------------------------------------ 小工具

        private void Add(ResultItem item)
        {
            if (item != null) Items.Add(item);
        }

        /// <summary>原图透传（不吃图，但也不能把共享图直接交出去）</summary>
        private static Mat PassThrough(Mat srcMat)
            => srcMat != null && !srcMat.IsDisposed && !srcMat.Empty() ? srcMat.Clone() : new Mat();
    }
}
