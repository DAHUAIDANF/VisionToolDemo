using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace VisionToolDemo.Vision.Monitor
{
    /// <summary>
    /// 监视墙取图逻辑：从一堆文件里挑「第 N 新」的一张，按通配符筛选。
    ///
    /// 为什么把这点逻辑单独抽出来（而不是写在界面里）：
    /// 现场对"第几新"的口径非常敏感 —— 定位图与 AOI 图是成对落盘的，如果两边排序口径不一致
    /// （一边按文件名、一边按修改时间；或者时间相同的那一批顺序随机），
    /// 屏幕上就会出现"第 7 件的定位图配第 6 件的 AOI 图"，而人是看不出来的。
    /// 所以排序口径必须只有一个实现、并且能被测试钉住：
    ///   · 主序：最后写入时间（UTC，降序）—— 产线上就是"谁最后产生谁最新"；
    ///   · 次序：文件名（降序）—— 同一批写入的文件时间常常完全相同（毫秒级也可能撞），
    ///     这时按文件名降序，保证每次刷新顺序一致、不会跳来跳去。
    ///
    /// 另外这里**不碰图像解码**：解码在界面层做，纯逻辑只负责"挑哪张"，便于单测与在 Linux 上跑。
    /// </summary>
    public static class MontagePicker
    {
        /// <summary>常用图像扩展名（筛选框留空时用它，避免把 csv/json 也当图去解）</summary>
        public static readonly string[] ImageExtensions =
            { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff" };

        /// <summary>
        /// 拆分筛选表达式：支持 `;` 竖线 `|` 逗号 空白 分隔，例如
        /// `*.png;*.jpg` 或 `定位_*.png | AOI_*.png`。全空返回空数组（= 不筛）。
        /// </summary>
        public static string[] SplitPatterns(string filter)
        {
            if (string.IsNullOrWhiteSpace(filter)) return Array.Empty<string>();
            return filter.Split(new[] { ';', '|', ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(p => p.Trim())
                         .Where(p => p.Length > 0)
                         .ToArray();
        }

        /// <summary>文件名是否命中任一模式（不区分大小写，与 Windows 一致）</summary>
        public static bool Matches(string fileName, string[] patterns)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            if (patterns == null || patterns.Length == 0) return IsImageFile(fileName);
            foreach (string p in patterns)
                if (WildcardMatch(fileName, p)) return true;
            return false;
        }

        public static bool IsImageFile(string fileName)
        {
            string ext = Path.GetExtension(fileName ?? "");
            return ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 筛选 + 排序：返回"最新→最旧"的文件全路径。
        /// 读不到时间的文件（已被删/正在写）直接跳过 —— 宁可少一格，也不要显示半个文件。
        /// </summary>
        public static string[] NewestFirst(IEnumerable<string> paths, string filter)
        {
            string[] patterns = SplitPatterns(filter);
            var list = new List<(string Path, DateTime Time, string Name)>();
            foreach (string p in paths ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                string name = Path.GetFileName(p);
                if (!Matches(name, patterns)) continue;
                try
                {
                    var fi = new FileInfo(p);
                    if (!fi.Exists) continue;
                    list.Add((fi.FullName, fi.LastWriteTimeUtc, name));
                }
                catch
                {
                    // 文件正在被别的进程独占/已删除：跳过，不抛
                }
            }
            return list
                .OrderByDescending(x => x.Time)
                .ThenByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Path)
                .ToArray();
        }

        /// <summary>
        /// 取第 <paramref name="newestIndex"/> 新的一张（1 = 最新）。越界或没有返回 null。
        /// </summary>
        public static string Pick(IEnumerable<string> paths, string filter, int newestIndex)
        {
            int k = Math.Max(1, newestIndex);
            string[] ordered = NewestFirst(paths, filter);
            return ordered.Length >= k ? ordered[k - 1] : null;
        }

        /// <summary>
        /// 通配符匹配（只支持 * 与 ?，够用且不会引入正则注入）：
        /// `*.png`、`定位_*.png`、`AOI_000?.png`。
        /// </summary>
        public static bool WildcardMatch(string text, string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return true;
            if (pattern == "*") return true;
            return Wildcard(text ?? "", pattern, 0, 0);
        }

        private static bool Wildcard(string s, string p, int si, int pi)
        {
            while (pi < p.Length)
            {
                char pc = p[pi];
                if (pc == '*')
                {
                    // 连续 * 视作一个
                    while (pi < p.Length && p[pi] == '*') pi++;
                    if (pi == p.Length) return true;                 // 尾星匹配一切
                    for (int skip = si; skip <= s.Length; skip++)
                        if (Wildcard(s, p, skip, pi)) return true;
                    return false;
                }
                if (si >= s.Length) return false;
                if (pc == '?')
                {
                    si++;
                    pi++;
                    continue;
                }
                if (char.ToUpperInvariant(pc) != char.ToUpperInvariant(s[si])) return false;
                si++;
                pi++;
            }
            return si == s.Length;
        }

        /// <summary>
        /// 把目录里的文件列出来（只在调用方给的是有效目录时），用于界面刷新。
        /// 目录不存在返回空数组而不是抛异常：现场经常先把格子配好，目录后建。
        /// </summary>
        public static string[] ListFiles(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return Array.Empty<string>();
            try
            {
                return Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        // ==================== 托盘阵列（位号）====================

        /// <summary>位号样式：0=字母行+数字列（A1）1=纯顺序号（行优先 1..N）2=数字行+字母列（1A）</summary>
        public const int SlotStyleLetterRow = 0;

        public const int SlotStyleSequence = 1;

        public const int SlotStyleNumberRow = 2;

        /// <summary>
        /// 生成托盘位号。行/列从 0 开始。
        ///
        /// 为什么位号要由软件算、不让用户手输：托盘一出错就是整盘报废，
        /// 而"哪一格对应托盘哪个穴位"必须和机械手/贴标机认的位号一字不差。
        /// 手输 48 个标签既慢又必然出错，所以位号一律按布局算，人只填前缀（如果有）。
        /// </summary>
        public static string SlotLabel(int row, int column, int columns, int style, string prefix = "")
        {
            int r = Math.Max(0, row);
            int c = Math.Max(0, column);
            int cols = Math.Max(1, columns);
            string core = style switch
            {
                SlotStyleSequence => (r * cols + c + 1).ToString(),
                SlotStyleNumberRow => (r + 1).ToString() + SlotLetter(c),
                _ => SlotLetter(r) + (c + 1).ToString(),
            };
            return (prefix ?? "") + core;
        }

        /// <summary>0→A、1→B…… 25→Z、26→AA（最多 6 行，够用且不会溢出）</summary>
        public static string SlotLetter(int index)
        {
            int i = Math.Max(0, index);
            if (i < 26) return ((char)('A' + i)).ToString();
            return ((char)('A' + i / 26 - 1)).ToString() + ((char)('A' + i % 26)).ToString();
        }

        /// <summary>
        /// 文件名里是否出现该位号（整词匹配）。
        ///
        /// 必须做边界判断：位号 A1 不能命中 `A10.png`、也不能命中 `BA1.png`，
        /// 否则"托盘第 1 格"会显示第 10 格的图，且屏幕上完全看不出来（现场最难查的一类错）。
        /// 纯数字位号（顺序号制）额外要求后面也不是字母，避免 `1` 命中 `1A`。
        /// </summary>
        public static bool HasSlotToken(string fileName, string slot)
        {
            if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(slot)) return false;
            bool allDigits = slot.All(char.IsDigit);
            string tail = allDigits ? "(?![0-9A-Za-z])" : "(?![0-9])";
            try
            {
                return System.Text.RegularExpressions.Regex.IsMatch(
                    fileName, "(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(slot) + tail,
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 按产品数量挑最合适的阵列（行/列都由软件算，不让现场自己试）。
        ///
        /// 评分 = 空位数 × 2 + |行−列|：先少留空格，再尽量方正；同分的取行数小的（横屏下更宽）。
        /// 例：4 个产品 → 2×2；6 个 → 2×3（不是 1×6，太扁）；7 个 → 2×4；12 个 → 3×4。
        /// 数量超过上限（行 6 × 列 8 = 48）时给满阵列，不报错。
        /// </summary>
        public static void BestGridFor(int count, int maxRows, int maxColumns, out int rows, out int columns)
        {
            int mr = Math.Max(1, maxRows);
            int mc = Math.Max(1, maxColumns);
            int n = Math.Clamp(count, 1, mr * mc);
            int bestR = 1, bestC = Math.Min(n, mc), bestScore = int.MaxValue;
            for (int r = 1; r <= mr; r++)
            {
                for (int c = 1; c <= mc; c++)
                {
                    int area = r * c;
                    if (area < n) continue;
                    int score = (area - n) * 2 + Math.Abs(r - c);
                    // 严格小于才换：遍历从 r=1 起，同分时自然保留行数更小的组合
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestR = r;
                        bestC = c;
                    }
                }
            }
            rows = bestR;
            columns = bestC;
        }

        /// <summary>按位号取第 N 新的一张（1 = 最新）；没有该位号的图返回 null。</summary>
        public static string PickBySlot(IEnumerable<string> paths, string filter, string slot, int newestIndex)
        {
            if (string.IsNullOrEmpty(slot)) return null;
            int k = Math.Max(1, newestIndex);
            string[] ordered = NewestFirst(paths, filter)
                .Where(p => HasSlotToken(Path.GetFileName(p), slot))
                .ToArray();
            return ordered.Length >= k ? ordered[k - 1] : null;
        }

        /// <summary>目录里出现过哪些位号（用于界面提示"这批图里只有 A1~A6"）</summary>
        public static string[] SlotsPresent(IEnumerable<string> paths, string filter, IReadOnlyList<string> candidates)
        {
            var hits = new List<string>();
            if (candidates == null) return hits.ToArray();
            string[] files = NewestFirst(paths, filter);
            foreach (string slot in candidates)
                if (files.Any(p => HasSlotToken(Path.GetFileName(p), slot)))
                    hits.Add(slot);
            return hits.ToArray();
        }
    }
}
