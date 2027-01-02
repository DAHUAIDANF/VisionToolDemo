using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Pipeline;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 生产级加固回归：xlsx 数值边界、算子链/流水线文件健壮性、浏览器协议校验、
    /// 自动化循环输出图释放与批量取消。
    /// </summary>
[Collection(AutomationGlobals.CollectionName)]
    public class ProductionHardeningTests : IDisposable
    {
        private static string ReadSheet1(byte[] xlsxBytes)
        {
            using var ms = new MemoryStream(xlsxBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            var e = zip.GetEntry("xl/worksheets/sheet1.xml");
            using var s = e.Open();
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd();
        }

        [Fact]
        public void Xlsx_NaN与Infinity与带空白前导零必须留作文本()
        {
            var rows = new List<BatchRow>
            {
                new BatchRow
                {
                    File = "n.png", Verdict = "—", Ms = 1,
                    Steps = new List<ChainStepResult>
                    {
                        new ChainStepResult
                        {
                            OpName = "某算子", Ms = 1, Ok = true,
                            Results = new List<ResultItem>
                            {
                                R.Text("非数", "NaN"),
                                R.Text("无穷", "Infinity"),
                                R.Text("带空格料号", " 00123"),
                                R.Text("负前导零", "-00123"),
                                R.Text("负数", "-1.5"),
                            },
                        },
                    },
                },
            };

            string sheet = ReadSheet1(XlsxWriter.Build(BatchProcessor.BuildWorkbook(rows)));

            Assert.DoesNotContain("<v>NaN</v>", sheet);
            Assert.DoesNotContain("<v>Infinity</v>", sheet);
            Assert.DoesNotContain("<v> 00123</v>", sheet);
            Assert.DoesNotContain("<v>-00123</v>", sheet);
            Assert.Contains(" 00123", sheet);          // 带空白前导零文本原样保留
            Assert.Contains("-00123", sheet);
            Assert.Contains("<v>-1.5</v>", sheet);     // 普通负数仍写成数值
        }

        [Fact]
        public void 算子链_缺少算子名或null元素在加载阶段报错()
        {
            Assert.Throws<InvalidOperationException>(() => OperatorChain.FromJson("[{\"OpName\":\"\"}]"));
            Assert.Throws<InvalidOperationException>(() => OperatorChain.FromJson("[null]"));
            Assert.Empty(OperatorChain.FromJson("null"));
            Assert.Empty(OperatorChain.FromJson("[]"));
        }

        [Fact]
        public void 算子链_运行时空步骤按失败返回不空引用()
        {
            using var src = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(0));
            var steps = new List<ChainStepData> { null };
            var outp = OperatorChain.Run(steps, src, out var results, out string error);
            Assert.Null(outp);
            Assert.Contains("空步骤", error);
            Assert.Single(results);
            Assert.False(results[0].Ok);
        }

        [Fact]
        public void 流水线_加载损坏文件不清空已有步骤且保存不残留临时文件()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vt-pipe-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                string op = VisionTaskRegistry.GetVisionToolNames().First();
                IVisionTask probe = VisionTaskRegistry.CreateTask(op);
                var pipe = new VisionPipeline();
                pipe.Steps.Add(new PipelineStep(probe, probe.ParamDescriptions.Select(p => p.DefaultValue).ToArray()));

                string badFile = Path.Combine(dir, "bad.json");
                File.WriteAllText(badFile, "[{\"TaskName\":\"不存在的算子\"}]");
                Assert.ThrowsAny<Exception>(() => pipe.LoadFromFile(badFile));
                Assert.Single(pipe.Steps);                          // 原步骤未被清空
                Assert.Same(probe, pipe.Steps[0].Task);

                string nullFile = Path.Combine(dir, "null.json");
                File.WriteAllText(nullFile, "null");
                Assert.Throws<InvalidOperationException>(() => pipe.LoadFromFile(nullFile));
                Assert.Single(pipe.Steps);

                string goodFile = Path.Combine(dir, "good.json");
                pipe.SaveToFile(goodFile);
                Assert.True(File.Exists(goodFile));
                Assert.False(File.Exists(goodFile + ".tmp"));      // 临时文件已替换掉
                Assert.Contains(op, File.ReadAllText(goodFile));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Fact]
        public void 浏览器_打开网址只允许http与https()
        {
            bool oldDry = AutomationContext.DryRun;
            AutomationContext.DryRun = true;
            try
            {
                using var src = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(0));
                var task = new BrowserTask();
                int[] p = { 0, 6, 0 };   // 自动浏览器 / 动作=打开网址 / 找不到不中止

                task.NodeStringProvider = slot => slot == 1 ? "file:///C:/Windows/System32/calc.exe" : "";
                using (var dst = task.Execute(src, p))
                {
                    Assert.True(task.Skipped);
                    Assert.Contains("http/https", task.LastSummary);
                }

                task = new BrowserTask { NodeStringProvider = slot => slot == 1 ? "https://example.com" : "" };
                using (var dst = task.Execute(src, p))
                {
                    Assert.False(task.Skipped);
                    Assert.Contains("干跑", task.LastSummary);
                }
            }
            finally
            {
                AutomationContext.DryRun = oldDry;
            }
        }

        [Fact]
        public void 自动化结果_同一节点重复输出会释放被覆盖的旧图()
        {
            var result = new AutomationRunResult();
            var oldImg = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(0));
            var newImg = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(1));
            try
            {
                result.SetNodeImage(1, oldImg);
                result.SetNodeImage(1, newImg);
                Assert.Same(newImg, result.NodeImages[1]);
                Assert.Throws<ObjectDisposedException>(() => oldImg.Empty());
            }
            finally
            {
                result.DisposeImages();
            }
        }

        [Fact]
        public void 批量处理_取消后不再处理后续图片但仍导出报告()
        {
            string dir = Path.Combine(Path.GetTempPath(), "vt-cancel-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                using (var img = new Mat(32, 32, MatType.CV_8UC3, Scalar.All(100)))
                {
                    VisionHelper.ImWriteUnicode(Path.Combine(dir, "a.png"), img);
                    VisionHelper.ImWriteUnicode(Path.Combine(dir, "b.png"), img);
                }
                string op = VisionTaskRegistry.GetVisionToolNames().First();
                IVisionTask probe = VisionTaskRegistry.CreateTask(op);
                var chain = new List<ChainStepData>
                {
                    new ChainStepData { OpName = op, Values = probe.ParamDescriptions.Select(p => p.DefaultValue).ToArray() },
                };

                using var cts = new CancellationTokenSource();
                cts.Cancel();
                var rows = BatchProcessor.Run(dir, null, chain, null, null,
                    out string report, out string reportPath, cts.Token);

                Assert.Empty(rows);
                Assert.True(File.Exists(reportPath), "已取消时报告仍应写出");
                Assert.Contains("批量处理报告", report);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    
        /// <summary>用例结束复位干跑开关：它是进程级静态，只开不关会污染同集合里的后续类
        /// （典型表现：标定不写变换文件、批量续跑判为失败，单独跑这些用例却是好的）。</summary>
        public void Dispose()
        {
            AutomationContext.DryRun = false;
            AutomationContext.BeginRound();
        }
}
}
