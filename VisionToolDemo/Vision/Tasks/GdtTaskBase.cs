using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 形位公差算子的共用基类：把"取点"这一段统一掉。
    ///
    /// 7 个公差算子（直线度/圆度/同心度/平行度/垂直度/平面度/点到点）共用同一套取样逻辑，
    /// 差别只在"用拟合出的基元算什么"。把它们各自写一遍会出现取样参数不一致、
    /// 同一个轮廓在不同算子里取到不同点集的坑。
    ///
    /// 取样有两条路径，由"取样方式"参数选择：
    ///   0 = 二值轮廓（阈值 + 找轮廓）—— 适合形状干净、能整块二值化的目标
    ///   1 = 亚像素边缘（灰度梯度 + 抛物线拟合）—— 适合尺寸量测，精度到 0.1px 级
    /// </summary>
    public abstract class GdtTaskBase : IVisionTask, IResultReporter, IStructuredResult
    {
        public abstract string TaskName { get; }
        public string LastSummary { get; protected set; } = "";

        /// <summary>最近一次拟合用的有效点数</summary>
        public int LastPointCount { get; protected set; }

        /// <summary>像素当量（mm/px）。≤0 表示只输出像素单位。</summary>
        public double MmPerPixel { get; protected set; } = 0;

        public abstract TaskParamDesc[] ParamDescriptions { get; }

        public abstract Mat Execute(Mat srcMat, int[] paramValues);

        /// <summary>把像素量换算成显示字符串：设了 mm/px 就双单位输出</summary>
        protected string Unit(double px)
        {
            if (MmPerPixel > 0)
                return string.Format("{0:F3}px/{1:F5}mm", px, px * MmPerPixel);
            return string.Format("{0:F3}px", px);
        }

        protected string UnitPct(double px, double reference)
        {
            string s = Unit(px);
            if (reference > 1e-9)
                s += string.Format("({0:F3}%)", 100.0 * px / reference);
            return s;
        }

        // ------------------------------------------------------------------ 良品分数线
        //
        // 形位公差算子原来只报数（圆度 0.42mm、直线度 0.08mm…），判不判全靠人看，
        // 结果面板上一排"—"。这里补上和产线一致的判定口径：**单边上限**，
        // 公差可填两个单位任选其一：
        //   「公差上限px」——按像素填，不依赖标定，调机阶段直接量
        //   「公差上限um」——按微米填（ISO 图纸都是 mm/µm），需要先填像素当量
        // 两者都填时以 px 为准（更"直接"，不会因为当量填错而偷偷改变判定）。
        // 都为 0 = 不判（沿用旧行为），保证老流水线参数数组少两个值也不会变盘。

        /// <summary>本次判定结果：Info=没设公差或测不出</summary>
        public ResultState TolState { get; protected set; } = ResultState.Info;

        /// <summary>折算到像素的公差上限；未设公差为 NaN</summary>
        public double TolLimitPx { get; protected set; } = double.NaN;

        /// <summary>设了公差但无法判定时的原因（如未填像素当量），给现场一句人话</summary>
        public string TolNote { get; protected set; } = "";

        /// <summary>
        /// 判定主测量值是否在公差内。valuePx 单位像素；测不出（NaN）时保持 Info。
        /// </summary>
        protected void JudgeTolerance(double valuePx, int tolPx, int tolUm)
        {
            TolState = ResultState.Info;
            TolLimitPx = double.NaN;
            TolNote = "";
            if (double.IsNaN(valuePx)) return;

            if (tolPx > 0)
            {
                TolLimitPx = tolPx;
            }
            else if (tolUm > 0)
            {
                if (MmPerPixel <= 0)
                {
                    // 不当"0 公差=必 NG"也不当"没设"，明确告诉现场为什么没判
                    TolNote = "公差填的是 um，但没填像素当量，无法换算";
                    return;
                }
                TolLimitPx = tolUm / 1000.0 / MmPerPixel;
            }
            else return;

            TolState = valuePx <= TolLimitPx + 1e-9 ? ResultState.Ok : ResultState.Ng;
        }

        /// <summary>安全取参：老流水线存的参数数组比新版短，直接下标会抛 IndexOutOfRange</summary>
        protected static int Pv(int[] values, int index)
            => values != null && index >= 0 && index < values.Length ? values[index] : 0;

        /// <summary>公差上限的文字（带单位）：px 与 µm 谁在用就写谁</summary>
        protected string TolLimitText()
        {
            if (double.IsNaN(TolLimitPx)) return "";
            return MmPerPixel > 0
                ? string.Format("{0:F4}mm", TolLimitPx * MmPerPixel)
                : string.Format("{0:F1}px", TolLimitPx);
        }

        /// <summary>摘要尾巴：设了公差才有内容，没设时摘要与旧版逐字一致</summary>
        protected string TolSuffix()
        {
            if (TolNote.Length > 0) return "  公差未判：" + TolNote;
            if (double.IsNaN(TolLimitPx)) return "";
            return string.Format("  ≤{0} {1}", TolLimitText(), TolState == ResultState.Ok ? "OK" : "NG");
        }

        // ---- 角度类公差（三点角度 / 平行垂直度）：单位 0.01° ----
        //
        // 角度不能用 µm/px 那套：它的量纲是"度"。参数只能填整数，直接用整度太粗
        // （±1° 的公差在产线上等于没有），所以参数按 **0.01°** 为单位填，200 = ±2.00°。

        /// <summary>角度判定结果</summary>
        public ResultState AngleTolState { get; protected set; } = ResultState.Info;

        /// <summary>角度公差（度）；未设为 NaN</summary>
        public double AngleTolDeg { get; protected set; } = double.NaN;

        /// <summary>按偏差绝对值判角度公差。tolCentiDeg 单位 0.01°，0=不判</summary>
        protected void JudgeAngleTolerance(double deviationDeg, int tolCentiDeg)
        {
            AngleTolState = ResultState.Info;
            AngleTolDeg = double.NaN;
            if (double.IsNaN(deviationDeg) || tolCentiDeg <= 0) return;
            AngleTolDeg = tolCentiDeg / 100.0;
            AngleTolState = Math.Abs(deviationDeg) <= AngleTolDeg + 1e-9 ? ResultState.Ok : ResultState.Ng;
        }

        protected string AngleTolSuffix()
        {
            if (double.IsNaN(AngleTolDeg)) return "";
            return string.Format("  |偏差|≤{0:F2}deg {1}", AngleTolDeg,
                AngleTolState == ResultState.Ok ? "OK" : "NG");
        }

        /// <summary>被判定的主测量值（像素）。测不出来返回 NaN</summary>
        protected virtual double PrimaryValuePx => double.NaN;

        /// <summary>主测量值的名字（圆度/直线度/平面度/同心度/距离…）</summary>
        protected virtual string PrimaryLabel => "";

        /// <summary>各算子自己的附加几何项，由子类补齐</summary>
        protected virtual void AddExtraItems(List<ResultItem> list) { }

        /// <summary>
        /// 主测量值那一行。长度类的单位随当量在 px/mm 之间切；角度类（三点角度/平行垂直度）
        /// 是 deg，与当量无关，所以允许子类整个换掉这一行。
        /// </summary>
        protected virtual ResultItem PrimaryItem()
        {
            if (PrimaryLabel.Length == 0) return null;
            double v = PrimaryValuePx;
            bool mm = MmPerPixel > 0;
            var item = mm
                ? R.Num(PrimaryLabel, v * MmPerPixel, "mm", 4, TolState)
                : R.Num(PrimaryLabel, v, "px", 3, TolState);
            return AttachLengthTol(item, v, TolLimitPx, MmPerPixel);
        }

        /// <summary>
        /// 把公差挂到实测那一行上（面板同一行就能读到 值/公差/余量），
        /// 不再单开一行"公差上限"——那样现场得自己拿两个数相减去比。
        /// 余量符号按"上限 - 实测"，负数就是超差。
        /// </summary>
        protected static ResultItem AttachLimit(ResultItem item, double value, double limit,
            string unit, int decimals)
        {
            if (item == null || double.IsNaN(limit)) return item;
            double? shown = item.Value == "—" ? (double?)null : Parse(item.Value);
            if (shown == null) return item;
            string lim = "≤" + limit.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture) + unit;
            double diff = limit - (double)shown;
            string margin = (diff >= 0 ? "余 " : "超 ")
                + Math.Round(Math.Abs(diff), decimals, MidpointRounding.AwayFromZero)
                    .ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture) + unit;
            R.WithTol(item, lim, margin, limit, diff);
            return item;
        }

        /// <summary>长度类公差：按当前单位（px/mm）折算后再挂</summary>
        protected static ResultItem AttachLengthTol(ResultItem item, double valuePx, double limitPx, double mmPerPixel)
        {
            if (double.IsNaN(limitPx)) return item;
            return mmPerPixel > 0
                ? AttachLimit(item, valuePx, limitPx * mmPerPixel, "mm", 4)
                : AttachLimit(item, valuePx, limitPx, "px", 1);
        }

        private static double? Parse(string s)
            => double.TryParse(s, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : (double?)null;

        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(10);
                ResultItem primary = PrimaryItem();
                if (primary != null) list.Add(primary);

                // 公差已经挂在实测行上（面板有"公差/余量"两列）；这里只留"设了公差但判不了"的原因
                if (double.IsNaN(TolLimitPx) && TolNote.Length > 0)
                    list.Add(R.Text("公差判定", TolNote));

                AddExtraItems(list);

                if (LastPointCount > 0) list.Add(R.Int("有效点数", LastPointCount, "个"));
                if (MmPerPixel > 0) list.Add(R.Num("像素当量", MmPerPixel * 1000.0, "um", 1));
                return list;
            }
        }

        /// <summary>
        /// 统一取样。参数下标约定（各算子把自己的参数拼成这个数组后调用）：
        ///   mode       取样方式 0二值轮廓 1亚像素边缘
        ///   threshold  二值阈值 / 边缘梯度阈值
        ///   polarity   极性 0亮 1暗（二值）/ 0任意 1暗→亮 2亮→暗（边缘）
        ///   step       扫描步长
        ///   maxContours 二值路径取前 N 大轮廓
        ///   minArea%   二值路径最小面积百分比
        /// </summary>
        protected List<GeometryFit.P2> SamplePoints(Mat gray, int mode, int threshold,
            int polarity, int step, int maxContours, double minAreaPercent)
        {
            if (mode == 1)
            {
                // 亚像素路径：先判断该沿行还是沿列扫。
                // 用 Sobel 分别算两个方向的梯度总能量，谁大沿谁扫（边缘更锐）。
                double gx = 0, gy = 0;
                using (Mat sx = new()) using (Mat sy = new())
                {
                    Cv2.Sobel(gray, sx, MatType.CV_16S, 1, 0, 3);
                    Cv2.Sobel(gray, sy, MatType.CV_16S, 0, 1, 3);
                    using Mat ax = sx.Abs(); using Mat ay = sy.Abs();
                    gx = Cv2.Mean(ax).Val0;
                    gy = Cv2.Mean(ay).Val0;
                }
                // 水平边缘（gy 强，灰度沿 y 变化）→ 需要**逐列**扫描（scanRows=false）；
                // 竖直边缘（gx 强，灰度沿 x 变化）→ 需要**逐行**扫描（scanRows=true）。
                // 判据写反会让采样点数为 0，整条亚像素路径直接失效。
                bool scanRows = gx > gy;
                return GeometryFit.SubPixelEdgePoints(gray, scanRows, step, threshold, polarity);
            }

            using Mat bin = new();
            ThresholdTypes tt = polarity == 1 ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
            Cv2.Threshold(gray, bin, threshold, 255, tt);
            // 阈值拉到极值会让二值图几乎全白/全黑（没有有效几何），
            // 后续 MinAreaRect/拟合会 native abort —— 这里直接返回空点集，上层会提示"有效点不足"
            long fg = Cv2.CountNonZero(bin);
            double fgRatio = fg / (double)(bin.Cols * (long)bin.Rows);
            if (fgRatio > 0.999 || fgRatio < 0.001)
                return new List<GeometryFit.P2>();
            return GeometryFit.ContourPoints(bin, maxContours, minAreaPercent);
        }

        protected static string PolarityTip =>
            "取样方式=0二值轮廓时：0亮前景(亮物/白块)，1暗前景(暗孔/黑块)。" +
            "取样方式=1亚像素边缘时：0任意边缘，1暗→亮(上升沿)，2亮→暗(下降沿)。";

        // ------------------------------------------------------------------ 绘制工具

        protected static void DrawCross(Mat dst, double x, double y, Scalar color, int arm = 7)
        {
            int ix = (int)Math.Round(x), iy = (int)Math.Round(y);
            // 臂长随图缩放：小图上 7px 臂长放大显示后是几十像素的大十字，会压住被测特征
            int a = MatDraw.T(dst, Math.Max(1, arm));
            Cv2.Line(dst, ix - a, iy, ix + a, iy, color, MatDraw.T(dst, 1), LineTypes.AntiAlias);
            Cv2.Line(dst, ix, iy - a, ix, iy + a, color, MatDraw.T(dst, 1), LineTypes.AntiAlias);
        }

        protected static void DrawText(Mat dst, string text, double x, double y, Scalar color)
        {
            // 中文安全绘制（GDI+）：Cv2.PutText 的 Hershey 字体画不了中文
            MatDraw.DrawText(dst, text, Math.Max(2, (int)Math.Round(x)), Math.Max(14, (int)Math.Round(y)), color, 12);
        }

        /// <summary>把点拟合出的直线画到图幅两端</summary>
        protected static void DrawFittedLine(Mat dst, GeometryFit.Line2 line, Scalar color)
        {
            double t = Math.Sqrt((dst.Cols * (double)dst.Cols) + (dst.Rows * (double)dst.Rows));
            var p1 = new Point((int)Math.Round(line.Px - (t * line.Dx)), (int)Math.Round(line.Py - (t * line.Dy)));
            var p2 = new Point((int)Math.Round(line.Px + (t * line.Dx)), (int)Math.Round(line.Py + (t * line.Dy)));
            Cv2.Line(dst, p1, p2, color, MatDraw.T(dst, 1), LineTypes.AntiAlias);
        }

        /// <summary>
        /// 把参与拟合的点画成小十字。点太多时抽稀，否则整幅糊成一片看不出形状。
        /// </summary>
        protected static void DrawPoints(Mat dst, IReadOnlyList<GeometryFit.P2> pts, Scalar color)
        {
            if (pts == null || pts.Count == 0) return;
            int stride = Math.Max(1, pts.Count / 600);
            for (int i = 0; i < pts.Count; i += stride)
            {
                int ix = (int)Math.Round(pts[i].X), iy = (int)Math.Round(pts[i].Y);
                if (ix < 0 || iy < 0 || ix >= dst.Cols || iy >= dst.Rows) continue;
                // 必须按通道数写像素：OpenCvSharp 的 Scalar 是 4 个 double（32 字节），
                // 直接 Set 到 3 通道图上会写 32 字节只该写 3 字节 —— 每个采样点都越界踩一次堆，
                // 画上千个点之后 Mat 头部被写坏，下一次调用或 Dispose 直接原生崩溃（实测如此）。
                if (dst.Channels() == 3)
                    dst.Set(iy, ix, new Vec3b((byte)color.Val0, (byte)color.Val1, (byte)color.Val2));
                else if (dst.Channels() == 4)
                    dst.Set(iy, ix, new Vec4b((byte)color.Val0, (byte)color.Val1, (byte)color.Val2, 255));
                else
                    dst.Set(iy, ix, (byte)color.Val0);
            }
        }
    }
}
