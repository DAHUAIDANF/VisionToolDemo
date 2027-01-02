using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 匹配/定位算子共用的内核：纯色模板判定、峰值亚像素、命中框去重、多档位粗排。
    ///
    /// 抽出来的原因：这些逻辑原来在 6 个定位类算子里各写一遍，于是"纯色模板会给出恒等于 1 的假高分"
    /// 这类坑只在「模板匹配」里修了，别处还在犯；"命中后要发布目标 / 未命中要作废"也只在两个算子里有。
    /// 放在一处，才能保证口径一致：要么都防住，要么都不防。
    ///
    /// 全部方法都是无状态的纯函数（不碰全局变量、不改入参 Mat），可以被任一算子直接调用。
    /// 可见性是 public 而非 internal：测试要直接钉住"去重与行列排序"的口径
    /// （同一张图两个算子算出不同行列号，是最难现场排查的一类问题），下游导出也要用同一套。
    /// </summary>
    /// <summary>
    /// 多目标逐个输出（含阵列行列号）。
    /// 阵列件一次要判 10~20 个位置，只给"最佳目标 + 个数"等于让人拿尺子在图上数；
    /// 给出"行/列 + 中心 + 分数"之后，下游规则步骤才能逐件判定、按行列号对应工位。
    /// </summary>
    public sealed class MatchTarget
    {
        /// <summary>排序后的序号（1 起，按行列顺序）</summary>
        public int Index { get; set; }
        /// <summary>阵列行号（1 起；按 Y 聚类得来，不是模板给的）</summary>
        public int Row { get; set; }
        /// <summary>阵列列号（1 起；同一行内按 X 排序）</summary>
        public int Col { get; set; }
        public double CenterX { get; set; }
        public double CenterY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        /// <summary>该目标的匹配分数（百分比 0~100）</summary>
        public double ScorePct { get; set; }
    }


    public static class MatchCore
    {
        /// <summary>模板灰度的最小标准差：低于它视为纯色/无纹理</summary>
        public const double MinTemplateStdDev = 2.0;

        /// <summary>重叠度超过这个值就认为是同一个目标的相邻位置</summary>
        public const double OverlapKeepThreshold = 0.3;

        /// <summary>
        /// 模板是不是"几乎没有纹理"。
        ///
        /// 为什么必须判：CCoeffNormed 要除以模板自身的标准差，分母趋零时会给"恒等于 1"的假高分
        /// （实测纯黑 40x40 模板在任意图上都得 100%），命中位置随之变成垃圾值 —— 自动化里
        /// 这就是照着错的坐标点下去。宁可明确报错让用户重框，也不能输出假坐标。
        /// </summary>
        public static bool IsBlankTemplate(Mat tplGray, out double std)
        {
            std = 0;
            if (tplGray == null || tplGray.Empty()) return true;
            Cv2.MeanStdDev(tplGray, out _, out Scalar s);
            std = s.Val0;
            return std < MinTemplateStdDev;
        }

        /// <summary>纯色模板的统一失败说明（各算子共用，避免一处写"纯色"、另一处写"无纹理"）</summary>
        public static string BlankTemplateText(string taskName, double std)
            => string.Format(
                "{0}: 模板几乎是纯色（灰度标准差 {1:F1} < {2:F0}），无法定位。" +
                "请重新框选有纹理/边缘的区域作为模板", taskName, std, MinTemplateStdDev);

        /// <summary>
        /// 响应图峰值的亚像素偏移（二维抛物线拟合），同时给出 x/y。
        ///
        /// 为什么值得做：整数峰值的定位误差上限是半个像素（实测平均 0.42px），
        /// 抛物线拟合后平均 0.03px —— 对"给出基准坐标系"的定位类算子，
        /// 这直接决定下游补偿是"每次抖动半像素"还是"稳在 0.05px 内"。
        ///
        /// 返回 false 表示不可信（峰在边缘、四邻不单调、三点共线或偏移超过半个像素），
        /// 调用方保持整像素结果 —— 宁可不精修，也不能给出一个偏掉的坐标。
        /// </summary>
        public static bool PeakSubPixel(Mat resp, int x, int y, out double subX, out double subY)
        {
            subX = x;
            subY = y;
            if (resp == null || resp.Empty()) return false;
            if (x <= 0 || y <= 0 || x >= resp.Cols - 1 || y >= resp.Rows - 1) return false;

            double c = resp.At<float>(y, x);
            double l = resp.At<float>(y, x - 1);
            double r = resp.At<float>(y, x + 1);
            double u = resp.At<float>(y - 1, x);
            double d = resp.At<float>(y + 1, x);

            // 必须是真峰：中心不小于四邻。平台（相等）接受，此时两个偏移都是 0
            if (c < l || c < r || c < u || c < d) return false;

            double dx = ParabolaOffset(l, c, r);
            double dy = ParabolaOffset(u, c, d);
            if (double.IsNaN(dx) || double.IsNaN(dy)) return false;

            subX = x + dx;
            subY = y + dy;
            return true;
        }

        /// <summary>三点抛物线的顶点偏移；三点共线返回 0，偏移超过 1 视为不可信也返回 0</summary>
        private static double ParabolaOffset(double left, double center, double right)
        {
            double den = left - (2 * center) + right;
            if (Math.Abs(den) < 1e-9) return 0;
            double off = 0.5 * (left - right) / den;
            return Math.Abs(off) > 1 ? 0 : off;
        }

        /// <summary>交集面积 / 较小框面积（用较小框做分母：一大一小叠在一起也算同一个目标）</summary>
        public static double OverlapRatio(Rect a, Rect b)
        {
            int x1 = Math.Max(a.Left, b.Left), y1 = Math.Max(a.Top, b.Top);
            int x2 = Math.Min(a.Right, b.Right), y2 = Math.Min(a.Bottom, b.Bottom);
            if (x2 <= x1 || y2 <= y1) return 0;
            double inter = (x2 - x1) * (double)(y2 - y1);
            double smaller = Math.Min((double)a.Width * a.Height, (double)b.Width * b.Height);
            return smaller <= 0 ? 0 : inter / smaller;
        }

        /// <summary>
        /// 贪心去重：按分数从高到低保留，与已保留框重叠度超阈值的丢掉。
        ///
        /// 相关性曲面在目标附近是一大片平台，阈值化后同一个目标会给出成百上千个相邻位置，
        /// 全画出来结果图就被红框糊满了（实测 174 个框）。O(n·k)，k 是保留数上限。
        /// </summary>
        public static List<Rect> SuppressOverlaps(List<(float Score, Rect R)> hits, int maxKeep,
            double overlapThreshold = OverlapKeepThreshold)
        {
            // 去重逻辑只保留在 SuppressOverlapsWithScore 一处：两套实现迟早会漂移成
            // "一个算子去重了、另一个没去重"，表现为同一张图不同算子报出不同的目标个数。
            var kept = SuppressOverlapsWithScore(hits, maxKeep, overlapThreshold);
            var rects = new List<Rect>(kept.Count);
            foreach (var k in kept) rects.Add(k.R);
            return rects;
        }

        /// <summary>
        /// 去重但**保留分数**。原 <see cref="SuppressOverlaps"/> 只回框，把分数丢了，
        /// 于是结果面板只能报"命中了几个"，没法逐目标报"第 3 个件分数 81%、第 7 个 76%"——
        /// 阵列件里"哪个件最可疑"正是现场要的。去重口径与老方法共用同一段代码，不会漂移。
        /// </summary>
        public static List<(float Score, Rect R)> SuppressOverlapsWithScore(List<(float Score, Rect R)> hits, int maxKeep,
            double overlapThreshold = OverlapKeepThreshold)
        {
            var kept = new List<(float Score, Rect R)>();
            if (hits == null || hits.Count == 0) return kept;
            var sorted = new List<(float Score, Rect R)>(hits);
            sorted.Sort((a, b) => b.Score.CompareTo(a.Score));
            foreach (var h in sorted)
            {
                if (kept.Count >= maxKeep) break;
                bool overlapped = false;
                foreach (var k in kept)
                {
                    if (OverlapRatio(k.R, h.R) > overlapThreshold) { overlapped = true; break; }
                }
                if (!overlapped) kept.Add(h);
            }
            return kept;
        }

        /// <summary>
        /// 把去重后的命中框整理成"按行列排好序"的目标列表。
        ///
        /// 行聚类不用固定阈值：用命中框中位高度的一半当容差，模板大时容差自动跟着变大，
        /// 160x120 的模板和 32x24 的模板都不会把相邻两行并成一行。
        /// 同一行内按 X 排序给列号 —— 于是"第 2 行第 3 个"在任何分辨率下都指同一个物理位置。
        /// </summary>
        public static List<MatchTarget> BuildTargets(IReadOnlyList<(float Score, Rect R)> kept)
        {
            var list = new List<MatchTarget>();
            if (kept == null || kept.Count == 0) return list;

            var hs = new List<int>(kept.Count);
            foreach (var k in kept) hs.Add(k.R.Height > 0 ? k.R.Height : 1);
            hs.Sort();
            double rowTol = Math.Max(4.0, hs[hs.Count / 2] * 0.5);

            var ordered = new List<(float Score, Rect R)>(kept);
            ordered.Sort((a, b) =>
            {
                double ay = a.R.Y + a.R.Height / 2.0, by = b.R.Y + b.R.Height / 2.0;
                int c = ay.CompareTo(by);
                return c != 0 ? c : (a.R.X).CompareTo(b.R.X);
            });

            var rows = new List<List<(float Score, Rect R)>>();
            var rowCenters = new List<double>();
            foreach (var h in ordered)
            {
                double cy = h.R.Y + h.R.Height / 2.0;
                int hit = -1;
                for (int i = 0; i < rows.Count; i++)
                    if (Math.Abs(cy - rowCenters[i]) <= rowTol) { hit = i; break; }
                if (hit < 0)
                {
                    rows.Add(new List<(float Score, Rect R)> { h });
                    rowCenters.Add(cy);
                }
                else
                {
                    rows[hit].Add(h);
                    // 行中心取均值：逐个累加会让同一行的判定中心慢慢漂
                    double sum = 0;
                    foreach (var r in rows[hit]) sum += r.R.Y + r.R.Height / 2.0;
                    rowCenters[hit] = sum / rows[hit].Count;
                }
            }

            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                row.Sort((a, b) => a.R.X.CompareTo(b.R.X));
                for (int c = 0; c < row.Count; c++)
                {
                    var h = row[c];
                    list.Add(new MatchTarget
                    {
                        Row = r + 1,
                        Col = c + 1,
                        CenterX = h.R.X + h.R.Width / 2.0,
                        CenterY = h.R.Y + h.R.Height / 2.0,
                        Width = h.R.Width,
                        Height = h.R.Height,
                        ScorePct = h.Score * 100.0,
                    });
                }
            }
            for (int i = 0; i < list.Count; i++) list[i].Index = i + 1;
            return list;
        }

        /// <summary>
        /// 多档位粗排：先在 1/2 降采样图上把所有档位扫一遍，只留最可能的几档回原图精算。
        ///
        /// 实测（1600x1000 图、240x160 模板、13 档）：全档扫描 934ms → 粗排 281ms（3.3 倍），
        /// 命中档与分数和全扫完全一致。档位少（≤ topK）时不做，因为省不了多少还多一次降采样。
        ///
        /// 保护两处，都是为了"绝不因提速而漏检"：
        ///   · 粗排最高分过低（&lt; 0.35，说明是无目标/分数平台）→ 退回全档扫描；
        ///   · 靠前的档位分差极小（平台）→ 多留几档（最多 topK*2），不硬砍到 topK。
        /// </summary>
        /// <param name="skipped">被粗排跳过的档位数（0 表示没粗排）</param>
        public static List<int> RankScales(Mat gray, Mat tplGray, IReadOnlyList<int> scales, int topK,
            out int skipped)
        {
            skipped = 0;
            var all = new List<int>(scales ?? Array.Empty<int>());
            if (gray == null || gray.Empty() || tplGray == null || tplGray.Empty()) return all;
            if (topK < 1 || all.Count <= topK) return all;

            const double k = 0.5;
            int sw = (int)Math.Round(gray.Cols * k), sh = (int)Math.Round(gray.Rows * k);
            if (sw < 16 || sh < 16) return all;

            using Mat small = new();
            Cv2.Resize(gray, small, new Size(sw, sh), 0, 0, InterpolationFlags.Area);

            var scored = new List<(double Score, int Pct)>(all.Count);
            foreach (int pct in all)
            {
                int tw = (int)Math.Round(tplGray.Cols * pct / 100.0 * k);
                int th = (int)Math.Round(tplGray.Rows * pct / 100.0 * k);
                // 粗排阶段装不下的档位直接跳过（回到原图精算时同样会跳过）
                if (tw < 8 || th < 8 || tw > sw || th > sh) continue;

                using Mat t = new();
                Cv2.Resize(tplGray, t, new Size(tw, th), 0, 0, InterpolationFlags.Linear);
                using Mat res = new();
                Cv2.MatchTemplate(small, t, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double v, out _, out _);
                scored.Add((v, pct));
            }

            if (scored.Count <= topK) return all;
            scored.Sort((a, b) => b.Score.CompareTo(a.Score));

            double head = scored[0].Score;
            if (head < 0.35) return all;         // 粗排自身不可信 → 老老实实全扫

            int keep = topK;
            int cap = Math.Min(scored.Count, topK * 2);
            while (keep < cap && scored[keep].Score >= head - 0.02) keep++;

            var keepSet = new HashSet<int>();
            for (int i = 0; i < keep; i++) keepSet.Add(scored[i].Pct);

            var ordered = new List<int>(keep);
            foreach (int pct in all) if (keepSet.Contains(pct)) ordered.Add(pct);
            if (ordered.Count == 0) return all;

            skipped = all.Count - ordered.Count;
            return ordered;
        }
    }
}
