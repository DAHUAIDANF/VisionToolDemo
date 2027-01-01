using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 图像配准算子（相位相关）：当前图与模板（参考图）做相位相关，
    /// 算出亚像素位移，输出对齐（平移补偿）后的当前图。
    /// 用于多图自动对齐、位置漂移补偿、图像拼接前的配准。
    /// 参数：输出模式（0=对齐图 1=位移量可视化）、绘制位移箭头。
    /// </summary>
    public class ImageAlignTask : IVisionTask, IResultReporter, IStatefulTask, IStructuredResult
    {
        /// <summary>
        /// 结构化结果：ΔX / ΔY / 合成位移 / 位移上限判定。
        ///
        /// 为什么要有判定项：这个算子原来是"算出位移就完事"，图上永远都能对齐，
        /// 所以它永远不会 NG —— 相机被撞歪 30 像素也照常"成功"。
        /// 「位移上限」就是它的良品分数线：0=不判（保持旧行为），填 2 表示位移超过 2px 判 NG。
        /// </summary>
        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(5);
                if (double.IsNaN(ShiftX) || double.IsNaN(ShiftY))
                {
                    list.Add(R.Text("位移", "—"));
                    list.Add(R.Text("说明", LastSummary));
                    return list;
                }

                list.Add(R.Num("横向位移", ShiftX, "px", 2));
                list.Add(R.Num("纵向位移", ShiftY, "px", 2));
                var st = MaxShiftPx > 0 ? (ShiftOk ? ResultState.Ok : ResultState.Ng) : ResultState.Info;
                list.Add(R.Num("位移", ShiftMagnitude, "px", 2, st));
                if (MaxShiftPx > 0) list.Add(R.Int("位移上限", MaxShiftPx, "px"));
                list.Add(R.Text("说明", LastSummary));
                return list;
            }
        }

        /// <summary>本次亚像素位移（像素；NaN=没算出）</summary>
        public double ShiftX { get; private set; } = double.NaN;
        public double ShiftY { get; private set; } = double.NaN;

        /// <summary>合成位移幅度 sqrt(ΔX²+ΔY²)</summary>
        public double ShiftMagnitude { get; private set; } = double.NaN;

        /// <summary>本次采用的位移上限（px）；0=不判</summary>
        public int MaxShiftPx { get; private set; }

        /// <summary>是否满足位移上限（MaxShiftPx=0 时恒为 true，但面板显示 —）</summary>
        public bool ShiftOk { get; private set; } = true;

        public string TaskName => "图像配准";

        /// <summary>参考图（模板）：当前图与之对齐</summary>
        public Mat TemplateMat { get; set; }

        public string LastSummary { get; private set; } = "";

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
                SupportRoi = true,
                ParamName = "输出模式",
                Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "模式:{0}",
                Tip = "0=对齐后的图（位移补偿）；1=位移量灰度可视化"
            },
            new TaskParamDesc
            {
                ParamName = "绘制箭头",
                Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "箭头:{0}",
                Tip = "在对齐图上画位移方向箭头（便于观察漂移）"
            },
            // —— 新增参数必须追加在**末尾**（参数按下标存进流水线 JSON，中间插入会错位）——
            new TaskParamDesc
            {
                ParamName = "位移上限",
                Min = 0, Max = 100, DefaultValue = 0,
                DisplayFormat = "≤{0}px",
                Tip = "良品分数线：本次合成位移 sqrt(ΔX²+ΔY²) 超过此值判 NG。\n" +
                      "0 = 不判（只看位移、不下结论，保持旧流水线行为）。\n" +
                      "填 2 表示「相机漂移超过 2 像素就算不合格」，适合长期在线的工位。"
            }
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            ShiftX = double.NaN;
            ShiftY = double.NaN;
            ShiftMagnitude = double.NaN;
            ShiftOk = true;
            if (srcMat == null || srcMat.Empty())
                return new Mat();
            if (TemplateMat == null || TemplateMat.Empty())
            {
                LastSummary = "图像配准: 未设置参考图（模板）";
                return srcMat.Clone();
            }

            int mode = paramValues[0];
            bool drawArrow = paramValues[1] != 0;
            // 旧流水线存的是 2 个参数：越界读会抛，按"不判"兜底（参数一律追加在末尾）
            MaxShiftPx = paramValues != null && paramValues.Length > 2 ? Math.Max(0, paramValues[2]) : 0;

            using (Mat gray = VisionHelper.ToGray(srcMat))
            using (Mat refGray = VisionHelper.ToGray(TemplateMat))
            using (Mat grayF = new Mat())
            using (Mat refF = new Mat())
            {
                // phaseCorrelate 要求输入为 CV_32FC1 / CV_64FC1（OpenCV 校验 src1.type()），
                // 灰度 8U 必须先转 32F，否则抛 "src1.type() == CV_32FC1 ..."。
                gray.ConvertTo(grayF, MatType.CV_32F);
                refGray.ConvertTo(refF, MatType.CV_32F);

                // 相位相关要求两图同尺寸（OpenCV 校验 src1.size == src2.size）。
                // 现场常见误用：用「图上拉的小选区」当参考图 —— 尺寸不等就直接抛异常把整条链打断。
                // 这里给出明确结论并放行原图，不让算子崩、也不假装算出位移（结果项保持 NaN）。
                if (refGray.Size() != gray.Size())
                {
                    LastSummary = string.Format(
                        "图像配准: 参考图 {0}x{1} 与当前图 {2}x{3} 尺寸不一致，无法做相位相关（请用整幅基准图作参考，或用「模板匹配」找局部）",
                        refGray.Cols, refGray.Rows, gray.Cols, gray.Rows);
                    return srcMat.Clone();
                }


                // 相位相关（OpenCV 内部做 DFT + 互功率谱 + 逆变换找峰值）。
                // window 参数不能传 null：OpenCvSharp 封装在 window 为 null 时抛
                // "Value cannot be null. (Parameter 'window')"。传一张与输入同尺寸的
                // 全 1 浮点窗 = 不做加窗（等价 OpenCV C++ 的 noArray() 默认行为）。
                using (Mat win = new Mat(grayF.Rows, grayF.Cols, MatType.CV_32F, Scalar.All(1)))
                {
                    Point2d shift = Cv2.PhaseCorrelate(refF, grayF, win, out double response);

                    double dx = shift.X, dy = shift.Y;
                    ShiftX = dx;
                    ShiftY = dy;
                    ShiftMagnitude = Math.Sqrt(dx * dx + dy * dy);
                    // 位移上限=0 → 不判（旧行为）；>0 → 超过即 NG
                    ShiftOk = MaxShiftPx <= 0 || ShiftMagnitude <= MaxShiftPx;
                    Mat dst;
                    if (mode == 0)
                    {
                        // 对齐图：把当前图按位移平移回去
                        using (Mat M = Mat.FromPixelData(2, 3, MatType.CV_32F, new float[] { 1, 0, (float)dx, 0, 1, (float)dy }))
                        {
                            dst = new Mat();
                            Cv2.WarpAffine(srcMat, dst, M, srcMat.Size(), InterpolationFlags.Cubic,
                                BorderTypes.Replicate);
                        }
                    }
                    else
                    {
                        // 位移量可视化：灰度图，像素值 = 距离中心的位移幅度（放大 20 倍显示）
                        dst = new Mat(gray.Rows, gray.Cols, MatType.CV_8U, Scalar.All(0));
                        int cx = dst.Cols / 2, cy = dst.Rows / 2;
                        for (int y = 0; y < dst.Rows; y++)
                            for (int x = 0; x < dst.Cols; x++)
                            {
                                double v = Math.Sqrt((x - cx - dx * 20) * (x - cx - dx * 20)
                                                   + (y - cy - dy * 20) * (y - cy - dy * 20));
                                dst.At<byte>(y, x) = (byte)Math.Min(255, v * 2);
                            }
                    }

                    if (drawArrow && mode == 0 && dst.Channels() == 1)
                        dst = dst.CvtColor(ColorConversionCodes.GRAY2BGR);
                    if (drawArrow)
                    {
                        Point c = new(dst.Cols / 2, dst.Rows / 2);
                        Point e = new((int)(c.X + dx * 5), (int)(c.Y + dy * 5));
                        Cv2.ArrowedLine(dst, c, e, new Scalar(0, 0, 255), 2, LineTypes.AntiAlias, 0, 0.3);
                    }

                    LastSummary = MaxShiftPx > 0
                        ? $"图像配准: 位移 ΔX={dx:F1} ΔY={dy:F1} 像素（合成 {ShiftMagnitude:F1}px ≤{MaxShiftPx}px {(ShiftOk ? "OK" : "NG")}）"
                        : $"图像配准: 位移 ΔX={dx:F1} ΔY={dy:F1} 像素（参考 vs 当前）";
                    return dst;
                }
            }
        }
    }
}
