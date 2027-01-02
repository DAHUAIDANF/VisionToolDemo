using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// "批量报表与运行留档必须原子写 + 失败必须留痕"的接线回归测试。
    ///
    /// 背景：SafeFile 本身有契约测试（SafeFileTests），但批量报告（txt/csv/xlsx）和
    /// 自动化运行留档（graph/trace/event/result.csv/report.html）原本是裸 File.WriteAllText，
    /// 断电留下的是半截文件；失败还被 `catch { }` 吞掉，现场只能看到"没有报表"。
    /// 这里断言的是**调用方接线**：写成功、覆盖干净、失败不抛且返回空串、不留 .tmp。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class SafeWriteWiringTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _logDir;

        public SafeWriteWiringTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "safewrite-tests-" + Guid.NewGuid().ToString("N"));
            _logDir = Path.Combine(_dir, "logs");
            Directory.CreateDirectory(_dir);
            AppLog.Enabled = true;
            AppLog.Initialize(_logDir);
        }

        public void Dispose()
        {
            AppLog.Enabled = true;
            AppLog.Initialize(Path.Combine(Path.GetTempPath(), "visiontool-tests-logs"));
            try { Directory.Delete(_dir, true); } catch { }
        }

        private static List<BatchRow> Rows(params string[] files)
        {
            return files.Select(f => new BatchRow
            {
                File = f,
                Ok = true,
                Verdict = "OK",
                Ms = 12,
                Summary = "模板匹配: 命中 1",
            }).ToList();
        }

        private string[] TmpLeftovers(string root)
            => Directory.Exists(root)
                ? Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories)
                : Array.Empty<string>();

        // ==================== CSV ====================

        [Fact]
        public void 批量Csv_带BOM_Excel打开中文不乱码()
        {
            string path = BatchProcessor.WriteCsv(Rows("a.png", "b.png"), _dir);

            Assert.False(string.IsNullOrEmpty(path));
            byte[] head = File.ReadAllBytes(path).Take(3).ToArray();
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, head);
        }

        [Fact]
        public void 批量Csv_覆盖写不留上一批的尾巴()
        {
            string first = BatchProcessor.WriteCsv(Rows("a.png", "b.png", "c.png", "d.png"), _dir);
            long len1 = new FileInfo(first).Length;

            // 第二批只有一行：旧内容比新内容长得多，若用"覆盖但不清零"的写法，尾部会残留上一批的数据
            string second = BatchProcessor.WriteCsv(Rows("e.png"), _dir);
            string text = File.ReadAllText(second, Encoding.UTF8);

            Assert.Equal(first, second);
            Assert.True(new FileInfo(second).Length < len1);
            Assert.Contains("e.png", text);
            Assert.DoesNotContain("d.png", text);
            Assert.Empty(TmpLeftovers(_dir));
        }

        [Fact]
        public void 批量Csv_目标目录不存在时会自己建目录并写成功()
        {
            // SafeFile 会先 CreateDirectory：比裸 File.WriteAllText 更强（后者直接抛 DirectoryNotFound）
            string missing = Path.Combine(_dir, "不存在的子目录");
            string path = BatchProcessor.WriteCsv(Rows("a.png"), missing);

            Assert.False(string.IsNullOrEmpty(path));
            Assert.True(Directory.Exists(missing));
            Assert.True(File.Exists(path));
        }

        // ==================== XLSX ====================

        [Fact]
        public void 批量Xlsx_能写出可被识别为zip的工作簿()
        {
            string path = BatchProcessor.WriteXlsx(Rows("a.png", "b.png"), _dir);

            Assert.False(string.IsNullOrEmpty(path));
            byte[] head = File.ReadAllBytes(path).Take(2).ToArray();
            Assert.Equal(new byte[] { 0x50, 0x4B }, head);   // xlsx 本质是 zip
            Assert.Empty(TmpLeftovers(_dir));
        }

        [Fact]
        public void 批量Xlsx_重复导出同一目录能覆盖且不留tmp()
        {
            string p1 = BatchProcessor.WriteXlsx(Rows("a.png"), _dir);
            string p2 = BatchProcessor.WriteXlsx(Rows("b.png", "c.png"), _dir);

            Assert.Equal(p1, p2);
            Assert.True(new FileInfo(p2).Length > 0);
            Assert.Empty(TmpLeftovers(_dir));
        }

        [Fact]
        public void 批量Xlsx_目标目录不存在时返回空串且不抛()
        {
            string missing = Path.Combine(_dir, "没有这个目录");
            string path = BatchProcessor.WriteXlsx(Rows("a.png"), missing);

            Assert.Equal("", path);
            Assert.Contains("xlsx 报表写盘失败", ReadLog());
        }

        // ==================== Run 的前置失败 ====================

        [Fact]
        public void 批量运行_输入目录不存在时报告里说清楚且不抛()
        {
            var rows = BatchProcessor.Run(Path.Combine(_dir, "无此目录"), _dir, null, null, null,
                out string report, out string reportPath);

            Assert.Empty(rows);
            Assert.Contains("输入文件夹不存在", report);
            Assert.Equal("", reportPath);
            Assert.Contains("批量处理未开始", ReadLog());
        }

        [Fact]
        public void 批量运行_算子链为空时报告里说清楚()
        {
            var rows = BatchProcessor.Run(_dir, Path.Combine(_dir, "out"), new List<ChainStepData>(), null, null,
                out string report, out _);

            Assert.Empty(rows);
            Assert.Contains("算子链是空的", report);
        }

        [Fact]
        public void 批量运行_输出目录建不出来时报告里说清楚()
        {
            // 用一个"文件"当父目录：CreateDirectory 必然失败
            string blocker = Path.Combine(_dir, "blocker.txt");
            File.WriteAllText(blocker, "x");
            string badOut = Path.Combine(blocker, "out");
            var chain = new List<ChainStepData> { new ChainStepData { OpName = "阈值分割" } };

            var rows = BatchProcessor.Run(_dir, badOut, chain, null, null, out string report, out _);

            Assert.Empty(rows);
            Assert.Contains("建不了输出目录", report);
            Assert.Contains("批量处理未开始", ReadLog());
        }

        // ==================== 自动化运行留档 ====================

        [Fact]
        public void 运行留档_原子写出graphJson且不留tmp()
        {
            string root = Path.Combine(_dir, "运行记录");
            RunRecorder.RootDirOverride = root;
            try
            {
                var graph = new AutomationGraph();
                graph.Add(AutoNodeKind.Start, 10, 10);
                var result = new AutomationRunResult { Ok = true, TotalMs = 123 };

                string dir = RunRecorder.Save(graph, result, new[] { "第 1 步完成" });

                Assert.False(string.IsNullOrEmpty(dir));
                Assert.True(Directory.Exists(dir));
                Assert.True(File.Exists(Path.Combine(dir, "graph.json")));
                // 图快照必须能再读回来（旧图找回就靠它）
                Assert.NotEqual("", File.ReadAllText(Path.Combine(dir, "graph.json")));
                Assert.Empty(TmpLeftovers(root));
            }
            finally
            {
                RunRecorder.RootDirOverride = null;
            }
        }

        // ==================== 运行记录列表的时间/步数（单行摘要） ====================

        [Fact]
        public void 运行留档_写单行摘要且ListFast能读到步数与耗时()
        {
            string root = Path.Combine(_dir, "运行记录");
            RunRecorder.RootDirOverride = root;
            try
            {
                var graph = new AutomationGraph();
                graph.Add(AutoNodeKind.Start, 10, 10);
                var result = new AutomationRunResult { Ok = true, TotalMs = 37, Steps = 6 };

                string dir = RunRecorder.Save(graph, result, new[] { "第 1 步完成" });
                string sum = Path.Combine(dir, RunRecorder.SummaryFileName);
                Assert.True(File.Exists(sum), "必须写出单行摘要，界面列表靠它显示步数/耗时");
                // 单行：tab 分隔 5 段（判定 / 结论 / 步数 / 耗时 / 错误）
                string[] f = File.ReadAllText(sum).Split('\t');
                Assert.Equal(5, f.Length);
                Assert.Equal("1", f[0]);
                Assert.Equal("6", f[2]);
                Assert.Equal("37", f[3]);

                // ListFast 不解析 event.json，但要能给出真实步数与耗时（曾经永远 0ms 0 步）
                var info = RunRecorder.ListFast(10).FirstOrDefault(r => r.Dir == dir);
                Assert.NotNull(info);
                Assert.Equal(6, info.Steps);
                Assert.Equal(37L, info.TotalMs);
                Assert.True(info.Ok);
            }
            finally
            {
                RunRecorder.RootDirOverride = null;
            }
        }

        private string ReadLog()
        {
            if (!Directory.Exists(_logDir)) return "";
            var file = Directory.GetFiles(_logDir, "app-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            return file == null ? "" : File.ReadAllText(file);
        }
    }
}
