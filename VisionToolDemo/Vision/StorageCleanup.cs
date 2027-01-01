using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// 存储自动回收。
    ///
    /// 为什么需要：产线机器上程序是"装一次、跑几年"。运行记录（每轮一个目录，含 graph/trace/
    /// 截图/结果图）与截图目录只增不减，几个月就能把 C 盘塞满；磁盘一满，配置写不进、
    /// 结果图存不出，现场看到的是"程序莫名报错"，很难联想到是磁盘。
    ///
    /// 策略（保守优先，只删自己生成的东西）：
    ///   · 运行记录：只匹配 yyyyMMdd_HHmmss 形式的目录，超过 30 天或数量超过 500 就删旧的；
    ///   · 截图目录：只删 *.png 且超过 30 天；子目录不碰；
    ///   · 任何异常都吞掉（清理失败不能让程序起不来），结果写日志；
    ///   · 启动时在后台线程跑，不拖慢启动。
    /// </summary>
    public static class StorageCleanup
    {
        /// <summary>保留天数（超过即删）</summary>
        public const int KeepDays = 30;

        /// <summary>运行记录最多保留的轮次数（按目录名，越多越占空间）</summary>
        public const int KeepRunRecords = 500;

        /// <summary>磁盘剩余空间告警阈值（1GB）：低于这个值写 WARN，提醒现场清盘</summary>
        public const long LowDiskBytes = 1024L * 1024 * 1024;

        private static readonly Regex RunDirPattern =
            new Regex(@"^\d{8}_\d{6}(_\d+)?$", RegexOptions.Compiled);

        /// <summary>
        /// 启动时调用：后台线程清理 + 磁盘空间检查（不阻塞启动）。
        /// 两个目录由调用方传入（默认取运行记录与截图目录），这样这条逻辑不依赖界面/算子层，可独立测试。
        /// </summary>
        public static void CleanupAtStartup(string runRoot, string shotRoot)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    long before = FreeBytes(runRoot);
                    int recDirs = CleanRunRecords(runRoot, out long freed1);
                    int shots = CleanScreenshots(shotRoot, out long freed2);

                    if (recDirs > 0 || shots > 0)
                    {
                        AppLog.Info(string.Format(CultureInfo.InvariantCulture,
                            "存储清理：删除运行记录 {0} 个目录、过期截图 {1} 个，释放约 {2} MB",
                            recDirs, shots, (freed1 + freed2) / (1024 * 1024)));
                    }

                    long free = FreeBytes(runRoot);
                    if (free > 0 && free < LowDiskBytes)
                    {
                        AppLog.Warn(string.Format(CultureInfo.InvariantCulture,
                            "磁盘空间不足：可用 {0} MB（阈值 {1} MB）。请清理运行记录/截图或扩容，否则配置与结果图可能写失败。",
                            free / (1024 * 1024), LowDiskBytes / (1024 * 1024)));
                    }
                    else if (before > 0 && free > 0)
                    {
                        AppLog.Info(string.Format(CultureInfo.InvariantCulture, "磁盘可用空间：{0} MB", free / (1024 * 1024)));
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn("存储清理失败（不影响运行）", ex);
                }
            });
        }

        /// <summary>清理运行记录目录：返回删除的目录数，freed 为释放字节数</summary>
        public static int CleanRunRecords(string root, out long freed,
            int keepDays = KeepDays, int keepCount = KeepRunRecords)
        {
            freed = 0;
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return 0;

            DirectoryInfo[] dirs;
            try
            {
                dirs = new DirectoryInfo(root).GetDirectories();
            }
            catch { return 0; }

            var mine = new System.Collections.Generic.List<DirectoryInfo>();
            foreach (var d in dirs)
            {
                // 只认自己的命名（yyyyMMdd_HHmmss 或带 _n 后缀），别的目录一律不碰
                if (RunDirPattern.IsMatch(d.Name)) mine.Add(d);
            }
            mine.Sort((a, b) => b.Name.CompareTo(a.Name));   // 目录名按时间排序，新的在前

            DateTime cutoff = DateTime.Now.AddDays(-keepDays);
            int removed = 0;

            for (int i = 0; i < mine.Count; i++)
            {
                var d = mine[i];
                bool tooMany = i >= keepCount;
                bool tooOld = d.LastWriteTime < cutoff;
                if (!tooMany && !tooOld) continue;

                long size = DirSize(d);
                try
                {
                    d.Delete(true);
                    freed += size;
                    removed++;
                }
                catch (Exception ex)
                {
                    AppLog.Warn("存储清理：删不掉 " + d.FullName + " —— " + ex.Message);
                }
            }
            return removed;
        }

        /// <summary>清理截图目录里过期的 png：返回删除的文件数</summary>
        public static int CleanScreenshots(string dir, out long freed, int keepDays = KeepDays)
        {
            freed = 0;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;

            DateTime cutoff = DateTime.Now.AddDays(-keepDays);
            int removed = 0;
            try
            {
                foreach (var f in new DirectoryInfo(dir).GetFiles("*.png"))
                {
                    if (f.LastWriteTime >= cutoff) continue;
                    long size = f.Length;
                    try { f.Delete(); freed += size; removed++; } catch { }
                }
            }
            catch { }
            return removed;
        }

        /// <summary>目录总大小（失败返回 0，仅用于日志估算）</summary>
        private static long DirSize(DirectoryInfo d)
        {
            long total = 0;
            try
            {
                foreach (var f in d.GetFiles("*", SearchOption.AllDirectories))
                {
                    try { total += f.Length; } catch { }
                }
            }
            catch { }
            return total;
        }

        /// <summary>所在卷可用字节数（取不到返回 0）</summary>
        public static long FreeBytes(string path)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(root)) return 0;
                var drive = new DriveInfo(root);
                return drive.IsReady ? drive.AvailableFreeSpace : 0;
            }
            catch { return 0; }
        }
    }
}
