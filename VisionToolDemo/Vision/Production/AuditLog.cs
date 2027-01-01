using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace VisionToolDemo.Vision.Production
{
    /// <summary>
    /// 审计日志（谁在什么时候改了什么）。
    ///
    /// 与 AppLog 的区别：AppLog 记的是"程序发生了什么"（异常、相机掉线、清理），
    /// 审计记的是"人做了什么"（换角色、改口令、改算子链、导配方、开批量）。
    /// 产线出问题时最常问的两句是"谁改的""什么时候改的"，只有这种流水账答得上来。
    ///
    /// 落盘：%LOCALAPPDATA%\VisionToolDemo\logs\audit-yyyyMMdd.log（与 app 日志同目录、分开文件，
    /// 便于整包交给质量部门；写失败一律吞掉，绝不能影响主流程）。
    /// </summary>
    public static class AuditLog
    {
        private static readonly object _lock = new object();
        private static string _dir;
        private static bool _broken;

        /// <summary>审计目录（与 AppLog 同目录，未初始化时跟随 AppLog）</summary>
        public static string Dir
        {
            get
            {
                if (!string.IsNullOrEmpty(_dir)) return _dir;
                try { return AppLog.Dir; } catch { return "logs"; }
            }
        }

        public static void Initialize(string dir = null)
        {
            lock (_lock)
            {
                _dir = string.IsNullOrWhiteSpace(dir) ? null : dir;
                _broken = false;
                try { Directory.CreateDirectory(Dir); } catch { _broken = true; }
            }
        }

        /// <summary>记一条审计（动作 + 详情）。任何失败都被吞掉。</summary>
        public static void Write(string action, string detail)
        {
            lock (_lock)
            {
                if (_broken) return;
                try
                {
                    string dir = Dir;
                    Directory.CreateDirectory(dir);
                    string file = Path.Combine(dir, "audit-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
                    string line = string.Format(CultureInfo.InvariantCulture,
                        "{0}  [{1}]  {2}  ——  {3}{4}",
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                        AccessControl.RoleText,
                        action ?? "",
                        detail ?? "",
                        Environment.NewLine);
                    File.AppendAllText(file, line, new UTF8Encoding(false));
                }
                catch
                {
                    _broken = true;   // 目录不可写：本次会话不再尝试
                }
            }
        }
    }
}
