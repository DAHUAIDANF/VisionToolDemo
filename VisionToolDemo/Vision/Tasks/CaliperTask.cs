using System;
using Newtonsoft.Json;
using OpenCvSharp;
using System.Collections.Generic;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 卡尺工具：沿一条带方向的扫描线提取灰度剖面，检测剖面中的最强边缘并标注。
    /// 卡尺的位置/角度/长度由 UI 层在原图上画线注入（真实像素坐标）；
    /// 可调参数：边缘阈值、检测带宽（垂直于扫描方向的采样范围）。
    /// 显示分工：扫描带矩形（黄）+ 方向箭头（青）由 UI 层叠加在原图上；
    /// 本任务在结果图上只标注找到的边缘线（绿升/橙降）。
    /// </summary>
    public class CaliperTask : IVisionTask, IResultReporter, IStatefulTask, ILineCaliper, IStructuredResult
    {

        /// <summary>结构化结果：两条实测边缘位置。位置是沿卡尺方向的偏移量，不是图像坐标，故不画十字线。</summary>
        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(4);
                list.Add(R.Flag("已画卡尺", HasCaliper));
                if (!HasCaliper)
                {
                    list.Add(R.Text("说明", "还没有画卡尺"));
                    return list;
                }
                bool riseOk = !double.IsNaN(EdgeRise);
                bool fallOk = !double.IsNaN(EdgeFall);
                list.Add(R.Num("上升沿", EdgeRise, "px", 2, riseOk ? ResultState.Ok : ResultState.Ng));
                list.Add(R.Num("下降沿", EdgeFall, "px", 2, fallOk ? ResultState.Ok : ResultState.Ng));
                if (riseOk && fallOk)
                {
                    // 尺寸判定：两条边缘的距离就是"实测尺寸"。原来这一项只报数不判定，
                    // 所以尺寸超差的工件也永远绿 —— 上下限就是它的良品分数线。
                    // 公差/余量直接挂在实测行上，面板同一行就能看到 "值 / 公差 / 余量"。
                    list.Add(R.NumBand("边缘距离", EdgeDistance, SizeMin, SizeMax, "px", 2, DimensionState));
                    // 有像素当量时再给一行 mm，并把公差一起换算（别在 mm 行上留 px 的公差）
                    if (PixelUm > 0)
                        list.Add(R.NumBand("实测尺寸", EdgeDistanceMm,
                            SizeMin * PixelUm / 1000.0, SizeMax * PixelUm / 1000.0, "mm", 4, DimensionState));
                }
                return list;
            }
        }

        /// <summary>两条边缘的实测距离（px）；任一未检出为 NaN</summary>
        public double EdgeDistance =>
            double.IsNaN(EdgeRise) || double.IsNaN(EdgeFall) ? double.NaN : Math.Abs(EdgeFall - EdgeRise);

        /// <summary>本次采用的尺寸下限（px）；0=不判</summary>
        public int SizeMin { get; private set; }

        /// <summary>本次采用的尺寸上限（px）；0=不判</summary>
        public int SizeMax { get; private set; }

        /// <summary>像素当量（µm/px）；0=不换算</summary>
        public int PixelUm { get; private set; }

        /// <summary>实测尺寸换算成 mm（没填像素当量时为 NaN）</summary>
        public double EdgeDistanceMm => PixelUm > 0 && !double.IsNaN(EdgeDistance)
            ? EdgeDistance * PixelUm / 1000.0 : double.NaN;

        /// <summary>尺寸判定：没设上下限时只报数（—），设了才判 OK/NG</summary>
        private ResultState DimensionState
        {
            get
            {
                if (SizeMin <= 0 && SizeMax <= 0) return ResultState.Info;
                double d = EdgeDistance;
                if (double.IsNaN(d)) return ResultState.Ng;
                bool ok = (SizeMin <= 0 || d >= SizeMin) && (SizeMax <= 0 || d <= SizeMax);
                return ok ? ResultState.Ok : ResultState.Ng;
            }
        }
        public string TaskName => "直线卡尺";

        /// <summary>卡尺线段真实像素坐标（UI层画线后赋值），OpenCvSharp 坐标系</summary>
        public Point CaliperStart { get; private set; }

        public Point CaliperEnd { get; set; }
        public bool HasCaliper { get; private set; }

        /// <summary>最近一次 Execute 的结果摘要（找到的边缘位置，未画卡尺时为空）</summary>
        public string LastSummary { get; private set; } = "";

        /// <summary>上升沿位置（沿卡尺方向的像素偏移，相对卡尺中心线；未检出为 NaN）</summary>
        public double EdgeRise { get; private set; } = double.NaN;

        /// <summary>下降沿位置（同上）</summary>
        public double EdgeFall { get; private set; } = double.NaN;

        /// <summary>UI层画线后调用，同时设置起止点并标记卡尺有效</summary>
        public void SetCaliper(Point start, Point end)
        {
            CaliperStart = start;
            CaliperEnd = end;
            HasCaliper = true;
        }

        public void ClearCaliper()
        {
            CaliperStart = new Point();
            CaliperEnd = new Point();
            HasCaliper = false;
        }

        /// <summary>状态 = 卡尺线段坐标 [sx, sy, ex, ey]（未画卡尺时不保存）</summary>
        public string SaveState()
        {
            return HasCaliper
                ? JsonConvert.SerializeObject(new[] { CaliperStart.X, CaliperStart.Y, CaliperEnd.X, CaliperEnd.Y })
                : null;
        }

        public void LoadState(string state)
        {
            if (string.IsNullOrEmpty(state)) return;
            try
            {
                int[] p = JsonConvert.DeserializeObject<int[]>(state);
                if (p is { Length: 4 })
                    SetCaliper(new Point(p[0], p[1]), new Point(p[2], p[3]));
            }
            catch
            {
                // 状态内容损坏时忽略，保持未画卡尺
            }
        }

        public TaskParamDesc[] ParamDescriptions =>
        [
            new TaskParamDesc
            {
                ParamName = "边缘阈值",
                Min = 1,
                Max = 255,
                DefaultValue = 30,
                DisplayFormat = "阈值:{0}",
                Tip = "判定用的分界线，越过它算检出；先按良品图取中值，再按 NG 样本收紧。",
                ForceOdd = false
            },
            new TaskParamDesc
            {
                ParamName = "检测带宽",
                Min = 1,
                Max = 600,
                DefaultValue = 100,
                DisplayFormat = "带宽:{0}",
                Tip = "沿卡尺方向的搜索带宽（像素），实际半宽 = 带宽/2。目标边位置波动大就加大；加大后更容易抓到旁边的干扰边。",
                ForceOdd = false
            },
            // —— 新增参数必须追加在**末尾**（参数按下标存进流水线 JSON，中间插入会错位）——
            new TaskParamDesc
            {
                ParamName = "尺寸下限",
                Min = 0,
                Max = 5000,
                DefaultValue = 0,
                DisplayFormat = "≥{0}px",
                Tip = "良品分数线：两条边缘的实测距离（px）小于该值判 NG。\n0 = 不判（只报数，保持旧流水线行为）。"
            },
            new TaskParamDesc
            {
                ParamName = "尺寸上限",
                Min = 0,
                Max = 5000,
                DefaultValue = 0,
                DisplayFormat = "≤{0}px",
                Tip = "良品分数线：两条边缘的实测距离（px）大于该值判 NG。\n0 = 不判。"
            },
            new TaskParamDesc
            {
                ParamName = "像素当量（微米）",
                Min = 0,
                Max = 100000,
                DefaultValue = 0,
                DisplayFormat = "当量:{0}um",
                Tip = "标定得到的 1 像素代表多少微米。填了之后实测尺寸同时给出 mm，。" +
                      "图纸公差是 mm 时不用自己换算。\n0 = 只报 px。\n" +
                      "判定仍是 px 与上下限的等价比较，换算成 mm 只影响显示，不改变结论。"
            }
        ];

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            SizeMin = 0;
            SizeMax = 0;
            PixelUm = 0;
            if (srcMat == null || srcMat.Empty())
                return new Mat();
            int edgeThresh = paramValues[0];
            int bandHalf = Math.Max(1, paramValues[1] / 2);
            // 旧流水线只存了 2 个参数：越界读会抛，按"不判"兜底
            SizeMin = paramValues != null && paramValues.Length > 2 ? Math.Max(0, paramValues[2]) : 0;
            SizeMax = paramValues != null && paramValues.Length > 3 ? Math.Max(0, paramValues[3]) : 0;
            // 像素当量：老链没这一项，按"不换算"兜底
            PixelUm = paramValues != null && paramValues.Length > 4 ? Math.Max(0, paramValues[4]) : 0;

            Mat dst = VisionHelper.ToBgrCopy(srcMat);
            LastSummary = "";
            EdgeRise = double.NaN;
            EdgeFall = double.NaN;
            if (!HasCaliper)
                return dst; // 未画卡尺时只返回原图

            int cx = (CaliperStart.X + CaliperEnd.X) / 2;
            int cy = (CaliperStart.Y + CaliperEnd.Y) / 2;
            double dx = CaliperEnd.X - CaliperStart.X;
            double dy = CaliperEnd.Y - CaliperStart.Y;
            double length = Math.Sqrt((dx * dx) + (dy * dy));
            int halfLength = Math.Max(1, (int)(length / 2));
            double dirX = dx / length;
            double dirY = dy / length;
            // 垂直方向（扫描带的宽度方向）
            double nX = -dirY;
            double nY = dirX;

            // 沿扫描带采样：长度方向步进 + 带宽方向取均值，抑制噪声（双线性插值取亚像素）
            int sampleCount = (int)length;
            double[] profile = new double[sampleCount];
            bool[] valid = new bool[sampleCount];
            using Mat gray = VisionHelper.ToGray(srcMat);
            for (int i = 0; i < sampleCount; i++)
            {
                int t = i - halfLength;
                double px = cx + (t * dirX);
                double py = cy + (t * dirY);
                if (px < 0 || py < 0 || px >= gray.Cols - 1 || py >= gray.Rows - 1)
                    continue;

                double sum = 0;
                int hits = 0;
                for (int w = -bandHalf; w <= bandHalf; w++)
                {
                    double x = px + (w * nX);
                    double y = py + (w * nY);
                    if (x < 0 || y < 0 || x >= gray.Cols - 1 || y >= gray.Rows - 1)
                        continue;
                    sum += SampleBilinear(gray, x, y);
                    hits++;
                }
                if (hits > 0)
                {
                    profile[i] = sum / hits;
                    valid[i] = true;
                }
            }

            // 一阶差分求梯度，只在连续有效段内找最强上升/下降沿
            int bestRise = -1, bestFall = -1;
            double maxGrad = 0, minGrad = 0;
            for (int i = 1; i < sampleCount; i++)
            {
                if (!valid[i] || !valid[i - 1]) continue;
                double grad = profile[i] - profile[i - 1];
                if (grad > maxGrad) { maxGrad = grad; bestRise = i; }
                if (grad < minGrad) { minGrad = grad; bestFall = i; }
            }

            // —— 绘制：只在结果图上标注找到的边缘线 ——
            bool hasRise = bestRise > 0 && maxGrad >= edgeThresh;
            bool hasFall = bestFall > 0 && -minGrad >= edgeThresh;
            if (hasRise)
                DrawEdgeLine(dst, cx, cy, dirX, dirY, nX, nY, halfLength, bandHalf, bestRise, Scalar.LimeGreen);
            if (hasFall)
                DrawEdgeLine(dst, cx, cy, dirX, dirY, nX, nY, halfLength, bandHalf, bestFall, Scalar.Orange);

            // 摘要：边缘位置相对带中心的偏移（px）
            if (hasRise || hasFall)
            {
                EdgeRise = hasRise ? bestRise - halfLength : double.NaN;
                EdgeFall = hasFall ? bestFall - halfLength : double.NaN;
                string riseTxt = hasRise ? $"{bestRise - halfLength}px" : "—";
                string fallTxt = hasFall ? $"{bestFall - halfLength}px" : "—";
                LastSummary = $"直线卡尺: 上升沿 {riseTxt} 下降沿 {fallTxt}";
                // 设了尺寸公差才在摘要里给结论（没设时保持旧摘要，避免现场对不上历史记录）
                if (DimensionState != ResultState.Info)
                {
                    string mm = PixelUm > 0 ? $"/{EdgeDistanceMm:F3}mm" : "";
                    LastSummary += $" 尺寸 {EdgeDistance:F2}px{mm}"
                        + (SizeMin > 0 ? $" ≥{SizeMin}" : "") + (SizeMax > 0 ? $" ≤{SizeMax}" : "")
                        + (DimensionState == ResultState.Ok ? " OK" : " NG");
                    if (DimensionState == ResultState.Ng)
                        // 中文必须走 GDI+：Hershey 字体只有 ASCII，画出来是 "?G: ?? 1.23px"
                        MatDraw.DrawText(dst, $"NG: 尺寸 {EdgeDistance:F2}px{mm}", 8,
                            Math.Max(4, dst.Rows - 28), new Scalar(0, 0, 255), 15);
                }
            }
            else
            {
                LastSummary = "直线卡尺: 未检出边缘（可调低阈值或加大带宽）";
            }

            return dst;
        }

        /// <summary>在结果图上画找到的边缘线：垂直于扫描方向、横贯扫描带的线段</summary>
        private static void DrawEdgeLine(Mat dst, int cx, int cy, double dirX, double dirY, double nX, double nY, int halfLength, int bandHalf, int idx, Scalar color)
        {
            int t = idx - halfLength;
            double ex = cx + (t * dirX);
            double ey = cy + (t * dirY);
            Point p1 = new((int)(ex + (nX * bandHalf)), (int)(ey + (nY * bandHalf)));
            Point p2 = new((int)(ex - (nX * bandHalf)), (int)(ey - (nY * bandHalf)));
            Cv2.Line(dst, p1, p2, color, MatDraw.T(dst, 2), LineTypes.AntiAlias);
        }

        /// <summary>双线性插值采样，获得亚像素灰度值</summary>
        private static double SampleBilinear(Mat gray, double x, double y)
        {
            int x0 = (int)x, y0 = (int)y;
            double fx = x - x0, fy = y - y0;

            double v00 = gray.Get<byte>(y0, x0);
            double v10 = gray.Get<byte>(y0, x0 + 1);
            double v01 = gray.Get<byte>(y0 + 1, x0);
            double v11 = gray.Get<byte>(y0 + 1, x0 + 1);

            return (((v00 * (1 - fx)) + (v10 * fx)) * (1 - fy))
                 + (((v01 * (1 - fx)) + (v11 * fx)) * fy);
        }
    }
}