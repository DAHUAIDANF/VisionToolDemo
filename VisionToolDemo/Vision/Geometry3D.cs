using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace VisionToolDemo.Vision
{
    /// <summary>一个三维点（毫米）。</summary>
    public struct Pt3
    {
        public double X, Y, Z;
        public Pt3(double x, double y, double z) { X = x; Y = y; Z = z; }
    }

    /// <summary>平面拟合结果。</summary>
    public sealed class PlaneFit
    {
        /// <summary>单位法向（指向"观测侧"，即相机方向）与平面方程 n·p = D</summary>
        public double Nx, Ny, Nz, D;
        public int TotalCount, InlierCount;
        public double InlierRatio => TotalCount > 0 ? (double)InlierCount / TotalCount : 0;
        /// <summary>内点到平面的均方根距离（mm）</summary>
        public double Rms;
        /// <summary>平面度：内点距离的 max-min（mm）—— 与 GD&amp;T 的平面度同口径</summary>
        public double Flatness;
        /// <summary>平面法向与相机 Z 轴的夹角（度）：0 = 正对相机（台面水平）</summary>
        public double TiltDeg;
        public double CentroidX, CentroidY, CentroidZ;
    }

    /// <summary>球拟合结果。</summary>
    public sealed class SphereFit
    {
        public double Cx, Cy, Cz, Radius;
        public int TotalCount, InlierCount;
        public double Rms;
        /// <summary>直径（mm）</summary>
        public double Diameter => Radius * 2;
        public bool Ok;
        public string Error = "";
    }

    /// <summary>圆柱拟合结果。</summary>
    public sealed class CylinderFit
    {
        /// <summary>轴上一点与单位轴向量</summary>
        public double Px, Py, Pz, Ax, Ay, Az;
        public double Radius;
        public int TotalCount, InlierCount;
        public double Rms;
        public double Diameter => Radius * 2;
        public bool Ok;
        public string Error = "";
    }

    /// <summary>ICP 配准结果。</summary>
    public sealed class IcpFit
    {
        /// <summary>4×4 齐次变换（源点云 → 目标点云），行主序 16 个</summary>
        public double[] Matrix = new double[16];
        public double Rx, Ry, Rz;      // 欧拉角（度，ZYX 顺序）便于现场看
        public double Tx, Ty, Tz;
        public double Rms;
        public int Iterations;
        public bool Converged;
        public bool Ok;
        public string Error = "";
    }

    /// <summary>
    /// 三维几何拟合的全部数学（点云平面 / 球 / 圆柱 / ICP）。
    /// 纯函数、不碰界面与硬件，可单测；同一份点云算两次结果逐位相同（RANSAC 用固定种子）。
    ///
    /// 为什么这些要自己写：OpenCvSharp 暴露的 rgbd 模块只有"深度→点云"和法向估计，
    /// 没有平面度/球柱拟合/ICP，而这些正是 3D 检测（台阶高度、平面度、孔径、位姿纠偏）
    /// 的核心量。全部用闭式解 + 固定种子 RANSAC，不引入 PCL 那类重依赖。
    /// </summary>
    public static class Geometry3D
    {
        /// <summary>
        /// 从 XYZ 坐标图（CV_32FC3，来自「深度转点云」）取点：
        /// 跳过 NaN/Inf、跳过 Z≤0（深度无效）、按步长抽稀。
        /// </summary>
        public static List<Pt3> CollectPoints(Mat cloud, int step, out int invalid)
        {
            invalid = 0;
            var list = new List<Pt3>();
            if (cloud == null || cloud.Empty() || cloud.Type() != MatType.CV_32FC3) return list;
            step = Math.Max(1, step);
            var idx = new Vec3f[1];
            for (int y = 0; y < cloud.Rows; y += step)
            {
                for (int x = 0; x < cloud.Cols; x += step)
                {
                    var v = cloud.At<Vec3f>(y, x);
                    if (!float.IsFinite(v.Item0) || !float.IsFinite(v.Item1) || !float.IsFinite(v.Item2)
                        || v.Item2 <= 0)
                    {
                        invalid++;
                        continue;
                    }
                    list.Add(new Pt3(v.Item0, v.Item1, v.Item2));
                }
            }
            return list;
        }

        // ------------------------------------------------------------ 平面

        /// <summary>
        /// 平面拟合：RANSAC 选内点 + 内点最小二乘精修。
        /// 直接用全点做最小二乘是最常见的错误 —— 工件边缘飞点、反光空洞会把平面拉歪，
        /// 平面度被算大几倍，现场就会误判"工件翘曲"。
        /// </summary>
        public static PlaneFit FitPlane(IReadOnlyList<Pt3> pts, double toleranceMm, int iterations, int seed = 20270101)
        {
            var r = new PlaneFit();
            if (pts == null || pts.Count < 3) return r;
            r.TotalCount = pts.Count;

            double tol = toleranceMm > 0 ? toleranceMm : 1.0;
            iterations = Math.Max(1, iterations);
            var rnd = new Random(seed);
            int bestCount = 0;
            double bestNx = 0, bestNy = 0, bestNz = 1, bestD = 0;

            for (int it = 0; it < iterations; it++)
            {
                int i1 = rnd.Next(pts.Count), i2 = rnd.Next(pts.Count), i3 = rnd.Next(pts.Count);
                if (i1 == i2 || i2 == i3 || i1 == i3) continue;
                if (!PlaneFrom3(pts[i1], pts[i2], pts[i3], out double nx, out double ny, out double nz, out double d))
                    continue;   // 三点共线 → 这是常见情况（栅格上取到同一行），不是错误
                int cnt = 0;
                for (int i = 0; i < pts.Count; i++)
                    if (Math.Abs(nx * pts[i].X + ny * pts[i].Y + nz * pts[i].Z - d) <= tol) cnt++;
                if (cnt > bestCount)
                {
                    bestCount = cnt; bestNx = nx; bestNy = ny; bestNz = nz; bestD = d;
                }
            }

            // 内点精修：只用内点重算最小二乘平面（RANSAC 的粗解直接当结果，误差会停在 tol 量级）
            var inliers = new List<Pt3>(bestCount > 0 ? bestCount : pts.Count);
            if (bestCount > 0)
            {
                for (int i = 0; i < pts.Count; i++)
                    if (Math.Abs(bestNx * pts[i].X + bestNy * pts[i].Y + bestNz * pts[i].Z - bestD) <= tol)
                        inliers.Add(pts[i]);
            }
            if (inliers.Count < 3) inliers = new List<Pt3>(pts);

            if (!LeastSquaresPlane(inliers, out double fx, out double fy, out double fz, out double fd))
                return r;

            r.Nx = fx; r.Ny = fy; r.Nz = fz; r.D = fd;
            r.InlierCount = inliers.Count;

            double sum = 0, min = double.MaxValue, max = double.MinValue;
            double cx = 0, cy = 0, cz = 0;
            foreach (var p in inliers)
            {
                double dist = fx * p.X + fy * p.Y + fz * p.Z - fd;
                sum += dist * dist;
                min = Math.Min(min, dist);
                max = Math.Max(max, dist);
                cx += p.X; cy += p.Y; cz += p.Z;
            }
            r.Rms = Math.Sqrt(sum / inliers.Count);
            r.Flatness = max - min;
            r.CentroidX = cx / inliers.Count;
            r.CentroidY = cy / inliers.Count;
            r.CentroidZ = cz / inliers.Count;
            // 与相机 Z 轴夹角：cos = |nz|；正对相机时 nz=±1
            double nzAbs = Math.Min(1.0, Math.Abs(fz));
            r.TiltDeg = Math.Acos(nzAbs) * 180.0 / Math.PI;
            return r;
        }

        private static bool PlaneFrom3(Pt3 a, Pt3 b, Pt3 c, out double nx, out double ny, out double nz, out double d)
        {
            nx = ny = nz = d = 0;
            double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
            double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
            double cx = uy * vz - uz * vy;
            double cy = uz * vx - ux * vz;
            double cz = ux * vy - uy * vx;
            double len = Math.Sqrt(cx * cx + cy * cy + cz * cz);
            if (len < 1e-12) return false;
            nx = cx / len; ny = cy / len; nz = cz / len;
            d = nx * a.X + ny * a.Y + nz * a.Z;
            return true;
        }

        /// <summary>最小二乘平面：对协方差矩阵取最小特征值对应的特征向量做法向（总最小二乘）</summary>
        private static bool LeastSquaresPlane(IReadOnlyList<Pt3> pts, out double nx, out double ny, out double nz, out double d)
        {
            nx = ny = nz = d = 0;
            int n = pts.Count;
            if (n < 3) return false;
            double mx = 0, my = 0, mz = 0;
            foreach (var p in pts) { mx += p.X; my += p.Y; mz += p.Z; }
            mx /= n; my /= n; mz /= n;

            double cxx = 0, cyy = 0, czz = 0, cxy = 0, cxz = 0, cyz = 0;
            foreach (var p in pts)
            {
                double dx = p.X - mx, dy = p.Y - my, dz = p.Z - mz;
                cxx += dx * dx; cyy += dy * dy; czz += dz * dz;
                cxy += dx * dy; cxz += dx * dz; cyz += dy * dz;
            }
            var c = new double[3, 3];
            c[0, 0] = cxx; c[1, 1] = cyy; c[2, 2] = czz;
            c[0, 1] = c[1, 0] = cxy;
            c[0, 2] = c[2, 0] = cxz;
            c[1, 2] = c[2, 1] = cyz;

            if (!SmallestEigenVector(c, out double vx, out double vy, out double vz)) return false;
            nx = vx; ny = vy; nz = vz;
            d = nx * mx + ny * my + nz * mz;
            return true;
        }

        /// <summary>
        /// 对称 3×3 矩阵最小特征值对应的单位特征向量。
        /// 用 (tr·I − A) 的最大特征向量来求：A 的特征值 λ 对应 (tr−λ)，λ 最小 ⇒ tr−λ 最大。
        /// 避免实现完整特征分解，幂迭代足够且稳定（协方差矩阵特征值分离度大）。
        /// </summary>
        private static bool SmallestEigenVector(double[,] a, out double x, out double y, out double z)
        {
            x = y = z = 0;
            double tr = a[0, 0] + a[1, 1] + a[2, 2];
            var m = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    m[i, j] = (i == j ? tr : 0) - a[i, j];

            // 初值取最大对角元所在轴，避开纯对称时初值与特征向量正交的退化
            double vx = 1, vy = 1, vz = 1;
            for (int it = 0; it < 200; it++)
            {
                double nx = m[0, 0] * vx + m[0, 1] * vy + m[0, 2] * vz;
                double ny = m[1, 0] * vx + m[1, 1] * vy + m[1, 2] * vz;
                double nz = m[2, 0] * vx + m[2, 1] * vy + m[2, 2] * vz;
                double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len < 1e-15) return false;
                nx /= len; ny /= len; nz /= len;
                double diff = Math.Abs(nx - vx) + Math.Abs(ny - vy) + Math.Abs(nz - vz);
                vx = nx; vy = ny; vz = nz;
                if (diff < 1e-12) break;
            }
            x = vx; y = vy; z = vz;
            return true;
        }

        // ------------------------------------------------------------ 球

        /// <summary>
        /// 球拟合（代数最小二乘 / Kasa 法）：x²+y²+z² = 2a·x + 2b·y + 2c·z + d 线性求解，
        /// 再回代球心与半径。对完整球面精度足够；只有半个球面时半径会偏小，
        /// 所以结果里同时给出 RMS，现场据此判断"拟合是否可信"。
        /// </summary>
        public static SphereFit FitSphere(IReadOnlyList<Pt3> pts)
        {
            var r = new SphereFit();
            if (pts == null || pts.Count < 4) { r.Error = "点数不足 4 个，无法拟合球"; return r; }
            int n = pts.Count;
            r.TotalCount = n;

            // 正规方程 (A^T A) x = A^T b，A 的列 = [2x, 2y, 2z, 1]，b = x²+y²+z²
            var ata = new double[4, 4];
            var atb = new double[4];
            foreach (var p in pts)
            {
                double[] row = { 2 * p.X, 2 * p.Y, 2 * p.Z, 1 };
                double rhs = p.X * p.X + p.Y * p.Y + p.Z * p.Z;
                for (int i = 0; i < 4; i++)
                {
                    atb[i] += row[i] * rhs;
                    for (int j = 0; j < 4; j++) ata[i, j] += row[i] * row[j];
                }
            }
            // 加一点岭项：纯平面上的点会让 4×4 系统接近奇异（球退化为平面），
            // 岭项让它给出"半径极大"的结果而不是 NaN，算子层据此报"不像球"。
            double ridge = 1e-9 * (Math.Abs(ata[0, 0]) + Math.Abs(ata[1, 1]) + Math.Abs(ata[2, 2]) + 1);
            for (int i = 0; i < 3; i++) ata[i, i] += ridge;

            if (!SolveLinear(ata, atb, 4, out double[] s))
            {
                r.Error = "正规方程奇异（点近似共面或共线），无法定出球心";
                return r;
            }

            r.Cx = s[0]; r.Cy = s[1]; r.Cz = s[2];
            double rr = s[0] * s[0] + s[1] * s[1] + s[2] * s[2] + s[3];
            if (!(rr > 0) || !double.IsFinite(rr))
            {
                r.Error = "解出的半径平方非正，点云不是球面";
                return r;
            }
            r.Radius = Math.Sqrt(rr);

            double sum = 0;
            int inl = 0;
            double tol = Math.Max(0.05, r.Radius * 0.05);
            foreach (var p in pts)
            {
                double dx = p.X - r.Cx, dy = p.Y - r.Cy, dz = p.Z - r.Cz;
                double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz) - r.Radius;
                sum += dist * dist;
                if (Math.Abs(dist) <= tol) inl++;
            }
            r.Rms = Math.Sqrt(sum / n);
            r.InlierCount = inl;
            r.Ok = true;
            return r;
        }

        // ------------------------------------------------------------ 圆柱

        /// <summary>
        /// 圆柱拟合：先 PCA 定主轴（轴向量），把点投到与轴垂直的平面，
        /// 在平面上用最小二乘圆拟合（Kasa）得到半径与"轴上的点"。
        /// 只用一阶（主轴）近似：长径比 ≥1 的轴类件足够；短圆环（高度小于半径）时
        /// 主轴方向本身不稳，结果要结合 RMS 看。
        /// </summary>
        public static CylinderFit FitCylinder(IReadOnlyList<Pt3> pts)
        {
            var r = new CylinderFit();
            if (pts == null || pts.Count < 8) { r.Error = "点数不足 8 个，无法拟合圆柱"; return r; }
            r.TotalCount = pts.Count;

            // 质心与协方差
            int n = pts.Count;
            double mx = 0, my = 0, mz = 0;
            foreach (var p in pts) { mx += p.X; my += p.Y; mz += p.Z; }
            mx /= n; my /= n; mz /= n;
            var c = new double[3, 3];
            foreach (var p in pts)
            {
                double dx = p.X - mx, dy = p.Y - my, dz = p.Z - mz;
                c[0, 0] += dx * dx; c[1, 1] += dy * dy; c[2, 2] += dz * dz;
                c[0, 1] += dx * dy; c[0, 2] += dx * dz; c[1, 2] += dy * dz;
            }
            c[1, 0] = c[0, 1]; c[2, 0] = c[0, 2]; c[2, 1] = c[1, 2];

            // 主轴 = 最大特征向量：对 (A) 直接幂迭代
            if (!LargestEigenVector(c, out double ax, out double ay, out double az))
            {
                r.Error = "主轴求解失败（点云退化）";
                return r;
            }
            r.Ax = ax; r.Ay = ay; r.Az = az;

            // 在垂直于轴的平面上取两个基向量 u, v
            if (!PerpendicularBasis(ax, ay, az, out double ux, out double uy, out double uz, out double vx, out double vy, out double vz))
            {
                r.Error = "主轴方向异常，无法建立截面坐标系";
                return r;
            }

            // 投影到 (u,v)：圆拟合 x²+y² = 2a·x + 2b·y + k
            var ata = new double[3, 3];
            var atb = new double[3];
            foreach (var p in pts)
            {
                double dx = p.X - mx, dy = p.Y - my, dz = p.Z - mz;
                double pu = dx * ux + dy * uy + dz * uz;
                double pv = dx * vx + dy * vy + dz * vz;
                double[] row = { 2 * pu, 2 * pv, 1 };
                double rhs = pu * pu + pv * pv;
                for (int i = 0; i < 3; i++)
                {
                    atb[i] += row[i] * rhs;
                    for (int j = 0; j < 3; j++) ata[i, j] += row[i] * row[j];
                }
            }
            if (!SolveLinear(ata, atb, 3, out double[] s))
            {
                r.Error = "截面圆方程奇异，无法定出半径";
                return r;
            }
            double rr = s[0] * s[0] + s[1] * s[1] + s[2];
            if (!(rr > 0) || !double.IsFinite(rr)) { r.Error = "半径平方非正，点云不是柱面"; return r; }
            r.Radius = Math.Sqrt(rr);

            // 轴上的点 = 质心 + 截面圆心偏移（换算回世界坐标）
            double cu = s[0], cv = s[1];
            r.Px = mx + cu * ux + cv * vx;
            r.Py = my + cu * uy + cv * vy;
            r.Pz = mz + cu * uz + cv * vz;

            double sum = 0; int inl = 0;
            double tol = Math.Max(0.05, r.Radius * 0.05);
            foreach (var p in pts)
            {
                double dx = p.X - r.Px, dy = p.Y - r.Py, dz = p.Z - r.Pz;
                // 点到轴的距离 = |(p - P) × 轴|
                double cx = dy * r.Az - dz * r.Ay;
                double cy = dz * r.Ax - dx * r.Az;
                double cz = dx * r.Ay - dy * r.Ax;
                double dist = Math.Sqrt(cx * cx + cy * cy + cz * cz) - r.Radius;
                sum += dist * dist;
                if (Math.Abs(dist) <= tol) inl++;
            }
            r.Rms = Math.Sqrt(sum / n);
            r.InlierCount = inl;
            r.Ok = true;
            return r;
        }

        private static bool LargestEigenVector(double[,] a, out double x, out double y, out double z)
        {
            x = y = z = 0;
            double vx = 1, vy = 1, vz = 1;
            for (int it = 0; it < 200; it++)
            {
                double nx = a[0, 0] * vx + a[0, 1] * vy + a[0, 2] * vz;
                double ny = a[1, 0] * vx + a[1, 1] * vy + a[1, 2] * vz;
                double nz = a[2, 0] * vx + a[2, 1] * vy + a[2, 2] * vz;
                double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len < 1e-15) return false;
                nx /= len; ny /= len; nz /= len;
                double diff = Math.Abs(nx - vx) + Math.Abs(ny - vy) + Math.Abs(nz - vz);
                vx = nx; vy = ny; vz = nz;
                if (diff < 1e-12) break;
            }
            x = vx; y = vy; z = vz;
            return true;
        }

        private static bool PerpendicularBasis(double ax, double ay, double az,
            out double ux, out double uy, out double uz, out double vx, out double vy, out double vz)
        {
            ux = uy = uz = vx = vy = vz = 0;
            // 取与轴最不平行的坐标轴做叉积，避免退化
            double refX = Math.Abs(ax), refY = Math.Abs(ay), refZ = Math.Abs(az);
            double tx = 0, ty = 0, tz = 0;
            if (refX <= refY && refX <= refZ) tx = 1;
            else if (refY <= refZ) ty = 1;
            else tz = 1;

            ux = ay * tz - az * ty;
            uy = az * tx - ax * tz;
            uz = ax * ty - ay * tx;
            double lu = Math.Sqrt(ux * ux + uy * uy + uz * uz);
            if (lu < 1e-12) return false;
            ux /= lu; uy /= lu; uz /= lu;

            vx = ay * uz - az * uy;
            vy = az * ux - ax * uz;
            vz = ax * uy - ay * ux;
            double lv = Math.Sqrt(vx * vx + vy * vy + vz * vz);
            if (lv < 1e-12) return false;
            vx /= lv; vy /= lv; vz /= lv;
            return true;
        }

        // ------------------------------------------------------------ ICP

        /// <summary>
        /// 点到点 ICP：把源点云对齐到目标点云，输出 4×4 变换。
        /// 旋转用 Horn 四元数法（只需 4×4 最大特征向量，比 SVD 好写好验）；
        /// 对应点用暴力最近邻（点数已抽稀到 ≤ <paramref name="maxPoints"/>）。
        /// 用途：同一工位换批次/换安装后的位姿纠偏 —— 先配准再测，比重新示教快得多。
        /// </summary>
        public static IcpFit Icp(IReadOnlyList<Pt3> src, IReadOnlyList<Pt3> dst,
            int maxIterations = 30, double toleranceMm = 0.02, int maxPoints = 800)
        {
            var res = new IcpFit();
            if (src == null || dst == null || src.Count < 10 || dst.Count < 10)
            {
                res.Error = "点云太小（各需 10 点以上）";
                return res;
            }

            var s = EvenSample(src, maxPoints);
            var d = EvenSample(dst, maxPoints);

            // 累计变换：初始为单位阵
            double[,] T = Identity();
            double lastRms = double.MaxValue;

            for (int iter = 0; iter < Math.Max(1, maxIterations); iter++)
            {
                // 1) 找最近点对（用当前累计变换后的源点）
                var pairs = new List<(Pt3 A, Pt3 B)>(s.Count);
                double sumSq = 0;
                foreach (var p in s)
                {
                    var q = Apply(T, p);
                    double best = double.MaxValue;
                    Pt3 bestPt = default;
                    foreach (var t in d)
                    {
                        double dx = q.X - t.X, dy = q.Y - t.Y, dz = q.Z - t.Z;
                        double dd = dx * dx + dy * dy + dz * dz;
                        if (dd < best) { best = dd; bestPt = t; }
                    }
                    if (best == double.MaxValue) continue;
                    pairs.Add((q, bestPt));
                    sumSq += best;
                }
                if (pairs.Count < 6) { res.Error = "有效点对不足 6 组"; return res; }

                double rms = Math.Sqrt(sumSq / pairs.Count);
                res.Rms = rms;
                res.Iterations = iter + 1;
                if (Math.Abs(lastRms - rms) < toleranceMm && iter > 2)
                {
                    res.Converged = true;
                    break;
                }
                lastRms = rms;

                // 2) 求本次增量（质心对齐 + Horn 旋转），并右乘到累计变换
                var delta = RigidFromPairs(pairs);
                T = Multiply(delta, T);
            }

            for (int i = 0; i < 16; i++) res.Matrix[i] = T[i / 4, i % 4];
            res.Tx = T[0, 3]; res.Ty = T[1, 3]; res.Tz = T[2, 3];
            EulerFrom(T, out res.Rx, out res.Ry, out res.Rz);
            res.Ok = true;
            return res;
        }

        private static List<Pt3> EvenSample(IReadOnlyList<Pt3> pts, int maxPoints)
        {
            if (pts.Count <= maxPoints)
            {
                var all = new List<Pt3>(pts.Count);
                foreach (var p in pts) all.Add(p);
                return all;
            }
            var o = new List<Pt3>(maxPoints);
            double step = (double)pts.Count / maxPoints;
            for (int i = 0; i < maxPoints; i++)
                o.Add(pts[Math.Min(pts.Count - 1, (int)(i * step))]);
            return o;
        }

        /// <summary>由点对求刚体变换（Horn 四元数法）。</summary>
        private static double[,] RigidFromPairs(List<(Pt3 A, Pt3 B)> pairs)
        {
            int n = pairs.Count;
            double cax = 0, cay = 0, caz = 0, cbx = 0, cby = 0, cbz = 0;
            foreach (var (a, b) in pairs) { cax += a.X; cay += a.Y; caz += a.Z; cbx += b.X; cby += b.Y; cbz += b.Z; }
            cax /= n; cay /= n; caz /= n; cbx /= n; cby /= n; cbz /= n;

            // 中心化后的互协方差
            double sxx = 0, sxy = 0, sxz = 0, syx = 0, syy = 0, syz = 0, szx = 0, szy = 0, szz = 0;
            foreach (var (a, b) in pairs)
            {
                double ax = a.X - cax, ay = a.Y - cay, az = a.Z - caz;
                double bx = b.X - cbx, by = b.Y - cby, bz = b.Z - cbz;
                sxx += ax * bx; sxy += ax * by; sxz += ax * bz;
                syx += ay * bx; syy += ay * by; syz += ay * bz;
                szx += az * bx; szy += az * by; szz += az * bz;
            }

            // Horn 的 4×4 对称矩阵 N
            var m = new double[4, 4];
            m[0, 0] = sxx + syy + szz;
            m[0, 1] = syz - szy; m[0, 2] = szx - sxz; m[0, 3] = sxy - syx;
            m[1, 0] = m[0, 1]; m[1, 1] = sxx - syy - szz;
            m[1, 2] = sxy + syx; m[1, 3] = szx + sxz;
            m[2, 0] = m[0, 2]; m[2, 1] = m[1, 2]; m[2, 2] = -sxx + syy - szz;
            m[2, 3] = syz + szy;
            m[3, 0] = m[0, 3]; m[3, 1] = m[1, 3]; m[3, 2] = m[2, 3];
            m[3, 3] = -sxx - syy + szz;

            double[] q = LargestEigenVector4(m);
            if (q == null) return Identity();
            // 列主序四元数 (w, x, y, z) → 旋转矩阵
            double w = q[0], x = q[1], y = q[2], z = q[3];
            double len = Math.Sqrt(w * w + x * x + y * y + z * z);
            if (len < 1e-12) return Identity();
            w /= len; x /= len; y /= len; z /= len;

            var R = new double[3, 3];
            R[0, 0] = 1 - 2 * (y * y + z * z); R[0, 1] = 2 * (x * y - w * z); R[0, 2] = 2 * (x * z + w * y);
            R[1, 0] = 2 * (x * y + w * z); R[1, 1] = 1 - 2 * (x * x + z * z); R[1, 2] = 2 * (y * z - w * x);
            R[2, 0] = 2 * (x * z - w * y); R[2, 1] = 2 * (y * z + w * x); R[2, 2] = 1 - 2 * (x * x + y * y);

            // t = cb - R·ca
            double tx = cbx - (R[0, 0] * cax + R[0, 1] * cay + R[0, 2] * caz);
            double ty = cby - (R[1, 0] * cax + R[1, 1] * cay + R[1, 2] * caz);
            double tz = cbz - (R[2, 0] * cax + R[2, 1] * cay + R[2, 2] * caz);

            var T = Identity();
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    T[i, j] = R[i, j];
            T[0, 3] = tx; T[1, 3] = ty; T[2, 3] = tz;
            return T;
        }

        private static double[] LargestEigenVector4(double[,] a)
        {
            double[] v = { 1, 1, 1, 1 };
            for (int it = 0; it < 300; it++)
            {
                var nv = new double[4];
                for (int i = 0; i < 4; i++)
                {
                    double s = 0;
                    for (int j = 0; j < 4; j++) s += a[i, j] * v[j];
                    nv[i] = s;
                }
                double len = Math.Sqrt(nv[0] * nv[0] + nv[1] * nv[1] + nv[2] * nv[2] + nv[3] * nv[3]);
                if (len < 1e-15) return null;
                double diff = 0;
                for (int i = 0; i < 4; i++)
                {
                    nv[i] /= len;
                    diff += Math.Abs(nv[i] - v[i]);
                }
                v = nv;
                if (diff < 1e-13) break;
            }
            return v;
        }

        private static double[,] Identity()
        {
            var t = new double[4, 4];
            t[0, 0] = t[1, 1] = t[2, 2] = t[3, 3] = 1;
            return t;
        }

        private static double[,] Multiply(double[,] a, double[,] b)
        {
            var r = new double[4, 4];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                {
                    double s = 0;
                    for (int k = 0; k < 4; k++) s += a[i, k] * b[k, j];
                    r[i, j] = s;
                }
            return r;
        }

        private static Pt3 Apply(double[,] t, Pt3 p) => new Pt3(
            t[0, 0] * p.X + t[0, 1] * p.Y + t[0, 2] * p.Z + t[0, 3],
            t[1, 0] * p.X + t[1, 1] * p.Y + t[1, 2] * p.Z + t[1, 3],
            t[2, 0] * p.X + t[2, 1] * p.Y + t[2, 2] * p.Z + t[2, 3]);

        private static void EulerFrom(double[,] t, out double rx, out double ry, out double rz)
        {
            double sy = Math.Sqrt(t[0, 0] * t[0, 0] + t[1, 0] * t[1, 0]);
            rz = Math.Atan2(t[1, 0], t[0, 0]) * 180 / Math.PI;
            ry = Math.Atan2(-t[2, 0], sy) * 180 / Math.PI;
            rx = Math.Atan2(t[2, 1], t[2, 2]) * 180 / Math.PI;
        }

        // ------------------------------------------------------------ 线性求解

        /// <summary>带主元高斯消元解 n×n 线性方程组；奇异返回 false（不返回 NaN 解）</summary>
        private static bool SolveLinear(double[,] a, double[] b, int n, out double[] x)
        {
            x = new double[n];
            var m = (double[,])a.Clone();
            var v = (double[])b.Clone();

            for (int col = 0; col < n; col++)
            {
                int pivot = col;
                double best = Math.Abs(m[col, col]);
                for (int r = col + 1; r < n; r++)
                    if (Math.Abs(m[r, col]) > best) { best = Math.Abs(m[r, col]); pivot = r; }
                if (best < 1e-14) return false;
                if (pivot != col)
                {
                    for (int c = 0; c < n; c++) { (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]); }
                    (v[col], v[pivot]) = (v[pivot], v[col]);
                }
                double p = m[col, col];
                for (int r = col + 1; r < n; r++)
                {
                    double f = m[r, col] / p;
                    if (f == 0) continue;
                    for (int c = col; c < n; c++) m[r, c] -= f * m[col, c];
                    v[r] -= f * v[col];
                }
            }
            for (int i = n - 1; i >= 0; i--)
            {
                double s = v[i];
                for (int j = i + 1; j < n; j++) s -= m[i, j] * x[j];
                if (Math.Abs(m[i, i]) < 1e-14) return false;
                x[i] = s / m[i, i];
            }
            return true;
        }
    }
}
