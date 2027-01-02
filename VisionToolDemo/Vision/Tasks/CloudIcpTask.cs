using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Production;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 点云配准（ICP）：把本轮点云对齐到"参考点云"，输出位姿偏差。
    ///
    /// 现场用途：同一工位换批次、相机被碰过、夹具换了一套之后，原来示教的坐标全偏了。
    /// 传统做法是重新示教（要停线）；用参考点云配准一次，直接得到"偏了多少、转了多少"，
    /// 后面的检测/抓取按这个变换补偿即可。
    ///
    /// 参考点云的来源有两种，都在这个算子里：先跑一次「保存参考」，之后每轮「配准到参考」。
    /// 节点字符串槽 0 = 参考文件名（不含扩展名，默认「参考点云」）。
    /// </summary>
    public class CloudIcpTask : VisionTaskBase, IResultReporter, IStructuredResult, Automation.IStringParamTask
    {
        public override string TaskName => "点云配准ICP";

        /// <summary>节点属性里的文本：参考点云文件名（不含扩展名）</summary>
        public string NodeText { get; set; } = "";

        /// <summary>未使用（接口要求）</summary>
        public string NodeKey { get; set; } = "";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "动作 0配准到参考1保存参考", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "动作:{0}", Group = "配准",
                Tip = "0 = 把本轮点云配准到参考点云（输出偏差）；\n" +
                      "1 = 把本轮点云存成参考点云（首次或换工装后做一次）。" },
            new TaskParamDesc { ParamName = "采样步长", Min = 1, Max = 32, DefaultValue = 4,
                DisplayFormat = "步长:{0}", Group = "配准",
                Tip = "每隔几个像素取一个点；ICP 内部再抽稀到 800 点做最近邻，步长只影响取点阶段耗时。" },
            new TaskParamDesc { ParamName = "最大迭代", Min = 5, Max = 200, DefaultValue = 30,
                DisplayFormat = "迭代≤{0}", Group = "配准",
                Tip = "ICP 最大迭代次数。正常 5~10 次就收敛；一直跑满说明初值偏差太大或点云不像。" },
            new TaskParamDesc { ParamName = "收敛容差(µm)", Min = 1, Max = 1000, DefaultValue = 20,
                DisplayFormat = "收敛:{0}µm", Group = "配准",
                Tip = "相邻两次迭代的残差变化小于此值即视为收敛。" },
            new TaskParamDesc { ParamName = "残差上限(µm)", Min = 0, Max = 10000, DefaultValue = 0,
                DisplayFormat = "上限:{0}µm", Group = "判定",
                Tip = "配准残差均方根的判定上限。0 = 不判定。\n" +
                      "残差大说明两片点云对不上（不是同一工件/遮挡严重），此时输出的位姿不能拿去补偿。" },
        };

        public IReadOnlyList<ResultItem> LastResultItems { get; private set; } = Array.Empty<ResultItem>();

        public IcpFit LastIcp { get; private set; }

        /// <summary>参考点云目录（程序目录下的「参考点云」）</summary>
        public static string RefDir => Path.Combine(AppContext.BaseDirectory, "参考点云");

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            LastIcp = null;
            LastResultItems = Array.Empty<ResultItem>();
            if (srcMat == null || srcMat.Type() != MatType.CV_32FC3)
            {
                SetSummary(TaskName + ": 跳过 —— 输入不是 CV_32FC3 坐标图（先接「深度转点云」）");
                LastResultItems = new[] { R.Text("状态", "输入不是点云（需要 CV_32FC3 坐标图）") };
                return srcMat?.Clone() ?? new Mat();
            }

            bool saveMode = p.Length > 0 && p[0] == 1;
            int step = p.Length > 1 ? Math.Clamp(p[1], 1, 32) : 4;
            int maxIter = p.Length > 2 ? Math.Clamp(p[2], 5, 200) : 30;
            double tolMm = (p.Length > 3 ? Math.Clamp(p[3], 1, 1000) : 20) / 1000.0;
            double limitUm = p.Length > 4 ? Math.Max(0, p[4]) : 0;

            string name = (NodeText ?? "").Trim();
            if (name.Length == 0) name = "参考点云";
            foreach (char bad in Path.GetInvalidFileNameChars())
                name = name.Replace(bad, '_');
            if (name.Length == 0) name = "参考点云";

            var pts = Geometry3D.CollectPoints(srcMat, step, out int invalid);
            if (pts.Count < 10)
            {
                SetSummary(string.Format("{0}: 失败 —— 有效点不足（{1} 点）", TaskName, pts.Count));
                LastResultItems = new[] { R.Text("状态", "有效点不足 10 个") };
                return srcMat.Clone();
            }

            if (saveMode)
            {
                string path = Path.Combine(RefDir, name + ".csv");
                try
                {
                    Directory.CreateDirectory(RefDir);
                    var sb = new StringBuilder(pts.Count * 24);
                    sb.AppendLine("# VisionToolDemo 参考点云（x,y,z 单位 mm）");
                    sb.AppendLine("# 保存时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    sb.AppendLine("# 点数：" + pts.Count);
                    foreach (var q in pts)
                        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0:F4},{1:F4},{2:F4}", q.X, q.Y, q.Z));
                    SafeFile.WriteAllText(path, sb.ToString());
                    AuditLog.Write(TaskName + "保存参考点云", path + " / " + pts.Count + " 点");
                    SetSummary(string.Format("{0}: 已保存参考点云 —— {1} 点 → {2}", TaskName, pts.Count, path));
                    LastResultItems = new[]
                    {
                        R.Text("动作", "保存参考"),
                        R.Int("点数", pts.Count, "点"),
                        R.Text("文件", path),
                        R.Text("判定", "—（保存参考不判定）"),
                        R.Text("说明", "后续把「动作」改成 0配准到参考，即可每轮输出位姿偏差"),
                    };
                }
                catch (Exception ex)
                {
                    AppLog.Warn(TaskName + " 保存参考点云失败：" + path, ex);
                    SetSummary(TaskName + ": 保存失败 —— " + ex.Message);
                    LastResultItems = new[] { R.Text("状态", "保存失败：" + ex.Message) };
                }
                return srcMat.Clone();
            }

            // 配准：读参考点云
            string refPath = Path.Combine(RefDir, name + ".csv");
            var reference = LoadCloud(refPath, out string loadErr);
            if (reference.Count < 10)
            {
                SetSummary(string.Format("{0}: 失败 —— 找不到可用的参考点云（{1}）{2}",
                    TaskName, refPath, loadErr.Length > 0 ? "：" + loadErr : ""));
                LastResultItems = new[]
                {
                    R.Text("动作", "配准到参考"),
                    R.Text("参考文件", refPath),
                    R.Text("判定", "—（没有参考点云，先跑一次「保存参考」）"),
                };
                return srcMat.Clone();
            }

            var fit = Geometry3D.Icp(pts, reference, maxIter, tolMm);
            LastIcp = fit;
            if (!fit.Ok)
            {
                SetSummary(TaskName + ": 失败 —— " + fit.Error);
                LastResultItems = new[] { R.Text("状态", "配准失败：" + fit.Error) };
                return srcMat.Clone();
            }

            double rmsUm = fit.Rms * 1000;
            bool hasLimit = limitUm > 0;
            bool ok = !hasLimit || rmsUm <= limitUm;
            double shift = Math.Sqrt(fit.Tx * fit.Tx + fit.Ty * fit.Ty + fit.Tz * fit.Tz);

            SetSummary(string.Format("{0}: {1} —— 偏移 X{2:F3} Y{3:F4} 高处{4:F3}mm，绕Z {5:F3}°，残差 {6:F1}µm，{7} 次{8}",
                TaskName, hasLimit ? (ok ? "OK" : "NG") : "完成",
                fit.Tx, fit.Ty, fit.Tz, fit.Rz, rmsUm, fit.Iterations,
                fit.Converged ? "（已收敛）" : "（未收敛）"));

            var items = new List<ResultItem>(14)
            {
                R.Text("动作", "配准到参考"),
                R.Text("参考文件", refPath),
                R.Int("源点数", pts.Count, "点"),
                R.Int("参考点数", reference.Count, "点"),
                R.Num("位移X", fit.Tx, "mm", 4),
                R.Num("位移Y", fit.Ty, "mm", 4),
                R.Num("位移Z", fit.Tz, "mm", 4),
                R.Num("总位移", shift, "mm", 4),
                R.Num("绕X旋转", fit.Rx, "°", 3),
                R.Num("绕Y旋转", fit.Ry, "°", 3),
                R.Num("绕Z旋转", fit.Rz, "°", 3),
            };
            if (hasLimit)
                items.Add(R.NumMax("残差均方根", rmsUm, limitUm, "µm", 1, ok ? ResultState.Ok : ResultState.Ng));
            else
                items.Add(R.Num("残差均方根", rmsUm, "µm", 1));
            items.Add(R.Int("迭代次数", fit.Iterations, "次"));
            items.Add(R.Text("收敛", fit.Converged ? "是" : "否（残差仍在变化，位姿仅供排查）"));
            items.Add(hasLimit ? R.Flag("判定", ok) : R.Text("判定", "—（未设残差上限，不判）"));
            items.Add(R.Text("变换矩阵", string.Format(CultureInfo.InvariantCulture,
                "[{0:F5} {1:F5} {2:F5} {3:F3}; {4:F5} {5:F5} {6:F5} {7:F3}; {8:F5} {9:F5} {10:F5} {11:F3}]",
                fit.Matrix[0], fit.Matrix[1], fit.Matrix[2], fit.Matrix[3],
                fit.Matrix[4], fit.Matrix[5], fit.Matrix[6], fit.Matrix[7],
                fit.Matrix[8], fit.Matrix[9], fit.Matrix[10], fit.Matrix[11])));
            items.Add(R.Text("说明", LastSummary));
            LastResultItems = items;
            return srcMat.Clone();
        }

        private static List<Pt3> LoadCloud(string path, out string error)
        {
            error = "";
            var list = new List<Pt3>();
            if (!File.Exists(path)) { error = "文件不存在"; return list; }
            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    string t = line.Trim();
                    if (t.Length == 0 || t[0] == '#') continue;
                    var parts = t.Split(new[] { ',', ' ', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 3) { error = "第 " + (list.Count + 1) + " 个数据行格式不对（要 x,y,z）"; continue; }
                    if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                        || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                        || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                    { error = "参考点云里有非数字行：" + t; continue; }
                    list.Add(new Pt3(x, y, z));
                }
            }
            catch (Exception ex)
            {
                error = "读取失败：" + ex.Message;
            }
            return list;
        }
    }
}
