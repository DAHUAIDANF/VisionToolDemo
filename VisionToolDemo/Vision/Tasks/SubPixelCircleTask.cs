using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 亚像素圆测量算子：二值化 → 提取所有候选轮廓 → 逐轮廓最小二乘圆拟合（Kasa 代数法），
    /// 输出亚像素圆心与半径，并在原图上绘制全部检出圆。
    /// 支持多目标（多圆同时检出）；自动处理白底黑圆（前景占比过高时反相）。
    /// 参数：二值化阈值、半径下限/上限（像素，0=不限）。
    /// </summary>
    public class SubPixelCircleTask : IVisionTask, IResultReporter, IStructuredResult
    {
        /// <summary>
        /// 结构化结果：个数/圆心/半径/拟合误差。
        ///
        /// 拟合误差是这里的"良品分数线"：Kasa 拟合对残缺圆（被遮挡、对比度差、边缘毛刺）
        /// 也会给出一个半径，圆看起来照样是圆的 —— 原来只要检出就永远 OK。
        /// 误差 = 轮廓点到拟合圆的 RMS 偏离 / 半径，10% 以上基本可以认为"这不是一个圆"。
        /// </summary>
        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(7);
                // 检出个数就是命中判据：0 个直接 NG（没有"漏检也算通过"这种口径）
                list.Add(R.Int("检出个数", CircleCount, "个", CircleCount > 0 ? ResultState.Ok : ResultState.Ng));
                if (Found)
                {
                    list.Add(R.At("圆心横坐标", Center.X, Nx(Center.X), Ny(Center.Y), "px", 2));
                    list.Add(R.At("圆心纵坐标", Center.Y, Nx(Center.X), Ny(Center.Y), "px", 2));
                    list.Add(R.Num("半径", Radius, "px", 2));
                    var errState = MaxFitErrorPct > 0
                        ? (FitOk ? ResultState.Ok : ResultState.Ng)
                        : ResultState.Info;
                    list.Add(R.Num("拟合误差", FitErrorPct, "%", 2, errState));
                    if (MaxFitErrorPct > 0) list.Add(R.Int("误差上限", MaxFitErrorPct, "%"));
                }
                list.Add(R.Text("说明", LastSummary));
                return list;
            }
        }

        /// <summary>本次检出圆个数</summary>
        public int CircleCount { get; private set; }

        /// <summary>主结果圆的拟合误差（%；轮廓到拟合圆的 RMS 偏离 / 半径）</summary>
        public double FitErrorPct { get; private set; } = double.NaN;

        /// <summary>本次采用的误差上限（%）；0=不判</summary>
        public int MaxFitErrorPct { get; private set; }

        /// <summary>是否满足误差上限（MaxFitErrorPct=0 时恒 true，面板显示 —）</summary>
        public bool FitOk { get; private set; } = true;

        /// <summary>本次输入图尺寸（坐标归一化的参照系；0=没跑过）</summary>
        private int InputCols, InputRows;

        private double Nx(double px) => InputCols > 0 ? Math.Clamp(px / InputCols, 0, 1) : double.NaN;
        private double Ny(double py) => InputRows > 0 ? Math.Clamp(py / InputRows, 0, 1) : double.NaN;

        public string TaskName => "亚像素圆测量";

        public string LastSummary { get; private set; } = "";

        public Point2f Center { get; private set; }

        public double Radius { get; private set; }

        public bool Found { get; private set; }

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                SupportRoi = true,
                ParamName = "二值化阈值",
                Min = 0, Max = 255, DefaultValue = 128,
                DisplayFormat = "阈值:{0}",
                Tip = "灰度转二值的前景阈值"
            },
            new TaskParamDesc
            {
                ParamName = "半径下限",
                Min = 0, Max = 200, DefaultValue = 5,
                DisplayFormat = "Rmin:{0}",
                Tip = "拟合圆半径下限（像素）；0=不限"
            },
            new TaskParamDesc
            {
                ParamName = "半径上限",
                Min = 0, Max = 500, DefaultValue = 0,
                DisplayFormat = "Rmax:{0}",
                Tip = "拟合圆半径上限（像素）；0=不限"
            },
            // —— 新增参数必须追加在**末尾**（参数按下标存进流水线 JSON，中间插入会错位）——
            new TaskParamDesc
            {
                ParamName = "拟合误差上限",
                Min = 0, Max = 50, DefaultValue = 0,
                DisplayFormat = "误差≤{0}%",
                Tip = "良品分数线：轮廓点到拟合圆的 RMS 偏离 / 半径，超过此值判 NG。\n" +
                      "0 = 不判（只要检出圆就算成功，保持旧流水线行为）。\n" +
                      "圆形件实测通常 <5%；残缺圆/遮挡圆/毛刺边上会到 10% 以上。"
            }
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            Found = false;
            Radius = 0;
            CircleCount = 0;
            FitErrorPct = double.NaN;
            FitOk = true;
            if (srcMat == null || srcMat.Empty())
                return new Mat();

            // 坐标参照系（结果面板点行定位用）
            InputCols = srcMat.Cols;
            InputRows = srcMat.Rows;

            int thresh = Math.Max(0, Math.Min(255, paramValues[0]));
            int rMin = paramValues[1];
            int rMax = paramValues[2];
            // 旧流水线只有 3 个参数：越界读会抛，按"不判"兜底
            MaxFitErrorPct = paramValues != null && paramValues.Length > 3 ? Math.Max(0, paramValues[3]) : 0;

            using (Mat gray = VisionHelper.ToGray(srcMat))
            {
                Mat bin = new();
                Cv2.Threshold(gray, bin, thresh, 255, ThresholdTypes.Binary);

                // 白底黑圆等场景：前景（白）占比过高说明白是背景，反相后检测暗目标
                double whiteRatio = Cv2.CountNonZero(bin) / (double)(bin.Rows * bin.Cols);
                if (whiteRatio > 0.5)
                    Cv2.BitwiseNot(bin, bin);

                // 提取所有轮廓
                Point[][] contours;
                HierarchyIndex[] hierarchy;
                Cv2.FindContours(bin, out contours, out hierarchy,
                    RetrievalModes.List, ContourApproximationModes.ApproxNone);
                bin.Dispose();

                Mat dst = srcMat.Channels() == 1
                    ? srcMat.CvtColor(ColorConversionCodes.GRAY2BGR)
                    : srcMat.Clone();

                // 逐轮廓拟合圆（Kasa 代数最小二乘法），收集有效圆
                var circles = new List<(Point2f c, double r, int pts, double errPct)>();
                foreach (var cc in contours)
                {
                    if (cc.Length < 20) continue;

                    int n = cc.Length;
                    double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0, sxz = 0, syz = 0;
                    foreach (var p in cc)
                    {
                        double x = p.X, y = p.Y;
                        double z = x * x + y * y;
                        sx += x; sy += y; sxx += x * x; syy += y * y;
                        sxy += x * y; sxz += x * z; syz += y * z;
                    }
                    double C = n * sxx - sx * sx;
                    double D = n * sxy - sx * sy;
                    double G = n * syy - sy * sy;
                    double H = n * sxz - sx * (sxx + syy);
                    double I = n * syz - sy * (sxx + syy);
                    double denom = C * G - D * D;
                    if (Math.Abs(denom) < 1e-9) continue;   // 共线退化，跳过

                    // Kasa 法正规方程（2x2 消元）：a=(I*D-H*G)/denom, b=(H*D-C*I)/denom
                    double a = (I * D - H * G) / denom;
                    double b = (H * D - C * I) / denom;
                    double cFit = -(sxx + syy + a * sx + b * sy) / n;
                    double cx = -a / 2, cy = -b / 2;
                    double r = Math.Sqrt(cx * cx + cy * cy - cFit);
                    if (double.IsNaN(r) || double.IsInfinity(r)) continue;
                    if ((rMin > 0 && r < rMin) || (rMax > 0 && r > rMax)) continue;
                    // 圆心必须在图像范围内（排除整幅背景拟合出的假圆）
                    if (cx < 0 || cy < 0 || cx >= srcMat.Cols || cy >= srcMat.Rows) continue;

                    // 拟合误差：轮廓点到拟合圆的 RMS 偏离 / 半径。
                    // Kasa 是代数拟合（最小化 Σ(x²+y²+ax+by+c)²，不是几何距离），
                    // 单看半径判断不了"这到底是不是个圆"，必须再算一次点到圆的真实偏离。
                    double sumSq = 0;
                    foreach (var p in cc)
                    {
                        double d = Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)) - r;
                        sumSq += d * d;
                    }
                    double errPct = r > 1e-6 ? Math.Sqrt(sumSq / n) / r * 100.0 : double.NaN;

                    circles.Add((new Point2f((float)cx, (float)cy), r, n, errPct));
                }

                if (circles.Count == 0)
                {
                    LastSummary = "亚像素圆测量: 未检出圆（阈值 " + thresh + "）";
                    return dst;
                }

                // 全部绘制：绿圈 + 红心 + 半径标签
                foreach (var (c, r, pts, err) in circles)
                {
                    Cv2.Circle(dst, (int)c.X, (int)c.Y, (int)r, new Scalar(0, 255, 0), 2, LineTypes.AntiAlias);
                    Cv2.Circle(dst, (int)c.X, (int)c.Y, 3, new Scalar(0, 0, 255), -1);
                    Cv2.PutText(dst, $"R={r:F2}", new Point((int)c.X + 10, (int)(c.Y - r - 5)),
                        HersheyFonts.HersheySimplex, 0.5, new Scalar(0, 255, 255), 1);
                }

                // 取点最多的圆作为主结果（兼容单值结果接口）
                var best = circles[0];
                foreach (var c in circles)
                    if (c.pts > best.pts) best = c;
                Found = true;
                Center = best.c;
                Radius = best.r;
                CircleCount = circles.Count;
                FitErrorPct = best.errPct;
                FitOk = MaxFitErrorPct <= 0 || double.IsNaN(FitErrorPct) || FitErrorPct <= MaxFitErrorPct;

                LastSummary = MaxFitErrorPct > 0
                    ? $"亚像素圆测量: 检出 {circles.Count} 个圆  主圆 R={Radius:F2} 误差 {FitErrorPct:F2}% {(FitOk ? "OK" : "NG(>上限 " + MaxFitErrorPct + "%)")}"
                    : $"亚像素圆测量: 检出 {circles.Count} 个圆";
                if (MaxFitErrorPct > 0 && !FitOk)
                {
                    Cv2.PutText(dst, $"NG: 误差 {FitErrorPct:F1}% > {MaxFitErrorPct}%",
                        new Point(8, Math.Max(18, dst.Rows - 12)),
                        HersheyFonts.HersheySimplex, 0.6, new Scalar(0, 0, 255), 2);
                }
                return dst;
            }
        }
    }
}
