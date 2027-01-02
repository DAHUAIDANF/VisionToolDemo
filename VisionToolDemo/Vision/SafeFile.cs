using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// 配置文件的安全写盘。
    ///
    /// 为什么需要：产线工控机常年不关机，停电/强制重启/进程被杀是常态。
    /// 原来的 File.WriteAllText 直接覆盖目标文件——若在写入过程中掉电，文件会变成
    /// 半截 JSON，下次启动整条算子链/通信配置/主题全部读不出来（改一堆参数白干）。
    ///
    /// 做法（同目录临时文件 → 刷盘 → 原子替换）：
    ///   1) 先写 xxx.tmp（同目录，保证与目标同卷，替换才是原子的）；
    ///   2) Flush(true) 强制落盘，避免"替换成功但内容还在系统缓存里"；
    ///   3) 目标存在 → File.Replace（原子替换）；不存在 → File.Move；
    ///   4) 失败时清理临时文件并把异常交给调用方，由调用方决定是否提示。
    ///
    /// 网络盘/部分虚拟文件系统不支持原子替换时，退化为"覆盖写"，行为与原来一致（不更差）。
    /// </summary>
    public static class SafeFile
    {
        /// <summary>原子写文本（默认 UTF-8 无 BOM，与 .NET 原 File.WriteAllText 默认一致）</summary>
        public static void WriteAllText(string path, string content)
            => WriteAllText(path, content, new UTF8Encoding(false));

        public static void WriteAllText(string path, string content, Encoding encoding)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("路径为空", nameof(path));
            encoding ??= new UTF8Encoding(false);
            // 注意：这里先编码成字节再写。若用 StreamWriter 包住同一个流，
            // 它的 Dispose 会把底层 FileStream 一起关掉，之后的 Flush(true) 必抛
            // ObjectDisposedException —— 那样每次保存配置都会失败（已由验证程序复现）。
            // BOM 要手动补：GetBytes() **不会**带前导 BOM，只有 GetPreamble() 才有。
            // 批量 CSV 传的就是 UTF8Encoding(true)，漏了 BOM 用 Excel 双击打开中文全乱码。
            byte[] preamble = encoding.GetPreamble();
            byte[] body = encoding.GetBytes(content ?? "");
            WriteAtomically(path, stream =>
            {
                if (preamble != null && preamble.Length > 0) stream.Write(preamble, 0, preamble.Length);
                stream.Write(body, 0, body.Length);
            });
        }

        public static void WriteAllBytes(string path, byte[] data)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("路径为空", nameof(path));
            WriteAtomically(path, stream => stream.Write(data ?? Array.Empty<byte>(), 0, data?.Length ?? 0));
        }

        /// <summary>安全版：失败返回 false 并给出原因（界面提示用），不抛异常</summary>
        public static bool TryWriteAllText(string path, string content, out string error, Encoding encoding = null)
        {
            error = null;
            try
            {
                WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // 同一进程内按路径排队：临时文件名只带进程号，界面线程（保存配置）与后台线程
        // （批量写运行记录）同时保存同一份文件时，后一个线程会撞上“文件正被另一进程使用”
        // （实测 IOException），再叠加前一个线程拿走临时文件，还会出现 FileNotFoundException。
        // 表现就是“参数改了没存上”，而且弹窗说保存失败——现场最容易当成软件毛病的一类问题。
        private static readonly object _gateSync = new object();

        /// <summary>
        /// 每路径一把锁的闸门。**引用计数**，最后一个使用者离开就整条移除：
        /// 结果图/批次报告/日志文件名都带时间戳或序号，路径几乎不重复，只增不删的字典
        /// 会随运行小时数线性长（几千次批量后上千条 string + object 留在静态表里）。
        /// 引用计数保证"只要还有人在写同一路径，条目就不会被移除"，串行性不受影响。
        /// </summary>
        private sealed class Gate
        {
            public readonly object Sync = new object();
            public int Refs;
        }

        private static readonly Dictionary<string, Gate> _gates =
            new Dictionary<string, Gate>(StringComparer.OrdinalIgnoreCase);

        private static string GateKey(string path)
        {
            try { return Path.GetFullPath(path); } catch { return path; }
        }

        private static Gate RentGate(string key)
        {
            lock (_gateSync)
            {
                if (!_gates.TryGetValue(key, out Gate gate))
                {
                    gate = new Gate();
                    _gates[key] = gate;
                }
                gate.Refs++;
                return gate;
            }
        }

        private static void ReturnGate(string key, Gate gate)
        {
            lock (_gateSync)
            {
                if (--gate.Refs > 0) return;
                // 最后一个使用者离开：顺手把空条目摘掉（此刻没人握着它，之后再来的人会新建一把空锁）
                _gates.Remove(key);
            }
        }

        private static void WriteAtomically(string path, Action<Stream> write)
        {
            // 进程内同一路径的写入必须串行；跨进程靠临时文件名带进程号区分
            string key = GateKey(path);
            Gate gate = RentGate(key);
            try
            {
                lock (gate.Sync)
                {
                    WriteAtomicallyCore(path, write);
                }
            }
            finally
            {
                ReturnGate(key, gate);   // 异常路径也必须归还计数，否则闸门永远留在表里
            }
        }

        private static void WriteAtomicallyCore(string path, Action<Stream> write)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // 临时文件带进程号：多个实例同时写同一配置时也不会互相删对方的半成品
            string tmp = path + "." + Environment.ProcessId.ToString() + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    write(fs);
                    fs.Flush(true);      // 关键：把数据真正刷到磁盘，而不是留在 OS 缓存里
                }

                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null); }
                    catch (Exception)
                    {
                        // 网络盘/不支持原子替换：退化为覆盖（至少数据完整，只是不原子）
                        File.Copy(tmp, path, true);
                    }
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }
}
