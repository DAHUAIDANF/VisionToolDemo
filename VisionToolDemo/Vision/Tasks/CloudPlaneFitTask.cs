using System;
using System.Collections.Generic;
using OpenCvSharp;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 点云平面拟合：对 XYZ 坐标图（来自「深度转点云」）拟合平面，输出平面度、倾角、
    /// 中心高度与内点比。现场对应的是 GD&amp;T 的"平面度"和"台阶高度"这类只有 3D 才量的量。
    /// </summary>
    public class CloudPlaneFitTask : VisionTaskBase, IResultReporter, IStructuredResult
    {
        public override string TaskName => "点云平面拟合";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "采样步长", Min = 1, Max = 32, DefaultValue = 4,
                DisplayFormat = "步长:{0}", Group = "拟合",
                Tip = "每隔几个像素取一个点。3D 相机一帧几十万点，全量做 RANSAC 会卡住节拍；\n" +
                      "步长 4 通常只剩 3~5 万个点，精度几乎不变（平面是低频量）。" },
            new TaskParamDesc { ParamName = "离群容差(µm)", Min = 1, Max = 50000, DefaultValue = 500,
                DisplayFormat = "容差:{0}µm", Group = "拟合",
                Tip = "判断「一个点是否属于这个平面」的距离阈值。\n" +
                      "设小了：内点比骤降，平面度被飞点带偏；设大了：真翘曲被当成噪声吞掉。\n" +
                      "一般取「预期平面度的 2~5 倍」。" },
            new TaskParamDesc { ParamName = "迭代次数", Min = 5, Max = 500, DefaultValue = 120,
                DisplayFormat = "迭代:{0}", Group = "拟合",
                Tip = "RANSAC 抽样次数。内点占比 30% 以上时，120 次几乎必然抽到全内点的一组。" },
            new TaskParamDesc { ParamName = "最少内点比(%)", Min = 1, Max = 100, DefaultValue = 30,
                DisplayFormat = "内点≥{0}%", Group = "拟合",
                Tip = "内点占比低于此值判为「没找到平面」（例如拍到了两个高低差很大的面）。\n" +
                      "这种情况下不给可用平面度，避免把「两个面」的落差当成平面度报出来。" },
            new TaskParamDesc { ParamName = "平面度上限(µm)", Min = 0, Max = 100000, DefaultValue = 0,
                DisplayFormat = "上限:{0}µm", Group = "判定",
                Tip = "平面度判定上限。0 = 只测量不判定（默认，向后兼容）。" },
        };

        public IReadOnlyList<ResultItem> LastResultItems { get; private set; } = Array.Empty<ResultItem>();

        public PlaneFit Plane { get; private set; }

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            Plane = null;
            LastResultItems = Array.Empty<ResultItem>();
            if (srcMat == null || srcMat.Type() != MatType.CV_32FC3)
            {
                SetSummary(TaskName + ": 跳过 —— 输入不是 CV_32FC3 坐标图（先接「深度转点云」）");
                LastResultItems = new[] { R.Text("状态", "输入不是点云（需要 CV_32FC3 坐标图）") };
                return srcMat?.Clone() ?? new Mat();
            }

            int step = p.Length > 0 ? Math.Clamp(p[0], 1, 32) : 4;
            double tol = (p.Length > 1 ? Math.Clamp(p[1], 1, 50000) : 500) / 1000.0;
            int iters = p.Length > 2 ? Math.Clamp(p[2], 5, 500) : 120;
            double minInlierPct = p.Length > 3 ? Math.Clamp(p[3], 1, 100) : 30;
            double limitUm = p.Length > 4 ? Math.Max(0, p[4]) : 0;

            var pts = Geometry3D.CollectPoints(srcMat, step, out int invalid);
            if (pts.Count < 3)
            {
                SetSummary(string.Format("{0}: 失败 —— 有效点不足（{1} 点，无效 {2}）", TaskName, pts.Count, invalid));
                LastResultItems = new[] { R.Text("状态", "有效点不足 3 个") };
                return srcMat.Clone();
            }

            var fit = Geometry3D.FitPlane(pts, tol, iters);
            Plane = fit;
            bool enough = fit.InlierCount >= 3 && fit.InlierRatio * 100 >= minInlierPct;
            double flatUm = fit.Flatness * 1000;
            bool hasLimit = limitUm > 0;
            bool ok = enough && (!hasLimit || flatUm <= limitUm);

            SetSummary(string.Format("{0}: {1} —— {2} 点，平面度 {3:F1}µm，倾角 {4:F2}°，内点 {5:F0}%{6}",
                TaskName, enough ? (hasLimit ? (ok ? "OK" : "NG") : "完成") : "未找到稳定平面",
                pts.Count, flatUm, fit.TiltDeg, fit.InlierRatio * 100,
                hasLimit ? string.Format("（上限 {0:F0}µm）", limitUm) : "，未设上限不判"));

            var items = new List<ResultItem>(12)
            {
                R.Int("有效点", pts.Count, "点"),
                R.Int("内点", fit.InlierCount, "点"),
                R.Num("内点比", fit.InlierRatio * 100, "%", 1),
                R.Text("法向", string.Format("{0:F4}, {1:F4}, {2:F4}", fit.Nx, fit.Ny, fit.Nz)),
                R.Num("倾角", fit.TiltDeg, "°", 3),
                R.Num("中心高度", fit.CentroidZ, "mm", 4),
                R.Num("残差均方根", fit.Rms * 1000, "µm", 1),
            };
            if (enough)
            {
                items.Add(hasLimit
                    ? R.NumMax("平面度", flatUm, limitUm, "µm", 1, ok ? ResultState.Ok : ResultState.Ng)
                    : R.Num("平面度", flatUm, "µm", 1));
                items.Add(hasLimit ? R.Flag("判定", ok) : R.Text("判定", "—（未设平面度上限，不判）"));
            }
            else
            {
                // 没找到稳定平面时给"—"而不是数字：把两面的落差报成平面度，现场会去磨一个本来合格的工件
                items.Add(R.Text("平面度", "—（内点比不足，未形成单一平面）"));
                items.Add(R.Text("判定", "—（未形成单一平面，不判）"));
            }
            items.Add(R.Text("说明", LastSummary));
            LastResultItems = items;
            return srcMat.Clone();
        }
    }
}
