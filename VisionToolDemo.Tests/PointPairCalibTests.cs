using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Calib;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 九点标定 / 手眼标定的契约（A 类补强第一项）。
    ///
    /// 这组用例钉住的是"标定算错"的几种现实形态：
    ///   · 用已知 6 参数正变换生成点，反解必须还原（否则换算方向反了，机械手会撞）；
    ///   · 点全共线还硬解出一个矩阵（现场表现为"标定成功了但位置全偏"）；
    ///   · 示教表少一列只报"格式错误"，不给行号（现场只能逐行数）。
    /// </summary>
    // 标定算子内部读 AutomationContext.DryRun（干跑不落盘），属于自动化全局状态：
    // 必须与 NodeCoverageTests 等串行，否则会被别的类置成干跑，变成"变换文件没写出来"。
    [Collection(AutomationGlobals.CollectionName)]
    public class PointPairCalibTests
    {
        private static List<CalibPair> MakePairs(Affine2D m, int n = 9)
        {
            // 3x3 网格覆盖视野（与现场"四角+中心"示教一致）
            var list = new List<CalibPair>();
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                {
                    double px = 20 + c * 180, py = 15 + r * 120;
                    list.Add(new CalibPair(px, py, m.ApplyX(px, py), m.ApplyY(px, py)));
                }
            return list.Take(n).ToList();
        }

        [Fact]
        public void SolveAffine_RecoversKnownTransform()
        {
            // 一个"看着像现场"的变换：0.1mm/px、X 方向带 2% 斜切、旋转约 -5.7°、有平移
            var truth = new Affine2D { A = 0.1, B = 0.02, C = 5.0, D = -0.01, E = 0.098, F = -3.0 };
            var pairs = MakePairs(truth);

            var sol = PointPairCalib.SolveAffine(pairs);

            Assert.True(sol.Ok, "正变换生成的点必须能解出来：" + sol.Error);
            Assert.Equal(truth.A, sol.Transform.A, 6);
            Assert.Equal(truth.B, sol.Transform.B, 6);
            Assert.Equal(truth.C, sol.Transform.C, 6);
            Assert.Equal(truth.D, sol.Transform.D, 6);
            Assert.Equal(truth.E, sol.Transform.E, 6);
            Assert.Equal(truth.F, sol.Transform.F, 6);
            Assert.True(sol.RmsError < 1e-6, "无噪声点的残差应接近 0，实际 " + sol.RmsError);
        }

        [Fact]
        public void SolveRigid_RecoversRotationScaleTranslation()
        {
            double theta = 12.0 * Math.PI / 180.0, s = 0.05, tx = 10.0, ty = -4.0;
            var truth = new Affine2D
            {
                A = s * Math.Cos(theta),
                B = -s * Math.Sin(theta),
                C = tx,
                D = s * Math.Sin(theta),
                E = s * Math.Cos(theta),
                F = ty,
            };
            var pairs = MakePairs(truth);

            var sol = PointPairCalib.SolveRigid(pairs);

            Assert.True(sol.Ok, "刚体正变换必须能解出来：" + sol.Error);
            Assert.Equal(theta * 180.0 / Math.PI, sol.Transform.RotationDeg, 3);
            Assert.Equal(s, sol.Transform.ScaleX, 6);
            Assert.Equal(s, sol.Transform.ScaleY, 6);
            Assert.Equal(tx, sol.Transform.ApplyX(0, 0), 4);   // 像素原点处的机械坐标 = 平移
            Assert.Equal(ty, sol.Transform.ApplyY(0, 0), 4);
            Assert.True(sol.RmsError < 1e-6, "无噪声点的残差应接近 0");
        }

        [Fact]
        public void SolveAffine_CollinearPairs_ReportsError()
        {
            // 三个点排在一条直线上：矩阵奇异，必须报错，不能给一个"能算但全错"的矩阵
            var pairs = new List<CalibPair>
            {
                new CalibPair(0, 0, 0, 0),
                new CalibPair(100, 100, 10, 10),
                new CalibPair(200, 200, 20, 20),
            };
            var sol = PointPairCalib.SolveAffine(pairs);
            Assert.False(sol.Ok, "共线点不该解出仿射");
            Assert.True(sol.Error.Length > 0, "失败必须有原因文字");
            Assert.Contains("共线", sol.Error);
        }

        [Fact]
        public void SolveRigid_CoincidentPairs_ReportsError()
        {
            var pairs = new List<CalibPair>
            {
                new CalibPair(50, 50, 1, 1),
                new CalibPair(50, 50, 1.1, 1),
                new CalibPair(50, 50, 1, 1.1),
            };
            var sol = PointPairCalib.SolveRigid(pairs);
            Assert.False(sol.Ok, "像素全重合时不该解出刚体变换");
        }

        [Fact]
        public void Residual_RisesWithOneWrongPoint()
        {
            var truth = new Affine2D { A = 0.1, C = 5, E = 0.1, F = -3 };
            var pairs = MakePairs(truth);
            // 第 5 个点示教错 2mm（现场最常见的"手点歪了"）
            pairs[4] = new CalibPair(pairs[4].PxX, pairs[4].PxY, pairs[4].RobX + 2.0, pairs[4].RobY);

            var sol = PointPairCalib.SolveAffine(pairs);
            Assert.True(sol.Ok);
            Assert.True(sol.MaxError > 0.5, "单点偏 2mm 时最大残差应该明显变大，实际 " + sol.MaxError);
            Assert.Equal(pairs.Count, sol.Errors.Length);
        }

        [Fact]
        public void TryReadFile_ParsesCommentsAndSeparators()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vtd_calib_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "pairs.csv");
            try
            {
                File.WriteAllText(path,
                    "# 示教表\n" +
                    "20,15,7.0,-2.0\n" +
                    "200\t15\t25.5\t-2.4\n" +
                    "\n" +
                    "20 135 7.2 11.4\n" +
                    "200,135,25.7,11.0\n");
                Assert.True(PointPairCalib.TryReadFile(path, out var pairs, out string err), err);
                Assert.Equal(4, pairs.Count);
                Assert.Equal(20, pairs[0].PxX);
                Assert.Equal(25.5, pairs[1].RobX, 6);      // 制表符分隔
                Assert.Equal(11.4, pairs[2].RobY, 6);      // 空格分隔
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void TryReadFile_ShortLine_ReportsLineNumber()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vtd_calib_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "bad.csv");
            try
            {
                File.WriteAllText(path, "20,15,7.0,-2.0\n200,15,25.5\n");
                Assert.False(PointPairCalib.TryReadFile(path, out _, out string err));
                Assert.Contains("第 2 行", err);           // 行号必须给出来，现场才能一行一行对
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void TryReadFile_TooFewPairs_RefusesToSolve()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vtd_calib_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "two.csv");
            try
            {
                File.WriteAllText(path, "20,15,7.0,-2.0\n200,15,25.5,-2.4\n");
                Assert.False(PointPairCalib.TryReadFile(path, out _, out string err));
                Assert.Contains("至少 3 组", err);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ------------------------------ 算子层 ------------------------------

        [Fact]
        public void NPointCalib_NoFile_DoesNotThrow_AndSaysWhy()
        {
            var task = new NPointCalibTask();
            using var src = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(9));
            using var dst = task.Execute(src, task.ParamDescriptions.Select(d => d.DefaultValue).ToArray());

            Assert.NotNull(dst);
            Assert.Contains("未标定", task.LastSummary);
            Assert.Null(task.Affine);
            Assert.False(task.Passed);

            var items = task.LastResultItems;
            Assert.NotEmpty(items);
            Assert.Contains(items, it => it.Name == "说明");
            // 没数据时判定必须是"—"，不能给绿灯也不能给红灯
            Assert.Contains(items, it => it.Name == "判定" && it.Value.Contains("—"));
        }

        [Fact]
        public void NPointCalib_WithFile_SolvesWritesAndJudges()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vtd_npcalib_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string csv = Path.Combine(dir, "九点.csv");
            try
            {
                var truth = new Affine2D { A = 0.1, B = 0, C = 5, D = 0, E = 0.1, F = -3 };
                var sb = new System.Text.StringBuilder();
                foreach (var p in MakePairs(truth))
                    sb.AppendLine(string.Format("{0},{1},{2},{3}", p.PxX, p.PxY, p.RobX, p.RobY));
                File.WriteAllText(csv, sb.ToString());

                var task = new NPointCalibTask { NodeText = csv };
                int[] values = task.ParamDescriptions.Select(d => d.DefaultValue).ToArray();
                values[1] = 50;      // 残差上限 0.05mm：无噪声数据必然通过
                using var src = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(9));
                using var dst = task.Execute(src, values);

                Assert.NotNull(dst);
                Assert.NotNull(task.Affine);
                Assert.True(task.Passed, "干净数据的残差应通过 0.05mm 上限：" + task.LastSummary);
                Assert.Equal(0.1, task.Affine.ScaleX, 6);

                // 变换文件必须写出来（换产品换文件靠它）
                string written = Path.Combine(dir, "九点-nine-point.json");
                Assert.True(File.Exists(written), "变换文件应写在点对表同目录：" + written);
                Assert.Contains("\"a\"", File.ReadAllText(written));

                var items = task.LastResultItems;
                Assert.Contains(items, it => it.Name == "缩放（横）");
                Assert.Contains(items, it => it.Name == "残差均方根" && it.State == ResultState.Ok);
                Assert.Contains(items, it => it.Name == "判定" && it.Value == "OK");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void HandEyeCalib_WithFile_RecoversRigidAndFailsLimitWhenNoisy()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vtd_he_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string csv = Path.Combine(dir, "手眼.csv");
            try
            {
                double theta = 8 * Math.PI / 180, s = 0.05;
                var truth = new Affine2D
                {
                    A = s * Math.Cos(theta), B = -s * Math.Sin(theta), C = 12,
                    D = s * Math.Sin(theta), E = s * Math.Cos(theta), F = -7,
                };
                var pairs = MakePairs(truth);
                pairs[3] = new CalibPair(pairs[3].PxX, pairs[3].PxY, pairs[3].RobX + 5, pairs[3].RobY);   // 一个点偏 5mm
                var sb = new System.Text.StringBuilder();
                foreach (var p in pairs)
                    sb.AppendLine(string.Format("{0},{1},{2},{3}", p.PxX, p.PxY, p.RobX, p.RobY));
                File.WriteAllText(csv, sb.ToString());

                var task = new HandEyeCalibTask { NodeText = csv };
                int[] values = task.ParamDescriptions.Select(d => d.DefaultValue).ToArray();
                values[0] = 50;     // 0.05mm 上限
                using var src = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(9));
                using var dst = task.Execute(src, values);

                Assert.NotNull(task.Affine);
                Assert.False(task.Passed, "有一个点偏 5mm 时不该通过 0.05mm 上限");
                Assert.Contains(task.LastResultItems, it => it.Name == "判定" && it.Value == "NG");
                Assert.Contains(task.LastResultItems, it => it.Name == "残差均方根" && it.State == ResultState.Ng);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
