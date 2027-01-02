using System;
using System.Collections.Generic;
using OpenCvSharp;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 点云球/柱拟合：球（孔、球头、销钉端头）或圆柱（轴、孔壁、销）的直径与轴线。
    /// 2D 图像只能量"投影直径"，件倾斜时投影变短；3D 拟合给的是真实直径与轴方向。
    /// </summary>
    public class CloudFitTask : VisionTaskBase, IResultReporter, IStructuredResult
    {
        public override string TaskName => "点云球柱拟合";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "拟合类型 0球1圆柱", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "类型:{0}", Group = "拟合",
                Tip = "0 = 球（孔、球头），最少 4 点；1 = 圆柱（轴、销、孔壁），最少 8 点且需要能看出「圆柱长度方向」。" },
            new TaskParamDesc { ParamName = "采样步长", Min = 1, Max = 32, DefaultValue = 4,
                DisplayFormat = "步长:{0}", Group = "拟合",
                Tip = "每隔几个像素取一个点，降低计算量。" },
            new TaskParamDesc { ParamName = "直径公差(µm)", Min = 0, Max = 100000, DefaultValue = 0,
                DisplayFormat = "公差:±{0}µm", Group = "判定",
                Tip = "直径相对**标称直径**的允许偏差（双向）。0 = 不判定（默认）。\n" +
                      "标称直径填在下面的「标称直径」参数里。" },
            new TaskParamDesc { ParamName = "标称直径(mm×100)", Min = 0, Max = 100000, DefaultValue = 0,
                DisplayFormat = "标称:{0}/100mm", Group = "判定",
                Tip = "标称直径 ×100（整数参数只能填整数，0.01mm 分辨率够用）。\n" +
                      "例如标称 12.50mm 填 1250。填 0 表示不比较（只测不判）。" },
        };

        public IReadOnlyList<ResultItem> LastResultItems { get; private set; } = Array.Empty<ResultItem>();

        public SphereFit Sphere { get; private set; }

        public CylinderFit Cylinder { get; private set; }

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            Sphere = null; Cylinder = null;
            LastResultItems = Array.Empty<ResultItem>();
            if (srcMat == null || srcMat.Type() != MatType.CV_32FC3)
            {
                SetSummary(TaskName + ": 跳过 —— 输入不是 CV_32FC3 坐标图（先接「深度转点云」）");
                LastResultItems = new[] { R.Text("状态", "输入不是点云（需要 CV_32FC3 坐标图）") };
                return srcMat?.Clone() ?? new Mat();
            }

            bool cylinder = p.Length > 0 && p[0] == 1;
            int step = p.Length > 1 ? Math.Clamp(p[1], 1, 32) : 4;
            double tolUm = p.Length > 2 ? Math.Max(0, p[2]) : 0;
            double nominalMm = p.Length > 3 ? Math.Max(0, p[3]) / 100.0 : 0;

            var pts = Geometry3D.CollectPoints(srcMat, step, out int invalid);
            var items = new List<ResultItem>
            {
                R.Int("有效点", pts.Count, "点"),
                R.Int("无效点", invalid, "点"),
            };

            double diameterMm, rms, inlierPct;
            string kind = cylinder ? "圆柱" : "球";
            if (cylinder)
            {
                var f = Geometry3D.FitCylinder(pts);
                Cylinder = f;
                if (!f.Ok)
                {
                    SetSummary(TaskName + ": 失败 —— " + f.Error);
                    items.Add(R.Text("结果", "—（" + f.Error + "）"));
                    LastResultItems = items;
                    return srcMat.Clone();
                }
                diameterMm = f.Diameter; rms = f.Rms;
                inlierPct = f.TotalCount > 0 ? (double)f.InlierCount / f.TotalCount * 100 : 0;
                items.Add(R.Text("轴线", string.Format("{0:F3},{1:F3},{2:F3}", f.Ax, f.Ay, f.Az)));
                items.Add(R.Num("轴上点横坐标", f.Px, "mm", 3));
                items.Add(R.Num("轴上点纵坐标", f.Py, "mm", 3));
                items.Add(R.Num("轴上点高度", f.Pz, "mm", 3));
            }
            else
            {
                var f = Geometry3D.FitSphere(pts);
                Sphere = f;
                if (!f.Ok)
                {
                    SetSummary(TaskName + ": 失败 —— " + f.Error);
                    items.Add(R.Text("结果", "—（" + f.Error + "）"));
                    LastResultItems = items;
                    return srcMat.Clone();
                }
                diameterMm = f.Diameter; rms = f.Rms;
                inlierPct = f.TotalCount > 0 ? (double)f.InlierCount / f.TotalCount * 100 : 0;
                items.Add(R.Num("球心横坐标", f.Cx, "mm", 3));
                items.Add(R.Num("球心纵坐标", f.Cy, "mm", 3));
                items.Add(R.Num("球心高度", f.Cz, "mm", 3));
            }

            items.Add(R.Num("内点比", inlierPct, "%", 1));
            items.Add(R.Num("残差均方根", rms * 1000, "µm", 1));

            bool hasTol = tolUm > 0 && nominalMm > 0;
            bool ok = true;
            if (hasTol)
            {
                double devUm = (diameterMm - nominalMm) * 1000;
                ok = Math.Abs(devUm) <= tolUm;
                items.Add(R.Num("直径偏差", devUm, "µm", 1, ok ? ResultState.Ok : ResultState.Ng));
                // 直径按**双向公差带**给（标称±公差），余量取两侧较小的那个 —— 单向写上限会把超小径放过去
                double lo = nominalMm - tolUm / 1000.0, hi = nominalMm + tolUm / 1000.0;
                items.Add(R.NumBand("直径", diameterMm, lo, hi, "mm", 3, ok ? ResultState.Ok : ResultState.Ng));
                items.Add(R.Flag("判定", ok));
            }
            else
            {
                items.Add(R.Num("直径", diameterMm, "mm", 3));
                items.Add(R.Text("判定", "—（未设标称直径与公差，不判）"));
            }

            SetSummary(string.Format("{0}: {1} —— {2} {3:F3}mm（内点 {4:F0}%，残差 {5:F1}µm）{6}",
                TaskName, hasTol ? (ok ? "OK" : "NG") : "完成", kind, diameterMm, inlierPct, rms * 1000,
                hasTol ? string.Format("，标称 {0:F2}mm ±{1:F0}µm", nominalMm, tolUm) : "，未设公差"));
            items.Add(R.Text("说明", LastSummary));
            LastResultItems = items;
            return srcMat.Clone();
        }
    }
}
