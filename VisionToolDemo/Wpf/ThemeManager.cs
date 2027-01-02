using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Wpf
{
    /// <summary>
    /// 主题管理器：多套界面配色 + 即时切换 + 持久化。
    /// 原理：Styles.xaml 里所有颜色都是 Application.Resources 中的 SolidColorBrush 实例，
    /// 各控件模板用 StaticResource 引用的是同一个实例。因此切换主题时**就地改这些实例的
    /// Color**，全界面所有引用（包括已解析的 StaticResource）会立即跟随变色，无需重建模板。
    /// 持久化：主题名写入 %APPDATA%\VisionToolDemo\theme.json，启动时自动恢复。
    /// </summary>
    public sealed class ThemePalette
    {
        /// <summary>主题显示名</summary>
        public string Name { get; set; } = "";

        /// <summary>颜色表：资源 key → 颜色</summary>
        public Dictionary<string, Color> Colors { get; } = new();

        public ThemePalette(string name) { Name = name; }

        /// <summary>链式设置单个颜色</summary>
        public ThemePalette Set(string key, Color c) { Colors[key] = c; return this; }
    }

    public static class ThemeManager
    {
        /// <summary>所有内置主题（索引 0 = 默认深蓝灰，与老界面一致）</summary>
        public static readonly ThemePalette[] Themes =
        [
            MakeDefault(),
            MakeGreen(),
            MakePurple(),
            MakeWarm(),
            MakeLight(),
        ];

        /// <summary>当前主题索引（默认 0）</summary>
        public static int Current { get; private set; }

        /// <summary>
        /// 逐键诊断日志开关。默认关闭：一次切换有 (1+页面数)×18 次改色，
        /// 逐键写盘会让切换卡住（实测本机 204 次逐行追加 ≈ 2.2 秒），
        /// 排查"哪个键没变色"时才临时打开（每次切换后写一次）。
        /// </summary>
        public static bool Verbose { get; set; }

        /// <summary>上一次成功应用的主题索引（-1 = 还没应用过）</summary>
        private static int _appliedIndex = -1;

        /// <summary>上一次应用后实际生效的配色（key → 打包 ARGB），用于判断"重复点同一主题"</summary>
        private static Dictionary<string, uint> _appliedColors = new();

        /// <summary>主题索引 → 打包后的配色表（避免每次切换重新打包）</summary>
        private static readonly Dictionary<int, Dictionary<string, uint>> _packed = new();

        /// <summary>Verbose 模式下的逐键明细缓冲：每次切换只落盘一次，绝不逐键写文件</summary>
        private static readonly List<string> _paintNotes = new();

        /// <summary>
        /// 页面级合并了 Styles.xaml 的根元素（每页一套独立 brush 实例，与 Application 级不同步）。
        ///
        /// **必须是弱引用**：主窗口与 7 个页面是懒加载一次性创建的，强引用无所谓；但
        /// TrackPreviewWindow（实时跟踪预览）是**每次点按钮 new 一个、关掉就废**的窗口，
        /// 它也走 RegisterPage。强引用下关掉的预览窗口连同位图缓存、DispatcherTimer、
        /// 取帧线程闭包一起被这个静态表钉住永不回收 —— 每开一次泄漏一份，越用越涨。
        /// 弱引用 + UnregisterPage 双保险：忘了注销也只是多一条死引用，下次注册时剔掉。
        /// </summary>
        private static readonly List<WeakReference<FrameworkElement>> _pageRoots = new();

        /// <summary>_pageRoots 的锁（注册/注销/应用主题分别在 UI 线程与构造期调用）</summary>
        private static readonly object _rootLock = new object();

        /// <summary>打包配色表：Color → uint(ARGB)</summary>
        private static Dictionary<string, uint> PackedOf(int index)
        {
            if (_packed.TryGetValue(index, out var cached)) return cached;
            var map = new Dictionary<string, uint>();
            foreach (var kv in Themes[index].Colors)
                map[kv.Key] = ThemePlan.Pack(kv.Value.A, kv.Value.R, kv.Value.G, kv.Value.B);
            _packed[index] = map;
            return map;
        }

        /// <summary>
        /// 页面注册：把页面根元素加入主题同步列表，并立即把当前主题应用到其合并字典
        /// （懒加载页面创建时调用，避免新页面显示默认配色）。
        /// 每页只有一份 Styles.xaml 副本、18 个 brush，这里是纯内存操作，不写日志。
        /// </summary>
        public static void RegisterPage(FrameworkElement root)
        {
            if (root == null) return;
            lock (_rootLock)
            {
                PruneDeadRootsLocked();
                foreach (var w in _pageRoots)
                    if (w.TryGetTarget(out var exist) && ReferenceEquals(exist, root)) return;
                _pageRoots.Add(new WeakReference<FrameworkElement>(root));
            }
            if (Application.Current == null) return;
            try
            {
                int scanned = 0;
                foreach (ResourceDictionary m in root.Resources.MergedDictionaries)
                    Repaint(m, Themes[Current], ref scanned);
            }
            catch (Exception ex) { Log("页面注册同步异常: " + ex.Message); }
        }

        /// <summary>
        /// 注销页面根（窗口关闭时调用）。弱引用本身已经不会钉住对象，这里只是及时把死条目剔掉，
        /// 免得长期反复开关窗口后列表里堆一堆空壳。
        /// </summary>
        public static void UnregisterPage(FrameworkElement root)
        {
            lock (_rootLock) PruneDeadRootsLocked(root);
        }

        /// <summary>剔掉已被回收的页面根；给定 target 时同时剔掉它自己（注销用）</summary>
        private static void PruneDeadRootsLocked(FrameworkElement target = null)
        {
            for (int i = _pageRoots.Count - 1; i >= 0; i--)
            {
                bool alive = _pageRoots[i].TryGetTarget(out var t);
                if (!alive || (target != null && ReferenceEquals(t, target)))
                    _pageRoots.RemoveAt(i);
            }
        }

        /// <summary>取页面根的当前快照（应用主题时用：遍历期间列表可能被注销改动）</summary>
        private static List<FrameworkElement> SnapshotRoots()
        {
            var list = new List<FrameworkElement>();
            lock (_rootLock)
            {
                PruneDeadRootsLocked();
                foreach (var w in _pageRoots)
                    if (w.TryGetTarget(out var t)) list.Add(t);
            }
            return list;
        }

        /// <summary>切换到指定主题并持久化；无 WPF 环境（无头/冒烟）时静默跳过</summary>
        public static void Apply(int index)
        {
            if (index < 0 || index >= Themes.Length) return;
            var t = Themes[index];
            var packed = PackedOf(index);

            // 重复点击同一套主题（或配色本来就已经是这套）：直接返回。
            // 以前每次点击都无条件走一遍全量就地改色 + 逐键写盘，等于白卡一次。
            if (index == _appliedIndex && ThemePlan.Same(_appliedColors, packed)) return;
            Current = index;

            int changed = 0, scanned = 0, roots = 0;
            var diff = ThemePlan.ChangedKeys(_appliedColors, packed);
            _paintNotes.Clear();
            var sw = Stopwatch.StartNew();
            try
            {
                if (Application.Current == null) { Save(); return; }
                changed += Repaint(Application.Current.Resources, t, ref scanned);
                // 页面级合并的 Styles.xaml 实例是独立 brush，必须一并就地改色，主题才能即时生效
                foreach (var root in SnapshotRoots())
                {
                    try
                    {
                        foreach (ResourceDictionary m in root.Resources.MergedDictionaries)
                            changed += Repaint(m, t, ref scanned);
                        roots++;
                    }
                    catch (Exception ex) { Log("页面同步异常: " + ex.Message); }
                }
                _appliedIndex = index;
                _appliedColors = packed;
            }
            catch (Exception ex)
            {
                // 主题应用失败不影响程序运行（保持旧配色），但记录原因供排查
                Log("应用异常: " + ex.GetType().Name + " " + ex.Message);
            }
            sw.Stop();

            // 一次切换只写一行（含耗时与改色处数），下次再报"卡"可直接看数字
            var missing = ThemePlan.MissingKeys(t.Colors.Keys);
            Log($"切换「{t.Name}」：配色差异 {diff.Count} 键，改色 {changed}/{scanned} 处，" +
                $"页面根 {roots} 个，用时 {sw.ElapsedMilliseconds} ms" +
                (missing.Count > 0 ? "；缺配色键: " + string.Join(",", missing) : "") +
                (Verbose && _paintNotes.Count > 0 ? "；逐键: " + string.Join(" ", _paintNotes) : ""));
            Save();
        }

        /// <summary>
        /// 递归遍历资源字典（含全部 MergedDictionaries），对每个颜色 key **就地改 SolidColorBrush 实例**。
        /// 关键：ResourceDictionary 的索引器【不查 MergedDictionaries】，直接 Application.Current.Resources[key]
        /// 永远取不到 Styles.xaml 里的实例；而控件 StaticResource 早已一次性绑定到 merged 里的实例，
        /// 只有就地改这个实例，已加载的所有控件才会即时变色（替换键对已绑定控件无效——那是主题不生效的根因）。
        ///
        /// 返回真正改动的 brush 数，scanned 累加命中的 brush 总数（含已是目标色而跳过的）。
        /// 已是目标色的 brush 一律跳过：改 Color 会让所有引用它的元素失效重绘，重复设同色是纯浪费。
        /// 本方法在 UI 线程上、每次切换跑 (1+页面数)×18 次，因此**不做任何 IO 与字符串拼接**。
        /// </summary>
        private static int Repaint(ResourceDictionary rd, ThemePalette t, ref int scanned)
        {
            if (rd == null) return 0;
            int changed = 0;
            foreach (ResourceDictionary m in rd.MergedDictionaries)
                changed += Repaint(m, t, ref scanned);
            foreach (var kv in t.Colors)
            {
                if (rd[kv.Key] is not SolidColorBrush b) continue;   // 只查本字典直接定义的键
                scanned++;
                if (b.Color == kv.Value) continue;                   // 已是目标色，跳过重绘
                try
                {
                    // 就地改：已绑定控件（含 StaticResource 与 DynamicResource）全部跟随
                    b.Color = kv.Value;
                }
                catch (InvalidOperationException)
                {
                    // 个别被冻结（Style Setter 共享时 WPF 会冻结 Freezable）的 brush 无法就地改：
                    // 替换键 + 控件改为 DynamicResource 引用（Styles.xaml 的 Setter 已是动态引用）即跟随
                    rd[kv.Key] = new SolidColorBrush(kv.Value);
                }
                changed++;
                if (Verbose)
                    _paintNotes.Add($"{kv.Key}=#{kv.Value.R:X2}{kv.Value.G:X2}{kv.Value.B:X2}");
            }
            return changed;
        }

        /// <summary>theme.log 上限（字节）：超了就只留尾部——它只用于排查"切主题后颜色不对"，
        /// 不是审计记录。不设上限的话，长期边用边切主题会把它涨到几 MB 甚至几十 MB。</summary>
        private const long LogMaxBytes = 128 * 1024;
        /// <summary>截断后保留的尾部长度（字节，约 64KB，够查最近几百次切换）</summary>
        private const long LogKeepBytes = 64 * 1024;

        /// <summary>
        /// 诊断日志：主题切换详情写 %APPDATA%\VisionToolDemo\theme.log。
        /// 调用点已收敛到"每次切换一行"（逐键明细只在 Verbose 打开时才有，且同样一次落盘）。
        /// 文件超过 <see cref="LogMaxBytes"/> 时先裁到尾部 <see cref="LogKeepBytes"/>，按行对齐，不留半行。
        /// </summary>
        private static void Log(string line)
        {
            try
            {
                string path = ConfigPath().Replace("theme.json", "theme.log");
                // 首次启动时 %APPDATA%\VisionToolDemo 目录可能尚不存在，先创建避免日志静默丢失
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var fi = new System.IO.FileInfo(path);
                if (fi.Exists && fi.Length > LogMaxBytes) TrimLog(path);
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " 主题[" + Themes[Current].Name + "] " + line + Environment.NewLine);
            }
            catch { }
        }

        /// <summary>把 theme.log 裁到尾部 LogKeepBytes（从行首开始保留）；任何失败都静默，日志不能影响主题切换</summary>
        private static void TrimLog(string path)
        {
            try
            {
                byte[] all = File.ReadAllBytes(path);
                int keep = (int)Math.Min(LogKeepBytes, all.Length);
                int start = all.Length - keep;
                // 往后找第一个换行，从下一行开始留：避免首行是被切断的半行（也避免切坏 UTF-8 多字节字符）
                int nl = Array.IndexOf(all, (byte)'\n', start);
                int from = nl >= 0 && nl + 1 < all.Length ? nl + 1 : start;
                var tail = new byte[all.Length - from];
                Array.Copy(all, from, tail, 0, tail.Length);
                File.WriteAllBytes(path, tail);
            }
            catch { }
        }

        /// <summary>启动时恢复上次主题</summary>
        public static void Restore()
        {
            try
            {
                string path = ConfigPath();
                if (File.Exists(path))
                {
                    string name = File.ReadAllText(path).Trim();
                    for (int i = 0; i < Themes.Length; i++)
                        if (Themes[i].Name == name) { Apply(i); return; }
                }
            }
            catch { }
        }

        private static void Save()
        {
            try
            {
                string path = ConfigPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // 原子写：产线机器断电/强制重启是常态，主题文件写一半会读不出来，
                // 下次启动就"主题莫名其妙回到默认"。
                VisionToolDemo.Vision.SafeFile.WriteAllText(path, Themes[Current].Name);
            }
            catch (Exception ex) { Log("保存主题失败: " + ex.Message); }
        }

        /// <summary>配置文件路径：%APPDATA%\VisionToolDemo\theme.json</summary>
        private static string ConfigPath()
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return System.IO.Path.Combine(dir, "VisionToolDemo", "theme.json");
        }

        // ==================== 五套主题配色 ====================

        /// <summary>① 默认：深蓝灰（原界面配色）</summary>
        private static ThemePalette MakeDefault() => new ThemePalette("深蓝灰")
            .Set("Bg", Rgb(0x1A, 0x1E, 0x24))
            .Set("PanelBg", Rgb(0x1F, 0x24, 0x2C))
            .Set("CardBg", Rgb(0x33, 0x3C, 0x4B))
            .Set("CardBgHover", Rgb(0x3E, 0x49, 0x59))
            .Set("NavBg", Rgb(0x12, 0x16, 0x1C))
            .Set("Line", Rgb(0x4A, 0x56, 0x66))
            .Set("Fg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("FgDim", Rgb(0xE6, 0xE6, 0xE6))
            .Set("FgFaint", Rgb(0xC0, 0xC0, 0xC0))
            .Set("Accent", Rgb(0x4C, 0x8D, 0xF6))
            .Set("AccentDim", Rgb(0x20, 0x30, 0x4A))
            .Set("Ok", Rgb(0x45, 0xDE, 0xA8))
            .Set("Warn", Rgb(0xFF, 0xC9, 0x4A))
            .Set("Ng", Rgb(0xFF, 0x8A, 0x8A))
            .Set("InputBg", Rgb(0x10, 0x15, 0x1B))
            .Set("SelBg", Rgb(0x40, 0x50, 0x6B))
            .Set("CardSubFg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("OnAccent", Rgb(0xFF, 0xFF, 0xFF));

        /// <summary>② 深墨绿：工业仪表风格</summary>
        private static ThemePalette MakeGreen() => new ThemePalette("深墨绿")
            .Set("Bg", Rgb(0x16, 0x20, 0x1B))
            .Set("PanelBg", Rgb(0x1B, 0x27, 0x20))
            .Set("CardBg", Rgb(0x2C, 0x3A, 0x31))
            .Set("CardBgHover", Rgb(0x36, 0x46, 0x3B))
            .Set("NavBg", Rgb(0x10, 0x19, 0x13))
            .Set("Line", Rgb(0x3F, 0x52, 0x46))
            .Set("Fg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("FgDim", Rgb(0xE6, 0xE6, 0xE6))
            .Set("FgFaint", Rgb(0xC0, 0xC0, 0xC0))
            .Set("Accent", Rgb(0x3F, 0xBF, 0x7F))
            .Set("AccentDim", Rgb(0x1B, 0x33, 0x27))
            .Set("Ok", Rgb(0x45, 0xDE, 0xA8))
            .Set("Warn", Rgb(0xFF, 0xC9, 0x4A))
            .Set("Ng", Rgb(0xFF, 0x8A, 0x8A))
            .Set("InputBg", Rgb(0x0E, 0x17, 0x12))
            .Set("SelBg", Rgb(0x33, 0x50, 0x3F))
            .Set("CardSubFg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("OnAccent", Rgb(0xFF, 0xFF, 0xFF));

        /// <summary>③ 深紫罗兰：夜间护眼</summary>
        private static ThemePalette MakePurple() => new ThemePalette("深紫罗兰")
            .Set("Bg", Rgb(0x1C, 0x19, 0x26))
            .Set("PanelBg", Rgb(0x22, 0x1F, 0x30))
            .Set("CardBg", Rgb(0x38, 0x32, 0x4D))
            .Set("CardBgHover", Rgb(0x42, 0x3B, 0x5A))
            .Set("NavBg", Rgb(0x14, 0x11, 0x19))
            .Set("Line", Rgb(0x4F, 0x46, 0x63))
            .Set("Fg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("FgDim", Rgb(0xE6, 0xE6, 0xE6))
            .Set("FgFaint", Rgb(0xC0, 0xC0, 0xC0))
            .Set("Accent", Rgb(0x9B, 0x7B, 0xF5))
            .Set("AccentDim", Rgb(0x2C, 0x24, 0x45))
            .Set("Ok", Rgb(0x45, 0xDE, 0xA8))
            .Set("Warn", Rgb(0xFF, 0xC9, 0x4A))
            .Set("Ng", Rgb(0xFF, 0x8A, 0x8A))
            .Set("InputBg", Rgb(0x11, 0x0F, 0x1A))
            .Set("SelBg", Rgb(0x4A, 0x3F, 0x6B))
            .Set("CardSubFg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("OnAccent", Rgb(0xFF, 0xFF, 0xFF));

        /// <summary>④ 暖橙红：暖色工作台</summary>
        private static ThemePalette MakeWarm() => new ThemePalette("暖橙红")
            .Set("Bg", Rgb(0x22, 0x1A, 0x16))
            .Set("PanelBg", Rgb(0x28, 0x20, 0x19))
            .Set("CardBg", Rgb(0x44, 0x35, 0x2A))
            .Set("CardBgHover", Rgb(0x50, 0x3F, 0x32))
            .Set("NavBg", Rgb(0x17, 0x12, 0x0E))
            .Set("Line", Rgb(0x5A, 0x4A, 0x3B))
            .Set("Fg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("FgDim", Rgb(0xE6, 0xE6, 0xE6))
            .Set("FgFaint", Rgb(0xC0, 0xC0, 0xC0))
            .Set("Accent", Rgb(0xF0, 0x8A, 0x3C))
            .Set("AccentDim", Rgb(0x3A, 0x2A, 0x1D))
            .Set("Ok", Rgb(0x45, 0xDE, 0xA8))
            .Set("Warn", Rgb(0xFF, 0xC9, 0x4A))
            .Set("Ng", Rgb(0xFF, 0x8A, 0x8A))
            .Set("InputBg", Rgb(0x15, 0x0F, 0x0B))
            .Set("SelBg", Rgb(0x5C, 0x45, 0x30))
            .Set("CardSubFg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("OnAccent", Rgb(0xFF, 0xFF, 0xFF));

        /// <summary>⑤ 亮色浅色：白天办公</summary>
        private static ThemePalette MakeLight() => new ThemePalette("亮色浅色")
            .Set("Bg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("PanelBg", Rgb(0xF5, 0xF5, 0xF5))
            .Set("CardBg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("CardBgHover", Rgb(0xEB, 0xEB, 0xEB))
            .Set("NavBg", Rgb(0xF0, 0xF0, 0xF0))
            .Set("Line", Rgb(0xD0, 0xD0, 0xD0))
            .Set("Fg", Rgb(0x00, 0x00, 0x00))
            .Set("FgDim", Rgb(0x1F, 0x1F, 0x1F))
            .Set("FgFaint", Rgb(0x3A, 0x3A, 0x3A))
            .Set("Accent", Rgb(0x2F, 0x6F, 0xDB))
            .Set("AccentDim", Rgb(0xD5, 0xE2, 0xF8))
            .Set("Ok", Rgb(0x12, 0xA0, 0x6E))
            .Set("Warn", Rgb(0xC9, 0x8A, 0x00))
            .Set("Ng", Rgb(0xD6, 0x45, 0x45))
            .Set("InputBg", Rgb(0xFF, 0xFF, 0xFF))
            .Set("SelBg", Rgb(0xC9, 0xDC, 0xFA))
            .Set("CardSubFg", Rgb(0x00, 0x00, 0x00))
            .Set("OnAccent", Rgb(0xFF, 0xFF, 0xFF));

        /// <summary>按 RGB 构造颜色</summary>
        private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
    }
}
