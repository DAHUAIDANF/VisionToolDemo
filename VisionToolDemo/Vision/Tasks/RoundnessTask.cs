using System;
using System.Collections.Generic;
using OpenCvSharp;
using VisionToolDemo.Vision.Params;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 圆度：对取样点做最小二乘圆拟合，输出**最小包容环带宽度**（ISO 1101 半径法）：
    /// 所有点到圆心距离的最大值 − 最小值。同时给出半径、圆度/半径比、RMS 与偏心。
    ///
    /// 圆度用"半径带宽度"而不是拟合残差 RMS：RMS 会把单向的椭圆化误差
    /// 摊到整个圆周上，读数虚低；公差判定必须用实际包容带。
    /// </summary>
    public class RoundnessTask : GdtTaskBase
    {
        public override string TaskName => "圆度";

        /// <summary>圆度（最小包容环带宽度，px）</summary>
        public double RoundnessValue { get; private set; } = double.NaN;

        /// <summary>拟合半径（px）</summary>
        public double Radius { get; private set; } = double.NaN;

        public double RadiusMin { get; private set; } = double.NaN;
        public double RadiusMax { get; private set; } = double.NaN;
        public double Rms { get; private set; } = double.NaN;

        /// <summary>圆心</summary>
        public GeometryFit.P2 Center { get; private set; }

        /// <summary>圆度 / 半径（‰）：归一化后才能横向比较不同直径的圆</summary>
        public double RoundnessRatio { get; private set; } = double.NaN;

        /// <summary>是否已由用户在图上手动点过点（≥3）；true 时 Execute 直接用手动点评估圆度</summary>
        public bool HasManualPoints { get; private set; }
        public List<GeometryFit.P2> ManualPoints { get; } = new();
        public void SetManualPoints(IEnumerable<GeometryFit.P2> pts)
        { ManualPoints.Clear(); ManualPoints.AddRange(pts); HasManualPoints = true; }
        public void ClearManualPoints() { HasManualPoints = false; ManualPoints.Clear(); }

        public override TaskParamDesc[] ParamDescriptions =>
        [
            new TaskParamDesc { ParamName = "取样方式 0轮廓1边缘", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "取样:{0}",
                Tip = "0=沿轮廓取样，1=沿边缘梯度取样；边缘干净的工件用 1 更准。", Group = "取样" },
            new TaskParamDesc { ParamName = "阈值", Min = 1, Max = 255, DefaultValue = 127,
                DisplayFormat = "阈值:{0}",
                Tip = "判定用的分界线，越过它算检出；先按良品图取中值，再按 NG 样本收紧。", Group = "取样" },
            new TaskParamDesc { ParamName = "极性 0亮1暗", Min = 0, Max = 2, DefaultValue = 0,
                DisplayFormat = "极性:{0}", Group = "取样", Tip = PolarityTip },
            new TaskParamDesc { ParamName = "扫描步长", Min = 1, Max = 50, DefaultValue = 1,
                DisplayFormat = "步长:{0}px",
                Tip = "卡尺每前进这么多像素取一条灰度剖面；越小越准，耗时按反比增加。", Group = "取样" },
            new TaskParamDesc { ParamName = "最大轮廓数", Min = 1, Max = 20, DefaultValue = 1,
                DisplayFormat = "轮廓:{0}",
                Tip = "超过这个数只保留面积最大的若干个，防止碎片把结果刷满。", Group = "取样" },
            new TaskParamDesc { ParamName = "最小面积%", Min = 0, Max = 100, DefaultValue = 0,
                DisplayFormat = "面积:{0}%",
                Tip = "小于该面积的连通域按噪声丢掉，避免灰尘、毛刺被判成缺陷。", Group = "取样" },
            new TaskParamDesc { ParamName = "像素当量（微米）", Min = 0, Max = 100000, DefaultValue = 0,
                DisplayFormat = "当量:{0}um",
                Tip = "由标定板量出的物理尺寸换算值。换了镜头或工作距离必须重测，否则微米值全错。", Group = "换算" },
            new TaskParamDesc { ParamName = "公差上限（像素）", Min = 0, Max = 100000, DefaultValue = 0,
                DisplayFormat = "公差:{0}px", Group = "判定", Tip = "圆度合格线（最小包容环带宽度），像素单位。0=不判。" +
                "调机阶段没有标定时用它：先跑一次看圆度读数，再填一个略大于该读数的值。" },
            new TaskParamDesc { ParamName = "公差上限（微米）", Min = 0, Max = 100000, DefaultValue = 0,
                DisplayFormat = "公差:{0}um", Group = "判定", Tip = "同上，但按微米填（图纸给的是 mm/µm）。" +
                "需要先填像素当量；两项都填时按 px 那一项判。" },
        ];

        /// <summary>被判定的主测量值 = 圆度（px）</summary>
        protected override double PrimaryValuePx => RoundnessValue;
        protected override string PrimaryLabel => "圆度";

        protected override void AddExtraItems(List<ResultItem> list)
        {
            list.Add(MmPerPixel > 0
                ? R.Num("拟合半径", Radius * MmPerPixel, "mm", 4)
                : R.Num("拟合半径", Radius, "px", 2));
            if (!double.IsNaN(RadiusMin) && !double.IsNaN(RadiusMax))
                list.Add(R.Text("半径带", string.Format("{0:F2}~{1:F2}px", RadiusMin, RadiusMax)));
            list.Add(R.Num("圆度/半径", RoundnessRatio, "‰", 3));
            list.Add(R.Num("残差均方根", Rms, "px", 3));
        }

        public override Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            RoundnessValue = Radius = RadiusMin = RadiusMax = Rms = RoundnessRatio = double.NaN;
            LastPointCount = 0;
            Center = default;
            TolState = ResultState.Info;
            TolLimitPx = double.NaN;
            TolNote = "";
            Mat dst = VisionHelper.ToBgrCopy(srcMat);
            if (srcMat == null || srcMat.Empty()) return dst;

            // 取值走强类型层（P2）：9 个槽位换成命名字段；像素当量 /1000 换算留在原位。
            // 手动画点模式只跳过 0~5 的取样槽位，公差 7/8 与当量 6 照样生效。
            RoundnessParams rp = ParamCodec.FromValues<RoundnessParams>(this, paramValues);
            MmPerPixel = rp.MicronPerPixel / 1000.0;

            using Mat gray = VisionHelper.ToGray(srcMat);
            // 手动模式：直接用用户在图上点的点评估圆度（自动取样对不上真实轮廓时用）
            List<GeometryFit.P2> pts = HasManualPoints
                ? new List<GeometryFit.P2>(ManualPoints)
                : SamplePoints(gray, rp.SampleMode, rp.Threshold,
                    rp.Polarity, rp.ScanStep, rp.MaxContours, rp.MinAreaPercent);
            LastPointCount = pts.Count;

            if (pts.Count < 3)
            {
                LastSummary = "圆度: 有效点不足（" + pts.Count + " 个，至少 3 个）";
                return dst;
            }
            if (!GeometryFit.FitCircle(pts, out GeometryFit.Circle2 c))
            {
                LastSummary = "圆度: 点集退化，无法拟合圆";
                return dst;
            }
            if (!GeometryFit.Roundness(pts, c, out double rnd, out double rMin, out double rMax))
            {
                LastSummary = "圆度: 包容带计算失败";
                return dst;
            }

            Radius = c.R;
            RadiusMin = rMin;
            RadiusMax = rMax;
            RoundnessValue = rnd;
            Center = new GeometryFit.P2(c.Cx, c.Cy);
            RoundnessRatio = c.R > 1e-9 ? 1000.0 * rnd / c.R : double.NaN;

            double sumSq = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                double d = c.RadialDeviation(pts[i].X, pts[i].Y);
                sumSq += d * d;
            }
            Rms = Math.Sqrt(sumSq / pts.Count);

            // 良品分数线：圆度（包容带宽度）不超过公差即 OK
            JudgeTolerance(RoundnessValue, rp.TolerancePx, rp.ToleranceMicron);

            // 结果图：拟合圆（绿）、最小/最大包容圆（青/品红）、圆心十字
            var cen = new Point((int)Math.Round(c.Cx), (int)Math.Round(c.Cy));
            Cv2.Circle(dst, cen, (int)Math.Round(c.R), Scalar.LimeGreen, MatDraw.T(dst, 1), LineTypes.AntiAlias);
            Cv2.Circle(dst, cen, (int)Math.Round(rMin), Scalar.Yellow, MatDraw.T(dst, 1), LineTypes.AntiAlias);
            Cv2.Circle(dst, cen, (int)Math.Round(rMax), Scalar.Magenta, MatDraw.T(dst, 1), LineTypes.AntiAlias);
            DrawCross(dst, c.Cx, c.Cy, Scalar.Red, 8);
            DrawPoints(dst, pts, new Scalar(90, 90, 90));
            DrawText(dst, string.Format("圆度 {0}", Unit(RoundnessValue)), c.Cx + 0, c.Cy - c.R - 10, Scalar.Yellow);
            DrawText(dst, string.Format("R {0}", Unit(Radius)), 6, 20, Scalar.LimeGreen);
            if (TolState == ResultState.Ng)
                DrawText(dst, string.Format("NG: 圆度 {0} > {1}", Unit(RoundnessValue), TolLimitText()),
                    6, 40, Scalar.Red);

            LastSummary = string.Format(
                "{0}: {1}  (R {2}, 半径带 {3:F2}~{4:F2}, 比值 {5:F2}‰, RMS {6:F3}px, 点数 {7}){8}",
                HasManualPoints ? "圆度(手动)" : "圆度",
                Unit(RoundnessValue), Unit(Radius), rMin, rMax, RoundnessRatio, Rms, pts.Count, TolSuffix());
            return dst;
        }
    }
}
