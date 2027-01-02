using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace VisionToolDemo.Vision.Production
{
    /// <summary>一条运行记录（班次统计的最小单位）</summary>
    public sealed class ShiftEntry
    {
        public DateTime Time { get; set; }
        public bool Ok { get; set; }
        public long Ms { get; set; }
        public int Items { get; set; }
        public string Chain { get; set; } = "";
    }

    /// <summary>
    /// 班次统计与报表。
    ///
    /// 为什么要有：原来只有"本次/平均"两个数字活在界面内存里，关掉软件就没了。
    /// 产线要的是"这一班跑了多少、良率多少、节拍稳不稳、几点开始 NG 变多"——
    /// 这些必须落盘并能在交接班时导出。
    ///
    /// 落盘：运行记录目录下 `班次-yyyyMMdd.csv`（追加写，一行一次运行），
    /// 导出：`班次报表-yyyyMMdd.html`（按小时聚合的良率与节拍）。
    /// 全部失败都静默（统计不能成为新的故障源），并返回原因给界面提示。
    /// </summary>
    public static class ShiftReport
    {
        private static readonly object _lock = new object();

        /// <summary>
        /// 统计目录覆盖（仅测试/多实例用）。不设则用 程序目录\运行记录。
        /// 测试必须设到临时目录，否则会往测试输出目录里堆一大批 班次-*.csv。
        /// </summary>
        public static string DirOverride { get; set; }

        /// <summary>统计目录：与运行记录同级（便携部署时就在程序目录，服务账户时退到 LocalAppData）</summary>
        public static string Dir
        {
            get
            {
                if (!string.IsNullOrEmpty(DirOverride))
                {
                    try { Directory.CreateDirectory(DirOverride); } catch { }
                    return DirOverride;
                }
                try
                {
                    string d = Path.Combine(AppContext.BaseDirectory, "运行记录");
                    Directory.CreateDirectory(d);
                    return d;
                }
                catch
                {
                    try
                    {
                        string d = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "VisionToolDemo", "运行记录");
                        Directory.CreateDirectory(d);
                        return d;
                    }
                    catch { return Path.GetTempPath(); }
                }
            }
        }

        private static string CsvPath(DateTime day)
            => Path.Combine(Dir, "班次-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv");

        /// <summary>记一次运行（视觉链跑一张图算一次）</summary>
        public static void Record(bool ok, long ms, int items, string chain)
        {
            lock (_lock)
            {
                try
                {
                    string path = CsvPath(DateTime.Now);
                    bool needHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
                    var sb = new StringBuilder();
                    if (needHeader) sb.AppendLine("时间,判定,耗时ms,结果项数,算子链");
                    sb.AppendLine(string.Join(",",
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        ok ? "OK" : "NG",
                        ms.ToString(CultureInfo.InvariantCulture),
                        items.ToString(CultureInfo.InvariantCulture),
                        Csv((chain ?? "").Length > 120 ? chain.Substring(0, 120) : (chain ?? ""))));
                    // 首建文件带 BOM（Excel 双击不乱码）；后续追加不带 BOM，否则每行前面会插一段 BOM
                    if (needHeader) SafeFile.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
                    else File.AppendAllText(path, sb.ToString(), new UTF8Encoding(false));
                }
                catch (Exception ex) { AppLog.Warn("写班次统计失败（不影响运行）", ex); }
            }
        }

        private static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

        /// <summary>读取某天的记录（坏行跳过，不抛）</summary>
        public static List<ShiftEntry> Load(DateTime day)
        {
            var list = new List<ShiftEntry>();
            lock (_lock)
            {
                string path = CsvPath(day);
                if (!File.Exists(path)) return list;
                try
                {
                    foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        if (string.IsNullOrWhiteSpace(line) || line.StartsWith("时间", StringComparison.Ordinal)) continue;
                        var parts = SplitCsv(line);
                        if (parts.Count < 4) continue;
                        if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) continue;
                        list.Add(new ShiftEntry
                        {
                            Time = t,
                            Ok = string.Equals(parts[1], "OK", StringComparison.OrdinalIgnoreCase),
                            Ms = long.TryParse(parts[2], out long ms) ? ms : 0,
                            Items = int.TryParse(parts[3], out int n) ? n : 0,
                            Chain = parts.Count > 4 ? parts[4] : ""
                        });
                    }
                }
                catch { }
            }
            return list;
        }

        private static List<string> SplitCsv(string line)
        {
            var outp = new List<string>();
            var cur = new StringBuilder();
            bool inQuote = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inQuote)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                        else inQuote = false;
                    }
                    else cur.Append(c);
                }
                else if (c == '"') inQuote = true;
                else if (c == ',') { outp.Add(cur.ToString()); cur.Clear(); }
                else cur.Append(c);
            }
            outp.Add(cur.ToString());
            return outp;
        }

        /// <summary>导出当天班次报表（HTML，可直接发给质量/生产）</summary>
        public static string ExportHtml(DateTime day, out string error)
        {
            error = null;
            try
            {
                var list = Load(day);
                string path = Path.Combine(Dir, "班次报表-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".html");

                int total = list.Count, ok = 0;
                long sum = 0, max = 0, min = long.MaxValue;
                var byHour = new SortedDictionary<int, int[]>( );   // 小时 → [总数, NG数, 总ms]

                foreach (var e in list)
                {
                    if (e.Ok) ok++;
                    sum += e.Ms;
                    if (e.Ms > max) max = e.Ms;
                    if (e.Ms < min) min = e.Ms;
                    int h = e.Time.Hour;
                    if (!byHour.TryGetValue(h, out var arr)) { arr = new int[3]; byHour[h] = arr; }
                    arr[0]++; if (!e.Ok) arr[1]++; arr[2] += (int)Math.Min(e.Ms, int.MaxValue);
                }
                if (min == long.MaxValue) min = 0;

                var sb = new StringBuilder();
                sb.AppendLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
                sb.AppendLine("<title>班次报表 " + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "</title>");
                sb.AppendLine("<style>body{font-family:system-ui,'Microsoft YaHei';margin:24px;color:#222}" +
                              "table{border-collapse:collapse;margin-top:12px}th,td{border:1px solid #ccc;padding:6px 12px;font-size:14px}" +
                              "th{background:#f3f4f6}.card{display:inline-block;border:1px solid #e5e7eb;border-radius:8px;padding:10px 18px;margin-right:12px}" +
                              ".card b{font-size:22px}</style></head><body>");
                sb.AppendLine("<h2>班次报表 " + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "</h2>");
                sb.AppendLine("<div class=\"card\">总数<b>" + total + "</b></div>");
                sb.AppendLine("<div class=\"card\">OK<b>" + ok + "</b></div>");
                sb.AppendLine("<div class=\"card\">NG<b>" + (total - ok) + "</b></div>");
                sb.AppendLine("<div class=\"card\">良率<b>" + (total > 0 ? (ok * 100.0 / total).ToString("F1", CultureInfo.InvariantCulture) + "%" : "—") + "</b></div>");
                sb.AppendLine("<div class=\"card\">平均节拍<b>" + (total > 0 ? (sum / total) + " ms" : "—") + "</b></div>");
                sb.AppendLine("<div class=\"card\">最大节拍<b>" + max + " ms</b></div>");
                sb.AppendLine("<table><tr><th>小时</th><th>总数</th><th>NG</th><th>良率</th><th>平均节拍</th></tr>");
                foreach (var kv in byHour)
                {
                    int n = kv.Value[0], ng = kv.Value[1];
                    long ms = kv.Value[2];
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "<tr><td>{0}:00</td><td>{1}</td><td>{2}</td><td>{3}</td><td>{4} ms</td></tr>",
                        kv.Key.ToString("D2", CultureInfo.InvariantCulture), n, ng,
                        (n > 0 ? ((n - ng) * 100.0 / n).ToString("F1", CultureInfo.InvariantCulture) + "%" : "—"),
                        n > 0 ? ms / n : 0));
                }
                sb.AppendLine("</table>");
                sb.AppendLine("<p style=\"color:#666\">由 VisionToolDemo 自动生成，数据源：" + CsvPath(day) + "</p>");
                sb.AppendLine("</body></html>");

                SafeFile.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                return path;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }
    }
}
