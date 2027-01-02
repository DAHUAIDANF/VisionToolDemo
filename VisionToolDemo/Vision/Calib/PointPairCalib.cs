using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace VisionToolDemo.Vision.Calib
{
    /// <summary>
    /// 一组"像素点 ↔ 机械点"标定点对（示教表的一行）。
    ///
    /// 为什么点对要落在文件里而不是参数数组里：九点标定一次要 18 个数字，
    /// 参数数组是 int[]（参数面板一行一个滑条），塞不进去也没法复用；
    /// 现场的实际做法本来就是"示教 9 个位置 → 存一张表 → 换产品直接换表"。
    /// </summary>
    public struct CalibPair
    {
        /// <summary>图像像素 X（浮点：亚像素定位结果直接可用）</summary>
        public double PxX;
        /// <summary>图像像素 Y</summary>
        public double PxY;
        /// <summary>机械坐标 X（mm）</summary>
        public double RobX;
        /// <summary>机械坐标 Y（mm）</summary>
        public double RobY;

        public CalibPair(double pxX, double pxY, double robX, double robY)
        {
            PxX = pxX;
            PxY = pxY;
            RobX = robX;
            RobY = robY;
        }
    }

    /// <summary>
    /// 2D 仿射：机械 = A·px + B·py + C / D·px + E·py + F。
    /// 6 个参数能同时表达"平移 + 旋转 + XY 独立缩放 + 斜切"，也就是相机装歪、
    /// 镜头非方像素、图像 X/Y 方向不等比这几种现场常见情况。
    /// </summary>
    public sealed class Affine2D
    {
        public double A { get; set; } = 1;
        public double B { get; set; }
        public double C { get; set; }
        public double D { get; set; }
        public double E { get; set; } = 1;
        public double F { get; set; }

        public double ApplyX(double px, double py) => A * px + B * py + C;
        public double ApplyY(double px, double py) => D * px + E * py + F;

        /// <summary>一次算出机械 X/Y（下游每帧都要用，避免两次调用重复求值）</summary>
        public void Transform(double px, double py, out double robX, out double robY)
        {
            robX = A * px + B * py + C;
            robY = D * px + E * py + F;
        }

        /// <summary>反向：机械 → 像素（把机械手上的目标点位标回图上，让"要抓哪里"看得见）</summary>
        public bool TryInverse(double robX, double robY, out double px, out double py)
        {
            double det = Determinant;
            if (!double.IsFinite(det) || Math.Abs(det) < 1e-12) { px = py = 0; return false; }
            double dx = robX - C, dy = robY - F;
            px = (E * dx - B * dy) / det;
            py = (-D * dx + A * dy) / det;
            return true;
        }

        /// <summary>行列式。负 = 图像与机械坐标系手性相反（相机倒装 / 镜像看镜）。</summary>
        public double Determinant => A * E - B * D;

        /// <summary>像素→机械时 X 方向的等效比例（mm/px）</summary>
        public double ScaleX => Math.Sqrt(A * A + D * D);

        /// <summary>像素→机械时 Y 方向的等效比例（mm/px）</summary>
        public double ScaleY => Math.Sqrt(B * B + E * E);

        /// <summary>图像 X 轴在机械坐标系里的方向角（度，逆时针为正）</summary>
        public double RotationDeg => Math.Atan2(D, A) * 180.0 / Math.PI;

        public double[] ToArray() => new[] { A, B, C, D, E, F };

        public static Affine2D FromArray(double[] m) =>
            m == null || m.Length < 6 ? new Affine2D() : new Affine2D { A = m[0], B = m[1], C = m[2], D = m[3], E = m[4], F = m[5] };

        public JObject ToJson(string kind) => new JObject
        {
            ["format"] = "vision-affine2d-v1",
            ["kind"] = kind,                 // "nine-point" / "hand-eye"
            ["a"] = A, ["b"] = B, ["c"] = C, ["d"] = D, ["e"] = E, ["f"] = F,
            ["scaleX"] = ScaleX, ["scaleY"] = ScaleY, ["rotationDeg"] = RotationDeg,
            ["mirrored"] = Determinant < 0,
        };

        public override string ToString() => string.Format(CultureInfo.InvariantCulture,
            "[{0:F6} {1:F6} {2:F4}; {3:F6} {4:F6} {5:F4}]", A, B, C, D, E, F);
    }

    /// <summary>标定求解结果（含残差与诊断，供算子写结果面板）。</summary>
    public sealed class CalibSolution
    {
        public Affine2D Transform { get; set; } = new();
        public int PointCount { get; set; }
        /// <summary>残差均方根（mm）</summary>
        public double RmsError { get; set; } = double.NaN;
        /// <summary>最大单点残差（mm）</summary>
        public double MaxError { get; set; } = double.NaN;
        /// <summary>每个点的残差（mm），下标与入参点对一致</summary>
        public double[] Errors { get; set; } = Array.Empty<double>();
        /// <summary>求解是否成功；失败原因在 <see cref="Error"/></summary>
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
    }

    /// <summary>
    /// "像素 ↔ 机械坐标"标定的全部数学，纯函数、不碰界面与硬件（可单测）。
    ///
    /// 两种模型，别混用：
    ///   · <see cref="SolveAffine"/>（6 参数）：允许 XY 不等比、允许斜切 —— 相机装歪、
    ///     镜头非方像素、图像存过一次"缩放+贴图"之后都能对上。九点标定用它。
    ///   · <see cref="SolveRigid"/>（4 参数：旋转 + 平移 + 单一尺度）：物理上"相机相对机械
    ///     只可能转个角度"，多出来的自由度只会去拟合噪声，抓取位置反而更飘。手眼标定用它。
    ///
    /// 全部用最小二乘闭式解，不迭代、不随机，同一张示教表算两次结果逐位相同
    /// （生产要求"同一张图重复运行结果一致"，标定也一样）。
    /// </summary>
    public static class PointPairCalib
    {
        /// <summary>点对文件头部注释（写出来方便现场用记事本看懂）</summary>
        public const string FileHelp =
            "# 每行一组：像素X,像素Y,机械X,机械Y   （分隔符可用逗号/制表符/空格；# 开头为注释）\n" +
            "# 九点标定建议 9 组，覆盖视野四角+中心；手眼标定至少 3 组且不要共线\n";

        /// <summary>
        /// 读点对文件。任一行解析失败都整体失败并给出**行号**——
        /// 现场最常见的错是"复制时少了一列"，只报"格式错误"等于让人逐行数。
        /// </summary>
        public static bool TryReadFile(string path, out List<CalibPair> pairs, out string error)
        {
            pairs = new List<CalibPair>();
            error = "";
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "没有指定点对文件";
                return false;
            }
            if (!File.Exists(path))
            {
                error = "点对文件不存在：" + path;
                return false;
            }

            string[] lines;
            try { lines = File.ReadAllLines(path, Encoding.UTF8); }
            catch (Exception ex)
            {
                error = "读点对文件失败：" + ex.Message;
                return false;
            }

            for (int i = 0; i < lines.Length; i++)
            {
                string raw = (lines[i] ?? "").Trim();
                if (raw.Length == 0) continue;
                if (raw.StartsWith("#") || raw.StartsWith("//")) continue;

                var parts = raw.Split(new[] { ',', '\t', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4)
                {
                    error = string.Format("第 {0} 行只有 {1} 列，至少需要 4 列（像素X,像素Y,机械X,机械Y）", i + 1, parts.Length);
                    return false;
                }
                if (!TryNum(parts[0], out double px) || !TryNum(parts[1], out double py)
                    || !TryNum(parts[2], out double rx) || !TryNum(parts[3], out double ry))
                {
                    error = string.Format("第 {0} 行的数字解析不出来：{1}", i + 1, raw);
                    return false;
                }
                pairs.Add(new CalibPair(px, py, rx, ry));
            }

            if (pairs.Count < 3)
            {
                error = string.Format("有效点对只有 {0} 组，至少 3 组才能解出变换（建议 9 组，覆盖视野四角+中心）", pairs.Count);
                return false;
            }
            return true;
        }

        private static bool TryNum(string s, out double v) =>
            double.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        /// <summary>
        /// 6 参数仿射最小二乘（九点标定）。
        /// 解法：两组互相独立的 3 元正规方程（X 一组、Y 一组），高斯消元。
        /// 点共线/重合时矩阵奇异 → 返回失败原因，不返回一个"看着能算但完全错"的矩阵。
        /// </summary>
        public static CalibSolution SolveAffine(IReadOnlyList<CalibPair> pairs)
        {
            var sol = new CalibSolution();
            if (pairs == null || pairs.Count < 3)
            {
                sol.Error = "点对少于 3 组，解不出仿射变换";
                return sol;
            }

            // 正规方程：M = [Σpx² Σpxpy Σpx; Σpxpy Σpy² Σpy; Σpx Σpy n]，对 X/Y 共用同一 M
            int n = pairs.Count;
            double sxx = 0, sxy = 0, sx = 0, syy = 0, sy = 0;
            double sxr = 0, syr = 0, sr = 0;     // r = 机械X
            double sxs = 0, sys = 0, ss = 0;     // s = 机械Y
            foreach (var p in pairs)
            {
                sxx += p.PxX * p.PxX;
                sxy += p.PxX * p.PxY;
                sx += p.PxX;
                syy += p.PxY * p.PxY;
                sy += p.PxY;
                double r = p.RobX, s = p.RobY;
                sxr += p.PxX * r; syr += p.PxY * r; sr += r;
                sxs += p.PxX * s; sys += p.PxY * s; ss += s;
            }

            double[,] m =
            {
                { sxx, sxy, sx },
                { sxy, syy, sy },
                { sx,  sy,  n  },
            };

            if (!GaussSolve(m, new[] { sxr, syr, sr }, out double[] cx))
            {
                sol.Error = "点对退化（全部重合或共线），无法求解：请让 9 个点分散覆盖视野，别排成一条线";
                return sol;
            }
            if (!GaussSolve(m, new[] { sxs, sys, ss }, out double[] cy))
            {
                sol.Error = "点对退化（全部重合或共线），无法求解：请让 9 个点分散覆盖视野，别排成一条线";
                return sol;
            }

            sol.Transform = new Affine2D { A = cx[0], B = cx[1], C = cx[2], D = cy[0], E = cy[1], F = cy[2] };
            FillResiduals(sol, pairs);
            sol.Ok = true;
            return sol;
        }

        /// <summary>
        /// 4 参数刚体（旋转 + 平移 + 单一尺度）最小二乘闭式解（手眼标定）。
        /// 2D Procrustes：θ = atan2(Σ cross, Σ dot)，s = |Σ| / Σ|x-质心|²，t = ybar - s·R·xbar。
        /// </summary>
        public static CalibSolution SolveRigid(IReadOnlyList<CalibPair> pairs)
        {
            var sol = new CalibSolution();
            if (pairs == null || pairs.Count < 3)
            {
                sol.Error = "点对少于 3 组，解不出刚体变换";
                return sol;
            }

            double mx = 0, my = 0, mr = 0, ms = 0;
            foreach (var p in pairs) { mx += p.PxX; my += p.PxY; mr += p.RobX; ms += p.RobY; }
            int n = pairs.Count;
            mx /= n; my /= n; mr /= n; ms /= n;

            double dot = 0, cross = 0, var = 0;
            foreach (var p in pairs)
            {
                double x = p.PxX - mx, y = p.PxY - my;
                double r = p.RobX - mr, s = p.RobY - ms;
                dot += x * r + y * s;         // Σ x·y （点积）
                cross += x * s - y * r;       // Σ cross
                var += x * x + y * y;
            }
            if (var <= 1e-12)
            {
                sol.Error = "点对在图像里全重合，无法求解：请让标定点分散开";
                return sol;
            }

            double theta = Math.Atan2(cross, dot);
            double scale = Math.Sqrt(dot * dot + cross * cross) / var;
            double cos = Math.Cos(theta), sin = Math.Sin(theta);

            // 机械 = scale · R(θ) · 像素 + t ，写成 2x3 仿射形式统一输出
            double a = scale * cos, b = -scale * sin;
            double d = scale * sin, e = scale * cos;
            double c = mr - (a * mx + b * my);
            double f = ms - (d * mx + e * my);

            sol.Transform = new Affine2D { A = a, B = b, C = c, D = d, E = e, F = f };
            FillResiduals(sol, pairs);
            sol.Ok = true;
            return sol;
        }

        /// <summary>按变换算每个点的残差（mm），同时给出均方根与最大值</summary>
        public static void FillResiduals(CalibSolution sol, IReadOnlyList<CalibPair> pairs)
        {
            if (sol?.Transform == null || pairs == null) return;
            var errs = new double[pairs.Count];
            double sum2 = 0, max = 0;
            for (int i = 0; i < pairs.Count; i++)
            {
                var p = pairs[i];
                double dx = sol.Transform.ApplyX(p.PxX, p.PxY) - p.RobX;
                double dy = sol.Transform.ApplyY(p.PxX, p.PxY) - p.RobY;
                double d = Math.Sqrt(dx * dx + dy * dy);
                errs[i] = d;
                sum2 += d * d;
                if (d > max) max = d;
            }
            sol.PointCount = pairs.Count;
            sol.Errors = errs;
            sol.RmsError = Math.Sqrt(sum2 / Math.Max(1, pairs.Count));
            sol.MaxError = max;
        }

        /// <summary>3×3 高斯消元（带主元，奇异返回 false）</summary>
        private static bool GaussSolve(double[,] m, double[] rhs, out double[] x)
        {
            x = new double[3];
            var a = new double[3, 4];
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++) a[i, j] = m[i, j];
                a[i, 3] = rhs[i];
            }
            for (int col = 0; col < 3; col++)
            {
                int piv = col;
                for (int r = col + 1; r < 3; r++)
                    if (Math.Abs(a[r, col]) > Math.Abs(a[piv, col])) piv = r;
                if (Math.Abs(a[piv, col]) < 1e-12) return false;
                if (piv != col)
                    for (int j = 0; j < 4; j++) { (a[col, j], a[piv, j]) = (a[piv, j], a[col, j]); }

                double d0 = a[col, col];
                for (int j = col; j < 4; j++) a[col, j] /= d0;
                for (int r = 0; r < 3; r++)
                {
                    if (r == col) continue;
                    double k = a[r, col];
                    if (Math.Abs(k) < 1e-18) continue;
                    for (int j = col; j < 4; j++) a[r, j] -= k * a[col, j];
                }
            }
            for (int i = 0; i < 3; i++) x[i] = a[i, 3];
            return true;
        }

        /// <summary>把点对表写成模板文件（等现场填；已存在则不覆盖，避免抹掉示教数据）</summary>
        public static bool WriteTemplate(string path, out string error)
        {
            error = "";
            try
            {
                if (File.Exists(path)) { error = "文件已存在，未覆盖：" + path; return false; }
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path,
                    FileHelp +
                    "0,0,0,0\n100,0,100,0\n200,0,200,0\n0,100,0,100\n100,100,100,100\n200,100,200,100\n0,200,0,200\n100,200,100,200\n200,200,200,200\n",
                    new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                error = "写点对模板失败：" + ex.Message;
                return false;
            }
        }
    }
}
