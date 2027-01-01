using System;
using System.IO;
using System.Text;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 训练日志落盘：一次训练一个文件，写到 %APPDATA%\VisionToolDemo\logs\train-yyyyMMdd-HHmmss.log。
    ///
    /// 为什么要有它：界面上那份日志是"内存里最近的 4 万字"，滚动窗口会裁掉老内容，
    /// 关掉软件就没了 —— 而训练失败、收敛不好这些事往往要回头翻几十分钟前的日志。
    ///
    /// 写入策略：先进内存缓冲，攒到 <see cref="FlushChars"/> 字符再落盘一次（避免每行一次 IO），
    /// Dispose/Flush 时把剩余部分写完。写文件失败不影响界面日志（返回 null / 静默丢弃）。
    /// </summary>
    public sealed class TrainLogFile : IDisposable
    {
        /// <summary>缓冲到多少字符就落盘一次（约 200~400 行）</summary>
        public const int FlushChars = 16_000;

        private readonly object _lock = new();
        private readonly StringBuilder _pending = new();
        private StreamWriter _writer;
        private bool _disposed;

        /// <summary>日志文件完整路径；创建失败时为 null</summary>
        public string Path { get; private set; }

        private TrainLogFile() { }

        /// <summary>测试用：把日志目录指到临时目录（生产环境保持 null）</summary>
        public static string FolderOverride { get; set; }

        public static string Folder
        {
            get
            {
                if (!string.IsNullOrEmpty(FolderOverride)) return FolderOverride;
                string root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                return System.IO.Path.Combine(root, "VisionToolDemo", "logs");
            }
        }

        /// <summary>文件名：train-20270101-164304.log（按开始时间命名，便于对上"那次训练"）</summary>
        public static string BuildFileName(DateTime when)
            => "train-" + when.ToString("yyyyMMdd-HHmmss") + ".log";

        /// <summary>
        /// 开一个日志文件（同名已存在时自动加 -2/-3…，同一秒内连开两个也不会互相覆盖）。
        /// 目录建不出来/文件打不开时返回 null（调用方退回只写界面日志）。
        /// </summary>
        public static TrainLogFile TryCreate(DateTime when, string folder = null)
        {
            try
            {
                string dir = string.IsNullOrEmpty(folder) ? Folder : folder;
                Directory.CreateDirectory(dir);
                string baseName = System.IO.Path.GetFileNameWithoutExtension(BuildFileName(when));
                string path = System.IO.Path.Combine(dir, baseName + ".log");
                int seq = 1;
                while (File.Exists(path))
                    path = System.IO.Path.Combine(dir, baseName + "-" + (++seq) + ".log");

                var f = new TrainLogFile { Path = path };
                // FileShare.Read：日志正在写的时候也能被记事本/编辑器打开看
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                f._writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
                return f;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>追加一段文本（自带换行）。缓冲满 <see cref="FlushChars"/> 自动落盘。线程安全。</summary>
        public void Write(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            lock (_lock)
            {
                if (_disposed || _writer == null) return;
                _pending.Append(text).Append('\n');
                if (_pending.Length >= FlushChars) FlushLocked();
            }
        }

        /// <summary>把缓冲写进磁盘并 flush（写失败就丢弃这段，不让日志把训练搞挂）</summary>
        public void Flush()
        {
            lock (_lock) FlushLocked();
        }

        private void FlushLocked()
        {
            if (_disposed || _writer == null) return;
            if (_pending.Length == 0) return;
            try
            {
                _writer.Write(_pending.ToString());
                _writer.Flush();
            }
            catch
            {
                // 磁盘满/被删：丢掉这段，下次还失败就一直丢，界面日志照常
            }
            _pending.Clear();
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                FlushLocked();
                _disposed = true;
                try { _writer?.Dispose(); } catch { }
                _writer = null;
            }
        }

        /// <summary>丢弃缓冲并删除本次日志文件（给测试/清理用；界面不使用）</summary>
        public void DeleteFile()
        {
            string path;
            lock (_lock)
            {
                _disposed = true;
                try { _writer?.Dispose(); } catch { }
                _writer = null;
                _pending.Clear();
                path = Path;
            }
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
