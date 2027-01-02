using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 多尺度模板匹配算子：模板在 50%~150% 多倍率下缩放，逐档做归一化相关匹配，
    /// 取全局最高分定位。抗尺度变化，适合模板与目标大小不一致的场景。
    /// 参数：最小倍率（%）、最大倍率（%）、步数（倍率档数）、匹配阈值（%）。
    ///
    /// 口径与「模板匹配」对齐（本轮补齐，之前是两套口径）：
    ///  · 纯色模板直接报错不假 OK —— 否则任意图都给 100%；
    ///  · 命中发布目标、未命中作废目标 —— 否则下游"鼠标点击"会拿去上一轮的陈旧坐标；
    ///  · 峰值亚像素 + 重叠去重 —— 中心精度从半像素级提到 0.05px 级，多目标不糊成一堆红框。
    /// </summary>
    public class MultiScaleMatchTask : IVisionTask, IResultReporter, IStatefulTask, IStructuredResult
    {
        /// <summary>
        /// 结构化结果：分数/中心。
        /// 未命中时也给分数：多尺度匹配常见故障是"倍率范围没覆盖到"，分数会停在阈值附近，
        /// 看到 74% 就能想到把上限调大，只看到"未命中"只能盲试。
        /// </summary>
        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(8);
                if (double.IsNaN(BestScore))
                {
                    // 没跑/跑不起来：不制造"0%"这种假数据（0% 和"没测"在现场是两件事）
                    list.Add(R.Text("匹配分数", "—"));
                    // 被拦下（没设模板 / 纯色模板 / 弹了异常）也算"这一轮没定位成功"：
                    // 必须给一项可判定的结论，否则自动化流程走到这一步什么都不说，
                    // 现场只能靠人读说明猜——这正是"每次都 OK 但坐标乱跳"的来源之一。
                    if (!string.IsNullOrEmpty(LastSummary))
                        list.Add(R.Text("判定", "NG", ResultState.Ng));
                    list.Add(R.Text("说明", LastSummary));
                    return list;
                }

                var st = Found ? ResultState.Ok : ResultState.Ng;
                list.Add(R.Num("匹配分数", BestScore, "%", 1, st));
                if (Found)
                {
                    list.Add(R.At("中心横坐标", BestCenter.X, Nx(BestCenter.X), Ny(BestCenter.Y), "px", 1));
                    list.Add(R.At("中心纵坐标", BestCenter.Y, Nx(BestCenter.X), Ny(BestCenter.Y), "px", 1));
                }
                if (BestScalePct > 0) list.Add(R.Int("最佳倍率", BestScalePct, "%"));
                if (BestBox.Width > 0) list.Add(R.Text("框尺寸", BestBox.Width + "x" + BestBox.Height));
                if (MatchCount > 0)
                {
                    list.Add(R.Int("命中(去重)", DistinctCount, "个"));
                    list.Add(R.Int("原始命中", MatchCount, "个"));
                }
                // 逐目标：只给前 4 个的坐标（再多会把结果面板撑成一张表），但要报清"还有几个"
                if (Targets.Count > 0)
                {
                    int maxRow = 1, maxCol = 1;
                    foreach (var t in Targets)
                    {
                        if (t.Row > maxRow) maxRow = t.Row;
                        if (t.Col > maxCol) maxCol = t.Col;
                    }
                    list.Add(R.Text("阵列", string.Format("{0} 行 × {1} 列", maxRow, maxCol)));
                    int shown = Math.Min(4, Targets.Count);
                    for (int i = 0; i < shown; i++)
                    {
                        var t = Targets[i];
                        string tag = "目标" + t.Index + "（" + t.Row + "行" + t.Col + "列）";
                        list.Add(R.At(tag + "横坐标", t.CenterX, Nx(t.CenterX), Ny(t.CenterY), "px", 1));
                        list.Add(R.At(tag + "纵坐标", t.CenterY, Nx(t.CenterX), Ny(t.CenterY), "px", 1));
                    }
                    if (Targets.Count > shown)
                        list.Add(R.Text("其余目标", string.Format("共 {0} 个，逐个坐标见逐目标导出", Targets.Count)));
                }
                list.Add(R.Text("定位精度", SubPixed ? "亚像素" : "整像素"));
                list.Add(R.Text("说明", LastSummary));
                return list;
            }
        }

        /// <summary>本次输入图尺寸（坐标归一化的参照系；0=没跑过）</summary>
        private int InputCols, InputRows;

        private double Nx(double px) => InputCols > 0 ? Math.Clamp(px / InputCols, 0, 1) : double.NaN;
        private double Ny(double py) => InputRows > 0 ? Math.Clamp(py / InputRows, 0, 1) : double.NaN;

        public string TaskName => "多尺度模板匹配";

        public Mat TemplateMat { get; set; }

        public string LastSummary { get; private set; } = "";

        public bool Found { get; private set; }

        /// <summary>最高归一化相关分数（百分比）。NaN = 这次没跑（无模板/无图像）</summary>
        public double BestScore { get; private set; } = double.NaN;

        public Point2f BestCenter { get; private set; }

        /// <summary>最佳倍率（%）：未命中时用来判断"是不是倍率范围没覆盖到"</summary>
        public int BestScalePct { get; private set; }

        /// <summary>命中框（原图坐标，模板左上角 + 尺寸）</summary>
        public Rect BestBox { get; private set; }

        /// <summary>阈值以上的命中点个数（原始计数，重叠位置也算）</summary>
        public int MatchCount { get; private set; }

        /// <summary>去重后真正画出来的框个数</summary>
        public int DistinctCount { get; private set; }

        /// <summary>
        /// 逐目标列表（按行列排好序，含中心与分数）。空 = 本次没命中/没跑。
        /// 阵列件现场要的正是这个：只给"最佳目标 + 个数"等于让人拿尺子在图上数。
        /// </summary>
        public IReadOnlyList<MatchTarget> Targets { get; private set; } =
            Array.Empty<MatchTarget>();

        /// <summary>这次是否用上了峰值亚像素</summary>
        public bool SubPixed { get; private set; }

        public string SaveState() => VisionHelper.SaveTemplateState(TemplateMat);

        public void LoadState(string state)
        {
            Mat m = VisionHelper.LoadTemplateState(state);
            if (m != null)
                TemplateMat = m;
        }

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                ParamName = "最小倍率",
                Min = 50, Max = 100, DefaultValue = 80,
                DisplayFormat = "最小:{0}%",
                Tip = "模板缩放下限（相对原尺寸）。工件比模板小就往下调：目标只有模板 3/4 大时填 75。"
            },
            new TaskParamDesc
            {
                ParamName = "最大倍率",
                Min = 100, Max = 200, DefaultValue = 130,
                DisplayFormat = "最大:{0}%",
                Tip = "模板缩放上限。工件比模板大就往上调：目标大 1.3 倍时填 130（必须 ≥ 最小倍率）。"
            },
            new TaskParamDesc
            {
                ParamName = "倍率步数",
                Min = 3, Max = 20, DefaultValue = 8,
                DisplayFormat = "档数:{0}",
                Tip = "在最小~最大之间分的档数。档数多则倍率分辨率高（精度≈范围/档数/2）但每档都要全图扫一遍，"
                    + "8 档起步，实测 8 档在 1600x1000 图上约 200~300ms。"
            },
            new TaskParamDesc
            {
                ParamName = "匹配阈值",
                Min = 50, Max = 100, DefaultValue = 75,
                DisplayFormat = "阈值:{0}%",
                Tip = "归一化相关分数下限，低于判定未命中。先按良品图取中值，再按 NG 样本收紧。"
            }
        };

        /// <summary>结果图上最多画几个框（去重之后）</summary>
        private const int MaxDrawnBoxes = 20;

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            Found = false;
            BestScore = double.NaN;
            Targets = Array.Empty<MatchTarget>();
            BestScalePct = 0;
            BestCenter = default;
            BestBox = default;
            MatchCount = 0;
            DistinctCount = 0;
            SubPixed = false;
            if (srcMat == null || srcMat.Empty())
                return new Mat();

            // 坐标参照系（结果面板点行定位用）
            InputCols = srcMat.Cols;
            InputRows = srcMat.Rows;

            if (TemplateMat == null || TemplateMat.Empty())
            {
                LastSummary = "多尺度模板匹配: 未设置模板";
                Automation.DetectionStore.Invalidate("多尺度模板匹配没有模板图");
                return srcMat.Clone();
            }

            int minPct = Math.Max(50, paramValues[0]);
            int maxPct = Math.Min(200, Math.Max(paramValues[1], minPct + 1));
            int steps = Math.Max(3, Math.Min(20, paramValues[2]));
            int threshPct = paramValues[3];
            double matchThresh = threshPct / 100.0;

            using (Mat gray = VisionHelper.ToGray(srcMat))
            using (Mat tplGray = VisionHelper.ToGray(TemplateMat))
            {
                // 纯色模板：CCoeffNormed 分母趋零会给"恒等于 1"的假高分，必须提前拦掉
                if (MatchCore.IsBlankTemplate(tplGray, out double tplStd))
                {
                    LastSummary = MatchCore.BlankTemplateText("多尺度模板匹配", tplStd);
                    Automation.DetectionStore.Invalidate("模板无纹理（纯色模板会给出假高分）");
                    return VisionHelper.ToBgrCopy(srcMat);
                }

                double best = -1;
                double bestScale = 1;
                Point bestLoc = default;
                int bestW = 0, bestH = 0;
                Mat bestRes = null;
                try
                {
                    // 多倍率扫描
                    for (int i = 0; i < steps; i++)
                    {
                        double scale = (minPct + ((maxPct - minPct) * i / (double)(steps - 1))) / 100.0;
                        int tw = Math.Max(4, (int)Math.Round(tplGray.Width * scale));
                        int th = Math.Max(4, (int)Math.Round(tplGray.Height * scale));
                        if (tw > gray.Width || th > gray.Height) continue;

                        using (Mat tpl = new())
                        {
                            Cv2.Resize(tplGray, tpl, new Size(tw, th), 0, 0, InterpolationFlags.Linear);
                            using (Mat res = new())
                            {
                                Cv2.MatchTemplate(gray, tpl, res, TemplateMatchModes.CCoeffNormed);
                                Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point maxLoc);
                                if (maxVal > best)
                                {
                                    best = maxVal;
                                    bestScale = scale;
                                    bestLoc = maxLoc;
                                    bestW = tw;
                                    bestH = th;
                                    bestRes?.Dispose();
                                    bestRes = res.Clone();
                                }
                            }
                        }
                    }

                    Mat dst = srcMat.Channels() == 1
                        ? srcMat.CvtColor(ColorConversionCodes.GRAY2BGR)
                        : srcMat.Clone();

                    if (bestRes == null)
                    {
                        LastSummary = string.Format("多尺度模板匹配: {0}~{1}% 各档缩放后模板都放不进原图（{2}x{3}）",
                            minPct, maxPct, gray.Width, gray.Height);
                        Automation.DetectionStore.Invalidate("多尺度模板匹配：模板在各倍率下都放不进原图");
                        return dst;
                    }

                    BestScore = best * 100;
                    // 最佳倍率也留一份：未命中时它是"倍率范围没覆盖到"的直接证据
                    BestScalePct = best > 0 ? (int)Math.Round(bestScale * 100) : 0;
                    BestBox = new Rect(bestLoc.X, bestLoc.Y, bestW, bestH);

                    double cx = bestLoc.X + (bestW / 2.0);
                    double cy = bestLoc.Y + (bestH / 2.0);
                    if (MatchCore.PeakSubPixel(bestRes, bestLoc.X, bestLoc.Y, out double subX, out double subY))
                    {
                        cx = subX + (bestW / 2.0);
                        cy = subY + (bestH / 2.0);
                        SubPixed = true;
                    }
                    BestCenter = new Point2f((float)cx, (float)cy);

                    // 命中点：阈值化后一次取出（同一目标会有一大片相邻位置，去重后再画）
                    using (Mat hits = new())
                    using (Mat nz = new())
                    {
                        Cv2.Threshold(bestRes, hits, matchThresh - 1e-6, 255, ThresholdTypes.Binary);
                        Cv2.FindNonZero(hits, nz);
                        var raw = new List<(float Score, Rect R)>(nz.Rows);
                        for (int i = 0; i < nz.Rows; i++)
                        {
                            Vec2i p = nz.Get<Vec2i>(i, 0);
                            raw.Add((bestRes.At<float>(p.Item1, p.Item0), new Rect(p.Item0, p.Item1, bestW, bestH)));
                        }
                        MatchCount = raw.Count;
                        var kept = MatchCore.SuppressOverlapsWithScore(raw, MaxDrawnBoxes);
                        DistinctCount = kept.Count;
                        Targets = MatchCore.BuildTargets(kept);
                        foreach (var k in kept) Cv2.Rectangle(dst, k.R, Scalar.Red, MatDraw.T(dst, 2));

                        Found = MatchCount > 0;
                        if (Found)
                        {
                            Cv2.Rectangle(dst, BestBox, Scalar.LimeGreen, MatDraw.T(dst, 2));
                            // 发布目标给动作算子（中心，不是左上角 —— 点的是中心）
                            Automation.DetectionStore.Publish(BestCenter, best, "多尺度模板匹配", BestBox, BestScalePct);

                            LastSummary = string.Format(
                                "多尺度模板匹配: 命中 {0} 处（去重后 {1} 处）分数 {2:F0}% 倍率 {3}% 中心({4:F1},{5:F1}) 试 {6} 档",
                                MatchCount, DistinctCount, best * 100, BestScalePct, cx, cy, steps);
                        }
                        else
                        {
                            if (best > 0)
                                Cv2.Rectangle(dst, BestBox, Scalar.Orange, MatDraw.T(dst, 2));

                            // 未命中必须作废目标：否则下游会用这一轮更早某个匹配节点留下的陈旧坐标
                            Automation.DetectionStore.Invalidate(string.Format(
                                "多尺度模板匹配未命中（最高 {0:F0}% < {1}%，最佳档 {2}%）", best * 100, threshPct, BestScalePct));

                            string hint = best >= 0.35
                                ? "。分数已接近阈值：把倍率范围放宽（例如 70~150）或把第 4 项阈值调低；" +
                                  "若目标有旋转，模板匹配不支持旋转，改用「形状匹配」"
                                : "。分数偏低：确认模板裁自本图同一分辨率，且模板内确实含有要定位的特征";
                            LastSummary = string.Format(
                                "多尺度模板匹配: 未命中（最高 {0:F0}% < {1}%，最佳档 {2}%，中心({3:F1},{4:F1})）{5}",
                                best * 100, threshPct, BestScalePct, cx, cy, hint);
                        }
                    }
                    return dst;
                }
                finally { bestRes?.Dispose(); }
            }
        }
    }
}
