using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VisionToolDemo.Vision.Production
{
    /// <summary>操作角色</summary>
    public enum AccessRole
    {
        /// <summary>操作员：只能开图、运行、看结果；不能改参数、不能改链、不能换配方</summary>
        Operator,
        /// <summary>工程师：全权限</summary>
        Engineer
    }

    /// <summary>
    /// 角色与口令（单机版）。
    ///
    /// 为什么要有：产线上操作员误改曝光/阈值/模板，几分钟就能让整条线判错，
    /// 而且事后没人知道是谁改的（现在有审计日志，但"能不能改"这一层同样要有）。
    /// 商业视觉软件都是"操作员只运行，工程师调机"两级。
    ///
    /// 实现取舍（单机、无域账户环境）：
    ///   · 首次运行默认是**工程师**并生成默认口令 admin —— 不能让老用户升级后突然改不了参数；
    ///   · 口令只存"盐 + SHA256"，不存明文；配置文件在 %APPDATA%\VisionToolDemo\access.json；
    ///   · 任何读写失败都降级为"保持当前角色"，绝不因为权限模块自己崩掉就锁死现场。
    /// </summary>
    public static class AccessControl
    {
        private const string DefaultPassword = "admin";
        private static readonly object _lock = new object();
        private static string _path;
        private static string _salt;
        private static string _hash;
        private static AccessRole _role = AccessRole.Engineer;

        /// <summary>当前角色（默认工程师，保证升级后不改变既有使用习惯）</summary>
        public static AccessRole Role => _role;

        public static bool IsEngineer => _role == AccessRole.Engineer;

        public static string RoleText => _role == AccessRole.Engineer ? "工程师" : "操作员";

        /// <summary>是否在用出厂口令（界面提示用，不阻塞任何操作）</summary>
        public static bool IsDefaultPassword { get; private set; } = true;

        /// <summary>
        /// 配置路径覆盖（仅测试/多实例用）。
        /// 不设则用 %APPDATA%\VisionToolDemo\access.json；测试必须设到临时目录，
        /// 否则跑一遍测试就把现场真机的工程师口令覆盖掉。
        /// </summary>
        public static string ConfigPathOverride { get; set; }

        private static string ConfigPath()
        {
            if (!string.IsNullOrEmpty(ConfigPathOverride)) return ConfigPathOverride;
            if (!string.IsNullOrEmpty(_path)) return _path;
            string dir;
            try { dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionToolDemo"); }
            catch { dir = AppContext.BaseDirectory; }
            _path = Path.Combine(dir, "access.json");
            return _path;
        }

        /// <summary>启动时调用：读配置，不存在则按默认（工程师 + admin）生成</summary>
        public static void Initialize()
        {
            lock (_lock)
            {
                try
                {
                    string p = ConfigPath();
                    if (File.Exists(p))
                    {
                        var o = JObject.Parse(File.ReadAllText(p));
                        string role = (string)o["role"];
                        _role = string.Equals(role, "operator", StringComparison.OrdinalIgnoreCase)
                            ? AccessRole.Operator : AccessRole.Engineer;
                        _salt = (string)o["salt"] ?? "";
                        _hash = (string)o["hash"] ?? "";
                        IsDefaultPassword = (bool?)o["isDefault"] ?? string.IsNullOrEmpty(_hash);
                        if (string.IsNullOrEmpty(_salt) || string.IsNullOrEmpty(_hash)) CreateDefault(p);
                        return;
                    }
                    CreateDefault(p);
                }
                catch
                {
                    // 配置坏了：不锁死现场，按工程师 + 默认口令继续（下次保存会重建文件）
                    _role = AccessRole.Engineer;
                    _salt = "";
                    _hash = "";
                    IsDefaultPassword = true;
                }
            }
        }

        private static void CreateDefault(string path)
        {
            _role = AccessRole.Engineer;
            _salt = NewSalt();
            _hash = Hash(DefaultPassword, _salt);
            IsDefaultPassword = true;
            Save(path);
        }

        private static void Save(string path = null)
        {
            try
            {
                path ??= ConfigPath();
                var o = new JObject
                {
                    ["role"] = _role == AccessRole.Engineer ? "engineer" : "operator",
                    ["salt"] = _salt ?? "",
                    ["hash"] = _hash ?? "",
                    ["isDefault"] = IsDefaultPassword
                };
                SafeFile.WriteAllText(path, o.ToString(Formatting.Indented), new UTF8Encoding(false));
            }
            catch (Exception ex) { AppLog.Warn("保存权限配置失败（本次会话仍按当前角色运行）", ex); }
        }

        /// <summary>切换角色。返回 null=成功，否则为失败原因（界面直接显示）</summary>
        public static string TrySetRole(AccessRole role, string password)
        {
            lock (_lock)
            {
                if (role == AccessRole.Engineer)
                {
                    if (!Verify(password))
                    {
                        AuditLog.Write("切换角色被拒", "口令错误，目标角色=工程师");
                        return "口令不正确";
                    }
                }
                var old = _role;
                _role = role;
                Save();
                AuditLog.Write("切换角色", old.ToString() + " → " + role.ToString());
                return null;
            }
        }

        /// <summary>修改工程师口令（需旧口令）</summary>
        public static string ChangePassword(string oldPwd, string newPwd)
        {
            lock (_lock)
            {
                if (!Verify(oldPwd)) return "旧口令不正确";
                if (string.IsNullOrWhiteSpace(newPwd) || newPwd.Length < 4) return "新口令至少 4 位";
                _salt = NewSalt();
                _hash = Hash(newPwd, _salt);
                IsDefaultPassword = false;
                Save();
                AuditLog.Write("修改口令", "工程师口令已更新");
                return null;
            }
        }

        private static bool Verify(string password)
        {
            if (string.IsNullOrEmpty(_hash)) return string.Equals(password, DefaultPassword, StringComparison.Ordinal);
            string h = Hash(password ?? "", _salt ?? "");
            // 定长比较，避免逐字符比较的时间差（单机场景意义有限，但成本为零）
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(h), Encoding.UTF8.GetBytes(_hash));
        }

        private static string NewSalt()
        {
            byte[] b = new byte[16];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(b);
            return Convert.ToBase64String(b);
        }

        private static string Hash(string password, string salt)
        {
            using var sha = SHA256.Create();
            byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes((salt ?? "") + "|" + (password ?? "")));
            return Convert.ToBase64String(h);
        }
    }
}
