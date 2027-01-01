using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// 通信日志：只记录"状态变化类"事件（连接、断开、超时、CRC 失败、自动重连、掉线），
    /// 不记录每帧成功，避免产线 7x24 跑时把磁盘刷爆。
    /// 内存保留最近 200 条供界面查看；同时按天落盘 %APPDATA%\VisionToolDemo\logs\comm-yyyyMMdd.log，
    /// 单文件超过 256KB 时滚动成 .1（只保留一份旧文件）。
    /// </summary>
    public static class CommLog
    {
        private const int MaxRing = 200;
        private const long MaxBytes = 256 * 1024;
        private static readonly object _lk = new();
        private static readonly List<string> _ring = new(MaxRing);
        private static bool _diskFailed;

        /// <summary>日志目录</summary>
        public static string Dir()
            => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionToolDemo", "logs");

        /// <summary>当天日志文件完整路径</summary>
        public static string FilePath()
            => Path.Combine(Dir(), "comm-" + DateTime.Now.ToString("yyyyMMdd") + ".log");

        /// <summary>写一条日志。tag 用 CAM / PLC / NET / SER。</summary>
        public static void Write(string tag, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " [" + tag + "] " + text;
            lock (_lk)
            {
                _ring.Add(line);
                if (_ring.Count > MaxRing) _ring.RemoveRange(0, _ring.Count - MaxRing);
                try
                {
                    Directory.CreateDirectory(Dir());
                    string path = FilePath();
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        string old = path + ".1";
                        try { if (File.Exists(old)) File.Delete(old); } catch { }
                        try { File.Move(path, old); } catch { }
                    }
                    File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
                    _diskFailed = false;
                }
                catch
                {
                    // 磁盘写不进去（只读/占满）不能影响生产：仅首次失败提示一次，之后只留内存日志
                    if (!_diskFailed)
                    {
                        _diskFailed = true;
                        _ring.Add(DateTime.Now.ToString("HH:mm:ss.fff") + " [SYS] 通信日志写盘失败，改为仅内存保留");
                    }
                }
            }
        }

        /// <summary>最近 n 条（界面展示用，新的在最后）</summary>
        public static string[] Tail(int n)
        {
            lock (_lk)
            {
                int take = Math.Clamp(n, 1, _ring.Count == 0 ? 1 : _ring.Count);
                if (_ring.Count == 0) return Array.Empty<string>();
                var r = new string[Math.Min(take, _ring.Count)];
                _ring.CopyTo(_ring.Count - r.Length, r, 0, r.Length);
                return r;
            }
        }

        /// <summary>清空内存日志（磁盘文件保留）</summary>
        public static void Clear()
        {
            lock (_lk) _ring.Clear();
        }
    }
}
