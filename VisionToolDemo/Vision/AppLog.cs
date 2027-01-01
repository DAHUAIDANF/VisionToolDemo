using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// 生产日志（现场排障用）。
    ///
    /// 为什么需要：界面上多数失败路径只弹一次提示，人一关就没有任何证据；无人值守/夜班
    /// 批量跑出问题时更是无据可查。这里提供一个"永远不抛异常"的轻量日志，落到
    /// %LOCALAPPDATA%\VisionToolDemo\logs\app-yyyyMMdd.log，按大小滚动（单文件 8MB，保留最近 5 个）。
    ///
    /// 生产环境的硬约束（比功能更重要）：
    ///   · **绝不抛异常**：磁盘满、目录只读、文件被占用都只能静默降级，不能把产线软件带崩；
    ///   · 线程安全：界面线程、相机线程、批量线程都会调用；
    ///   · 首行带毫秒级时间戳与级别，便于和运行记录（trace/event/result.csv）对齐时间线；
    ///   · 同一内容 1 秒内重复只写一次并计数，避免循环里刷爆磁盘。
    /// </summary>
    public static class AppLog
    {
        private static readonly object _lock = new object();

        /// <summary>单文件上限：超过就滚动（8MB 约可容纳现场数天的正常告警量）</summary>
        private const long MaxBytes = 8L * 1024 * 1024;

        /// <summary>保留的历史日志文件个数（不含当前文件）</summary>
        private const int KeepFiles = 5;

        private static string _dir;
        private static string _file;
        private static bool _broken;          // 目录不可写时置位，后续调用直接跳过（不反复重试拖慢主流程）

        private static string _lastMessage;
        private static string _lastLevel;      // 级别参与去重：同文本不同级别是两条不同的事件（WARN→ERROR 升级）
        private static DateTime _lastTime;
        private static int _suppressed;

        /// <summary>日志目录（未初始化时返回默认目录，不触发创建）</summary>
        public static string Dir => _dir ?? DefaultDir();

        /// <summary>是否启用（默认启用；测试或极端受限环境可关闭）</summary>
        public static bool Enabled { get; set; } = true;

        /// <summary>可在启动时改到别处（如产线要求日志落到程序目录或网络盘）</summary>
        public static void Initialize(string dir = null)
        {
            lock (_lock)
            {
                try
                {
                    _dir = string.IsNullOrWhiteSpace(dir) ? DefaultDir() : dir;
                    Directory.CreateDirectory(_dir);
                    _file = Path.Combine(_dir, "app-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
                    _broken = false;
                    Write("INFO", "日志启动，目录 " + _dir, null);
                }
                catch
                {
                    _broken = true;
                }
            }
        }

        private static string DefaultDir()
        {
            try
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(root))
                    return Path.Combine(root, "VisionToolDemo", "logs");
            }
            catch { }
            // 兜底：程序目录下 logs（便携部署/服务账户两种场景都常用）
            try { return Path.Combine(AppContext.BaseDirectory, "logs"); }
            catch { return "logs"; }
        }

        public static void Info(string message) => Write("INFO", message, null);
        public static void Warn(string message) => Write("WARN", message, null);
        public static void Error(string message) => Write("ERROR", message, null);

        public static void Error(string message, Exception ex) => Write("ERROR", message, ex);
        public static void Warn(string message, Exception ex) => Write("WARN", message, ex);

        /// <summary>写一条日志。任何失败都被吞掉（日志系统不能成为新的故障源）</summary>
        public static void Write(string level, string message, Exception ex)
        {
            if (!Enabled) return;
            lock (_lock)
            {
                try
                {
                    if (_broken) return;
                    if (_file == null) Initialize();

                    DateTime now = DateTime.Now;

                    // 重复消息折叠：同一内容 1 秒内只落一次盘，其余计数，等出现新内容时补一行"重复 N 次"
                    // 折叠条件里必须包含级别：
                    // 现场常见“同一条消息先 WARN 后 ERROR”（重试几次后升级为错误），
                    // 若只看文本，这条 ERROR 会被当成重复吞掉，停机后查日志只剩一条 WARN，
                    // 责任级别和时间点全错——这是最不该出现的误导。
                    if (!string.IsNullOrEmpty(message)
                        && string.Equals(message, _lastMessage, StringComparison.Ordinal)
                        && string.Equals(level, _lastLevel, StringComparison.Ordinal)
                        && (now - _lastTime).TotalSeconds < 1.0)
                    {
                        _suppressed++;
                        _lastTime = now;
                        return;
                    }

                    var sb = new StringBuilder(256);
                    if (_suppressed > 0)
                    {
                        sb.Append(_lastTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
                          .Append("  [INFO] 上一条 [").Append(_lastLevel ?? "INFO").Append("] 重复 ")
                          .Append(_suppressed.ToString(CultureInfo.InvariantCulture)).AppendLine(" 次");
                        _suppressed = 0;
                    }

                    sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                      .Append("  [").Append(level).Append("]  ")
                      .AppendLine(message ?? "");

                    if (ex != null)
                    {
                        sb.AppendLine("    异常：" + ex.GetType().Name + "：" + ex.Message);
                        if (!string.IsNullOrEmpty(ex.StackTrace)) sb.AppendLine(ex.StackTrace);
                        if (ex.InnerException != null)
                            sb.AppendLine("    内层：" + ex.InnerException.GetType().Name + "：" + ex.InnerException.Message);
                    }

                    RollIfNeeded();
                    File.AppendAllText(_file, sb.ToString(), new UTF8Encoding(false));
                    _lastMessage = message;
                    _lastLevel = level;
                    _lastTime = now;
                }
                catch
                {
                    // 写失败（磁盘满/只读/占用）→ 本次会话不再尝试，避免每次调用都阻塞
                    _broken = true;
                }
            }
        }

        /// <summary>超过上限就滚动：当前文件改名为带时间戳的归档，并只保留最近 KeepFiles 个</summary>
        private static void RollIfNeeded()
        {
            try
            {
                var fi = new FileInfo(_file);
                if (!fi.Exists || fi.Length < MaxBytes) return;

                string archive = Path.Combine(Path.GetDirectoryName(_file) ?? ".",
                    "app-" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".log");
                File.Move(_file, archive);

                // 清理过旧归档（按写入时间，保留最近 KeepFiles 个）
                string dir = Path.GetDirectoryName(_file);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                var olds = new DirectoryInfo(dir).GetFiles("app-*.log");
                if (olds.Length <= KeepFiles) return;
                Array.Sort(olds, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                for (int i = KeepFiles; i < olds.Length; i++)
                {
                    try { olds[i].Delete(); } catch { }
                }
            }
            catch
            {
                // 滚动失败不影响继续写（大不了这个文件超过 8MB）
            }
        }
    }
}
