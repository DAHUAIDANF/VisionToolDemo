using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 条码质量（印刷质量分级）：判断一个码"还能不能稳定读"，而不只是"这次读到了吗"。
    ///
    /// 为什么需要它：「条码/二维码识别」报的是这一次解码成功与否。现场真正的问题
    /// 是"这批标签喷得太淡/对比度不够，再跑两百件就会开始漏读"。等到漏读才发现，
    /// 已经流出去一批。质量分级就是给标签定一个可追踪的量化门槛。
    ///
    /// 实现口径（重要，避免误读为完整 ISO 合规）：
    ///   · 符号反差（Symbol Contrast）与调制度（Modulation）按 ISO/IEC 15415 的**定义思路**
    ///     用灰度直方图与 Otsu 阈值实测；
    ///   · 解码稳健性 = 在多个二值化阈值下重复解码的通过率（现场最直接的可读性度量）；
    ///   · **未实现**：未使用纠错率（UEC）与固定图案损伤（FPD）—— 两者都需要重编码
    ///     后逐模块比对，本项目没有该能力。所以等级是"参考等级"，用于同批次横向比较与
    ///     趋势监控，不能作为第三方检测报告使用。
    /// </summary>
    public class BarcodeQualityTask : VisionTaskBase, IResultReporter, IStructuredResult
    {
        public override string TaskName => "条码质量";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "等级下限 0不判1A2B3C4D", Min = 0, Max = 4, DefaultValue = 0,
                DisplayFormat = "下限:{0}", Group = "判定",
                Tip = "参考等级的下限（A 最好，D 最差）。0 = 不判（默认）。\n" +
                      "现场建议：出厂标签设 B（允许 C 者为次品），关键追溯码设 A。" },
            new TaskParamDesc { ParamName = "对比度下限(灰度级)", Min = 0, Max = 255, DefaultValue = 0,
                DisplayFormat = "对比≥{0}", Group = "判定",
                Tip = "符号反差（最亮-最暗，灰度级）的下限。0 = 不判。\n" +
                      "喷码过淡、标签发黄时这一项最先掉，是「墨水/碳带快用完了」的早期信号。" },
            new TaskParamDesc { ParamName = "调制度下限(%)", Min = 0, Max = 100, DefaultValue = 0,
                DisplayFormat = "调制度≥{0}%", Group = "判定",
                Tip = "黑白模块灰度区分度的下限（100% = 模块灰度正好落在纯黑/纯白）。0 = 不判。\n" +
                      "对比度够但调制度低，说明码被整体「灰化」（离焦、覆膜反光、镜头脏）。" },
            new TaskParamDesc { ParamName = "重试阈值数", Min = 1, Max = 9, DefaultValue = 5,
                DisplayFormat = "重试:{0}", Group = "解码",
                Tip = "在 Otsu 阈值上下各偏移若干个灰度重复解码，统计通过率。\n" +
                      "1 = 只按 Otsu 阈值解一次（最快）；5 = 推荐（能反映打光波动下的稳定性）。" },
            new TaskParamDesc { ParamName = "期望格式 0任意1仅二维码2仅一维码", Min = 0, Max = 2, DefaultValue = 0,
                DisplayFormat = "格式:{0}", Group = "解码",
                Tip = "限定要评估的码类型。混线工位建议限定，避免把一维码当成二维码评估而误判。" },
        };

        public IReadOnlyList<ResultItem> LastResultItems { get; private set; } = Array.Empty<ResultItem>();

        /// <summary>参考等级：1=A 2=B 3=C 4=D 5=F（完全读不出）</summary>
        public int Grade { get; private set; }

        /// <summary>符号反差（0~1）</summary>
        public double SymbolContrast { get; private set; }

        /// <summary>调制度（0~1）</summary>
        public double Modulation { get; private set; }

        /// <summary>多阈值解码通过率（0~1）</summary>
        public double DecodeRate { get; private set; }

        private static string GradeName(int g) => g switch
        {
            1 => "A（优）", 2 => "B（良）", 3 => "C（可）", 4 => "D（差）", 5 => "F（读不出）", _ => "—"
        };

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            LastResultItems = Array.Empty<ResultItem>();
            Grade = 0; SymbolContrast = 0; Modulation = 0; DecodeRate = 0;

            using var gray = ToGray(srcMat);
            if (gray.Empty()) return srcMat.Clone();

            int gradeLimit = p.Length > 0 ? Math.Clamp(p[0], 0, 4) : 0;
            double contrastLimit = p.Length > 1 ? Math.Clamp(p[1], 0, 255) : 0;
            double modLimitPct = p.Length > 2 ? Math.Clamp(p[2], 0, 100) : 0;
            int retries = p.Length > 3 ? Math.Clamp(p[3], 1, 9) : 5;
            int wantFormat = p.Length > 4 ? Math.Clamp(p[4], 0, 2) : 0;

            // 1) 找码区域：Otsu 二值后取最大连通块。整幅图里找最大高对比块，
            //    比"让用户自己框 ROI"稳（现场 ROI 一改，历史数据就不可比）。
            Rect region = FindCodeRegion(gray);
            using Mat crop = new(gray, region);

            // 2) 灰度分布：取 2%~98% 分位当最亮/最暗，避免单个坏点把反差算满
            double rmin, rmax;
            HistogramRange(crop, out rmin, out rmax);
            SymbolContrast = Math.Max(0, (rmax - rmin) / 255.0);

            // 3) 调制度：用 Otsu 分黑/白两类，看两类均值离阈值的距离
            double otsu = 0;
            using (Mat bin = new())
            {
                otsu = Cv2.Threshold(crop, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            }
            double mBlack, mWhite;
            MeanOfClasses(crop, otsu, out mBlack, out mWhite);
            double span = rmax - rmin;
            Modulation = span > 1e-6
                ? Math.Clamp(2.0 * Math.Min(mWhite - otsu, otsu - mBlack) / span, 0, 1)
                : 0;

            // 4) 解码稳健性：多个阈值下重复解码
            int okCount = 0, tried = 0;
            int half = retries / 2;
            for (int i = 0; i < retries; i++)
            {
                int t = (int)Math.Round(otsu) + (i - half) * 12;
                t = Math.Clamp(t, 1, 254);
                using Mat bin = new();
                Cv2.Threshold(crop, bin, t, 255, ThresholdTypes.Binary);
                using Mat bgr = new();
                Cv2.CvtColor(bin, bgr, ColorConversionCodes.GRAY2BGR);
                var bc = new BarcodeTask { NodeText = "", NodeKey = "" };
                var bparams = Array.ConvertAll(bc.ParamDescriptions, d => d.DefaultValue);
                if (bparams.Length > 6) bparams[6] = wantFormat switch { 1 => 1, 2 => 2, _ => 0 };
                using Mat ignored = bc.Execute(bgr, bparams);
                tried++;
                if (bc.Found) okCount++;
            }
            DecodeRate = tried > 0 ? (double)okCount / tried : 0;

            // 5) 参考等级：三项各自映射 A~D，取最差的一项（与 15415 的"取最低分项"同口径）
            int gSc = GradeOf(SymbolContrast, 0.60, 0.40, 0.20);
            int gMod = GradeOf(Modulation, 0.50, 0.30, 0.15);
            int gDec = GradeOf(DecodeRate, 0.90, 0.70, 0.50);
            Grade = Math.Max(Math.Max(gSc, gMod), gDec);
            if (okCount == 0) Grade = 5;   // 一次都读不出来：直接 F，不参与 A~D 比较

            bool gradeOk = gradeLimit == 0 || (Grade <= gradeLimit && Grade <= 4);
            bool contrastOk = contrastLimit <= 0 || SymbolContrast * 255 >= contrastLimit;
            bool modOk = modLimitPct <= 0 || Modulation * 100 >= modLimitPct;
            bool judged = gradeLimit != 0 || contrastLimit > 0 || modLimitPct > 0;
            bool ok = gradeOk && contrastOk && modOk;

            SetSummary(string.Format(
                "{0}: {1} —— 参考等级 {2}，反差 {3:F0} 级，调制度 {4:F0}%，解码 {5}/{6}{7}",
                TaskName, judged ? (ok ? "OK" : "NG") : "完成", GradeName(Grade),
                SymbolContrast * 255, Modulation * 100, okCount, tried,
                judged ? "" : "（未设门槛，只测量不判）"));

            var items = new List<ResultItem>(12)
            {
                R.Text("参考等级", GradeName(Grade) + "（按 ISO 15415 的反差/调制度/可解码性三项取最低，未含纠错与固定图案）"),
                R.Num("符号反差", SymbolContrast * 255, "灰度级", 1),
                R.Num("调制度", Modulation * 100, "%", 1),
                R.Flag("可解码", okCount > 0),
                R.Int("解码通过", okCount, "次"),
                R.Int("尝试次数", tried, "次"),
                R.Num("解码通过率", DecodeRate * 100, "%", 0),
                R.Text("评估区域", string.Format("x{0} y{1} 宽{2} 高{3}", region.X, region.Y, region.Width, region.Height)),
            };
            if (gradeLimit != 0)
            {
                items.Add(R.Text("等级门槛", "≥" + GradeName(gradeLimit)));
                items.Add(R.Flag("判定", ok));
            }
            else items.Add(R.Text("判定", "—（未设等级/反差/调制度门槛，不判）"));
            items.Add(R.Text("说明", LastSummary));
            LastResultItems = items;
            return srcMat.Clone();
        }

        private static Mat ToGray(Mat src)
        {
            if (src.Channels() == 1) return src.Clone();
            var g = new Mat();
            Cv2.CvtColor(src, g, ColorConversionCodes.BGR2GRAY);
            return g;
        }

        /// <summary>码区域：Otsu 二值 → 闭运算连块 → 最大外接矩形；找不到合理区域就用整图</summary>
        private static Rect FindCodeRegion(Mat gray)
        {
            Rect whole = new(0, 0, gray.Cols, gray.Rows);
            using Mat bin = new();
            Cv2.Threshold(gray, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            using Mat closed = new();
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 9));
            Cv2.MorphologyEx(bin, closed, MorphTypes.Close, kernel);
            Cv2.FindContours(closed, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            double best = 0;
            Rect bestRect = whole;
            foreach (var c in contours)
            {
                double area = Cv2.ContourArea(c);
                if (area <= best) continue;
                Rect r = Cv2.BoundingRect(c);
                // 太小的块（一个字符/一个斑点）不能当码区域
                if (r.Width < gray.Cols / 20 || r.Height < gray.Rows / 20) continue;
                best = area;
                bestRect = r;
            }
            return bestRect.Width > 4 && bestRect.Height > 4 ? bestRect : whole;
        }

        private static void HistogramRange(Mat gray, out double lo, out double hi)
        {
            var hist = new int[256];
            for (int y = 0; y < gray.Rows; y++)
            {
                for (int x = 0; x < gray.Cols; x++)
                {
                    int v = gray.At<byte>(y, x);
                    hist[v]++;
                }
            }
            long total = (long)gray.Rows * gray.Cols;
            lo = 0; hi = 255;
            long acc = 0;
            for (int i = 0; i < 256; i++)
            {
                acc += hist[i];
                if (acc >= total * 0.02) { lo = i; break; }
            }
            acc = 0;
            for (int i = 255; i >= 0; i--)
            {
                acc += hist[i];
                if (acc >= total * 0.02) { hi = i; break; }
            }
            if (hi < lo) hi = lo;
        }

        private static void MeanOfClasses(Mat gray, double threshold, out double meanDark, out double meanLight)
        {
            double sumD = 0, sumL = 0;
            long nD = 0, nL = 0;
            for (int y = 0; y < gray.Rows; y++)
                for (int x = 0; x < gray.Cols; x++)
                {
                    int v = gray.At<byte>(y, x);
                    if (v <= threshold) { sumD += v; nD++; }
                    else { sumL += v; nL++; }
                }
            meanDark = nD > 0 ? sumD / nD : threshold;
            meanLight = nL > 0 ? sumL / nL : threshold;
        }

        /// <summary>把 0~1 的指标映射成等级：≥a→A(1)，≥b→B(2)，≥c→C(3)，否则 D(4)</summary>
        private static int GradeOf(double value, double a, double b, double c)
            => value >= a ? 1 : value >= b ? 2 : value >= c ? 3 : 4;
    }
}
