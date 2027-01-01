using System;
using System.IO;
using System.Linq;
using Xunit;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 生产日志（AppLog）的契约测试。
    ///
    /// 契约来源：AppLog 的类注释（"绝不抛异常""级别+毫秒时间戳""重复折叠""按大小滚动"）。
    /// 现场价值在于：日志是停机后唯一的证据来源，所以"该落的没落"和"把程序带崩"都算严重缺陷。
    ///
    /// 每个用例自己 Initialize 一个独立目录：
    /// AppLog 是进程级静态状态，_broken / 去重窗口 / 当前文件名都跨用例残留，
    /// Initialize 是唯一会把 _broken 复位、把文件重定向到新目录的入口。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class AppLogTests : IDisposable
    {
        private readonly string _dir;

        public AppLogTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "applog-tests-" + Guid.NewGuid().ToString("N"));
            AppLog.Enabled = true;
            AppLog.Initialize(_dir);
        }

        public void Dispose()
        {
            AppLog.Enabled = true;
            // 把日志指回一个公共临时目录：否则后续测试继续往"已删除的目录"里建文件（会在 Temp 下不断留垃圾）
            AppLog.Initialize(Path.Combine(Path.GetTempPath(), "visiontool-tests-logs"));
            try { Directory.Delete(_dir, true); } catch { }
        }

        private string LogText()
        {
            string file = Directory.GetFiles(_dir, "app-*.log")
                .Where(f => !f.Contains("_"))     // 归档名带下划线时间戳，这里只读当天文件
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            Assert.NotNull(file);
            return File.ReadAllText(file);
        }

        [Fact]
        public void Initialize_CreatesDirectoryAndWritesStartupLine()
        {
            Assert.True(Directory.Exists(_dir));
            Assert.Contains("日志启动", LogText());
            Assert.Equal(_dir, AppLog.Dir);
        }

        [Fact]
        public void Levels_AreTaggedAndCarryMillisecondTimestamp()
        {
            string msg = "级别测试-" + Guid.NewGuid().ToString("N");
            AppLog.Info(msg + "-i");
            AppLog.Warn(msg + "-w");
            AppLog.Error(msg + "-e");

            string text = LogText();
            Assert.Contains("[INFO]  " + msg + "-i", text);
            Assert.Contains("[WARN]  " + msg + "-w", text);
            Assert.Contains("[ERROR]  " + msg + "-e", text);
            // 时间戳精确到毫秒，便于和运行记录的 result.csv / trace.json 对齐时间线
            Assert.Matches(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}  \[INFO\]", text);
        }

        [Fact]
        public void ErrorWithException_RecordsTypeMessageAndStackTrace()
        {
            string msg = "相机异常-" + Guid.NewGuid().ToString("N");
            try { throw new InvalidOperationException("设备未就绪"); }
            catch (Exception ex) { AppLog.Error(msg, ex); }

            string text = LogText();
            Assert.Contains(msg, text);
            Assert.Contains("异常：InvalidOperationException：设备未就绪", text);
            Assert.Contains("at ", text);   // 堆栈行
        }

        [Fact]
        public void SameLevelSameMessage_WithinOneSecond_IsFoldedAndCounted()
        {
            string msg = "循环告警-" + Guid.NewGuid().ToString("N");
            AppLog.Warn(msg);
            AppLog.Warn(msg);
            AppLog.Warn(msg);
            AppLog.Info("换个内容-" + Guid.NewGuid().ToString("N"));   // 触发补写"重复 N 次"

            string text = LogText();
            Assert.Equal(1, CountOccurrences(text, "[WARN]  " + msg));
            Assert.Contains("重复 2 次", text);
        }

        [Fact]
        public void DifferentLevelSameMessage_IsNotSwallowed()
        {
            // 同一句话先 WARN 后 ERROR 是现场常见情况（先告警，重试几次后升级为错误）。
            // 若去重只看消息文本，这条 ERROR 会被当成"重复"吞掉——停机后查日志只剩一条 WARN，
            // 责任级别和时间点全错。级别必须参与去重判断。
            string msg = "相机连续丢帧-" + Guid.NewGuid().ToString("N");
            AppLog.Warn(msg);
            AppLog.Error(msg);

            string text = LogText();
            Assert.Contains("[WARN]  " + msg, text);
            Assert.Contains("[ERROR]  " + msg, text);
        }

        [Fact]
        public void DirectoryDeletedAfterInit_DoesNotThrow()
        {
            Directory.Delete(_dir, true);

            // 日志系统不能成为新的故障源：目录被清理脚本删掉时只允许静默降级
            AppLog.Info("目录已删除-" + Guid.NewGuid().ToString("N"));
            AppLog.Error("目录已删除-异常-" + Guid.NewGuid().ToString("N"), new Exception("x"));
        }

        [Fact]
        public void Disabled_WritesNothing()
        {
            AppLog.Enabled = false;
            string before = LogText();
            AppLog.Error("不该出现的-" + Guid.NewGuid().ToString("N"));
            AppLog.Enabled = true;

            Assert.Equal(before, LogText());
        }

        [Fact]
        public void OversizedFile_RollsAndKeepsCurrentFileSmall()
        {
            // 单文件上限 8MB：用 11 条各约 1MB 的不同内容把它顶过阈值
            // （8MB = 8,388,608 字节，8 条 1MB 还不够，第 9 条起才可能触发滚动）
            string pad = new string('x', 1000 * 1000);
            for (int i = 0; i < 11; i++)
                AppLog.Info("填充-" + i + "-" + Guid.NewGuid().ToString("N") + pad);

            string[] archives = Directory.GetFiles(_dir, "app-*_*.log");
            Assert.NotEmpty(archives);
            Assert.True(new FileInfo(archives[0]).Length > 0);
            // 滚动后当天文件重新从空开始长，不该仍停在 8MB 以上
            Assert.True(new FileInfo(Directory.GetFiles(_dir, "app-*.log").First(f => !f.Contains("_"))).Length
                        < 8L * 1024 * 1024);
        }

        private static int CountOccurrences(string text, string needle)
        {
            int count = 0, idx = 0;
            while ((idx = text.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0) { count++; idx += needle.Length; }
            return count;
        }

        [Fact]
        public void ConcurrentWrites_AllLandWithoutCorruption()
        {
            // 界面线程、相机线程、批量线程会同时写日志：不允许抛异常，也不允许写出半行
            var msgs = Enumerable.Range(0, 40).Select(i => "并发-" + i + "-" + Guid.NewGuid().ToString("N")).ToArray();
            System.Threading.Tasks.Parallel.ForEach(msgs, m => AppLog.Info(m));

            string text = LogText();
            foreach (var m in msgs) Assert.Contains(m, text);
        }
    }
}
