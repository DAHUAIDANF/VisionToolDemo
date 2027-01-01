using System;
using System.Collections.Generic;
using System.Linq;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// 主题配色差异计算与色表自检。
    ///
    /// 为什么单独抽出来：<see cref="Wpf.ThemeManager"/> 依赖 WPF 类型（Color/SolidColorBrush），
    /// 而测试工程不开 UseWPF，无法直接实例化主题管理器。把"哪些键的颜色变了""配色表是否漏键"
    /// 这类纯逻辑放在这里（只用 uint 打包的 ARGB），就能被单元测试直接覆盖，
    /// 主题切换的性能行为（重复点击不重绘、只改真正变化的键）也就有了可回归的口径。
    /// </summary>
    public static class ThemePlan
    {
        /// <summary>
        /// Styles.xaml 里被主题托管的全部颜色键（SolidColorBrush 的 x:Key）。
        /// 新增界面颜色必须同时加到这份清单和每套调色板，否则切主题时那个颜色不会跟随。
        /// </summary>
        public static readonly string[] Keys =
        [
            "Bg", "PanelBg", "CardBg", "CardBgHover", "NavBg", "Line",
            "Fg", "FgDim", "FgFaint",
            "Accent", "AccentDim", "Ok", "Warn", "Ng",
            "InputBg", "SelBg", "CardSubFg", "OnAccent",
        ];

        /// <summary>把 ARGB 四个分量打包成一个可比较的值</summary>
        public static uint Pack(byte a, byte r, byte g, byte b)
            => ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;

        /// <summary>
        /// 目标配色相对当前配色真正变化的键（按名称排序，便于日志与断言比对）。
        /// 当前配色缺某个键时也算"变化"——那说明上一轮没覆盖到它。
        /// </summary>
        public static List<string> ChangedKeys(
            IReadOnlyDictionary<string, uint> from,
            IReadOnlyDictionary<string, uint> to)
        {
            var list = new List<string>();
            if (to == null) return list;
            foreach (var kv in to)
            {
                if (from != null && from.TryGetValue(kv.Key, out uint old) && old == kv.Value) continue;
                list.Add(kv.Key);
            }
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        /// <summary>两套配色是否完全一致（一致 = 不必重绘整窗）</summary>
        public static bool Same(
            IReadOnlyDictionary<string, uint> from,
            IReadOnlyDictionary<string, uint> to)
            => ChangedKeys(from, to).Count == 0;

        /// <summary>目标配色里缺少哪些规定键（漏配 = 该颜色切主题不跟随）</summary>
        public static List<string> MissingKeys(IEnumerable<string> present)
        {
            var set = new HashSet<string>(present ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            return Keys.Where(k => !set.Contains(k)).ToList();
        }

        /// <summary>目标配色里多出哪些 Styles.xaml 之外的键（多余 = 无害但通常是笔误）</summary>
        public static List<string> ExtraKeys(IEnumerable<string> present)
        {
            var known = new HashSet<string>(Keys, StringComparer.Ordinal);
            var list = (present ?? Enumerable.Empty<string>()).Where(k => !known.Contains(k)).ToList();
            list.Sort(StringComparer.Ordinal);
            return list;
        }
    }
}
