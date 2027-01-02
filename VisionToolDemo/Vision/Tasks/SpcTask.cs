using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Production;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// SPC 过程能力分析：每跑一件就把测量值追加到历史文件，用最近 N 件算 Cp/Cpk/Pp/Ppk、
    /// 超差数与趋势。
    ///
    /// 为什么这个必须进产线软件：单件判定只回答「这一件合格吗」。而质量要的是
    /// 「这条线能不能稳定做出合格件」 —— 也就是过程能力。没有 Cpk，工艺没法做
    /// 改进闭环，客诉时也拿不出证据。市面上常见的做法是外挂 Excel 手工录，
    /// 现场根本坚持不下来；这里每件自动累计，文件就是 CSV，随时可以拿去出图。
    ///
    /// 文件：程序目录「SPC\&lt;测量项名称&gt;.csv」（时间,数值），换产品换一个名称即可分开统计。
    /// 节点字符串槽 0 = 测量项名称（同时是文件名），槽 1 = 取哪个全局变量里的测量值。
    /// </summary>
    public class SpcTask : VisionTaskBase, IResultReporter, IStructuredResult, Automation.IStringParamTask
    {
        /// <summary>多个算子同时往同一个文件追加时，串行化写入（同一进程内）</summary>
        private static readonly object FileLock = new();

        public override string TaskName => "SPC能力分析";

        public string NodeText { get; set; } = "";

        public string NodeKey { get; set; } = "";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "最少样本数", Min = 5, Max = 1000, DefaultValue = 30,
                DisplayFormat = "样本≥{0}", Group = "样本",
                Tip = "少于这个件数时只累计、不算能力（30 件才有统计意义，这是 SPC 的常识门槛）。" },
            new TaskParamDesc { ParamName = "窗口样本数", Min = 10, Max = 5000, DefaultValue = 200,
                DisplayFormat = "窗口:{0}", Group = "样本",
                Tip = "用最近多少件算能力。取太大会把几小时前的状态混进来（换刀/换料后失真），\n" +
                      "推荐 100~200。" },
            new TaskParamDesc { ParamName = "规格上限(mm×1000)", Min = 0, Max = 100000000, DefaultValue = 0,
                DisplayFormat = "上限:{0}/1000mm", Group = "规格",
                Tip = "图纸上的上限（×1000，例如 12.05mm 填 12050）。0 = 不设上限。" },
            new TaskParamDesc { ParamName = "规格下限(mm×1000)", Min = 0, Max = 100000000, DefaultValue = 0,
                DisplayFormat = "下限:{0}/1000mm", Group = "规格",
                Tip = "图纸上的下限（×1000）。0 = 不设下限。" },
            new TaskParamDesc { ParamName = "Cpk门槛(×100)", Min = 0, Max = 1000, DefaultValue = 0,
                DisplayFormat = "Cpk≥{0}/100", Group = "判定",
                Tip = "Cpk 判定门槛（×100：133 = 1.33，汽车行业常用 1.33，关键特性 1.67）。0 = 不判。\n" +
                      "注意：Cpk 是「整批过程」的指标，只有样本数达门槛后才给出判定。" },
            new TaskParamDesc { ParamName = "清空历史 0不清1清", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "清历史:{0}", Group = "样本",
                Tip = "1 = 执行前删掉本测量项的历史文件（换批次/换测量项时用，避免新旧混算）。" },
        };

        public IReadOnlyList<ResultItem> LastResultItems { get; private set; } = Array.Empty<ResultItem>();

        /// <summary>SPC 目录（程序目录下的「SPC」）</summary>
        public static string SpcDir => Path.Combine(AppContext.BaseDirectory, "SPC");

        public int SampleCount { get; private set; }

        public double Mean { get; private set; } = double.NaN;

        public double Sigma { get; private set; } = double.NaN;

        public double Cp { get; private set; } = double.NaN;

        public double Cpk { get; private set; } = double.NaN;

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            LastResultItems = Array.Empty<ResultItem>();
            SampleCount = 0; Mean = Sigma = Cp = Cpk = double.NaN;

            int minSamples = p.Length > 0 ? Math.Clamp(p[0], 5, 1000) : 30;
            int window = p.Length > 1 ? Math.Clamp(p[1], 10, 5000) : 200;
            double usl = p.Length > 2 ? p[2] / 1000.0 : 0;
            double lsl = p.Length > 3 ? p[3] / 1000.0 : 0;
            double cpkLimit = p.Length > 4 ? p[4] / 100.0 : 0;
            bool clear = p.Length > 5 && p[5] == 1;

            string item = (NodeText ?? "").Trim();
            if (item.Length == 0) item = "测量项";
            foreach (char bad in Path.GetInvalidFileNameChars()) item = item.Replace(bad, '_');
            string varName = (NodeKey ?? "").Trim();

            string path = Path.Combine(SpcDir, item + ".csv");
            if (clear)
            {
                try
                {
                    lock (FileLock)
                    {
                        if (File.Exists(path)) File.Delete(path);
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn(TaskName + " 清空历史失败：" + path, ex);
                }
            }

            // 取本件的测量值
            string raw = "";
            bool have = varName.Length > 0 && AutomationContext.TryResolveVariable(varName, out raw);
            double value = double.NaN;
            if (have && double.TryParse((raw ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                value = v;

            var items = new List<ResultItem>(16) { R.Text("测量项", item) };

            if (!double.IsFinite(value))
            {
                // 没有测量值时不写历史（写 0 进去会永久污染这份数据的均值与标准差）
                SetSummary(string.Format("{0}: 跳过 —— 没取到测量值（变量：「{1}」）", TaskName, varName));
                items.Add(R.Text("状态", varName.Length == 0 ? "没有填变量名" : "变量里没有可用数值：" + raw));
                items.Add(R.Text("判定", "—（本件未计入统计）"));
                LastResultItems = items;
                return srcMat?.Clone() ?? new Mat();
            }

            try
            {
                Directory.CreateDirectory(SpcDir);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + "," + value.ToString("F6", CultureInfo.InvariantCulture);
                lock (FileLock)
                {
                    if (!File.Exists(path))
                        File.AppendAllText(path, "# VisionToolDemo SPC 记录（时间,测量值mm）\n", Encoding.UTF8);
                    File.AppendAllText(path, line + "\n", Encoding.UTF8);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(TaskName + " 追加历史失败：" + path, ex);
                SetSummary(TaskName + ": 失败 —— 历史文件写入失败：" + ex.Message);
                items.Add(R.Text("状态", "写入失败：" + ex.Message));
                LastResultItems = items;
                return srcMat?.Clone() ?? new Mat();
            }

            var hist = ReadValues(path, window);
            SampleCount = hist.Count;
            double cur = value;

            bool hasUsl = usl > 0, hasLsl = lsl > 0;
            double outHi = 0, outLo = 0;
            double sum = 0;
            foreach (double h in hist)
            {
                sum += h;
                if (hasUsl && h > usl) outHi++;
                if (hasLsl && h < lsl) outLo++;
            }
            double mean = hist.Count > 0 ? sum / hist.Count : cur;

            double sigma = double.NaN;
            if (hist.Count > 1)
            {
                double ss = 0;
                foreach (double h in hist) ss += (h - mean) * (h - mean);
                sigma = Math.Sqrt(ss / (hist.Count - 1));   // 样本标准差，与 Cp/Cpk 的常规口径一致
            }

            double cp = double.NaN, cpk = double.NaN, pp = double.NaN, ppk = double.NaN;
            if (hasUsl && hasLsl && double.IsFinite(sigma) && sigma > 1e-9)
            {
                double tol = usl - lsl;
                cp = tol / (6 * sigma);
                double kHi = (usl - mean) / (3 * sigma);
                double kLo = (mean - lsl) / (3 * sigma);
                cpk = Math.Min(kHi, kLo);
                // Pp/Ppk 用总体标准差（长期分散），与 Cpk 一起看能区分"设备能力"与"总波动"
                double sigP = Math.Sqrt(hist.SumSquared(mean) / hist.Count);
                if (sigP > 1e-9)
                {
                    pp = tol / (6 * sigP);
                    ppk = Math.Min((usl - mean) / (3 * sigP), (mean - lsl) / (3 * sigP));
                }
            }

            // 趋势：最近 10 件的均值 vs 之前 10 件（判断刀补/漂移是否在走）
            double trend = double.NaN;
            if (hist.Count >= 20)
            {
                double recent = 0, older = 0;
                int half = 10;
                for (int i = hist.Count - half; i < hist.Count; i++) recent += hist[i];
                for (int i = hist.Count - 2 * half; i < hist.Count - half; i++) older += hist[i];
                trend = recent / half - older / half;
            }

            bool enough = hist.Count >= minSamples;
            bool inSpec = (!hasUsl || cur <= usl) && (!hasLsl || cur >= lsl);
            bool hasCpkLimit = cpkLimit > 0;
            bool capabilityOk = !hasCpkLimit || (enough && double.IsFinite(cpk) && cpk >= cpkLimit);
            bool ok = inSpec && capabilityOk;

            items.Add(R.Num("本件测量值", cur, "mm", 4));
            items.Add(R.Int("样本数", hist.Count, "件"));
            items.Add(R.Num("均值", mean, "mm", 4));
            if (double.IsFinite(sigma)) items.Add(R.Num("标准差", sigma, "mm", 5));
            else items.Add(R.Text("标准差", "—（样本不足 2 件）"));

            if (double.IsFinite(cp)) items.Add(R.Num("Cp", cp, "", 3));
            else items.Add(R.Text("Cp", "—（需同时设上下限且有足够样本）"));
            if (double.IsFinite(cpk))
            {
                items.Add(hasCpkLimit
                    ? R.NumMax("Cpk", cpk, cpkLimit, "", 3, capabilityOk ? ResultState.Ok : ResultState.Ng)
                    : R.Num("Cpk", cpk, "", 3));
            }
            else items.Add(R.Text("Cpk", "—（需同时设上下限且有足够样本）"));
            if (double.IsFinite(pp)) items.Add(R.Num("Pp", pp, "", 3));
            if (double.IsFinite(ppk)) items.Add(R.Num("Ppk", ppk, "", 3));

            items.Add(R.Int("超上限", (long)outHi, "件"));
            items.Add(R.Int("超下限", (long)outLo, "件"));
            if (double.IsFinite(trend)) items.Add(R.Num("趋势(近20件)", trend, "mm", 4));
            else items.Add(R.Text("趋势", "—（样本不足 20 件）"));

            // 单件判定与能力判定分开写：混成一个数字会让现场分不清"这件坏"还是"过程坏"
            items.Add(R.Flag("本件合格", inSpec));
            if (hasCpkLimit)
                items.Add(enough
                    ? R.Flag("过程能力达标", capabilityOk)
                    : R.Text("过程能力", string.Format("—（样本 {0} < {1}，暂不判）", hist.Count, minSamples)));
            else items.Add(R.Text("过程能力", "—（未设 Cpk 门槛，不判）"));
            items.Add(R.Flag("判定", ok));
            items.Add(R.Text("数据文件", path));

            SetSummary(string.Format(
                "{0}: {1} —— 本件 {2:F4}mm，样本 {3} 件，均值 {4:F4}，Cpk {5}{6}{7}{8}",
                TaskName, ok ? "OK" : "NG", cur, hist.Count, mean,
                double.IsFinite(cpk) ? cpk.ToString("F2", CultureInfo.InvariantCulture) : "—",
                double.IsFinite(trend) ? string.Format("，趋势 {0:+0.0000;-0.0000}mm", trend) : "",
                enough ? "" : string.Format("（样本 {0}<{1}，能力暂不判）", hist.Count, minSamples),
                outHi + outLo > 0 ? string.Format("，窗口内超差 {0} 件", outHi + outLo) : ""));

            items.Add(R.Text("说明", LastSummary));
            LastResultItems = items;
            return srcMat?.Clone() ?? new Mat();
        }

        /// <summary>读最近 count 条有效数值（文档行/空行/坏行跳过）</summary>
        private static List<double> ReadValues(string path, int count)
        {
            var list = new List<double>();
            if (!File.Exists(path)) return list;
            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    string t = line.Trim();
                    if (t.Length == 0 || t[0] == '#') continue;
                    int comma = t.LastIndexOf(',');
                    if (comma < 0 || comma + 1 >= t.Length) continue;
                    if (double.TryParse(t.Substring(comma + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                        list.Add(v);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("SPC 读取历史失败：" + path, ex);
            }
            if (list.Count > count) list = list.GetRange(list.Count - count, count);
            return list;
        }
    }

    internal static class SpcMath
    {
        /// <summary>总体方差分子 Σ(x-μ)²（Pp/Ppk 用总体标准差）</summary>
        public static double SumSquared(this List<double> values, double mean)
        {
            double s = 0;
            foreach (double v in values) s += (v - mean) * (v - mean);
            return s;
        }
    }
}
