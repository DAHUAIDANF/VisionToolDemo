using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 批量处理端到端：真造两张图 → 真跑一条算子链 → 真写 CSV 和报告。
    ///
    /// 为什么必须端到端：前面所有测试都是拿现成对象拼字符串，
    /// 而 CSV 能不能出来取决于"Run 有没有把 steps 带回 BatchRow"这一环 ——
    /// 那个环断了，前面每个单元测试都还是绿的。
    /// </summary>
    public class BatchEndToEndTests
    {
        [Fact]
        public void 批量跑一条链_CSV与报告都落在输入目录()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vt-batch-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                // 两张有内容的图：纯色图在阈值/边缘类算子上会给出全黑，换成带噪声的更好判断
                for (int k = 0; k < 2; k++)
                {
                    using var img = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(0));
                    var rnd = new Random(7 + k);
                    for (int y = 0; y < 64; y++)
                        for (int x = 0; x < 64; x++)
                            img.Set(y, x, new Vec3b((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)));
                    VisionHelper.ImWriteUnicode(Path.Combine(dir, "img" + k + ".png"), img);
                }

                // 挑一个不需要模板、不需要文本参数的算子：用注册表按"含 灰度"找一个稳的
                string op = VisionTaskRegistry.GetVisionToolNames().FirstOrDefault(n => n.Contains("灰度"))
                            ?? VisionTaskRegistry.GetVisionToolNames().First();
                IVisionTask probe = VisionTaskRegistry.CreateTask(op);
                int[] defaults = probe.ParamDescriptions.Select(p => p.DefaultValue).ToArray();

                var chain = new List<ChainStepData>
                {
                    new ChainStepData { OpName = op, Values = defaults },
                };

                var rows = BatchProcessor.Run(dir, null, chain, null, null, out string report, out string reportPath);

                Assert.Equal(2, rows.Count);
                Assert.All(rows, r => Assert.True(string.IsNullOrEmpty(r.Error), r.Error));
                Assert.All(rows, r => Assert.Single(r.Steps));   // 步骤被带回 BatchRow

                // 每一步都得有结果项（三级兜底保证），否则这张表等于空的
                Assert.All(rows, r => Assert.NotEmpty(r.Steps[0].Results));

                // 报表与结果图同目录（输入目录下的「处理结果」），**不写输入目录**：
                // 现场输入目录常是相机落盘或只读共享盘，写不进去 = 报告丢失；混进源图里还会被打包带走
                string reportDir = BatchProcessor.ResolveReportDir(dir, null);
                Assert.Equal(Path.Combine(dir, BatchProcessor.DefaultOutputFolderName), reportDir);

                string csvPath = Path.Combine(reportDir, BatchProcessor.CsvFileName);
                Assert.True(File.Exists(csvPath), "CSV 没生成：" + csvPath);
                Assert.True(File.Exists(reportPath), "报告没生成");
                Assert.Equal(reportDir, Path.GetDirectoryName(reportPath));
                Assert.False(File.Exists(Path.Combine(dir, BatchProcessor.CsvFileName)),
                    "CSV 不应该写在输入目录里");

                var lines = File.ReadAllLines(csvPath);
                Assert.Equal("文件,判定,节拍ms,步骤,算子,项目,值,单位,公差,余量,状态,原因", lines[0]);
                Assert.True(lines.Length >= 3, "CSV 行数太少：" + lines.Length);
                Assert.Contains(lines, l => l.StartsWith("img0.png,"));
                Assert.Contains(lines, l => l.StartsWith("img1.png,"));

                // 判定只有 OK/NG/— 三种，且这一列必须跟结果面板同源（这里不空）
                Assert.All(rows, r => Assert.Contains(r.Verdict, new[] { "OK", "NG", "—" }));
                Assert.Contains("批量处理报告", report);
                Assert.Contains("结果表(XLSX)：", report);
                Assert.Contains("结果表(CSV)：", report);

                // xlsx 同样要真落盘，且必须是能解开的 zip（解不开＝Excel 打不开）
                string xlsxPath = Path.Combine(reportDir, BatchProcessor.XlsxFileName);
                Assert.True(File.Exists(xlsxPath), "xlsx 没生成：" + xlsxPath);
                using (var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath))
                {
                    Assert.Contains(zip.Entries, e => e.FullName == "xl/worksheets/sheet1.xml");
                    Assert.Contains(zip.Entries, e => e.FullName == "xl/worksheets/sheet2.xml");
                }
                Assert.Contains("结果表(XLSX)：", report);

                // 留一份给外部验证（openpyxl 读一遍）——测试目录本身会被删掉
                try
                {
                    File.Copy(xlsxPath, Path.Combine(Path.GetTempPath(), "vt-last-batch.xlsx"), true);
                }
                catch { }
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
