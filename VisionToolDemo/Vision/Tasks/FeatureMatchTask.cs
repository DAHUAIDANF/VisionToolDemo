using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 特征点匹配定位算子（ORB + 汉明距离匹配）：用模板图在当前图中找特征点，
    /// 通过单应性把模板角点投影到当前图，画出定位框。
    /// 对旋转/光照/部分遮挡比模板匹配更鲁棒。
    /// 参数：特征点数（每图上限）、最小匹配数（低于判定未命中）、绘制匹配（画框+连线）、
    ///       兜底分数下限%（特征点法不可用时改走模板匹配的判据）。
    /// </summary>
    /// <remarks>
    /// 为什么要兜底：ORB 的描述子按 31×31 的 patch 采样，图像边缘还要再留 15px，
    /// 所以短边小于 32px 的模板一个特征点都提不出来（实测 16×14 的模板：源 0 / 模板 0）。
    /// 这跟阈值调松紧无关，是算法的几何下限 —— 商业软件遇到这种情况会退回灰度/形状匹配，
    /// 而不是甩一句"未提取到特征点"就判 NG。这里照做，但把"走了哪条路、为什么"写进结果，
    /// 不允许悄悄换算法让现场以为是特征点匹配得来的定位。
    /// </remarks>
    public class FeatureMatchTask : IVisionTask, IResultReporter, IStatefulTask, IStructuredResult
    {
        /// <summary>特征点法的模板尺寸下限：ORB patch 31 + 边距，短边低于此值必然提不出描述子</summary>
        public const int MinTemplateSide = 32;

        /// <summary>
        /// 结构化结果：判定项在前（匹配对数，或兜底时的匹配分数），诊断项在后。
        /// 判定项一律带分数线（最小匹配数 / 兜底分数下限），面板的"公差 / 余量"两列才有内容。
        /// </summary>
        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(8);
                var st = Found ? ResultState.Ok : ResultState.Ng;

                if (UsedFallback)
                {
                    if (double.IsNaN(FallbackScore))
                    {
                        // 连分数都算不出来（模板无纹理）——这不是"没结论"，是明确的未命中
                        list.Add(new ResultItem("匹配分数", "—", "%", ResultState.Ng));
                        list.Add(R.Text("兜底方式", "模板匹配（不可用）"));
                    }
                    else
                    {
                        // 兜底时判据是分数，不是匹配对数；分数下限填 0 就只出数不下结论
                        var item = ScoreLimit > 0
                            ? R.NumMin("匹配分数", FallbackScore, ScoreLimit, "%", 1,
                                FallbackScore >= ScoreLimit ? ResultState.Ok : ResultState.Ng)
                            : R.Num("匹配分数", FallbackScore, "%", 1, ResultState.Info);
                        list.Add(item);
                        list.Add(R.Text("兜底方式", "模板匹配"));
                    }
                }
                else
                {
                    list.Add(R.IntMax("匹配对数", GoodMatches, MinMatches, "对", st));
                }

                if (FeatureAttempted)
                {
                    list.Add(R.Int("模板特征点", TplKeyPoints, "个"));
                    list.Add(R.Int("源图特征点", SrcKeyPoints, "个"));
                }

                if (Found)
                {
                    list.Add(R.At("中心横坐标", MatchCenter.X, Nx(MatchCenter.X), Ny(MatchCenter.Y), "px", 1));
                    list.Add(R.At("中心纵坐标", MatchCenter.Y, Nx(MatchCenter.X), Ny(MatchCenter.Y), "px", 1));
                }
                list.Add(R.Text("说明", LastSummary));
                return list;
            }
        }

        /// <summary>本次匹配对数（特征点法的判据实测值）</summary>
        public int GoodMatches { get; private set; }

        /// <summary>本次要求的最小匹配对数</summary>
        public int MinMatches { get; private set; }

        /// <summary>本次是否走了模板匹配兜底（说明字段里会写原因）</summary>
        public bool UsedFallback { get; private set; }

        /// <summary>是否尝试过特征点法（兜底前会先试，除非模板尺寸本来就不够）</summary>
        public bool FeatureAttempted { get; private set; }

        /// <summary>模板上提取到的特征点数（0 = 低纹理或模板过小）</summary>
        public int TplKeyPoints { get; private set; }

        /// <summary>源图上提取到的特征点数</summary>
        public int SrcKeyPoints { get; private set; }

        /// <summary>兜底时的最高相关分数（百分数；NaN = 没走兜底）</summary>
        public double FallbackScore { get; private set; } = double.NaN;

        /// <summary>兜底的判定下限（百分数，0 = 只出数不判定）</summary>
        public double ScoreLimit { get; private set; }

        /// <summary>定位中心（像素；命中时才有意义）</summary>
        public Point2f MatchCenter { get; private set; }

        /// <summary>本次输入图尺寸（坐标归一化的参照系；0=没跑过）</summary>
        private int InputCols, InputRows;

        private double Nx(double px) => InputCols > 0 ? Math.Clamp(px / InputCols, 0, 1) : double.NaN;
        private double Ny(double py) => InputRows > 0 ? Math.Clamp(py / InputRows, 0, 1) : double.NaN;

        public string TaskName => "特征点匹配定位";

        /// <summary>UI 层赋值：选择的模板图片</summary>
        public Mat TemplateMat { get; set; }

        public string LastSummary { get; private set; } = "";

        /// <summary>本次是否命中（供自动化"条件"节点分支用）</summary>
        public bool Found { get; private set; }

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
                ParamName = "特征点数",
                Min = 200,
                Max = 3000,
                DefaultValue = 800,
                DisplayFormat = "特征:{0}",
                Tip = "每张图提取的特征点上限（越多越慢、越准）"
            },
            new TaskParamDesc
            {
                ParamName = "最小匹配数",
                Min = 4,
                Max = 100,
                DefaultValue = 12,
                DisplayFormat = "匹配:{0}",
                Tip = "合格匹配对数下限，低于此值判定未命中"
            },
            new TaskParamDesc
            {
                ParamName = "绘制匹配",
                Min = 0,
                Max = 1,
                DefaultValue = 1,
                DisplayFormat = "绘制:{0}",
                Tip = "1=结果图画出定位框；0=只出原图"
            },
            new TaskParamDesc
            {
                ParamName = "兜底分数下限%",
                Min = 0,
                Max = 100,
                DefaultValue = 70,
                DisplayFormat = "兜底:{0}%",
                Tip = "特征点不足（模板小于 32px 或纹理太少）时改走模板匹配，分数达到此值才算命中；0=只出分数不判定"
            }
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            Found = false;
            GoodMatches = 0;
            UsedFallback = false;
            FeatureAttempted = false;
            TplKeyPoints = 0;
            SrcKeyPoints = 0;
            FallbackScore = double.NaN;
            MatchCenter = default;

            if (srcMat == null || srcMat.Empty())
                return new Mat();

            InputCols = srcMat.Cols;
            InputRows = srcMat.Rows;

            if (TemplateMat == null || TemplateMat.Empty())
            {
                LastSummary = "特征点匹配定位: 未设置模板";
                return srcMat.Clone();
            }

            int nFeatures = Pv(paramValues, 0, 800);
            int minMatches = Math.Max(4, Pv(paramValues, 1, 12));
            bool draw = Pv(paramValues, 2, 1) != 0;
            ScoreLimit = Math.Clamp(Pv(paramValues, 3, 70), 0, 100);
            MinMatches = minMatches;

            // 模板尺寸本来就不够：不试 ORB，直接兜底（试也一定是 0 个点，白等）
            if (Math.Min(TemplateMat.Width, TemplateMat.Height) < MinTemplateSide)
            {
                return FallbackToTemplate(srcMat, draw,
                    $"模板 {TemplateMat.Width}x{TemplateMat.Height} 小于 {MinTemplateSide}x{MinTemplateSide}，" +
                    "特征点法提不出描述子（模板建议 ≥40x40，或改用【模板匹配】算子）");
            }

            FeatureAttempted = true;

            // 默认 edgeThreshold=31 对中等模板同样苛刻：64x64 的模板只剩中间 2px 宽的合法关键点带，
            // 实测就是"源图 713 个点、模板 0 个点"。描述子按 31x31 patch 采样，边缘至少要留 15px，
            // 所以按模板短边把边距降到 15~31 之间（不能低于 15，否则描述子会采到图外）。
            int shortSide = Math.Min(TemplateMat.Width, TemplateMat.Height);
            int edge = Math.Min(31, Math.Max(15, shortSide / 4));

            using (var gray = VisionHelper.ToGray(srcMat))
            using (var tplGray = VisionHelper.ToGray(TemplateMat))
            using (var orb = ORB.Create(nFeatures, 1.2f, 8, edge, 0, 2, ORBScoreType.Harris, 31, 20))
            {
                Mat descSrc = new();
                orb.DetectAndCompute(gray, null, out KeyPoint[] kpSrc, descSrc);
                Mat descTpl = new();
                orb.DetectAndCompute(tplGray, null, out KeyPoint[] kpTpl, descTpl);

                SrcKeyPoints = kpSrc.Length;
                TplKeyPoints = kpTpl.Length;

                if (descSrc.Empty() || descTpl.Empty())
                {
                    descSrc.Dispose(); descTpl.Dispose();
                    string why = TplKeyPoints == 0 && SrcKeyPoints == 0
                        ? $"源图与模板都没提到特征点（源 0 / 模板 0，模板 {TemplateMat.Width}x{TemplateMat.Height} 纹理过少）"
                        : TplKeyPoints == 0
                            ? $"模板没提到特征点（源 {SrcKeyPoints} / 模板 0，模板纹理过少）"
                            : $"源图没提到特征点（源 0 / 模板 {TplKeyPoints}，画面纹理过少）";
                    return FallbackToTemplate(srcMat, draw, why);
                }

                // 汉明距离匹配：模板 → 源，最近邻 + ratio test（次近邻比 0.8）
                // 只用"距离 < 64"这一个硬阈值会漏掉大量真匹配 —— 噪声纹理上真对应的距离常在 80~110，
                // 实测同一个 64x64 模板：硬阈值只剩 5 对，ratio test 能拿到几十对。
                List<DMatch> good = new();
                using (var bf = new BFMatcher(NormTypes.Hamming, false))
                {
                    var knn = bf.KnnMatch(descTpl, descSrc, 2);
                    foreach (var pair in knn)
                    {
                        if (pair == null || pair.Length == 0) continue;
                        if (pair.Length == 1)
                        {
                            if (pair[0].Distance <= 64) good.Add(pair[0]);
                            continue;
                        }
                        // 最近邻明显优于次近邻才算独一无二的对应（避免重复纹理互相顶替）
                        if (pair[0].Distance < 0.8 * pair[1].Distance) good.Add(pair[0]);
                    }
                }
                descSrc.Dispose(); descTpl.Dispose();
                GoodMatches = good.Count;

                if (good.Count < minMatches)
                {
                    // 特征点法没凑够：还有模板匹配这条路，别直接把图判死
                    string why = good.Count == 0
                        ? $"特征点匹配 0 对（源 {SrcKeyPoints} / 模板 {TplKeyPoints}）"
                        : $"特征点匹配只有 {good.Count} 对，少于 {minMatches} 对";
                    return FallbackToTemplate(srcMat, draw, why);
                }

                // 用匹配点求单应性（RANSAC），把模板四角投影到当前图
                Point2f[] srcPts = good.Select(m => kpTpl[m.QueryIdx].Pt).ToArray();
                Point2f[] dstPts = good.Select(m => kpSrc[m.TrainIdx].Pt).ToArray();
                Point2f center = default;

                using (Mat srcPtsMat = Mat.FromPixelData(srcPts.Length, 1, MatType.CV_32FC2, srcPts))
                using (Mat dstPtsMat = Mat.FromPixelData(dstPts.Length, 1, MatType.CV_32FC2, dstPts))
                using (Mat H = Cv2.FindHomography(srcPtsMat, dstPtsMat, HomographyMethods.Ransac, 4.0))
                {
                    // 模板四角（原图坐标）
                    Point2f[] corners =
                    {
                        new(0, 0),
                        new(TemplateMat.Width, 0),
                        new(TemplateMat.Width, TemplateMat.Height),
                        new(0, TemplateMat.Height),
                    };
                    using (Mat cornersMat = Mat.FromPixelData(4, 1, MatType.CV_32FC2, corners))
                    {
                        // 投影到当前图
                        Point2f[] projected;
                        try
                        {
                            Mat dst = new();
                            Cv2.PerspectiveTransform(cornersMat, dst, H);
                            projected = new Point2f[4];
                            for (int i = 0; i < 4; i++)
                                projected[i] = dst.At<Point2f>(i, 0);
                            dst.Dispose();
                        }
                        catch
                        {
                            projected = corners;
                        }

                        // 输出图：彩色底 + 定位框
                        Mat result = srcMat.Channels() == 1
                            ? srcMat.CvtColor(ColorConversionCodes.GRAY2BGR)
                            : srcMat.Clone();

                        // 中心点：不管画不画框都要算（结果面板要按它定位，勾掉"绘制匹配"也得有值）
                        center = (projected[0] + projected[2]) * 0.5f;
                        MatchCenter = center;

                        if (draw)
                        {
                            // 投影框
                            for (int i = 0; i < 4; i++)
                            {
                                Point a = new((int)projected[i].X, (int)projected[i].Y);
                                Point b = new((int)projected[(i + 1) % 4].X, (int)projected[(i + 1) % 4].Y);
                                Cv2.Line(result, a, b, new Scalar(0, 255, 0), 2, LineTypes.AntiAlias);
                            }
                            Cv2.Circle(result, (int)center.X, (int)center.Y, 4, new Scalar(0, 0, 255), -1);
                            // 匹配点连线（前 24 对）
                            foreach (var m in good.Take(24))
                            {
                                Point a = new((int)kpTpl[m.QueryIdx].Pt.X, (int)kpTpl[m.QueryIdx].Pt.Y);
                                Point b = new((int)kpSrc[m.TrainIdx].Pt.X, (int)kpSrc[m.TrainIdx].Pt.Y);
                                Cv2.Line(result, a, b, new Scalar(255, 180, 0), 1, LineTypes.AntiAlias);
                            }
                        }
                        Found = true;
                        LastSummary = $"特征点匹配定位: 命中（匹配 {good.Count} 对，中心 {center.X:F0},{center.Y:F0}）";
                        return result;
                    }
                }
            }
        }

        /// <summary>安全取参：旧链存的 Values 数组可能没有新追加的参数，缺的按默认值走</summary>
        private static int Pv(int[] values, int index, int fallback)
            => values != null && index < values.Length ? values[index] : fallback;

        /// <summary>
        /// 特征点法不可用时的兜底：灰度归一化相关匹配。
        /// 只做"最高分 + 位置"，不硬凑匹配对数；判定按"兜底分数下限"，下限填 0 就只出数不判定。
        /// 说明字段必须写清"为什么兜底"，否则现场会以为这个位置是特征点法算出来的。
        /// </summary>
        private Mat FallbackToTemplate(Mat srcMat, bool draw, string reason)
        {
            UsedFallback = true;

            Mat result = srcMat.Channels() == 1
                ? srcMat.CvtColor(ColorConversionCodes.GRAY2BGR)
                : srcMat.Clone();

            if (TemplateMat.Width > srcMat.Cols || TemplateMat.Height > srcMat.Rows)
            {
                LastSummary = $"特征点匹配定位: 无法匹配（{reason}），且模板 {TemplateMat.Width}x{TemplateMat.Height} " +
                              $"大于图像 {srcMat.Cols}x{srcMat.Rows}";
                return result;
            }

            using (var gray = VisionHelper.ToGray(srcMat))
            using (var tplGray = VisionHelper.ToGray(TemplateMat))
            {
                // 纯色模板相关系数无处不为 1，会给出"满图都是它"的假命中，直接说没纹理
                Cv2.MeanStdDev(tplGray, out Scalar mean, out Scalar std);
                if (std.Val0 < 1.0)
                {
                    FallbackScore = double.NaN;
                    LastSummary = $"特征点匹配定位: 未命中（{reason}）；模板几乎无纹理（灰度标准差 {std.Val0:F1}），" +
                                  "模板匹配也无法定位，请换更大的模板或用【模板匹配】算子";
                    return result;
                }

                using var resp = new Mat();
                Cv2.MatchTemplate(gray, tplGray, resp, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(resp, out _, out double maxVal, out _, out Point maxLoc);

                FallbackScore = Math.Clamp(maxVal * 100.0, -100, 100);
                var center = new Point2f(maxLoc.X + TemplateMat.Width / 2f, maxLoc.Y + TemplateMat.Height / 2f);

                bool judged = ScoreLimit > 0;
                Found = judged && FallbackScore >= ScoreLimit;
                if (Found) MatchCenter = center;

                if (draw)
                {
                    var box = new Rect(maxLoc.X, maxLoc.Y, TemplateMat.Width, TemplateMat.Height);
                    Cv2.Rectangle(result, box, Found ? new Scalar(0, 255, 0) : new Scalar(0, 165, 255), 2, LineTypes.AntiAlias);
                    Cv2.Circle(result, (int)center.X, (int)center.Y, 4, new Scalar(0, 0, 255), -1);
                }

                string scoreText = double.IsNaN(FallbackScore) ? "—" : FallbackScore.ToString("F1");
                if (!judged)
                    LastSummary = $"特征点匹配定位: 已用模板匹配兜底（{reason}）；最高分 {scoreText}%，未设分数下限不判定";
                else if (Found)
                    LastSummary = $"特征点匹配定位: 已用模板匹配兜底（{reason}）；分数 {scoreText}% ≥ {ScoreLimit:F0}%，" +
                                  $"中心 {center.X:F0},{center.Y:F0}";
                else
                    LastSummary = $"特征点匹配定位: 未命中（{reason}）；模板匹配最高分 {scoreText}% < {ScoreLimit:F0}%";

                return result;
            }
        }
    }
}
