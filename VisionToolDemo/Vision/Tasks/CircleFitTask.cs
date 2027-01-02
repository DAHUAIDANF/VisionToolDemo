using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 圆拟合：二值化后取最大轮廓用 FitEllipse 做最小二乘椭圆拟合，
    /// 橙色画出椭圆、红色十字标出中心，摘要输出圆心、长短轴与倾角。
    /// 适合圆孔/圆销/瓶口定位测量，配合 ROI 框选使用。
    /// 参数：阈值、前景极性（0=亮为前景 1=暗为前景）。
    /// </summary>
    public class CircleFitTask : IVisionTask, IResultReporter, IStructuredResult
    {
        public string TaskName => "圆拟合";

        public string LastSummary { get; private set; } = "";

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                ParamName = "阈值",
                Min = 0,
                Max = 255,
                DefaultValue = 127,
                DisplayFormat = "阈值:{0}",
                Tip = "判定用的分界线，越过它算检出；先按良品图取中值，再按 NG 样本收紧。"
            },
            new TaskParamDesc
            {
                ParamName = "极性 0亮/1暗",
                Min = 0,
                Max = 1,
                DefaultValue = 1,
                DisplayFormat = "前景:{0}",
                Tip = "0=目标比背景亮，1=目标比背景暗。选反了会把成片背景当成目标。"
            },
            // 良品分数线：追加在参数表末尾，绝不插在中间——已保存的链按 Values 下标取参，
            // 中间插一个会让所有旧链的阈值/极性整体错位。默认 0=不判，旧链行为完全不变。
            new TaskParamDesc
            {
                ParamName = "圆度下限% 0=不判",
                Min = 0,
                Max = 100,
                DefaultValue = 0,
                DisplayFormat = "圆度≥:{0}%",
                Tip = "圆度 = 短轴/长轴（100%=正圆）。0=不判良品；填 90 表示圆度低于 90% 判 NG。" +
                      "缺陷检测/圆孔真圆度管控时需要它，否则只要拟合出椭圆就永远是 OK。"
            }
        };

        /// <summary>圆度（短轴/长轴，0~1）。手动点拟合时无长短轴，为 NaN（不显示假值）</summary>
        public double FitRoundness { get; private set; } = double.NaN;

        /// <summary>本次执行的圆度下限（%）。0=不判</summary>
        private int _minRoundness100;

        /// <summary>是否已由用户在图上手动点过点（≥3）；true 时 Execute 直接用手动点拟合圆</summary>
        public bool HasManualPoints { get; private set; }
        public List<GeometryFit.P2> ManualPoints { get; } = new();
        public void SetManualPoints(IEnumerable<GeometryFit.P2> pts)
        { ManualPoints.Clear(); ManualPoints.AddRange(pts); HasManualPoints = true; }
        public void ClearManualPoints() { HasManualPoints = false; ManualPoints.Clear(); }

        /// <summary>已拟合圆（每次 Execute 起始重置；FitOk=false 时数值无意义）</summary>
        public bool FitOk { get; private set; }
        public double FitCx { get; private set; }
        public double FitCy { get; private set; }
        public double FitR { get; private set; }
        public int FitPts { get; private set; }

        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(5);
                list.Add(R.Flag("拟合成功", FitOk));
                if (!FitOk)
                {
                    list.Add(R.Text("说明", LastSummary.Length > 0 ? LastSummary : "未拟合出圆"));
                    return list;
                }
                var st = ResultState.Ok;
                list.Add(R.At("圆心横坐标", FitCx, FitCx, FitCy, "px", 2, st));
                list.Add(R.At("圆心纵坐标", FitCy, FitCx, FitCy, "px", 2, st));
                list.Add(R.Num("半径", FitR, "px", 2, st));

                // 圆度 = 短轴/长轴。有了「圆度下限」这才是一条真判定：
                // 以前只要拟合出椭圆就是 OK，一个压扁的椭圆也报良品。
                ResultState roundState = ResultState.Info;
                if (!double.IsNaN(FitRoundness) && _minRoundness100 > 0)
                    roundState = FitRoundness * 100.0 >= _minRoundness100 ? ResultState.Ok : ResultState.Ng;
                list.Add(R.Num("圆度", FitRoundness * 100.0, "%", 1, roundState));

                list.Add(R.Int("点数", FitPts, "个"));
                return list;
            }
        }

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            FitOk = false; FitCx = 0; FitCy = 0; FitR = 0; FitPts = 0; FitRoundness = double.NaN;
            // 旧链保存的 Values 可能只有 2 个（加圆度下限之前存的），越界取参会抛异常，必须按长度兜底
            _minRoundness100 = paramValues != null && paramValues.Length > 2 ? Math.Max(0, paramValues[2]) : 0;
            if (srcMat == null || srcMat.Empty())
                return new Mat();

            Mat dst = VisionHelper.ToBgrCopy(srcMat);

            // —— 手动模式：用户在图上点的点直接最小二乘拟合圆（自动选最大轮廓对不上时用）——
            if (HasManualPoints)
            {
                if (!GeometryFit.FitCircle(ManualPoints, out GeometryFit.Circle2 mc))
                {
                    LastSummary = "圆拟合(手动): 点数不足 3 或点集退化";
                    return dst;
                }
                Cv2.Circle(dst, new Point((int)Math.Round(mc.Cx), (int)Math.Round(mc.Cy)),
                    (int)Math.Round(mc.R), Scalar.Orange, MatDraw.T(dst, 2), LineTypes.AntiAlias);
                var mc2 = new Point((int)Math.Round(mc.Cx), (int)Math.Round(mc.Cy));
                int arm = MatDraw.T(dst, 6);   // 十字臂长随图缩：小图放大显示时 6px 臂长会变成几十像素的大十字
                Cv2.Line(dst, mc2.X - arm, mc2.Y, mc2.X + arm, mc2.Y, Scalar.Red, MatDraw.T(dst, 1), LineTypes.AntiAlias);
                Cv2.Line(dst, mc2.X, mc2.Y - arm, mc2.X, mc2.Y + arm, Scalar.Red, MatDraw.T(dst, 1), LineTypes.AntiAlias);
                FitOk = true; FitCx = mc.Cx; FitCy = mc.Cy; FitR = mc.R; FitPts = ManualPoints.Count;
                LastSummary = string.Format("圆拟合(手动): 圆心({0:F1},{1:F1}) 半径{2:F1} 点数{3}",
                    mc.Cx, mc.Cy, mc.R, ManualPoints.Count);
                return dst;
            }

            using (Mat gray = VisionHelper.ToGray(srcMat))
            using (Mat bin = new())
            {
                ThresholdTypes type = paramValues[1] % 2 == 0 ? ThresholdTypes.Binary : ThresholdTypes.BinaryInv;
                Cv2.Threshold(gray, bin, paramValues[0], 255, type);

                Point[][] contours;
                HierarchyIndex[] hier;
                Cv2.FindContours(bin, out contours, out hier, RetrievalModes.External,
                    ContourApproximationModes.ApproxSimple);

                // 取面积最大的轮廓（过滤面积不足 0.5% 图面的噪声）
                double minArea = srcMat.Cols * (double)srcMat.Rows * 0.005;
                double bestArea = 0;
                Point[] best = null;
                foreach (Point[] c in contours)
                {
                    double area = Cv2.ContourArea(c);
                    if (area > bestArea && area >= minArea)
                    {
                        bestArea = area;
                        best = c;
                    }
                }

                if (best == null || best.Length < 5)
                {
                    LastSummary = "圆拟合: 未找到足够大的轮廓";
                    return dst;
                }

                RotatedRect ell = Cv2.FitEllipse(best);
                Cv2.Ellipse(dst, ell, Scalar.Orange, MatDraw.T(dst, 2), LineTypes.AntiAlias);
                int cx = (int)Math.Round(ell.Center.X), cy = (int)Math.Round(ell.Center.Y);
                int arm2 = MatDraw.T(dst, 6);   // 同上：十字臂长自适应
                Cv2.Line(dst, cx - arm2, cy, cx + arm2, cy, Scalar.Red, MatDraw.T(dst, 1), LineTypes.AntiAlias);
                Cv2.Line(dst, cx, cy - arm2, cx, cy + arm2, Scalar.Red, MatDraw.T(dst, 1), LineTypes.AntiAlias);

                FitOk = true; FitCx = ell.Center.X; FitCy = ell.Center.Y; FitR = Math.Max(ell.Size.Width, ell.Size.Height) / 2.0; FitPts = best.Length;

                double major = Math.Max(ell.Size.Width, ell.Size.Height);
                double minor = Math.Min(ell.Size.Width, ell.Size.Height);
                FitRoundness = major > 0 ? minor / major : double.NaN;   // 短轴/长轴，1=正圆

                LastSummary = string.Format(
                    "圆拟合: 圆心({0:F1},{1:F1}) 长轴{2:F1} 短轴{3:F1} 倾角{4:F1}°",
                    ell.Center.X, ell.Center.Y, ell.Size.Width, ell.Size.Height, ell.Angle);

                // 有分数线才下判定结论；没设分数线就只报数（不制造假 OK）
                if (_minRoundness100 > 0 && !double.IsNaN(FitRoundness))
                {
                    double rp = FitRoundness * 100.0;
                    bool pass = rp >= _minRoundness100;
                    LastSummary += string.Format(" 圆度{0:F1}% {1} 下限{2}%", rp, pass ? "≥" : "<", _minRoundness100);
                    if (!pass)
                    {
                        // 图上直接写结论，避免现场只看摘要里的数字自己算
                        // 中文必须走 GDI+（Hershey 只有 ASCII）
                        MatDraw.DrawText(dst, string.Format("NG: 圆度 {0:F1}% < {1}%", rp, _minRoundness100),
                            6, Math.Max(4, dst.Rows - 26), Scalar.Red, 15);
                    }
                }
                return dst;
            }
        }
    }
}
