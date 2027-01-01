using System;
using System.IO;
using System.Linq;
using Xunit;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 启动时存储回收（StorageCleanup）的契约测试。
    ///
    /// 契约来源：StorageCleanup 的注释与调用点（Program.Main 启动时后台执行）。
    /// 这块代码动的是别人的磁盘，最严重的缺陷不是"没删够"，而是"删错了别人的东西"，
    /// 所以主断言是"只删自己命名的目录/文件"，其次才是保留策略与释放字节数。
    /// 命名契约来自 RunRecorder：yyyyMMdd_HHmmss，同一秒重名时加 _n 后缀。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class StorageCleanupTests : IDisposable
    {
        private readonly string _root;
        private readonly string _logDir;

        public StorageCleanupTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "storage-tests-" + Guid.NewGuid().ToString("N"));
            // 日志目录放在被测根目录之外：放进去会变成"外来目录"，干扰"只删自己命名的目录"这条断言
            _logDir = Path.Combine(Path.GetTempPath(), "storage-logs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            // 清理失败会写告警日志：把日志指到临时目录，避免测试往开发机/构建机的真实日志目录里写东西
            AppLog.Initialize(_logDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
            try { Directory.Delete(_logDir, true); } catch { }
        }

        private string MakeDir(string name, int daysOld, int fileBytes = 0)
        {
            string p = Path.Combine(_root, name);
            Directory.CreateDirectory(p);
            if (fileBytes > 0)
            {
                File.WriteAllBytes(Path.Combine(p, "result.bin"), new byte[fileBytes]);
            }
            Directory.SetLastWriteTime(p, DateTime.Now.AddDays(-daysOld));
            return p;
        }

        [Fact]
        public void CleanRunRecords_DeletesExpiredAndKeepsRecent()
        {
            string old1 = MakeDir("20250101_100000", 400, fileBytes: 100);
            string old2 = MakeDir("20250102_100000_1", 200, fileBytes: 100);   // 同秒重名后缀
            string recent = MakeDir("20990101_100000", 1);

            int removed = StorageCleanup.CleanRunRecords(_root, out long freed);

            Assert.Equal(2, removed);
            Assert.False(Directory.Exists(old1));
            Assert.False(Directory.Exists(old2));
            Assert.True(Directory.Exists(recent));
            Assert.True(freed > 0);
        }

        [Fact]
        public void CleanRunRecords_NeverTouchesDirectoriesWithForeignNames()
        {
            // 用户在运行记录根目录里自己放的东西（截图、备份、脚本输出）绝不能被当成历史记录删掉
            string[] foreign = { "logs", "temp-20250101", "20250101", "20250101_100000_bak", "old_100000", "20250101_10" };
            foreach (var name in foreign) MakeDir(name, 500);

            int removed = StorageCleanup.CleanRunRecords(_root, out _);

            Assert.Equal(0, removed);
            foreach (var name in foreign) Assert.True(Directory.Exists(Path.Combine(_root, name)), name + " 被误删");
        }

        [Fact]
        public void CleanRunRecords_KeepsNewestByCountWhenNothingIsOld()
        {
            // 全部是今天生成的（不超龄），但数量超过上限：只允许删最旧的，保留最新的 N 个
            for (int i = 1; i <= 6; i++) MakeDir("2026010" + i + "_120000", 0);

            int removed = StorageCleanup.CleanRunRecords(_root, out _, keepDays: 30, keepCount: 2);

            Assert.Equal(4, removed);
            string[] left = Directory.GetDirectories(_root).Select(Path.GetFileName).OrderBy(n => n).ToArray();
            Assert.Equal(new[] { "20260105_120000", "20260106_120000" }, left);
        }

        [Fact]
        public void CleanRunRecords_ReportsFreedBytesOfDeletedContent()
        {
            MakeDir("20250101_100000", 400, fileBytes: 1024);
            MakeDir("20250102_100000", 400, fileBytes: 512);

            StorageCleanup.CleanRunRecords(_root, out long freed);

            Assert.Equal(1536, freed);
        }

        [Fact]
        public void CleanRunRecords_MissingRoot_IsNoOp()
        {
            Assert.Equal(0, StorageCleanup.CleanRunRecords(Path.Combine(_root, "不存在"), out long freed));
            Assert.Equal(0, freed);
            Assert.Equal(0, StorageCleanup.CleanRunRecords(null, out _));
        }

        [Fact]
        public void CleanScreenshots_DeletesOnlyExpiredPng()
        {
            string expired = Path.Combine(_root, "old.png");
            string fresh = Path.Combine(_root, "new.png");
            string expiredJpg = Path.Combine(_root, "old.jpg");
            File.WriteAllBytes(expired, new byte[100]);
            File.WriteAllBytes(fresh, new byte[100]);
            File.WriteAllBytes(expiredJpg, new byte[100]);
            File.SetLastWriteTime(expired, DateTime.Now.AddDays(-40));
            File.SetLastWriteTime(expiredJpg, DateTime.Now.AddDays(-40));

            int removed = StorageCleanup.CleanScreenshots(_root, out long freed);

            Assert.Equal(1, removed);
            Assert.False(File.Exists(expired));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(expiredJpg));   // 只清 png，别的格式不碰
            Assert.Equal(100, freed);
        }

        [Fact]
        public void CleanScreenshots_DoesNotDescendIntoSubDirectories()
        {
            string sub = Path.Combine(_root, "子目录");
            Directory.CreateDirectory(sub);
            string deep = Path.Combine(sub, "old.png");
            File.WriteAllBytes(deep, new byte[10]);
            File.SetLastWriteTime(deep, DateTime.Now.AddDays(-90));

            StorageCleanup.CleanScreenshots(_root, out _);

            Assert.True(File.Exists(deep));   // 只处理顶层目录，避免误删用户整理的子目录
        }

        [Fact]
        public void FreeBytes_ReturnsReadableValue()
        {
            Assert.True(StorageCleanup.FreeBytes(_root) > 0);
            // 取不到时只允许返回 0，不允许抛（挂载点失效的网络盘）
            Assert.True(StorageCleanup.FreeBytes(Path.Combine(_root, "不存在", "x")) >= 0);
        }
    }
}
