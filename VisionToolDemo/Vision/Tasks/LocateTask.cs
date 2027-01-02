using System;
using System.Collections.Generic;
using System.Diagnostics;
using OpenCvSharp;
using VisionToolDemo.Vision.Params;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 生产级定位算子：粗定位（降采样 + 多角度旋转模板）→ 全分辨率小窗精定位 →
    /// 抛物线亚像素 → 可选 mm 换算，输出中心/角度/分数/耗时，供下游步骤参数绑定引用。
    ///
    /// 与「模板匹配」的分工：
    ///  - 模板匹配 = 找目标、可多目标、可多尺度，用来"发现";
    ///  - 定位算子 = 只要**一个**结果，追求位置/角度的重复精度（亚像素 + 精修），
    ///    用来"给出基准坐标系"。产线上做对位、引导抓取用的是后者。
    ///
    /// 角度搜索命中后会在最佳角附近以更细步长重搜一轮，避免 5° 步长下"最好的一个角度"
    /// 距离真实姿态差几度，导致下游补偿永远差一点点。
    /// </summary>
    public class LocateTask : IVisionTask, IResultReporter, IStructuredResult, IStatefulTask
    {
        public string TaskName => "定位算子";

        /// <summary>模板图（由参数面板/流水线状态注入）</summary>
        public Mat TemplateMat { get; set; }

        public string LastSummary { get; private set; } = "";

        public bool Found { get; private set; }
        public double Score { get; private set; } = double.NaN;
        public double AngleDeg { get; private set; }
        public Point2d CenterPx { get; private set; }
        public Rect BestBox { get; private set; }
        public long ElapsedMs { get; private set; }
        public int AnglesTried { get; private set; }

        /// <summary>粗搜索实际试的最后一个角度（用于确认"角度上限有没有被覆盖到"）</summary>
        public int LastAngleTried { get; private set; }

        public double MmPerPixelUsed { get; private set; }

        public string SaveState() => VisionHelper.SaveTemplateState(TemplateMat);

        public void LoadState(string state)
        {
            Mat m = VisionHelper.LoadTemplateState(state);
            if (m != null) TemplateMat = m;
        }

        public TaskParamDesc[] ParamDescriptions =>
        [
            new TaskParamDesc { ParamName = "搜索范围", Min = 100, Max = 400, DefaultValue = 250,
                DisplayFormat = "range:{0}%", Tip = "以图像中心为准的搜索窗口大小占比。整幅图找用 400%，已知大致位置时收小可显著提速。" },
            new TaskParamDesc { ParamName = "角度下限", Min = -180, Max = 180, DefaultValue = -20,
                DisplayFormat = "a0:{0}°", Tip = "允许的姿态范围。工件只会小幅偏转就给 ±10°，范围越窄越快也越不易误配。" },
            new TaskParamDesc { ParamName = "角度上限", Min = -180, Max = 180, DefaultValue = 20,
                DisplayFormat = "a1:{0}°", Tip = "允许的最大逆时针角度（与「角度下限」配对使用；上限小于下限时程序会自动对调，不会白跑）。" },
            new TaskParamDesc { ParamName = "角度步长", Min = 1, Max = 30, DefaultValue = 5,
                DisplayFormat = "step:{0}°", Tip = "粗搜索步长。命中后会在此角附近以 1/4 步长再精搜。" },
            new TaskParamDesc { ParamName = "最小分数", Min = 30, Max = 100, DefaultValue = 70,
                DisplayFormat = "min:{0}%", Tip = "低于此分数判 NG（不是不返回结果，仍会给出最高分与位置便于排查）。" },
            new TaskParamDesc { ParamName = "亚像素", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "subpix:{0}", Tip = "1=开启抛物线亚像素（精度约 0.1px）；0=只到整像素。" },
            new TaskParamDesc { ParamName = "粗定位降采样", Min = 1, Max = 4, DefaultValue = 2,
                DisplayFormat = "ds:{0}", Tip = "粗搜索时图像与模板同时缩小的倍数，2~3 通常能快 3~4 倍且不影响最终精度。" },
            new TaskParamDesc { ParamName = "精修轮数", Min = 0, Max = 3, DefaultValue = 1,
                DisplayFormat = "refine:{0}", Tip = "0=只要粗搜索结果（最快）。每加一轮角度与位置窗口各收一半。" },
            new TaskParamDesc { ParamName = "输出单位", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "unit:{0}", Tip = "0=像素；1=毫米（需先做标定，否则自动退回像素并给出提示）。" },
            new TaskParamDesc { ParamName = "良品分数线", Min = 0, Max = 100, DefaultValue = 0,
                DisplayFormat = "pass:{0}%", Tip = "0=不判良品；>0 时分数达线才给 OK。与「最小分数」的区别：后者决定有没有定位结果，前者只决定判定。" },
        ];

        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(8);
                if (double.IsNaN(Score))
                {
                    list.Add(new ResultItem("定位分数", "—", "%", ResultState.Info));
                    return list;
                }

                var st = Found ? ResultState.Ok : ResultState.Ng;
                list.Add(R.Num("定位分数", Score * 100.0, "%", 1, st));
                bool mm = MmPerPixelUsed > 0;
                string unit = mm ? "mm" : "px";
                double k = mm ? MmPerPixelUsed : 1.0;
                list.Add(R.At("中心X", CenterPx.X * k, CenterPx.X * k, CenterPx.Y * k, unit, mm ? 3 : 2));
                list.Add(R.At("中心Y", CenterPx.Y * k, CenterPx.X * k, CenterPx.Y * k, unit, mm ? 3 : 2));
                list.Add(R.Num("角度", AngleDeg, "°", 2, st));
                // 角度搜索覆盖情况：范围不整除步长时，上一版会漏掉上限那一档，
                // 现场看到"目标就在 +20°却始终定位不到"。把实际试到的最后一个角度报出来可直接核对。
                if (AnglesTried > 0) list.Add(R.Int("角度上限试到", LastAngleTried, "°"));
                list.Add(R.Int("试过的角度数", AnglesTried, "个"));
                list.Add(R.Num("耗时", ElapsedMs, "ms", 0));
                list.Add(R.Text("判定", Found ? "OK" : "NG"));
                return list;
            }
        }

        public Mat Execute(Mat srcMat, int[] v)
        {
            var sw = Stopwatch.StartNew();
            Found = false;
            Score = double.NaN;
            AngleDeg = 0;
            AnglesTried = 0;
            MmPerPixelUsed = 0;
            CenterPx = default;
            BestBox = default;

            if (srcMat == null || srcMat.Empty())
            {
                LastSummary = "没有输入图像";
                Automation.DetectionStore.Invalidate("定位算子：没有输入图像");
                ElapsedMs = sw.ElapsedMilliseconds;
                return new Mat();
            }

            Mat output = srcMat.Clone();
            if (TemplateMat == null || TemplateMat.Empty())
            {
                LastSummary = "定位算子还没有模板图：在右侧「导入模板图…」导入标准小图，或在原图上拉框后点「用图上选区当模板」";
                Automation.DetectionStore.Invalidate("定位算子：没有模板图");
                ElapsedMs = sw.ElapsedMilliseconds;
                return output;
            }

            // 取值走强类型层（P2）：10 个槽位换成命名字段。夹取由编解码按参数表 Min/Max 完成
            // （与原先的 Clamp 同源），老配方短数组缺的位按槽位默认值补齐——原来 Get(v,i,def)
            // 的第三个参数就是同一个默认值。"角度反了就互换"仍留在下面，那是业务规则。
            LocateParams pr = ParamCodec.FromValues<LocateParams>(this, v);
            int searchPct = pr.SearchPercent;
            int a0 = pr.AngleLow;
            int a1 = pr.AngleHigh;
            if (a1 < a0) (a0, a1) = (a1, a0);
            int step = pr.AngleStep;
            int minScorePct = pr.MinScore;
            bool subpix = pr.SubPixel != 0;
            int ds = pr.CoarseDownsample;
            int refine = pr.RefineRounds;
            int unit = pr.OutputUnit;
            int passPct = pr.PassPercent;

            Mat gray = ToGray(srcMat);
            Mat tplGray = ToGray(TemplateMat);

            // 纯色模板：CCoeffNormed 分母趋零会给"恒等于 1"的假高分，定位类算子尤其危险
            // （坐标看着像真的，其实是任意位置）。宁可报错让现场重框，也不给假坐标。
            if (MatchCore.IsBlankTemplate(tplGray, out double tplStd))
            {
                LastSummary = MatchCore.BlankTemplateText("定位算子", tplStd);
                Automation.DetectionStore.Invalidate("模板无纹理（纯色模板会给出假高分）");
                ElapsedMs = sw.ElapsedMilliseconds;
                gray.Dispose(); tplGray.Dispose();
                return output;
            }

            if (tplGray.Width >= gray.Width || tplGray.Height >= gray.Height)
            {
                LastSummary = string.Format("模板（{0}×{1}）不小于图像（{2}×{3}），无法定位",
                    tplGray.Width, tplGray.Height, gray.Width, gray.Height);
                // 明确不抛异常：界面显示原因即可（失败不吞成"没找到"，要能看出是参数问题）
                ElapsedMs = sw.ElapsedMilliseconds;
                gray.Dispose(); tplGray.Dispose();
                return output;
            }

            // 搜索窗口：以图像中心为准裁剪（生产上"已知大致位置"能大幅减少误配与耗时）
            int ww = Math.Min(gray.Width, Math.Max(tplGray.Width + 1, gray.Width * searchPct / 100));
            int wh = Math.Min(gray.Height, Math.Max(tplGray.Height + 1, gray.Height * searchPct / 100));
            int wx = Math.Max(0, (gray.Width - ww) / 2);
            int wy = Math.Max(0, (gray.Height - wh) / 2);
            using var win = new Mat(gray, new Rect(wx, wy, ww, wh));

            // ---------- 粗定位：降采样 + 多角度 ----------
            using Mat coarseImg = ds > 1 ? Resize(win, 1.0 / ds) : win.Clone();
            using Mat coarseTpl = ds > 1 ? Resize(tplGray, 1.0 / ds) : tplGray.Clone();
            if (coarseTpl.Width >= coarseImg.Width || coarseTpl.Height >= coarseImg.Height)
            {
                LastSummary = "降采样后模板不小于搜索窗口，请调小「粗定位降采样」或放大「搜索范围」";
                ElapsedMs = sw.ElapsedMilliseconds;
                gray.Dispose(); tplGray.Dispose();
                return output;
            }

            double bestScore = double.MinValue;
            int bestAngle = 0;
            Point bestLoc = default;
            bool timedOut = false;

            // 角度端点必须覆盖到：步长 3、范围 -20~20 时，若直接 ang += step 会停在 19，
            // 恰好"目标就在 +20°"的图会永远差 1° 定位不到（下限用 <= 判断时上限被漏掉）。
            var angles = new List<int>();
            for (int a = a0; a <= a1; a += step) angles.Add(a);
            if (angles.Count == 0 || angles[angles.Count - 1] != a1) angles.Add(a1);
            LastAngleTried = angles[angles.Count - 1];

            foreach (int ang in angles)
            {
                using Mat rot = RotateAboutCenter(coarseTpl, ang);
                using Mat res = new Mat();
                Cv2.MatchTemplate(coarseImg, rot, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point maxLoc);
                AnglesTried++;
                if (maxVal > bestScore)
                {
                    bestScore = maxVal;
                    bestAngle = ang;
                    bestLoc = maxLoc;
                }
                // 硬性保护：参数给得离谱（±180°/1°步长 + 大图）时不能把产线拖死
                if (sw.ElapsedMilliseconds > 8000) { timedOut = true; break; }
            }

            Score = bestScore;
            AngleDeg = bestAngle;
            int curAngle = bestAngle;
            int curStep = Math.Max(1, step);
            Point2d locFull = new(bestLoc.X * (double)ds, bestLoc.Y * (double)ds); // 粗定位映射回全分辨率（窗口内坐标）

            // ---------- 精定位：全分辨率 + 角度细搜 + 小窗位置搜索 ----------
            for (int round = 0; round <= refine && !timedOut; round++)
            {
                if (round > 0)
                {
                    curStep = Math.Max(1, curStep / 4);
                    if (curStep <= 0) break;
                }

                double bestRoundScore = double.MinValue;
                Point2d bestRoundLoc = locFull;
                int bestRoundAngle = curAngle;
                int from = round == 0 ? Math.Max(a0, curAngle - step / 2) : curAngle - Math.Max(1, curStep);
                int to = round == 0 ? Math.Min(a1, curAngle + step / 2) : curAngle + Math.Max(1, curStep);

                for (int ang = from; ang <= to; ang += curStep)
                {
                    using Mat rot = RotateAboutCenter(tplGray, ang);
                    if (rot.Width >= win.Width || rot.Height >= win.Height) continue;

                    // 位置只在粗定位结果附近找：±(ds*3) 像素，够覆盖降采样误差
                    int pad = Math.Max(4, ds * 3);
                    int rx = (int)Math.Round(locFull.X) - pad;
                    int ry = (int)Math.Round(locFull.Y) - pad;
                    int rw = Math.Min(win.Width - rx, rot.Width + pad * 2);
                    int rh = Math.Min(win.Height - ry, rot.Height + pad * 2);
                    if (rx < 0 || ry < 0 || rw <= rot.Width || rh <= rot.Height) continue;

                    using var sub = new Mat(win, new Rect(rx, ry, rw, rh));
                    using Mat res = new Mat();
                    Cv2.MatchTemplate(sub, rot, res, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point maxLoc);
                    double sx = maxLoc.X, sy = maxLoc.Y;
                    if (subpix) sx += SubPix(res, maxLoc.X, maxLoc.Y, true);
                    if (subpix) sy += SubPix(res, maxLoc.X, maxLoc.Y, false);

                    if (maxVal > bestRoundScore)
                    {
                        bestRoundScore = maxVal;
                        bestRoundLoc = new Point2d(rx + sx, ry + sy);
                        bestRoundAngle = ang;
                    }
                    if (sw.ElapsedMilliseconds > 8000) { timedOut = true; break; }
                }

                if (bestRoundScore > double.MinValue)
                {
                    Score = bestRoundScore;
                    locFull = bestRoundLoc;
                    curAngle = bestRoundAngle;
                    AngleDeg = bestRoundAngle;
                }
            }

            // 定位结果是"窗口内"坐标，加回窗口偏移得到原图坐标
            CenterPx = new Point2d(
                wx + locFull.X + tplGray.Width / 2.0,
                wy + locFull.Y + tplGray.Height / 2.0);
            BestBox = new Rect(
                (int)Math.Round(wx + locFull.X), (int)Math.Round(wy + locFull.Y),
                tplGray.Width, tplGray.Height);

            // ---------- 标定换算 ----------
            bool mmOut = false;
            if (unit == 1)
            {
                if (CalibrationStore.Has && CalibrationStore.MmPerPixel > 0)
                {
                    MmPerPixelUsed = CalibrationStore.MmPerPixel;
                    mmOut = true;
                }
            }

            Found = Score * 100.0 >= minScorePct && (passPct <= 0 || Score * 100.0 >= passPct);

            // 命中发布目标 / 未命中作废目标：定位算子是"给出基准坐标系"的那一环，
            // 下游「鼠标点击·目标来源=上次检测」取的就是这里。不发布等于这条链断了；
            // 不作废则下游会照这一轮更早某个节点留下的陈旧坐标点下去。
            if (Found)
            {
                Automation.DetectionStore.Publish(
                    new Point2f((float)CenterPx.X, (float)CenterPx.Y), Score, "定位算子", BestBox, 100);
            }
            else
            {
                Automation.DetectionStore.Invalidate(string.Format(
                    "定位算子 NG（分数 {0:F1}% < 最小分数 {1}%）", Score * 100.0, minScorePct));
            }

            // ---------- 标注 ----------
            Annotate(output, mmOut);

            if (timedOut)
                LastSummary = string.Format("定位超时（>8s，已尝试 {0} 个角度）：请收小角度范围/搜索范围或加大角度步长", AnglesTried);
            else if (!Found)
                LastSummary = string.Format("定位 NG：最高分 {0:F1}%（{1}°），阈值 {2}%。角度 {3}° 附近最像",
                    Score * 100.0, AngleDeg, minScorePct, AngleDeg);
            else
                LastSummary = string.Format("定位 OK：中心 ({0:F2}, {1:F2}){2}，角度 {3:F2}°，分数 {4:F1}%，{5} ms",
                    mmOut ? CenterPx.X * MmPerPixelUsed : CenterPx.X,
                    mmOut ? CenterPx.Y * MmPerPixelUsed : CenterPx.Y,
                    mmOut ? " mm" : " px",
                    AngleDeg, Score * 100.0, sw.ElapsedMilliseconds);

            ElapsedMs = sw.ElapsedMilliseconds;
            gray.Dispose();
            tplGray.Dispose();
            return output;
        }

        private void Annotate(Mat output, bool mm)
        {
            if (double.IsNaN(Score) || BestBox.Width <= 0) return;
            // 标注尺寸跟着图的大小走：64×64 的 chip 在视觉页会被放大十几倍显示，
            // 固定的 2px 框线 / ±14px 十字 / 0.5 字号放大后会把目标整个盖住（实机上就是一团绿）。
            double k = MatDraw.AnnotateScale(output);
            int lineW = Math.Max(1, (int)Math.Round(2 * k));
            int half = Math.Max(3, (int)Math.Round(14 * k));
            var color = Found ? new Scalar(0, 200, 0) : new Scalar(0, 140, 255);
            var c = new Point((int)Math.Round(CenterPx.X), (int)Math.Round(CenterPx.Y));
            Cv2.Rectangle(output, BestBox, color, lineW);
            Cv2.Line(output, new Point(c.X - half, c.Y), new Point(c.X + half, c.Y), color, Math.Max(1, lineW / 2));
            Cv2.Line(output, new Point(c.X, c.Y - half), new Point(c.X, c.Y + half), color, Math.Max(1, lineW / 2));

            // 角度指示：从中心沿当前姿态画一段，直观看出偏转方向对不对
            double rad = AngleDeg * Math.PI / 180.0;
            int len = Math.Max(4, (int)Math.Round(Math.Max(20, BestBox.Width / 2) * k));
            Cv2.Line(output,
                c,
                new Point((int)Math.Round(c.X + len * Math.Cos(rad)), (int)Math.Round(c.Y + len * Math.Sin(rad))),
                color, lineW);

            // 小图不刷文字：8px 是 GDI+ 字号的止损下限，64px 的图上仍会占掉 1/8 高并溢出图像边界被裁；
            // 坐标/角度/分数在算子链卡片和结果面板里都有，图上留框和十字更看得清
            if (!MatDraw.AnnotateLabelsAllowed(output)) return;
            string text = mm
                ? string.Format("({0:F2},{1:F2})mm {2:F2}deg", CenterPx.X * MmPerPixelUsed, CenterPx.Y * MmPerPixelUsed, AngleDeg)
                : string.Format("({0:F1},{1:F1})px {2:F2}deg", CenterPx.X, CenterPx.Y, AngleDeg);
            MatDraw.PutText(output, text, new Point(BestBox.X, Math.Max(14, BestBox.Y - 6)),
                HersheyFonts.HersheySimplex, 0.5, color, 1);
        }

        /// <summary>CONSTANT 边界：旋转后四周补模板边缘值，避免补 0 黑边把相关系数拉低</summary>
        private static Mat RotateAboutCenter(Mat src, double deg)
        {
            if (Math.Abs(deg) < 0.0001) return src.Clone();
            var center = new Point2f(src.Width / 2f, src.Height / 2f);
            using Mat m = Cv2.GetRotationMatrix2D(center, deg, 1.0);
            var dst = new Mat();
            Cv2.WarpAffine(src, dst, m, src.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            return dst;
        }

        private static Mat Resize(Mat src, double k)
        {
            var dst = new Mat();
            Cv2.Resize(src, dst, new Size(Math.Max(1, (int)Math.Round(src.Width * k)), Math.Max(1, (int)Math.Round(src.Height * k))),
                0, 0, InterpolationFlags.Area);
            return dst;
        }

        private static Mat ToGray(Mat src)
        {
            if (src.Channels() == 1) return src.Clone();
            var g = new Mat();
            Cv2.CvtColor(src, g, src.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            return g;
        }

        /// <summary>得分面的抛物线顶点：返回相对峰值的亚像素偏移，|偏移|>1 视为不可信退回 0</summary>
        private static double SubPix(Mat res, int x, int y, bool alongX)
        {
            int ax = alongX ? x - 1 : x;
            int ay = alongX ? y : y - 1;
            int bx = alongX ? x + 1 : x;
            int by = alongX ? y : y + 1;
            if (ax < 0 || ay < 0 || bx >= res.Cols || by >= res.Rows) return 0;

            double left = res.At<float>(ay, ax);
            double center = res.At<float>(y, x);
            double right = res.At<float>(by, bx);
            double d = left - 2 * center + right;
            if (Math.Abs(d) < 1e-9) return 0;
            double off = 0.5 * (left - right) / d;
            return Math.Abs(off) > 1 ? 0 : off;
        }
    }
}
