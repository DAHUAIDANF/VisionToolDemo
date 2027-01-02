using System;
using System.Collections.Generic;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 三维几何拟合（C 类补强的数学底座）的契约。
    ///
    /// 这组用例的意义：平面度/直径/位姿偏差都是"报数就完事"的量 —— 算错了界面上看不出异常，
    /// 只会让现场去磨一个本来合格的工件，或者反过来放过翘曲件。所以用已知答案的合成点云钉住精度。
    /// </summary>
    public class Geometry3DTests
    {
        private static List<Pt3> TiltedPlane(double slopeX, double noise, int n = 4000, int seed = 7)
        {
            var rnd = new Random(seed);
            var list = new List<Pt3>(n);
            for (int i = 0; i < n; i++)
            {
                double x = (rnd.NextDouble() - 0.5) * 100;   // ±50mm
                double y = (rnd.NextDouble() - 0.5) * 100;
                double z = 100 + slopeX * x + (rnd.NextDouble() - 0.5) * noise;
                list.Add(new Pt3(x, y, z));
            }
            return list;
        }

        [Fact]
        public void FitPlane_FlatSurface_HasNearZeroFlatnessAndTilt()
        {
            var fit = Geometry3D.FitPlane(TiltedPlane(0, 0.02), 0.5, 120);
            Assert.True(fit.InlierCount > 3500, "内点数应接近 4000，实际 " + fit.InlierCount);
            Assert.True(fit.Flatness < 0.25, "±0.01mm 噪声的平面度不应超过 0.25mm，实际 " + fit.Flatness);
            Assert.True(fit.TiltDeg < 0.5, "水平面倾角应接近 0°，实际 " + fit.TiltDeg);
            Assert.True(Math.Abs(fit.CentroidZ - 100) < 0.5, "中心高度应≈100mm，实际 " + fit.CentroidZ);
        }

        [Fact]
        public void FitPlane_TiltedSurface_RecoversAngle()
        {
            // 斜率 0.1 → 倾角 atan(0.1)=5.71°
            var fit = Geometry3D.FitPlane(TiltedPlane(0.1, 0.01), 0.5, 150);
            Assert.True(Math.Abs(fit.TiltDeg - 5.71) < 0.6, "倾角应≈5.71°，实际 " + fit.TiltDeg);
        }

        [Fact]
        public void FitPlane_WithOutliers_StillKeepsMajorityInliers()
        {
            var pts = TiltedPlane(0, 0.01);
            var rnd = new Random(11);
            for (int i = 0; i < 800; i++)   // 20% 飞点：Z 偏 5mm（反光空洞/边缘毛刺的典型表现）
            {
                double x = (rnd.NextDouble() - 0.5) * 100;
                double y = (rnd.NextDouble() - 0.5) * 100;
                pts.Add(new Pt3(x, y, 105));
            }
            var fit = Geometry3D.FitPlane(pts, 0.5, 200);
            Assert.True(fit.InlierRatio > 0.6, "内点比应>60%（RANSAC 应识别出飞点），实际 " + fit.InlierRatio);
            Assert.True(fit.Flatness < 0.25, "平面度不应被飞点带大，实际 " + fit.Flatness);
        }

        [Fact]
        public void FitSphere_RecoversCenterAndRadius()
        {
            var rnd = new Random(3);
            var pts = new List<Pt3>(2000);
            for (int i = 0; i < 2000; i++)
            {
                // 球面均匀采样（用归一化高斯向量）
                double gx = Gauss(rnd), gy = Gauss(rnd), gz = Gauss(rnd);
                double len = Math.Sqrt(gx * gx + gy * gy + gz * gz);
                double r = 12.5;
                pts.Add(new Pt3(10 + r * gx / len, -5 + r * gy / len, 100 + r * gz / len));
            }
            var fit = Geometry3D.FitSphere(pts);
            Assert.True(fit.Ok, "球拟合应成功：" + fit.Error);
            Assert.True(Math.Abs(fit.Radius - 12.5) < 0.1, "半径应≈12.5mm，实际 " + fit.Radius);
            Assert.True(Math.Abs(fit.Cx - 10) < 0.1 && Math.Abs(fit.Cy + 5) < 0.1 && Math.Abs(fit.Cz - 100) < 0.1,
                "球心应≈(10,-5,100)，实际 " + fit.Cx + "," + fit.Cy + "," + fit.Cz);
        }

        [Fact]
        public void FitSphere_TooFewPoints_ReportsError()
        {
            var fit = Geometry3D.FitSphere(new List<Pt3> { new(0, 0, 0), new(1, 0, 0), new(0, 1, 0) });
            Assert.False(fit.Ok);
            Assert.True(fit.Error.Length > 0, "点数不足时必须给出原因，不能返回半径 0 的假结果");
        }

        [Fact]
        public void FitCylinder_RecoversRadiusAndAxis()
        {
            var rnd = new Random(5);
            var pts = new List<Pt3>(2000);
            for (int i = 0; i < 2000; i++)
            {
                double theta = rnd.NextDouble() * Math.PI * 2;
                double z = (rnd.NextDouble() - 0.5) * 40;   // 沿 Z 长 40mm
                pts.Add(new Pt3(8 * Math.Cos(theta), 8 * Math.Sin(theta), z));
            }
            var fit = Geometry3D.FitCylinder(pts);
            Assert.True(fit.Ok, "圆柱拟合应成功：" + fit.Error);
            Assert.True(Math.Abs(fit.Radius - 8) < 0.1, "半径应≈8mm，实际 " + fit.Radius);
            Assert.True(Math.Abs(Math.Abs(fit.Az) - 1) < 0.05, "轴向应沿 Z，实际 az=" + fit.Az);
        }

        [Fact]
        public void Icp_RecoversRigidTransform()
        {
            var rnd = new Random(9);
            var src = new List<Pt3>(300);
            var dst = new List<Pt3>(300);
            double theta = 5 * Math.PI / 180;
            double cos = Math.Cos(theta), sin = Math.Sin(theta);
            for (int i = 0; i < 300; i++)
            {
                double x = (rnd.NextDouble() - 0.5) * 60;
                double y = (rnd.NextDouble() - 0.5) * 60;
                double z = 100 + (rnd.NextDouble() - 0.5) * 10;
                src.Add(new Pt3(x, y, z));
                // dst = Rz(5°)·src + (3, -2, 0)
                dst.Add(new Pt3(cos * x - sin * y + 3, sin * x + cos * y - 2, z));
            }

            var fit = Geometry3D.Icp(src, dst, 40, 0.005);
            Assert.True(fit.Ok, "ICP 应成功：" + fit.Error);
            Assert.True(Math.Abs(fit.Rz - 5) < 0.5, "绕 Z 旋转应≈5°，实际 " + fit.Rz);
            Assert.True(Math.Abs(fit.Tx - 3) < 0.15, "X 位移应≈3mm，实际 " + fit.Tx);
            Assert.True(Math.Abs(fit.Ty + 2) < 0.15, "Y 位移应≈-2mm，实际 " + fit.Ty);
            Assert.True(fit.Rms < 0.05, "残差应接近 0，实际 " + fit.Rms + "mm");
        }

        [Fact]
        public void Icp_TooFewPoints_ReportsError()
        {
            var fit = Geometry3D.Icp(new List<Pt3> { new(0, 0, 0) }, new List<Pt3> { new(1, 1, 1) });
            Assert.False(fit.Ok);
            Assert.True(fit.Error.Length > 0);
        }

        [Fact]
        public void CollectPoints_SkipsInvalidDepth()
        {
            using var cloud = new OpenCvSharp.Mat(4, 4, OpenCvSharp.MatType.CV_32FC3);
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                    cloud.Set(y, x, new OpenCvSharp.Vec3f(x, y, y == 0 ? 0f : 100f));   // 第一行深度 0 = 无效
            var pts = Geometry3D.CollectPoints(cloud, 1, out int invalid);
            Assert.Equal(12, pts.Count);
            Assert.Equal(4, invalid);
        }

        private static double Gauss(Random rnd)
        {
            // Box-Muller，避免用 triangular 近似拖偏采样
            double u1 = 1.0 - rnd.NextDouble(), u2 = rnd.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }
    }
}
