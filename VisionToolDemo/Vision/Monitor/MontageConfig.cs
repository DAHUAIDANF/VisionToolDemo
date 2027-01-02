using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using VisionToolDemo.Vision.Production;

namespace VisionToolDemo.Vision.Monitor
{
    /// <summary>监视墙一个格子的配置。</summary>
    public sealed class MontageCellConfig
    {
        /// <summary>0=目录里第 N 新（生产时最常用）1=固定文件 2=相机实时帧</summary>
        public int Source { get; set; }

        /// <summary>格子上方的名字（现场写「定位图」「AOI 图」「工位3」）</summary>
        public string Label { get; set; } = "";

        /// <summary>本格自己的筛选（留空 = 用页面上的全局筛选），如 定位_*.png</summary>
        public string Filter { get; set; } = "";

        /// <summary>第几新（1 = 最新）。源=目录时用</summary>
        public int Newest { get; set; } = 1;

        /// <summary>源=固定文件时的完整路径</summary>
        public string FilePath { get; set; } = "";
    }

    /// <summary>
    /// 监视墙（图像墙）配置。
    ///
    /// 为什么不用 JSON：本项目其它配置（theme/access/imagesave）都是"人能直接改"的简单文本，
    /// 且现场经常用记事本直接改一行就交付。这里同样用 `键=值` + Tab 分列的纯文本，
    /// 好处是：不需要任何序列化库、文件坏了能一眼看出坏在哪行、拷贝给别的工位不会带 BOM 问题。
    /// 解析必须**永不抛异常**：配置文件被手工改坏时应该退回默认值并在状态栏提示，而不是让软件打不开。
    /// </summary>
    public sealed class MontageConfig
    {
        public int Rows { get; set; } = 2;

        public int Columns { get; set; } = 2;

        public string RootDir { get; set; } = "";

        public string Filter { get; set; } = "*.png;*.jpg;*.jpeg;*.bmp";

        /// <summary>是否连子目录一起看（批量处理/运行记录都是按轮次分子目录的）</summary>
        public bool IncludeSubDirs { get; set; } = true;

        public bool AutoRefresh { get; set; }

        /// <summary>自动刷新间隔（秒）</summary>
        public int IntervalSeconds { get; set; } = 5;

        /// <summary>
        /// 跟随流程刷新：工作流/流水线每跑完一轮就自动刷一次墙（生产时不需要人去点刷新）。
        /// 默认开 —— 生产场景要的就是这个；调机时若不想被刷，关掉即可。
        /// 旧配置文件里没有这一项时按开处理（现场升级后直接就是生产模式）。
        /// </summary>
        public bool FollowRun { get; set; } = true;

        /// <summary>托盘阵列模式：标签 = 位号，取图 = 该位号最新一张</summary>
        public bool TrayMode { get; set; } = true;

        /// <summary>位号样式：0=字母行+数字列(A1) 1=纯顺序号 2=数字行+字母列(1A)</summary>
        public int SlotStyle { get; set; }

        /// <summary>位号前缀（文件名与标签共用，如「位」）</summary>
        public string SlotPrefix { get; set; } = "";

        public List<MontageCellConfig> Cells { get; set; } = new();

        /// <summary>按行列补齐/裁剪格子配置（保持已配好的前缀不动）</summary>
        public void Normalize(int rows, int cols)
        {
            int need = Math.Max(1, rows) * Math.Max(1, cols);
            while (Cells.Count < need) Cells.Add(new MontageCellConfig());
            if (Cells.Count > need) Cells.RemoveRange(need, Cells.Count - need);
        }
    }

    /// <summary>监视墙配置的读写（纯文本，容错解析）。</summary>
    public static class MontageConfigFile
    {
        public const int MaxRows = 6;
        public const int MaxColumns = 8;

        /// <summary>配置文件位置：与 capture.json 同目录（%APPDATA%\VisionToolDemo）</summary>
        public static string DefaultPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VisionToolDemo", "montage.txt");

        public static MontageConfig Load(string path)
        {
            var cfg = new MontageConfig();
            try
            {
                if (!File.Exists(path))
                {
                    cfg.Normalize(cfg.Rows, cfg.Columns);
                    return cfg;
                }
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw ?? "";
                    if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1);
                    switch (key)
                    {
                        case "行数": cfg.Rows = ClampInt(val, 1, MaxRows, cfg.Rows); break;
                        case "列数": cfg.Columns = ClampInt(val, 1, MaxColumns, cfg.Columns); break;
                        case "目录": cfg.RootDir = Unescape(val); break;
                        case "筛选": cfg.Filter = Unescape(val); break;
                        case "含子目录": cfg.IncludeSubDirs = val.Trim() != "0"; break;
                        case "自动刷新": cfg.AutoRefresh = val.Trim() == "1"; break;
                        case "间隔秒":
                            // 非正数/非法一律回默认：夹到 1 秒会让监视墙每秒读一次盘
                            cfg.IntervalSeconds = int.TryParse((val ?? "").Trim(), NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out int sec) && sec >= 1 && sec <= 120
                                ? sec : cfg.IntervalSeconds;
                            break;
                        case "托盘阵列": cfg.TrayMode = val.Trim() != "0"; break;
                        case "跟随流程": cfg.FollowRun = val.Trim() != "0"; break;
                        case "位号样式": cfg.SlotStyle = IntInRange(val, 0, 2, cfg.SlotStyle); break;
                        case "位号前缀": cfg.SlotPrefix = Unescape(val); break;
                        default:
                            if (key.StartsWith("格", StringComparison.Ordinal))
                            {
                                var cell = ParseCell(val);
                                if (cell != null) cfg.Cells.Add(cell);
                            }
                            break;
                    }
                }
            }
            catch
            {
                // 读坏了就用默认配置：界面还能打开，状态栏会提示"配置读取失败"
            }
            cfg.Normalize(cfg.Rows, cfg.Columns);
            return cfg;
        }

        public static bool Save(string path, MontageConfig cfg, out string error)
        {
            error = null;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# 监控墙配置（可手工编辑；行/列 = 阵列，格N = 每格设置）");
                sb.AppendLine("# 格N 格式：来源|标签|筛选|第几新|固定文件（来源：0=目录最新 1=固定文件 2=相机）");
                sb.AppendLine("# 托盘阵列=1 时每格标签由布局算出的位号覆盖（A1/A2…），取图按位号匹配文件名");
                sb.Append("行数=").AppendLine(cfg.Rows.ToString(CultureInfo.InvariantCulture));
                sb.Append("列数=").AppendLine(cfg.Columns.ToString(CultureInfo.InvariantCulture));
                sb.Append("目录=").AppendLine(Escape(cfg.RootDir));
                sb.Append("筛选=").AppendLine(Escape(cfg.Filter));
                sb.Append("含子目录=").AppendLine(cfg.IncludeSubDirs ? "1" : "0");
                sb.Append("自动刷新=").AppendLine(cfg.AutoRefresh ? "1" : "0");
                sb.Append("间隔秒=").AppendLine(cfg.IntervalSeconds.ToString(CultureInfo.InvariantCulture));
                sb.Append("托盘阵列=").AppendLine(cfg.TrayMode ? "1" : "0");
                sb.Append("跟随流程=").AppendLine(cfg.FollowRun ? "1" : "0");
                sb.Append("位号样式=").AppendLine(cfg.SlotStyle.ToString(CultureInfo.InvariantCulture));
                sb.Append("位号前缀=").AppendLine(Escape(cfg.SlotPrefix ?? ""));
                for (int i = 0; i < cfg.Cells.Count; i++)
                {
                    MontageCellConfig c = cfg.Cells[i];
                    sb.Append("格").Append(i + 1).Append('=')
                      .Append(c.Source).Append('|')
                      .Append(Escape(c.Label)).Append('|')
                      .Append(Escape(c.Filter)).Append('|')
                      .Append(c.Newest.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(Escape(c.FilePath))
                      .AppendLine();
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                SafeFile.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static MontageCellConfig ParseCell(string val)
        {
            if (val == null) return null;
            // 必须按"未被转义的 |"分割：标签里本来就可能写 A|B（并位），
            // 先 Split('|') 再反转义会把一个标签劈成两段，后面所有字段整体错位一位 —— 且完全不报错。
            string[] f = SplitEscaped(val, '|');
            var c = new MontageCellConfig
            {
                Source = f.Length > 0 ? IntInRange(f[0], 0, 2, 0) : 0,
                Label = f.Length > 1 ? Unescape(f[1]) : "",
                Filter = f.Length > 2 ? Unescape(f[2]) : "",
                Newest = f.Length > 3 ? IntInRange(f[3], 1, 50, 1) : 1,
                FilePath = f.Length > 4 ? Unescape(f[4]) : "",
            };
            return c;
        }

        /// <summary>整数字段：越界视为"写错了"，回默认值（用于枚举/索引类字段，避免静默切成另一个模式）</summary>
        private static int IntInRange(string text, int min, int max, int fallback)
        {
            if (!int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                return fallback;
            return v >= min && v <= max ? v : fallback;
        }

        /// <summary>按分隔符切分，但 `\|` 这类转义字符不算分隔（标签里允许出现分隔符本身）</summary>
        private static string[] SplitEscaped(string text, char separator)
        {
            var parts = new List<string>();
            var cur = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\\' && i + 1 < text.Length)
                {
                    cur.Append(ch).Append(text[i + 1]);
                    i++;
                    continue;
                }
                if (ch == separator)
                {
                    parts.Add(cur.ToString());
                    cur.Clear();
                    continue;
                }
                cur.Append(ch);
            }
            parts.Add(cur.ToString());
            return parts.ToArray();
        }

        private static int ClampInt(string text, int min, int max, int fallback)
        {
            if (!int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                return fallback;
            return Math.Clamp(v, min, max);
        }

        /// <summary>转义：`\` `|` 与换行都要能安全存进单行（现场标签里常写 `A|B` 这种位号）</summary>
        public static string Escape(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("\\", "\\\\").Replace("|", "\\|").Replace("\r", "\\r").Replace("\n", "\\n");
        }

        public static string Unescape(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length)
                {
                    i++;
                    sb.Append(text[i] switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        '|' => '|',
                        '\\' => '\\',
                        _ => text[i],
                    });
                }
                else sb.Append(text[i]);
            }
            return sb.ToString();
        }
    }
}
