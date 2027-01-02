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
    /// 特征提取与校验的四道关口（顺序执行，任何一道不过都写清原因）：
    ///   1) **几何下限**：ORB 描述子按 patch 采样、边缘还要留半宽，短边小于 32px 的模板一个点都提不出来
    ///      （实测 16×14：源 0 / 模板 0）。这种情况不硬试，直接兜底模板匹配并写明"小于 32x32"。
    ///   2) **patch 分档**：描述子采样窗口按模板短边选（≥64 用 31、32~63 用 15）。
    ///      原来一律 31：32~63px 的模板只剩中间 1~2px 的合法关键点带，名义上"支持"实际提不出点 ——
    ///      这段真空区是最坑的，现场看着"模板够大"，算子还是报 0 个点。
    ///   3) **低对比度重提**：常规提取后模板或源图不足 4 个点，用 CLAHE 双图增强再提一次
    ///      （背光、同色材料、弱纹理的工业图常见）。两边都用增强图，保证描述子同分布，不能只增强一边。
    ///   4) **内点校验**：ratio test 的初匹配对数不等于可靠对应数 —— RANSAC 后真正一致的内点才算数。
    ///      判定用内点数，且单应性解不出来时**绝不拿模板四角原样当结果**（那会给出"模板中心"这个假坐标），
    ///      宁可兜底或判未命中：产线上最贵的是"假 OK"，不是"报 NG"。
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
                    // 判定项用**内点**而不是初匹配对数：ratio test 只保证"一对一"，不保证"几何一致"。
                    // 面板上显示的那个数必须就是下判定用的那个数，否则现场会对不上账。
                    list.Add(R.IntMax("内点数", Inliers, MinMatches, "对", st));
                }

                if (FeatureAttempted)
                {
                    // 初匹配 = ratio test 后的一对一对应数；内点数 ≤ 它，差值就是被几何校验剔除的外点
                    list.Add(R.Int("初匹配对数", GoodMatches, "对"));
                    list.Add(R.Int("模板特征点", TplKeyPoints, "个"));
                    list.Add(R.Int("源图特征点", SrcKeyPoints, "个"));
                    // 内点覆盖低于 30% 时定位基本靠外推：只报数不下结论，现场据此判断能否当高精度坐标用
                    list.Add(R.Num("内点覆盖", InlierCoverage * 100, "%", 0));
                    if (ContrastBoosted)
                        list.Add(R.Text("对比度增强", "CLAHE 重提特征"));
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

        /// <summary>本次初匹配对数（ratio test 后的一对一对应数，未经几何校验）</summary>
        public int GoodMatches { get; private set; }

        /// <summary>本次 RANSAC 内点数（真正几何一致的对应数，判定用的就是它）</summary>
        public int Inliers { get; private set; }

        /// <summary>内点在模板上占的包围盒比例（取宽/高的小者；越小说明定位越依赖外推，仅供诊断）</summary>
        public double InlierCoverage { get; private set; }

        /// <summary>本次是否为低对比度图做过 CLAHE 增强后重提特征（两边都增强）</summary>
        public bool ContrastBoosted { get; private set; }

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
                Tip = "每张图提取的特征点上限（越多越慢、越准）。500 万像素以上的图建议 1200～2000；" +
                      "提到 3000 仍提不出点说明是模板纹理太少，不是点数不够"
            },
            new TaskParamDesc
            {
                ParamName = "最小匹配数",
                Min = 4,
                Max = 100,
                DefaultValue = 12,
                DisplayFormat = "匹配:{0}",
                Tip = "合格内点数下限：RANSAC 后几何一致的对应数低于此值判定未命中，随后自动兜底模板匹配。" +
                      "纹理丰富的工件可提到 20～30 压低误匹配；只有 4～8 个内点时单应性本身就算不稳，不建议低于 8"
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
            Inliers = 0;
            InlierCoverage = 0;
            ContrastBoosted = false;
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
                Automation.DetectionStore.Invalidate("特征点匹配定位：没有模板图");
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

            // 描述子采样窗口（patchSize）按模板短边分档。原来一律 31：32~63px 的模板只剩中间 1~2px 宽的
            // 合法关键点带，名义上"支持"、实际一个点也提不出来（实测 64x64 模板：源图 713 点 / 模板 0 点）。
            // 短边小于 64 时改用 15 的窗口、边距同步降到 7~15，这段真空区才真正能出点。
            int shortSide = Math.Min(TemplateMat.Width, TemplateMat.Height);
            int patch = shortSide >= 64 ? 31 : 15;
            int edge = patch == 31
                ? Math.Min(31, Math.Max(15, shortSide / 4))     // patch 31 至少要留 15px
                : Math.Min(15, Math.Max(7, shortSide / 4));     // patch 15 至少要留 7px

            using (var gray = VisionHelper.ToGray(srcMat))
            using (var tplGray = VisionHelper.ToGray(TemplateMat))
            using (var orb = ORB.Create(nFeatures, 1.2f, 8, edge, 0, 2, ORBScoreType.Harris, patch, 20))
            {
                Mat descSrc = DetectOrb(orb, gray, out KeyPoint[] kpSrc);
                Mat descTpl = DetectOrb(orb, tplGray, out KeyPoint[] kpTpl);

                // 低对比度重提：背光、同色料、弱纹理的工件，常规提取常常只剩个位数点甚至 0 个。
                // 两边都过一遍 CLAHE 再提，保证模板与源图的描述子同分布 —— 只增强一边会直接把匹配拉坏。
                if (descSrc.Empty() || descTpl.Empty() || kpTpl.Length < 4 || kpSrc.Length < 4)
                {
                    using var gray2 = new Mat();
                    using var tplGray2 = new Mat();
                    using (CLAHE clahe = Cv2.CreateCLAHE(3.0, new OpenCvSharp.Size(8, 8)))
                    {
                        clahe.Apply(gray, gray2);
                        clahe.Apply(tplGray, tplGray2);
                    }
                    Mat descSrc2 = DetectOrb(orb, gray2, out KeyPoint[] kpSrc2);
                    Mat descTpl2 = DetectOrb(orb, tplGray2, out KeyPoint[] kpTpl2);
                    // 增强只允许"更好"，不允许"更差"：点数没涨就丢掉，保持原来那条路
                    if (kpTpl2.Length > kpTpl.Length || kpSrc2.Length > kpSrc.Length)
                    {
                        descSrc.Dispose(); descTpl.Dispose();
                        descSrc = descSrc2; descTpl = descTpl2;
                        kpSrc = kpSrc2; kpTpl = kpTpl2;
                        ContrastBoosted = true;
                    }
                    else
                    {
                        descSrc2.Dispose(); descTpl2.Dispose();
                    }
                }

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

                // 用初匹配点解**相似变换**（旋转 + 统一缩放 + 平移，4 个自由度），拿内点掩码做几何校验。
                // 为什么不是单应性：模板特征点常常挤在一小块纹理上（实测 64x64 模板只有 13 个点、
                // 全落在一个 20x8 的窄带里），8 自由度的单应性在这种分布下完全病态 ——
                // 实测解出 7 倍尺度、中心偏 30px 的框，而且 12 个初匹配全是内点，光看内点数根本发现不了。
                // 同一份数据换成 4 自由度的相似变换：scale 0.98、中心误差不到 1px。
                Point2f[] srcPts = good.Select(m => kpTpl[m.QueryIdx].Pt).ToArray();
                Point2f[] dstPts = good.Select(m => kpSrc[m.TrainIdx].Pt).ToArray();
                Point2f center = default;
                bool[] inlier;
                Mat xform = null;       // 2x3 = 相似变换；3x3 = 单应性（只有透视场景才走到）

                using (Mat srcPtsMat = Mat.FromPixelData(srcPts.Length, 1, MatType.CV_32FC2, srcPts))
                using (Mat dstPtsMat = Mat.FromPixelData(dstPts.Length, 1, MatType.CV_32FC2, dstPts))
                {
                    try
                    {
                        using (var maskA = new Mat())
                        {
                            Mat affine = Cv2.EstimateAffinePartial2D(srcPtsMat, dstPtsMat, maskA,
                                RobustEstimationAlgorithms.RANSAC, 3.0, 2000, 0.99, 10);
                            if (affine != null && !affine.Empty())
                            {
                                xform = affine;
                                inlier = ReadMask(maskA, good.Count);
                            }
                            else
                            {
                                affine?.Dispose();
                                inlier = ReadMask(null, good.Count);
                            }
                            Inliers = inlier.Count(b => b);
                        }

                        // 透视兜底：相机斜看工件时相似变换不够，再给单应性一次机会。
                        // 但必须过尺度校验 —— 病态解出来的框看着比真框还像真的，宁可判未命中。
                        if (Inliers < minMatches)
                        {
                            using (var maskH = new Mat())
                            {
                                Mat H = Cv2.FindHomography(srcPtsMat, dstPtsMat, HomographyMethods.Ransac, 4.0, maskH);
                                if (H != null && !H.Empty() && H.Rows == 3 && H.Cols == 3)
                                {
                                    bool[] flags = ReadMask(maskH, good.Count);
                                    int nH = flags.Count(b => b);
                                    if (nH >= minMatches)
                                    {
                                        Point2f[] probe = ProjectCorners(H, CornersOf(TemplateMat));
                                        float psx = Dist(probe[0], probe[1]) / Math.Max(1, TemplateMat.Width);
                                        float psy = Dist(probe[1], probe[2]) / Math.Max(1, TemplateMat.Height);
                                        if (psx >= 0.25f && psx <= 4f && psy >= 0.25f && psy <= 4f)
                                        {
                                            if (xform != null) xform.Dispose();
                                            xform = H;
                                            H = null;               // 所有权转给 xform
                                            inlier = flags;
                                            Inliers = nH;
                                        }
                                    }
                                }
                                if (H != null) H.Dispose();
                            }
                        }

                        if (xform == null || Inliers < minMatches)
                        {
                            // 初匹配够、内点不够 = 一大堆"看着对、方向却互相矛盾"的对应，重复纹理的典型症状
                            return FallbackToTemplate(srcMat, draw,
                                $"内点只有 {Inliers} 对（初匹配 {good.Count} 对），少于 {minMatches} 对");
                        }

                        Point2f[] projected;
                        try
                        {
                            projected = ProjectCorners(xform, CornersOf(TemplateMat));
                        }
                        catch (Exception ex)
                        {
                            // 以前这里 catch 之后拿"模板四角原样"顶替，中心恒为 (w/2,h/2)，等于凭空造一个假坐标
                            return FallbackToTemplate(srcMat, draw, $"投影模板角点失败（{ex.Message}）");
                        }

                        // 内点覆盖：内点在模板上占的包围盒（取宽/高比例的小者）。
                        // 点全挤在一角时定位要靠外推，勉强命中也不该按满精度用 —— 只做诊断项，不参与判定。
                        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                        for (int i = 0; i < srcPts.Length; i++)
                        {
                            if (!inlier[i]) continue;
                            minX = Math.Min(minX, srcPts[i].X); maxX = Math.Max(maxX, srcPts[i].X);
                            minY = Math.Min(minY, srcPts[i].Y); maxY = Math.Max(maxY, srcPts[i].Y);
                        }
                        if (maxX >= minX && maxY >= minY)
                        {
                            InlierCoverage = Math.Min(
                                (maxX - minX) / Math.Max(1, TemplateMat.Width),
                                (maxY - minY) / Math.Max(1, TemplateMat.Height));
                        }

                        // 投影合理性：尺度超出 0.25~4 倍说明这个变换不是在描述模板的刚体映射
                        float scaleX = Dist(projected[0], projected[1]) / Math.Max(1, TemplateMat.Width);
                        float scaleY = Dist(projected[1], projected[2]) / Math.Max(1, TemplateMat.Height);
                        if (scaleX < 0.25f || scaleX > 4f || scaleY < 0.25f || scaleY > 4f)
                        {
                            return FallbackToTemplate(srcMat, draw,
                                $"投影尺度异常（宽 x{scaleX:F2} / 高 x{scaleY:F2}，正常在 0.25~4 之间）");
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
                            MatDraw.Dot(result, new Point((int)center.X, (int)center.Y), new Scalar(0, 0, 255), 4);
                            // 匹配点连线：只画内点（前 24 对），外点连线是噪声，画上去现场会误以为"连得越多越准"
                            int drawn = 0;
                            for (int i = 0; i < good.Count && drawn < 24; i++)
                            {
                                if (i < inlier.Length && !inlier[i]) continue;
                                var m = good[i];
                                Point a = new((int)kpTpl[m.QueryIdx].Pt.X, (int)kpTpl[m.QueryIdx].Pt.Y);
                                Point b = new((int)kpSrc[m.TrainIdx].Pt.X, (int)kpSrc[m.TrainIdx].Pt.Y);
                                Cv2.Line(result, a, b, new Scalar(255, 180, 0), 1, LineTypes.AntiAlias);
                                drawn++;
                            }
                        }
                        Found = true;

                        // 发布目标：下游「鼠标点击·目标来源=上次检测」和「变量赋值」取的就是这里。
                        // 框用投影四角的轴对齐包围盒（目标可以旋转/透视，只要中心对得上就够动作算子用）；
                        // 分数用内点覆盖率（特征点法没有"相关系数"，用内点占比才是真实可信度）。
                        float bxMin = projected[0].X, bxMax = projected[0].X;
                        float bxMinY = projected[0].Y, bxMaxY = projected[0].Y;
                        for (int i = 1; i < 4; i++)
                        {
                            bxMin = Math.Min(bxMin, projected[i].X);
                            bxMax = Math.Max(bxMax, projected[i].X);
                            bxMinY = Math.Min(bxMinY, projected[i].Y);
                            bxMaxY = Math.Max(bxMaxY, projected[i].Y);
                        }
                        Automation.DetectionStore.Publish(
                            center, Math.Clamp(InlierCoverage, 0.0, 1.0), "特征点匹配定位",
                            new Rect((int)Math.Round(bxMin), (int)Math.Round(bxMinY),
                                     Math.Max(1, (int)Math.Round(bxMax - bxMin)),
                                     Math.Max(1, (int)Math.Round(bxMaxY - bxMinY))),
                            100);

                        LastSummary = ContrastBoosted
                            ? $"特征点匹配定位: 命中（内点 {Inliers}/初匹配 {good.Count} 对，中心 {center.X:F0},{center.Y:F0}；" +
                              "低对比度图已做 CLAHE 增强后提取）"
                            : $"特征点匹配定位: 命中（内点 {Inliers}/初匹配 {good.Count} 对，中心 {center.X:F0},{center.Y:F0}）";
                        return result;
                    }
                    finally
                    {
                        if (xform != null) xform.Dispose();
                    }
                }
            }
        }

        /// <summary>模板四角（模板自身坐标系）</summary>
        private static Point2f[] CornersOf(Mat tpl)
            => new[]
            {
                new Point2f(0, 0),
                new Point2f(tpl.Width, 0),
                new Point2f(tpl.Width, tpl.Height),
                new Point2f(0, tpl.Height),
            };

        /// <summary>把模板四角映射到当前图：2x3 走仿射变换，3x3 走透视变换</summary>
        private static Point2f[] ProjectCorners(Mat xform, Point2f[] corners)
        {
            using (Mat cornersMat = Mat.FromPixelData(4, 1, MatType.CV_32FC2, corners))
            using (Mat dst = new())
            {
                if (xform.Rows == 2)
                    Cv2.Transform(cornersMat, dst, xform);
                else
                    Cv2.PerspectiveTransform(cornersMat, dst, xform);
                Point2f[] projected = new Point2f[4];
                for (int i = 0; i < 4; i++)
                    projected[i] = dst.At<Point2f>(i, 0);
                return projected;
            }
        }

        /// <summary>提点并返回描述子（调用方负责 Dispose 返回的 Mat）</summary>
        private static Mat DetectOrb(ORB orb, Mat gray, out KeyPoint[] keyPoints)
        {
            Mat desc = new();
            orb.DetectAndCompute(gray, null, out keyPoints, desc);
            return desc;
        }

        /// <summary>读 RANSAC 内点掩码（1 = 内点）；掩码缺失时按"全内点"处理，宁少判也不误杀</summary>
        private static bool[] ReadMask(Mat mask, int count)
        {
            bool[] flags = new bool[count];
            for (int i = 0; i < count; i++) flags[i] = true;
            if (mask == null || mask.Empty() || mask.Rows < count) return flags;
            for (int i = 0; i < count; i++)
                flags[i] = mask.At<byte>(i, 0) != 0;
            return flags;
        }

        /// <summary>两点距离（投影尺度校验用）</summary>
        private static float Dist(Point2f a, Point2f b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y;
            return (float)Math.Sqrt(dx * dx + dy * dy);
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
                Automation.DetectionStore.Invalidate("特征点匹配定位：模板大于图像");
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
                    Automation.DetectionStore.Invalidate("特征点匹配定位：模板几乎无纹理，兜底也无法定位");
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
                    MatDraw.Dot(result, new Point((int)center.X, (int)center.Y), new Scalar(0, 0, 255), 4);
                }

                string scoreText = double.IsNaN(FallbackScore) ? "—" : FallbackScore.ToString("F1");
                if (!judged)
                    LastSummary = $"特征点匹配定位: 已用模板匹配兜底（{reason}）；最高分 {scoreText}%，未设分数下限不判定";
                else if (Found)
                    LastSummary = $"特征点匹配定位: 已用模板匹配兜底（{reason}）；分数 {scoreText}% ≥ {ScoreLimit:F0}%，" +
                                  $"中心 {center.X:F0},{center.Y:F0}";
                else
                    LastSummary = $"特征点匹配定位: 未命中（{reason}）；模板匹配最高分 {scoreText}% < {ScoreLimit:F0}%";

                // 兜底路径同样要维护"当前目标"：命中才发布，否则作废。
                // 少了这一步，兜底 NG 之后下游还会照上一轮的坐标点下去。
                if (Found)
                    Automation.DetectionStore.Publish(
                        center, Math.Clamp(FallbackScore / 100.0, 0.0, 1.0), "特征点匹配定位(模板兜底)",
                        new Rect(maxLoc.X, maxLoc.Y, TemplateMat.Width, TemplateMat.Height), 100);
                else
                    Automation.DetectionStore.Invalidate(
                        !judged
                            ? $"特征点匹配定位走模板兜底但未设分数下限，不产生目标（{reason}）"
                            : $"特征点匹配定位未命中（{reason}），模板兜底最高分 {scoreText}%");

                return result;
            }
        }
    }
}
