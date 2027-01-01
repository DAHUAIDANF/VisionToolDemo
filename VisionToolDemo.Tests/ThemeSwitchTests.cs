using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 主题切换的可回归口径（对应"切换主题好卡"）。
    ///
    /// 卡的主因不在改色本身，而在改色时顺手写日志：一次切换要动 (1+页面数)×18 个 brush，
    /// 旧实现每改一个 brush 就 Directory.CreateDirectory + File.AppendAllText 一次，
    /// 实测本机 204 次逐行追加 ≈ 2.2 秒，全在 UI 线程上同步跑。
    ///
    /// 这里覆盖三件事：
    ///   1) 配色差异计算（哪些键真的变了 / 两套配色是否一致 / 漏键多键）
    ///   2) 色表与 Styles.xaml 的 SolidColorBrush 是否一一对应（新增颜色忘了配主题会挂在这里）
    ///   3) 热路径形状守卫：改色循环里不得再出现逐键落盘（性能不变量，无头环境测不了运行时只能守源码）
    /// </summary>
    public class ThemeSwitchTests
    {
        // ================================================================ 1) 配色差异

        [Fact]
        public void ChangedKeys_SameColors_ReturnsEmpty()
        {
            var a = new Dictionary<string, uint> { ["Bg"] = ThemePlan.Pack(255, 1, 2, 3), ["Fg"] = 0xFFFFFFFF };
            var b = new Dictionary<string, uint> { ["Fg"] = 0xFFFFFFFF, ["Bg"] = ThemePlan.Pack(255, 1, 2, 3) };

            Assert.Empty(ThemePlan.ChangedKeys(a, b));
            Assert.True(ThemePlan.Same(a, b));
        }

        [Fact]
        public void ChangedKeys_OneKeyDiffers_ReturnsOnlyThatKey()
        {
            var a = new Dictionary<string, uint> { ["Bg"] = 0xFF000000, ["Fg"] = 0xFFFFFFFF };
            var b = new Dictionary<string, uint> { ["Bg"] = 0xFF101010, ["Fg"] = 0xFFFFFFFF };

            var diff = ThemePlan.ChangedKeys(a, b);
            Assert.Equal(new[] { "Bg" }, diff);
            Assert.False(ThemePlan.Same(a, b));
        }

        [Fact]
        public void ChangedKeys_KeyMissingInFrom_CountsAsChanged()
        {
            // 上一轮没覆盖到的键必须算变化，否则"以为是同一套主题"就跳过了重绘，界面留旧色
            var from = new Dictionary<string, uint> { ["Bg"] = 0xFF000000 };
            var to = new Dictionary<string, uint> { ["Bg"] = 0xFF000000, ["Fg"] = 0xFFFFFFFF };

            Assert.Equal(new[] { "Fg" }, ThemePlan.ChangedKeys(from, to));
        }

        [Fact]
        public void ChangedKeys_EmptyBaseline_ReportsEveryTargetKey()
        {
            var to = new Dictionary<string, uint> { ["Fg"] = 1, ["Bg"] = 2, ["Accent"] = 3 };
            var diff = ThemePlan.ChangedKeys(new Dictionary<string, uint>(), to);

            Assert.Equal(new[] { "Accent", "Bg", "Fg" }, diff);   // 按名称排序，便于日志比对
        }

        [Fact]
        public void ChangedKeys_NullBaseline_DoesNotThrow()
        {
            var to = new Dictionary<string, uint> { ["Bg"] = 2 };
            Assert.Single(ThemePlan.ChangedKeys(null!, to));
        }

        [Fact]
        public void Pack_PutsBytesInArgbOrder()
        {
            Assert.Equal(0xA1B2C3D4u, ThemePlan.Pack(0xA1, 0xB2, 0xC3, 0xD4));
            // 不同 ARGB 组合不能撞值（撞了会把"变了"误判成"没变"）
            Assert.NotEqual(ThemePlan.Pack(0xFF, 0x00, 0x00, 0x01), ThemePlan.Pack(0xFF, 0x00, 0x01, 0x00));
        }

        [Fact]
        public void MissingKeys_ReportsPaletteGaps()
        {
            var miss = ThemePlan.MissingKeys(new[] { "Bg", "Fg", "Accent" });
            Assert.DoesNotContain("Bg", miss);
            Assert.Contains("Warn", miss);
            Assert.Contains("OnAccent", miss);
            Assert.Equal(ThemePlan.Keys.Length - 3, miss.Count);
        }

        [Fact]
        public void ExtraKeys_ReportsUnknownEntries()
        {
            var extra = ThemePlan.ExtraKeys(ThemePlan.Keys.Concat(new[] { "Typo", "AccentSoft" }));
            Assert.Equal(new[] { "AccentSoft", "Typo" }, extra);
            Assert.Empty(ThemePlan.ExtraKeys(ThemePlan.Keys));
        }

        // ================================================================ 2) 色表与 Styles.xaml 对齐

        [Fact]
        public void ThemeKeys_ExactlyMatchSolidBrushesInStylesXaml()
        {
            string path = FindRepoFile(@"VisionToolDemo\Wpf\Styles.xaml");
            Assert.True(File.Exists(path), "找不到 Styles.xaml：" + path);

            string xaml = File.ReadAllText(path);
            var brushKeys = Regex.Matches(xaml, "<SolidColorBrush x:Key=\"([^\"]+)\"")
                                 .Select(m => m.Groups[1].Value)
                                 .Distinct()
                                 .OrderBy(k => k, StringComparer.Ordinal)
                                 .ToArray();
            var planKeys = ThemePlan.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

            // 少一个：那个颜色切主题不跟随；多一个：Styles 里有颜色没纳入主题托管
            Assert.Equal(planKeys, brushKeys);
        }

        // ================================================================ 3) 热路径形状守卫

        [Fact]
        public void RepaintHotPath_DoesNotWriteLogPerKey()
        {
            string path = FindRepoFile(@"VisionToolDemo\Wpf\ThemeManager.cs");
            Assert.True(File.Exists(path), "找不到 ThemeManager.cs：" + path);
            string src = File.ReadAllText(path);

            int start = src.IndexOf("private static int Repaint(", StringComparison.Ordinal);
            Assert.True(start > 0, "Repaint 签名变了，本守卫需要同步");
            int end = src.IndexOf("private static void Log(", start, StringComparison.Ordinal);
            Assert.True(end > start, "Log 方法位置变了，本守卫需要同步");

            string body = src.Substring(start, end - start);
            Assert.DoesNotContain("AppendAllText", body);   // 逐键落盘就是卡顿本身
            Assert.DoesNotContain("Directory.CreateDirectory", body);
            Assert.DoesNotContain("Log(", body);            // 逐键明细只能进内存缓冲（Verbose 模式最后一次性写）
        }

        [Fact]
        public void Apply_SkipsRepeatOfSameTheme()
        {
            // 同一个主题反复点（含点当前高亮那个点）不该再走一遍全量改色
            string path = FindRepoFile(@"VisionToolDemo\Wpf\ThemeManager.cs");
            string src = File.ReadAllText(path);

            Assert.Contains("ThemePlan.Same(_appliedColors, packed)", src);
            Assert.Contains("if (b.Color == kv.Value) continue;", src);
        }

        // ================================================================ 辅助

        /// <summary>从测试程序集目录向上找仓库根，再拼相对路径</summary>
        private static string FindRepoFile(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                string candidate = System.IO.Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate)) return candidate;
            }
            return System.IO.Path.Combine(AppContext.BaseDirectory, relative);
        }
    }
}
