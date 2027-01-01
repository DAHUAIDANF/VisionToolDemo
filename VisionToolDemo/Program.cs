using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using VisionToolDemo.Vision.Automation;

namespace VisionToolDemo
{
    internal static class Program
    {
        [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
        [DllImport("kernel32.dll")] private static extern bool AllocConsole();

        /// <summary>
        /// 应用程序的主入口点。
        ///
        /// 两种运行方式：
        ///   1) 默认：WPF 界面（矢量渲染 + 自动布局，按分辨率/DPI 自适应）；
        ///   2) --run 节点图.autograph.json：**无界面**跑一轮（无人值守/回归用），
        ///      默认干跑（不动鼠标键盘），要真操作必须显式加 --real。
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            args ??= Array.Empty<string>();
            for (int i = 0; i < args.Length; i++) args[i] = args[i].Trim();

            if (HasArg(args, "--help") || HasArg(args, "-h") || HasArg(args,"/?"))
            {
                AttachToConsole();
                PrintUsage();
                return;
            }

            // DPI 感知在 app.manifest 里已声明 PerMonitorV2，无需代码再设（WPF 无 WinForms 的 SetHighDpiMode）

            if (TryGetArgValue(args, "--run", out string graphPath))
            {
                AttachToConsole();
                int code = RunHeadless(graphPath, args);
                Environment.ExitCode = code;
                return;
            }

            // 生产日志：现场排障的第一手证据（%LOCALAPPDATA%\VisionToolDemo\logs）
            VisionToolDemo.Vision.AppLog.Initialize();
            // 审计与权限：必须在日志之后（审计复用同一目录），在任何界面动作之前
            VisionToolDemo.Vision.Production.AuditLog.Initialize();
            VisionToolDemo.Vision.Production.AccessControl.Initialize();
            VisionToolDemo.Vision.AppLog.Info("界面启动：v" + typeof(Program).Assembly.GetName().Version
                + "，进程 " + Environment.ProcessId + "，角色 " + VisionToolDemo.Vision.Production.AccessControl.RoleText);

            // 存储自动回收（后台线程）：运行记录/截图只增不减会把产线机器的盘塞满
            VisionToolDemo.Vision.StorageCleanup.CleanupAtStartup(
                VisionToolDemo.Vision.Automation.RunRecorder.RootDir,
                VisionToolDemo.Vision.Automation.AutomationContext.SaveImageDir);

            var app = new System.Windows.Application
            {
                ShutdownMode = System.Windows.ShutdownMode.OnMainWindowClose,
            };
            app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Wpf/Styles.xaml", UriKind.Absolute),
            });

            // 恢复上次选择的界面主题（存在 %APPDATA%\VisionToolDemo\theme.json）
            VisionToolDemo.Wpf.ThemeManager.Restore();

            // 自动化真实执行（鼠标模拟/打字间隔/失败重试等待）期间让界面保持响应，
            // 不再整窗假死（默认实现就是普通 Sleep，命令行/无头模式不受影响）
            VisionToolDemo.Vision.Automation.UiWait.Sleep = ms => VisionToolDemo.Wpf.Ui.SleepResponsive(ms);

            // —— 全局异常兜底：WPF 里 UI 线程未捕获异常默认会让进程直接终止（表现为"闪退"）。
            //    这里拦截后弹窗说明原因并保持程序继续运行，至少用户能看见是哪一步出的问题。
            app.DispatcherUnhandledException += (_, e) =>
            {
                // 先落盘再弹窗：弹窗可能被操作员直接关掉，日志才是事后能查的东西
                VisionToolDemo.Vision.AppLog.Error("界面线程未处理异常", e.Exception);
                System.Windows.MessageBox.Show(
                    "程序遇到未处理异常（已阻止退出，可继续操作）：\n" + e.Exception.Message
                    + "\n\n--- 堆栈 ---\n" + e.Exception.StackTrace,
                    "VisionTool", System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                e.Handled = true;
            };
            // 后台 Task 未观察异常在 .NET 里默认不终止进程，但也可能被 GC 时抛成
            // UnobservedTaskException；吞掉避免任何后台路径把进程带崩。
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                VisionToolDemo.Vision.AppLog.Error("后台任务未观察异常", e.Exception);
                e.SetObserved();
            };

            // 非 UI 线程（相机线程、批量线程、自动化执行线程）抛出的未捕获异常在 .NET 里
            // 会直接终止进程，WPF 的 DispatcherUnhandledException 拦不到——这里补上落盘，
            // 否则现场只会看到"程序突然没了"，连是哪个线程崩的都查不到。
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                VisionToolDemo.Vision.AppLog.Error("进程级未处理异常（即将终止）", e.ExceptionObject as Exception);

            app.Run(new VisionToolDemo.Wpf.MainWindow());
        }

        // ================================================================ 无界面运行

        /// <summary>
        /// 无界面跑节点图。退出码：0 = 正常（且判定不是 NG）、1 = 运行失败、2 = 判定 NG。
        /// 为什么做这个：现场常有"定时跑一遍看看"的需求，CI/回归也需要不弹窗的入口。
        /// </summary>
        private static int RunHeadless(string graphPath, string[] args)
        {
            bool real = HasArg(args, "--real") || HasArg(args, "--真实执行");
            int repeat = 1;
            if (TryGetArgValue(args, "--repeat", out string repText) && int.TryParse(repText, out int rp))
                repeat = Math.Max(1, Math.Min(1000, rp));
            bool quiet = HasArg(args, "--quiet");

            if (!File.Exists(graphPath))
            {
                Console.WriteLine("找不到节点图文件：" + graphPath);
                return 1;
            }

            Console.WriteLine("=== 无界面运行 ===");
            Console.WriteLine("节点图：" + graphPath);
            Console.WriteLine("模式：" + (real ? "★真实执行★（会操作鼠标键盘）" : "干跑（不会操作鼠标键盘；要真实执行加 --real）"));
            Console.WriteLine("轮数：" + repeat);
            Console.WriteLine(CoordinateSpace.Describe());
            Console.WriteLine();

            VisionToolDemo.Vision.AppLog.Initialize();
            VisionToolDemo.Vision.Production.AuditLog.Initialize();
            VisionToolDemo.Vision.Production.AccessControl.Initialize();
            VisionToolDemo.Vision.AppLog.Info("无界面运行：" + graphPath + "，模式 " + (real ? "真实执行" : "干跑")
                + "，轮数 " + repeat);

            AutomationContext.DryRun = !real;

            // 图文件读写：WPF 与无界面入口共用 AutomationGraphIO（从旧版编辑器抽出的纯序列化实现）
            AutomationGraph graph = new();
            try { AutomationGraphIO.Import(graph, File.ReadAllText(graphPath)); }
            catch (Exception ex)
            {
                Console.WriteLine("节点图解析失败：" + ex.Message);
                return 1;
            }

            string invalid = graph.Validate();
            if (invalid != null)
            {
                Console.WriteLine("校验不通过：" + invalid);
                return 1;
            }

            int failed = 0, ng = 0;
            for (int round = 1; round <= repeat; round++)
            {
                AutomationContext.BeginRound();
                RunRecorder.Begin();
                var lines = new System.Collections.Generic.List<string>();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var result = AutomationRunner.Run(graph, 2000,
                    quiet ? (Action<string>)null : s => { lines.Add(s); Console.WriteLine(s); });
                sw.Stop();
                if (quiet) lines.AddRange(result.Lines);

                string dir = RunRecorder.Save(graph, result, result.Lines, AutomationContext.MmPerPixel);
                string verdict = AutomationContext.FinalVerdict;

                Console.WriteLine(string.Format("[第 {0}/{1} 轮] {2}  步数 {3}  动作 {4}  跳过 {5}  {6}ms  判定 {7}  记录 {8}",
                    round, repeat, result.Ok ? "完成" : "失败", result.Steps, result.Actions,
                    result.SkippedActions, result.TotalMs,
                    verdict.Length == 0 ? "(未判定)" : verdict,
                    Path.GetFileName(dir)));

                if (!string.IsNullOrEmpty(result.Error))
                {
                    Console.WriteLine("  中止原因：" + result.Error);
                    VisionToolDemo.Vision.AppLog.Warn(string.Format("无界面运行失败（第 {0} 轮）：{1}", round, result.Error));
                }
                foreach (var rr in AutomationContext.RuleResults)
                    if (!rr.Ok) Console.WriteLine("  NG 规则：" + rr.ToString());

                result.DisposeImages();
                if (!result.Ok) failed++;
                else if (verdict == "NG") ng++;
            }

            Console.WriteLine();
            Console.WriteLine(string.Format("=== 结束：{0} 轮，失败 {1}，判定 NG {2} ===", repeat, failed, ng));
            return failed > 0 ? 1 : (ng > 0 ? 2 : 0);
        }

        private static void PrintUsage()
        {
            Console.WriteLine("VisionTool 视觉检测工作台");
            Console.WriteLine();
            Console.WriteLine("用法：");
            Console.WriteLine("  VisionToolDemo.exe                        启动界面（WPF，按分辨率/DPI 自适应）");
            Console.WriteLine("  VisionToolDemo.exe --run 图.autograph.json [--real] [--repeat N] [--quiet]");
            Console.WriteLine("                                            无界面跑节点图（默认干跑；--real 才会动鼠标键盘）");
            Console.WriteLine();
            Console.WriteLine("退出码：0 = 正常且判定不是 NG；1 = 运行失败；2 = 判定 NG。");
        }

        private static void AttachToConsole()
        {
            try
            {
                // WinExe 默认没有控制台，把它挂到父进程（终端/CI）的控制台上，输出才看得见
                if (!AttachConsole(-1)) AllocConsole();
            }
            catch { /* 挂不上就算了，记录文件里照样有全部信息 */ }
        }

        private static bool HasArg(string[] args, string name)
            => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

        private static bool TryGetArgValue(string[] args, string name, out string value)
        {
            value = "";
            for (int i = 0; i < args.Length; i++)
            {
                if (!args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (i + 1 >= args.Length) return false;
                value = args[i + 1];
                return true;
            }
            return false;
        }
    }
}
