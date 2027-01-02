using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using VisionToolDemo.Vision.Production;

namespace VisionToolDemo.Vision.Fusion
{
    /// <summary>
    /// 一个模态（数据源）的观测值。名称即"这一路信号叫什么"，例如 表面分数 / 平面度 / 温度。
    /// </summary>
    public readonly struct ModalValue
    {
        public ModalValue(string name, double value)
        {
            Name = name;
            Value = value;
        }

        public string Name { get; }

        public double Value { get; }

        public bool IsValid => !string.IsNullOrWhiteSpace(Name) && !double.IsNaN(Value) && !double.IsInfinity(Value);
    }

    /// <summary>单个模态在本次判定里的位置：标准化偏离、对总距离的贡献、是否被判为常量。</summary>
    public sealed class ModalStat
    {
        public string Name { get; init; } = "";

        public double Value { get; init; }

        /// <summary>稳健标准分：(x-中位数)/稳健尺度。正=偏大，负=偏小。</summary>
        public double Z { get; init; }

        /// <summary>对总马氏距离的贡献（可正可负；负表示这个模态在抵消其它模态的偏离）。</summary>
        public double Contribution { get; init; }

        /// <summary>归一化贡献占比（0~100，只统计正贡献，便于现场看"主要是谁"）。</summary>
        public double Share { get; init; }

        /// <summary>基线里该模态几乎不变（MAD=0），不参与距离计算；报「—」而不是 0。</summary>
        public bool Constant { get; init; }

        /// <summary>基线里没有这个模态（采基线后又加了新信号）。</summary>
        public bool Missing { get; init; }
    }

    /// <summary>
    /// 融合判定结果。
    ///
    /// 为什么把「分数 / 阈值 / 等级 / 逐模态贡献」放在一个对象里：
    /// 现场判 NG 之后第一个问题永远是"为什么" —— 只给一个分数等于让人再去猜。
    /// 贡献分解（Σ 贡献 = 距离）是马氏距离的标准性质，不是事后编的解释。
    /// </summary>
    public sealed class FusionOutcome
    {
        /// <summary>综合异常距离（马氏距离平方 D²；单变量模式时是 z²）。</summary>
        public double Score { get; init; }

        /// <summary>异常阈值（良品基线的分位距离）。</summary>
        public double Threshold { get; init; }

        /// <summary>预警阈值（= 阈值 × 预警带百分比）。</summary>
        public double WarnThreshold { get; init; }

        /// <summary>正常 / 可疑 / 异常。</summary>
        public string Level { get; init; } = "—";

        /// <summary>false = 这一件没判（基线不足、模态缺失、数值非法），此时 <see cref="Note"/> 写明原因。</summary>
        public bool Judged { get; init; }

        /// <summary>降级 / 失败 / 说明文字（永远给可读理由，不写"失败:xxx"了事）。</summary>
        public string Note { get; init; } = "";

        /// <summary>实际用的模型：多变量 / 单变量 / 降级单变量。</summary>
        public string Mode { get; init; } = "—";

        public int BaselineCount { get; init; }

        public int UsedModals { get; init; }

        public int ConstantModals { get; init; }

        public IReadOnlyList<ModalStat> Modals { get; init; } = Array.Empty<ModalStat>();

        /// <summary>按贡献降序取前 n 个，用于摘要与结果项。</summary>
        public IReadOnlyList<ModalStat> Top(int n) =>
            Modals.Where(m => !m.Constant && !m.Missing && m.Contribution > 0)
                  .OrderByDescending(m => m.Contribution)
                  .Take(Math.Max(1, n))
                  .ToArray();
    }

    /// <summary>
    /// 多模态异常判定（多源融合）的核心：只用良品数据建基线，之后任何一件都拿它的
    /// 多个信号一起去比 —— 比的是"这组信号的组合离良品有多远"，不是"每一路各自有没有超限"。
    ///
    /// 为什么必须是融合而不是"各路各自判 OK/NG 再投票"：
    ///   产线上大量异常是**组合异常** —— 温度高一点没事、压力低一点也没事，但两者同时出现就说明
    ///   模温没稳住；平面度偏大同时视觉分数正常，往往是装夹没到位而不是表面缺陷。
    ///   各路独立判据（3σ / 固定上下限）对这种"单看都合格、合起来不对"的情况完全瞎，
    ///   而马氏距离正是为这种情况设计的：它用协方差把"良品里本来就会一起变"的部分扣掉，
    ///   只留下"不该这样一起变"的部分。
    ///
    /// 三件必须坚持的事（现场踩过的坑）：
    ///   1. **稳健估计**：基线里总混着几件误判良品的异常件。用中位数 + MAD 代替均值 + 标准差，
    ///      少量飞点拉不动基线；同时采集时可剔除（参数里可选）。
    ///   2. **不许静默填 0**：某个模态这一件没值（通信掉了、算子没跑），必须判「—」并说明缺哪个，
    ///      不能当 0 去算 —— 0 往往正好在良品范围内，会把"没测到"伪装成"合格"。
    ///   3. **常量模态不参与**：基线里一直不变的信号（如固定工装的位置）MAD=0，标准化会除零，
    ///      必须单独标出来并保留在结果项里（现场会问"为什么这一路没贡献"）。
    ///
    /// 局限性（写在代码里，别让现场误以为万能）：
    ///   · 只能发现"与良品不同的组合"，对**良品基线里没出现过的新缺陷形态**，检出能力取决于
    ///     该缺陷是否改变了这些信号 —— 真正的"没见过的新缺陷"要靠图像无监督异常检测（后续接第五模态）；
    ///   · 阈值来自基线分位数，样本少（< 30 件）时偏松，宁可偏松也不要偏紧（误报会让人关掉功能）；
    ///   · 强非线性关系（如温度只在某个区间才影响尺寸）用线性协方差表达不好，需要分段建基线。
    /// </summary>
    public static class MultimodalFusion
    {
        /// <summary>基线目录（程序目录下，便于整目录拷贝给别的工位）</summary>
        public static string RootDir => Path.Combine(AppContext.BaseDirectory, "融合基线");

        /// <summary>一个基线最多多少件（再多对分位数没有增量信息，只会拖慢判定）</summary>
        public const int MaxSamples = 2000;

        /// <summary>做留一法估阈值的样本上限（超过就用全量分位，见 <see cref="BuildModel"/>）</summary>
        private const int LooMaxSamples = 300;

        public static string PathOf(string name)
        {
            string safe = SafeName(name);
            return Path.Combine(RootDir, safe + ".csv");
        }

        /// <summary>基线名 → 文件名。非法字符统一换成下划线，避免现场用「1#线/温度」这种名字直接崩。</summary>
        public static string SafeName(string name)
        {
            string n = (name ?? "").Trim();
            if (n.Length == 0) n = "默认";
            var sb = new StringBuilder(n.Length);
            foreach (char c in n)
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c == ',' ? '_' : c);
            return sb.ToString();
        }

        // ------------------------------------------------------------------ 基线读写（CSV：现场能直接用 Excel 复核）

        /// <summary>读基线。文件不存在返回 null（不是错误，调用方按"还没建基线"处理）。</summary>
        public static FusionBaseline TryLoad(string name, out string error)
        {
            error = null;
            string path = PathOf(name);
            if (!File.Exists(path)) return null;
            try
            {
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                var rows = new List<string[]>();
                var modals = new List<string>();
                foreach (string raw in lines)
                {
                    string line = (raw ?? "").Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    string[] cells = SplitCsv(line);
                    if (modals.Count == 0)
                    {
                        for (int i = 0; i < cells.Length; i++)
                        {
                            string header = cells[i].Trim();
                            if (i == 0) continue;              // 第 1 列是件号（写入时自动编号）
                            if (header.Length == 0) continue;
                            if (header.Contains(','))
                            {
                                error = "基线表头含逗号，无法解析：" + header;
                                return null;
                            }
                            modals.Add(header);
                        }
                        if (modals.Count == 0)
                        {
                            error = "基线文件没有有效表头（第一行应为 件号,模态1,模态2,...）";
                            return null;
                        }
                        continue;
                    }
                    rows.Add(cells);
                }

                var samples = new List<double[]>(rows.Count);
                foreach (string[] cells in rows)
                {
                    if (cells.Length < modals.Count + 1) continue;      // 行被截断：跳过，不让它变成 0
                    var values = new double[modals.Count];
                    bool ok = true;
                    for (int i = 0; i < modals.Count; i++)
                    {
                        if (!double.TryParse(cells[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                        {
                            ok = false;
                            break;
                        }
                    }
                    if (ok) samples.Add(values);
                }
                return new FusionBaseline(name ?? "默认", modals, samples);
            }
            catch (Exception ex)
            {
                error = "读基线失败：" + ex.Message;
                return null;
            }
        }

        /// <summary>
        /// 采集一件良品：按表头写一行。表头不存在则用本次的模态名建立。
        /// 返回 null = 写成功；否则返回"为什么没写"（现场排障用）。
        /// </summary>
        public static string Append(string name, IReadOnlyList<ModalValue> values, out FusionBaseline baseline)
        {
            baseline = null;
            if (values == null || values.Count == 0) return "没有可采集的模态值";

            var list = values.Where(v => v.IsValid).ToArray();
            if (list.Length == 0) return "所有模态值都非法（NaN/无穷/名称为空）";

            // 同名模态合并：现场复制粘贴容易写两行一样的名字，按后者覆盖
            var map = new Dictionary<string, double>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var v in list)
            {
                if (!map.ContainsKey(v.Name)) order.Add(v.Name);
                map[v.Name] = v.Value;
            }

            try
            {
                Directory.CreateDirectory(RootDir);
                string path = PathOf(name);
                if (!File.Exists(path))
                {
                    var header = new StringBuilder();
                    header.Append("件号");
                    foreach (string m in order) header.Append(',').Append(m);
                    SafeFile.WriteAllText(path, header.ToString() + Environment.NewLine, new UTF8Encoding(false));
                }

                FusionBaseline existing = TryLoad(name, out string err);
                if (err != null) return err;
                if (existing == null) return "基线文件刚建立但读不回来：" + path;
                baseline = existing;

                // 新出现的模态不能悄悄加列（旧行会全部缺值，等于把历史样本废掉还不报错）
                var unknown = order.Where(m => !existing.Modals.Contains(m, StringComparer.Ordinal)).ToArray();
                if (unknown.Length > 0)
                    return "模态「" + string.Join("」「", unknown) + "」不在已有基线里；请先「清空基线」再重新采集（避免旧样本缺列）";

                var missing = existing.Modals.Where(m => !map.ContainsKey(m)).ToArray();
                if (missing.Length > 0)
                    return "本次缺少模态「" + string.Join("」「", missing) + "」，未写入（不能补 0，否则污染基线）";

                if (existing.Count >= MaxSamples)
                    return "基线已有 " + existing.Count + " 件，达到上限 " + MaxSamples + "；如需重采请先清空基线";

                var line = new StringBuilder();
                line.Append(existing.Count + 1);
                foreach (string m in existing.Modals)
                    line.Append(',').Append(map[m].ToString("0.######", CultureInfo.InvariantCulture));
                File.AppendAllText(path, line.ToString() + Environment.NewLine, new UTF8Encoding(false));

                baseline = TryLoad(name, out _);
                return null;
            }
            catch (Exception ex)
            {
                return "写基线失败：" + ex.Message;
            }
        }

        /// <summary>清空基线。true = 删掉了，false = 本来就没有。</summary>
        public static bool Clear(string name)
        {
            string path = PathOf(name);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }

        private static string[] SplitCsv(string line)
        {
            // 基线是自家写的，不含引号/转义：只按逗号切，容忍制表符与分号（现场手工改过文件的情况）
            if (line.IndexOf('\t') >= 0 && line.IndexOf(',') < 0) return line.Split('\t');
            if (line.IndexOf(';') >= 0 && line.IndexOf(',') < 0) return line.Split(';');
            return line.Split(',');
        }

        // ------------------------------------------------------------------ 判定

        /// <summary>判定参数（由算子参数与节点文本传进来，保持纯函数便于单测）。</summary>
        public sealed class Options
        {
            /// <summary>判定分位（千分比）：990 = 99.0% 的良品距离以内算正常。</summary>
            public int QuantilePermille { get; set; } = 990;

            /// <summary>预警带百分比：距离达到阈值的这个比例即「可疑」（默认 60%）。</summary>
            public int WarnBandPercent { get; set; } = 60;

            /// <summary>基线少于这个件数就不判（只报已采集多少件）。</summary>
            public int MinSamples { get; set; } = 30;

            /// <summary>采集时是否剔除飞点（中位数 ± 6×MAD 之外）。</summary>
            public bool TrimOutliers { get; set; } = true;
        }

        /// <summary>
        /// 判定一件。返回的对象永远不为 null；判不了时 <see cref="FusionOutcome.Judged"/> = false 且 Note 说明原因。
        /// </summary>
        public static FusionOutcome Evaluate(FusionBaseline baseline, IReadOnlyList<ModalValue> values, Options options)
        {
            options ??= new Options();
            if (baseline == null)
                return NotJudged("还没有基线：先在良品上跑「采集基线」");
            if (baseline.Count < Math.Max(3, options.MinSamples))
                return NotJudged(string.Format("基线只有 {0} 件，参数要求至少 {1} 件",
                    baseline.Count, Math.Max(3, options.MinSamples)), baseline);

            var map = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (ModalValue v in values ?? Array.Empty<ModalValue>())
                if (v.IsValid) map[v.Name] = v.Value;

            var missing = baseline.Modals.Where(m => !map.ContainsKey(m)).ToArray();
            if (missing.Length > 0)
                return NotJudged("缺少模态「" + string.Join("」「", missing) + "」（通信掉了或算子没跑；不能当 0 算）", baseline);

            // 基线完整行（任何一列非法的行整行剔除：宁可少几件，也不要用半行数据估协方差）
            var rows = baseline.Samples.Where(r => r != null && r.Length == baseline.Modals.Count
                                                    && r.All(x => !double.IsNaN(x) && !double.IsInfinity(x))).ToList();
            if (rows.Count < 3)
                return NotJudged("基线里没有 3 件完整数据（有行缺值），请重采", baseline);

            var model = BuildModel(rows, options.TrimOutliers, -1);
            if (model == null || model.Active.Count == 0)
                return NotJudged("基线全部模态都是常量（没有波动），无法判定", baseline);

            double[] x = baseline.Modals.Select(m => map[m]).ToArray();
            double[] z = new double[model.Active.Count];
            for (int i = 0; i < model.Active.Count; i++)
                z[i] = (x[model.Active[i]] - model.Center[i]) / model.Scale[i];

            // ---- 距离：多变量用马氏 D²；模态只有 1 路或样本太少时降级为单变量 z²
            bool single = model.Active.Count == 1 || rows.Count < 3 * model.Active.Count;
            double score;
            double[] y = null;
            if (single)
            {
                score = z.Sum(t => t * t);
            }
            else
            {
                y = model.InverseTimes(z);
                if (y == null)
                {
                    single = true;
                    score = z.Sum(t => t * t);
                }
                else
                {
                    score = 0;
                    for (int i = 0; i < z.Length; i++) score += z[i] * y[i];
                    if (score < 0) score = 0;      // 数值误差导致的极小负值
                }
            }

            // ---- 阈值：良品自身的分位距离。样本不多时用留一法（否则阈值被"自己拟合自己"偏松）
            double threshold;
            string thresholdNote;
            if (rows.Count <= LooMaxSamples)
            {
                var loo = new List<double>(rows.Count);
                for (int k = 0; k < rows.Count; k++)
                {
                    var m2 = BuildModel(rows, options.TrimOutliers, k);
                    if (m2 == null || m2.Active.Count == 0) continue;
                    double d = m2.SelfDistance(rows[k], single);
                    if (!double.IsNaN(d) && !double.IsInfinity(d)) loo.Add(d);
                }
                threshold = Quantile(loo, options.QuantilePermille / 1000.0);
                thresholdNote = "留一法";
            }
            else
            {
                var all = new List<double>(rows.Count);
                foreach (double[] r in rows) all.Add(model.SelfDistance(r, single));
                threshold = Quantile(all, options.QuantilePermille / 1000.0);
                thresholdNote = "全量分位（样本多，略偏松）";
            }
            if (threshold < 1.0) threshold = 1.0;   // 下限保护：不让任何微小波动都判异常

            double warn = threshold * Math.Clamp(options.WarnBandPercent, 0, 100) / 100.0;

            var stats = new List<ModalStat>(baseline.Modals.Count);
            int activeIdx = 0;
            double posSum = 0;
            var contrib = new double[baseline.Modals.Count];
            for (int i = 0; i < baseline.Modals.Count; i++)
            {
                bool constant = !model.Active.Contains(i);
                double zi = 0;
                double c = 0;
                if (!constant)
                {
                    zi = z[activeIdx];
                    // 贡献 = z_i × (Σ⁻¹z)_i，Σ 贡献 = D²（单变量时就是 z²）
                    c = y != null ? zi * y[activeIdx] : zi * zi;
                    activeIdx++;
                    if (c > 0) posSum += c;
                    contrib[i] = c;
                }
                stats.Add(new ModalStat
                {
                    Name = baseline.Modals[i],
                    Value = x[i],
                    Z = zi,
                    Contribution = c,
                    Constant = constant,
                });
            }
            var withShare = stats.Select(s => new ModalStat
            {
                Name = s.Name,
                Value = s.Value,
                Z = s.Z,
                Contribution = s.Contribution,
                Constant = s.Constant,
                Missing = false,
                Share = s.Constant || posSum <= 1e-12 ? 0 : Math.Max(0, s.Contribution) / posSum * 100.0,
            }).ToList();

            string level = score > threshold ? "异常" : score >= warn ? "可疑" : "正常";
            string mode = single ? (model.Active.Count == 1 ? "单变量" : "降级单变量") : "多变量";
            string note = single && model.Active.Count > 1
                ? string.Format("降级原因：基线 {0} 件不足模态数 {1} 的 3 倍，无法估相关性", rows.Count, model.Active.Count)
                : "";
            if (model.IgnoredConstant > 0)
                note = (note.Length > 0 ? note + "；" : "") + string.Format("常量模态 {0} 个已忽略（基线里无波动）", model.IgnoredConstant);

            return new FusionOutcome
            {
                Score = score,
                Threshold = threshold,
                WarnThreshold = warn,
                Level = level,
                Judged = true,
                Note = note + (thresholdNote.Length > 0 ? (note.Length > 0 ? "；" : "") + "阈值=" + thresholdNote : ""),
                Mode = mode,
                BaselineCount = rows.Count,
                UsedModals = model.Active.Count,
                ConstantModals = model.IgnoredConstant,
                Modals = withShare,
            };
        }

        private static FusionOutcome NotJudged(string note, FusionBaseline baseline = null) => new FusionOutcome
        {
            Score = 0,
            Threshold = 0,
            WarnThreshold = 0,
            Level = "—",
            Judged = false,
            Note = note,
            Mode = "—",
            BaselineCount = baseline?.Count ?? 0,
            UsedModals = 0,
            ConstantModals = 0,
        };

        // ------------------------------------------------------------------ 模型（稳健中心/尺度 + 收缩协方差）

        private sealed class Model
        {
            public List<int> Active = new();      // 参与计算的列号
            public double[] Center = Array.Empty<double>();
            public double[] Scale = Array.Empty<double>();
            public double[][] Cov = Array.Empty<double[]>();   // 收缩后的协方差（Active 维度）
            public int IgnoredConstant;

            /// <summary>解 Σ y = z；奇异时返回 null（由调用方降级到单变量）</summary>
            public double[] InverseTimes(double[] z)
            {
                int p = z.Length;
                var a = new double[p][];
                for (int i = 0; i < p; i++) a[i] = (double[])Cov[i].Clone();
                var b = (double[])z.Clone();
                return Solve(a, b);
            }

            /// <summary>用本模型算某一行的距离（单变量模式走 z²）</summary>
            public double SelfDistance(double[] row, bool single)
            {
                double[] z = new double[Active.Count];
                for (int i = 0; i < Active.Count; i++)
                    z[i] = (row[Active[i]] - Center[i]) / Scale[i];
                if (single || Active.Count == 1) return z.Sum(t => t * t);
                double[] y = InverseTimes(z);
                if (y == null) return double.NaN;
                double d = 0;
                for (int i = 0; i < z.Length; i++) d += z[i] * y[i];
                return Math.Max(0, d);
            }
        }

        /// <summary>
        /// 建模。<paramref name="dropRow"/> 用留一法时传入要排除的那一行（-1 = 不排除）。
        /// 返回 null 表示没有可用列。
        /// </summary>
        private static Model BuildModel(List<double[]> rows, bool trimOutliers, int dropRow)
        {
            int p = rows[0].Length;
            var center = new double[p];
            var scale = new double[p];
            var active = new List<int>();
            int constant = 0;

            for (int c = 0; c < p; c++)
            {
                var col = new List<double>(rows.Count);
                for (int r = 0; r < rows.Count; r++)
                {
                    if (r == dropRow) continue;
                    col.Add(rows[r][c]);
                }
                if (col.Count < 3) { constant++; continue; }

                double med = Quantile(col, 0.5);
                var dev = col.Select(v => Math.Abs(v - med)).ToList();
                double mad = Quantile(dev, 0.5);
                double sigma = 1.4826 * mad;
                if (sigma <= 1e-12)
                {
                    // MAD 全 0：可能 >50% 的件完全同值（工装定位这类常量），也可能只是分辨率截断
                    double q75 = Quantile(col, 0.75), q25 = Quantile(col, 0.25);
                    sigma = (q75 - q25) / 1.349;
                }
                if (sigma <= 1e-12)
                {
                    constant++;
                    continue;
                }

                // 飞点剔除只影响中心/尺度估计：把 6σ 之外的值排除后重估一次（防止一两件错标良品把尺度撑大）
                if (trimOutliers && col.Count >= 10)
                {
                    var kept = col.Where(v => Math.Abs(v - med) <= 6 * sigma).ToList();
                    if (kept.Count >= Math.Max(3, col.Count / 2))
                    {
                        double med2 = Quantile(kept, 0.5);
                        double mad2 = Quantile(kept.Select(v => Math.Abs(v - med2)).ToList(), 0.5);
                        double s2 = 1.4826 * mad2;
                        if (s2 > 1e-12)
                        {
                            med = med2;
                            sigma = s2;
                        }
                    }
                }

                center[active.Count] = med;
                scale[active.Count] = sigma;
                active.Add(c);
            }

            if (active.Count == 0) return null;

            int q = active.Count;
            if (q == 1)
            {
                return new Model
                {
                    Active = active,
                    Center = center.Take(q).ToArray(),
                    Scale = scale.Take(q).ToArray(),
                    Cov = new[] { new[] { 1.0 } },
                    IgnoredConstant = constant,
                };
            }

            // ---- 协方差 + 收缩（Ledoit-Wolf 的简化版：小样本时往对角收缩，避免奇异）
            var cov = new double[q][];
            for (int i = 0; i < q; i++) cov[i] = new double[q];

            var norm = new List<double[]>(rows.Count);
            for (int r = 0; r < rows.Count; r++)
            {
                if (r == dropRow) continue;
                var z = new double[q];
                bool ok = true;
                for (int i = 0; i < q; i++)
                {
                    double v = (rows[r][active[i]] - center[i]) / scale[i];
                    if (double.IsNaN(v) || double.IsInfinity(v)) { ok = false; break; }
                    z[i] = v;
                }
                if (ok) norm.Add(z);
            }
            if (norm.Count < 3) return null;
            if (norm.Count > MaxSamples) norm = norm.Take(MaxSamples).ToList();

            for (int r = 0; r < norm.Count; r++)
                for (int i = 0; i < q; i++)
                    for (int j = i; j < q; j++)
                        cov[i][j] += norm[r][i] * norm[r][j];
            double denom = norm.Count - 1;
            for (int i = 0; i < q; i++)
                for (int j = i; j < q; j++)
                {
                    double v = cov[i][j] / denom;
                    cov[i][j] = v;
                    cov[j][i] = v;
                }

            double lambda = norm.Count >= 10 * q ? 0.02 : 0.25;   // 样本相对维度越多，收缩越轻
            for (int i = 0; i < q; i++)
                for (int j = 0; j < q; j++)
                    cov[i][j] = i == j ? (1 - lambda) * cov[i][j] + lambda * Math.Max(cov[i][i], 1e-6)
                                      : (1 - lambda) * cov[i][j];

            return new Model
            {
                Active = active,
                Center = center.Take(q).ToArray(),
                Scale = scale.Take(q).ToArray(),
                Cov = cov,
                IgnoredConstant = constant,
            };
        }

        /// <summary>带主元的高斯消元：解 a·x = b。奇异（主元 < 1e-12）返回 null。</summary>
        private static double[] Solve(double[][] a, double[] b)
        {
            int n = b.Length;
            for (int col = 0; col < n; col++)
            {
                int pivot = col;
                for (int r = col + 1; r < n; r++)
                    if (Math.Abs(a[r][col]) > Math.Abs(a[pivot][col])) pivot = r;
                if (Math.Abs(a[pivot][col]) < 1e-12) return null;
                if (pivot != col)
                {
                    (a[col], a[pivot]) = (a[pivot], a[col]);
                    (b[col], b[pivot]) = (b[pivot], b[col]);
                }
                for (int r = col + 1; r < n; r++)
                {
                    double f = a[r][col] / a[col][col];
                    if (f == 0) continue;
                    for (int c = col; c < n; c++) a[r][c] -= f * a[col][c];
                    b[r] -= f * b[col];
                }
            }
            var x = new double[n];
            for (int r = n - 1; r >= 0; r--)
            {
                double s = b[r];
                for (int c = r + 1; c < n; c++) s -= a[r][c] * x[c];
                x[r] = s / a[r][r];
                if (double.IsNaN(x[r]) || double.IsInfinity(x[r])) return null;
            }
            return x;
        }

        /// <summary>分位数（Hyndman-Fan type 7，与 R/Excel PERCENTILE 一致）。</summary>
        public static double Quantile(IList<double> values, double q)
        {
            if (values == null || values.Count == 0) return 0;
            var sorted = values.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();
            if (sorted.Length == 0) return 0;
            if (sorted.Length == 1) return sorted[0];
            double h = (sorted.Length - 1) * Math.Clamp(q, 0, 1);
            int lo = (int)Math.Floor(h);
            int hi = Math.Min(sorted.Length - 1, lo + 1);
            return sorted[lo] + (h - lo) * (sorted[hi] - sorted[lo]);
        }
    }

    /// <summary>一份良品基线：模态名（表头顺序）+ 每件的值。</summary>
    public sealed class FusionBaseline
    {
        public FusionBaseline(string name, IReadOnlyList<string> modals, IReadOnlyList<double[]> samples)
        {
            Name = name ?? "默认";
            Modals = modals ?? Array.Empty<string>();
            Samples = samples ?? Array.Empty<double[]>();
        }

        public string Name { get; }

        public IReadOnlyList<string> Modals { get; }

        public IReadOnlyList<double[]> Samples { get; }

        public int Count => Samples.Count;
    }
}
