using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Wpf
{
    /// <summary>
    /// 批量处理文件夹（WPF 版，等价旧界面的「批量处理文件夹」）：
    /// 对输入文件夹里的每张图跑同一条**算子链**，结果图另存并生成报告。
    ///
    /// 与旧界面的关键差别：这里跑的是"算子链"（可存文件），不依赖当前界面状态，
    /// 所以同一条链可以在这里批量跑，也可以在无人值守下用。
    /// </summary>
    public sealed class BatchWindow : Window
    {
        private readonly TextBox _inDir, _outDir;
        private readonly ComboBox _chainSource;
        private readonly TextBox _chainFile;
        private readonly CheckBox _resume;
        private readonly ProgressBar _bar;
        private readonly TextBlock _status, _summary;
        private TextBlock _resumeHint;
        private readonly ListBox _list;
        private readonly List<ChainStepData> _currentChain;
        private readonly RawImageParams _rawParams;
        private readonly Button _startBtn, _cancelBtn;
        private System.Threading.CancellationTokenSource _cts;
        private bool _running, _closeAfterRun;
        private string _reportPath = "";
        private string _xlsxPath = "";

        /// <summary>currentChain = 视觉页当前那条链（可以直接批量跑它）</summary>
        public BatchWindow(List<ChainStepData> currentChain, RawImageParams rawParams)
        {
            _currentChain = currentChain ?? new List<ChainStepData>();
            _rawParams = rawParams;

            Ui.ApplyTheme(this);
            Title = "批量处理文件夹";
            Width = 760;
            // 620 高时底部「开始批量处理 / 取消 / 打开结果表…」整行被挤出窗口（DockPanel 先给顶栏和
            // 底栏排队列，剩余高度为负就落到可视区外），窗口上只剩字段没有"开始"按钮 —— 实机复现。
            // 这里把窗口开够高，并给出最小尺寸，用户拖小也不会再把按钮挤没。
            Height = 760;
            MinWidth = 620;
            MinHeight = 560;

            _inDir = Ui.Input("");
            _outDir = Ui.Input("");
            _chainSource = Ui.Combo(new[] { "用视觉页当前的算子链", "用算子链文件…" }, 0);
            _chainFile = Ui.Input("");
            _chainFile.IsReadOnly = true;
            _resume = Ui.Check("断点续跑（跳过输出目录里已有结果图的图片）", false);
            _resume.ToolTip = "勾上后，输出目录里已经有「同名_结果.png」的图片不再重算，只跑剩下没处理过的。\n"
                + "夜班几千张跑到一半断电/被停，重新打开批量处理勾这个就能接着跑；\n"
                + "已经出过结果图的图片，重新跑一遍会覆盖上一轮产物，结果一般一样，白费节拍。";
            _resume.Checked += (_, _) => UpdateResumeHint();
            _resume.Unchecked += (_, _) => UpdateResumeHint();
            _bar = new ProgressBar { Height = 18, Minimum = 0, Maximum = 1, Value = 0, Margin = new Thickness(0, 6, 0, 6) };
            _status = Ui.Dim("选择输入文件夹后点「开始批量处理」。");
            _summary = Ui.Dim("");
            _list = new ListBox { MinHeight = 160, ItemTemplate = null };

            var panel = new DockPanel { Margin = new Thickness(14) };

            // 顶部：目录与算子链
            var top = new StackPanel();
            top.Children.Add(Ui.Row("输入文件夹", MakeBrowseRow(_inDir, BrowseIn)));
            top.Children.Add(Ui.Row("输出文件夹", MakeBrowseRow(_outDir, BrowseOut)));
            top.Children.Add(Ui.Row("算子链", _chainSource));
            top.Children.Add(Ui.Row("里程文件", MakeBrowseRow(_chainFile, BrowseChain, "选择…")));
            top.Children.Add(_resume);
            _resumeHint = Ui.Dim("");
            top.Children.Add(_resumeHint);
            top.Children.Add(Ui.Dim("输出留空 = <输入文件夹>\\处理结果；结果图、批量处理报告.txt、批量结果.csv/.xlsx 都写在这个目录里（不写输入目录）。"));
            _chainSource.SelectionChanged += (_, _) => UpdateChainHint();
            UpdateChainHint();
            DockPanel.SetDock(top, Dock.Top);
            panel.Children.Add(top);

            // 底部：按钮与进度
            var bottom = new StackPanel();
            bottom.Children.Add(_bar);
            bottom.Children.Add(_status);
            bottom.Children.Add(_summary);
            var openSheet = Ui.Btn("打开结果表", OpenSheet);
            var openReport = Ui.Btn("打开报告所在目录", OpenReportDir);
            var close = Ui.Btn("关闭", () => Close());
            _startBtn = Ui.Btn("开始批量处理", Start, true);
            _cancelBtn = Ui.Btn("取消", CancelRun);
            _cancelBtn.IsEnabled = false;
            var bar = Ui.Bar(_startBtn, _cancelBtn, openSheet, openReport, close);
            // 这一行以前只创建、没挂进 bottom：按钮整行都不在窗口里，
            // 实机上打开批量处理根本找不到「开始批量处理」，等于功能不可达。
            bottom.Children.Add(bar);
            DockPanel.SetDock(bottom, Dock.Bottom);
            panel.Children.Add(bottom);

            // 中间：结果列表
            var mid = new DockPanel();
            var head = Ui.Dim("逐文件结果（成功/失败、耗时、摘要、结果图路径）");
            DockPanel.SetDock(head, Dock.Top);
            mid.Children.Add(head);
            mid.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list });
            panel.Children.Add(mid);

            UpdateResumeHint();
            Content = panel;
        }

        private UIElement MakeBrowseRow(TextBox box, Action browse, string buttonText = "浏览…")
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var b = Ui.Btn(buttonText, browse);
            b.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(box, 0);
            Grid.SetColumn(b, 1);
            g.Children.Add(box);
            g.Children.Add(b);
            return g;
        }

        private void UpdateChainHint()
        {
            bool useFile = _chainSource.SelectedIndex == 1;
            _chainFile.IsEnabled = useFile;
            _status.Text = useFile
                ? "将使用所选算子链文件（模板图也在文件里）。"
                : string.Format("将使用视觉页当前的算子链（{0} 步）。", _currentChain.Count);
        }

        /// <summary>
        /// 续跑提示：直接告诉操作员"这一轮会跳过多少张"，别让他自己去数输出目录。
        /// 只认非空的结果图（断电留下的 0 字节文件不算已处理）。
        /// </summary>
        private void UpdateResumeHint()
        {
            if (_resumeHint == null) return;
            if (_resume.IsChecked != true)
            {
                _resumeHint.Text = "没勾选 = 全部重跑：上一轮的结果图会被覆盖。";
                return;
            }

            string inDir = _inDir.Text.Trim();
            if (inDir.Length == 0)
            {
                _resumeHint.Text = "先选输入文件夹，再统计哪些已经处理过。";
                return;
            }

            string outDir = BatchProcessor.ResolveReportDir(inDir, _outDir.Text.Trim());
            int done;
            try
            {
                done = Directory.Exists(outDir)
                    ? Directory.GetFiles(outDir, "*_结果.png").Count(BatchProcessor.IsFinishedResult)
                    : 0;
            }
            catch (Exception ex)
            {
                _resumeHint.Text = "统计已处理图片失败：" + ex.Message;
                return;
            }

            _resumeHint.Text = done > 0
                ? string.Format(CultureInfo.InvariantCulture, "输出目录里已有 {0} 张结果图，本轮跳过它们，只跑剩下的。", done)
                : "输出目录里还没有结果图：本轮按全量跑。";
        }

        private void BrowseIn()
        {
            var dlg = new OpenFolderDialog { Title = "选择要批量处理的图片文件夹" };
            if (dlg.ShowDialog(this) == true) { _inDir.Text = dlg.FolderName; UpdateResumeHint(); }
        }

        private void BrowseOut()
        {
            var dlg = new OpenFolderDialog { Title = "选择结果输出文件夹（可留空）" };
            if (dlg.ShowDialog(this) == true) { _outDir.Text = dlg.FolderName; UpdateResumeHint(); }
        }

        private void BrowseChain()
        {
            var dlg = new OpenFileDialog { Title = "选择算子链文件", Filter = "算子链 (*.chain.json)|*.chain.json|JSON|*.json|所有文件|*.*" };
            if (dlg.ShowDialog(this) == true)
            {
                _chainFile.Text = dlg.FileName;
                _chainSource.SelectedIndex = 1;
            }
        }

        private async void Start()
        {
            if (_running) return;

            string inDir = _inDir.Text.Trim();
            if (inDir.Length == 0) { Ui.Warn("先选输入文件夹"); return; }

            List<ChainStepData> chain;
            if (_chainSource.SelectedIndex == 1)
            {
                string file = _chainFile.Text.Trim();
                if (file.Length == 0 || !File.Exists(file)) { Ui.Warn("先选算子链文件"); return; }
                try { chain = OperatorChain.FromJson(File.ReadAllText(file)); }
                catch (Exception ex) { Ui.Error(ex.Message); return; }
            }
            else chain = _currentChain;

            if (chain.Count == 0) { Ui.Warn("算子链是空的：先回视觉页搭好链"); return; }

            _list.Items.Clear();
            _bar.Maximum = 1;
            _bar.Value = 0;
            _status.Text = "处理中…";
            _summary.Text = "";

            _running = true;
            _closeAfterRun = false;
            _startBtn.IsEnabled = false;
            _cancelBtn.IsEnabled = true;
            _cts?.Dispose();
            _cts = new System.Threading.CancellationTokenSource();
            var cancel = _cts.Token;

            try
            {
                string outDir = _outDir.Text.Trim();
                // Progress<T> 在 UI 线程构造：后台每处理完一张就把进度投递回 UI 线程刷新，
                // 批处理不再阻塞界面，期间可取消、可正常重绘
                var progress = new Progress<(int done, int total, string current)>(p =>
                {
                    _bar.Maximum = Math.Max(1, p.total);
                    _bar.Value = Math.Min(p.done + 1, p.total);
                    _status.Text = string.Format(CultureInfo.InvariantCulture, "处理中… {0}/{1}  {2}", p.done, p.total, p.current);
                });
                IProgress<(int done, int total, string current)> progressSink = progress;

                List<BatchRow> rows = null;
                string report = "", reportPath = "";
                bool resume = _resume.IsChecked == true;
                await System.Threading.Tasks.Task.Run(() =>
                {
                    rows = BatchProcessor.Run(inDir, outDir, chain, _rawParams,
                        (done, total, current) => progressSink.Report((done, total, current)),
                        out report, out reportPath, cancel, resume);
                });

                _reportPath = reportPath;
                // xlsx 路径是确定的（固定文件名、写在报表目录），不必改 Run 的签名去多传一个 out。
                // 报表目录 = 结果图目录（自选输出目录，或输入目录下的「处理结果」），不是输入目录本身。
                _xlsxPath = Path.Combine(BatchProcessor.ResolveReportDir(inDir, outDir), BatchProcessor.XlsxFileName);
                _bar.Value = _bar.Maximum;
                int skipped = rows.Count(r => r.Skipped);
                var counted = rows.Where(r => !r.Skipped).ToList();
                _status.Text = cancel.IsCancellationRequested
                    ? string.Format(CultureInfo.InvariantCulture,
                        "已取消：本轮处理 {0} 个（续跑跳过 {1}），已处理部分仍导出报表", counted.Count, skipped)
                    : string.Format("完成：本轮处理 {0} 个（续跑跳过 {1}），判定 OK {2} / NG {3}{4}",
                        counted.Count,
                        skipped,
                        counted.Count(r => r.Verdict == "OK"),
                        counted.Count(r => r.Verdict == "NG"),
                        reportPath.Length > 0 ? "   报告：" + reportPath : "   （报告写入失败）");
                _summary.Text = report.Length > 4000 ? report.Substring(0, 4000) + "…" : report;
                UpdateResumeHint();

                // 列表也走判定口径：判定是结论，运行成败只是"跑没跑成"，两件事不能混成同一个 OK
                foreach (var r in rows)
                    _list.Items.Add(r.Skipped
                        ? string.Format(CultureInfo.InvariantCulture, "[跳过] {0}  续跑：结果图已存在", r.File)
                        : string.Format(CultureInfo.InvariantCulture,
                            "[{0}] {1}  {2}ms  OK {3} / NG {4}{5}{6}",
                            r.Verdict, r.File, r.Ms, r.OkCount, r.NgCount,
                            r.Ok ? "" : "  ⚠ 运行失败",
                            r.Error.Length > 0 ? "  ⚠ " + r.Error : ""));

                if (rows.Count == 0 && report.Length > 0 && !cancel.IsCancellationRequested) Ui.Warn(report);
            }
            catch (Exception ex)
            {
                _status.Text = "批量处理失败：" + ex.Message;
                Ui.Error("批量处理失败：" + ex.Message);
            }
            finally
            {
                _running = false;
                _startBtn.IsEnabled = true;
                _cancelBtn.IsEnabled = false;
                _cts?.Dispose();
                _cts = null;
                if (_closeAfterRun) Close();
            }
        }

        private void CancelRun()
        {
            if (!_running) return;
            _cancelBtn.IsEnabled = false;
            _status.Text = "正在取消，当前图片处理完成后停止…";
            _cts?.Cancel();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_running)
            {
                // 后台还在处理当前图片：请求取消，等它回到 UI 线程后再真正关闭
                _closeAfterRun = true;
                _cancelBtn.IsEnabled = false;
                _status.Text = "正在取消，当前图片处理完成后关闭…";
                _cts?.Cancel();
                e.Cancel = true;
            }
            base.OnClosing(e);
        }

        private void OpenSheet()
        {
            try
            {
                // 优先 xlsx（两张表：明细 + 判定汇总）；没有就退回 CSV —— 至少让人能打开看到东西
                string reportDir = BatchProcessor.ResolveReportDir(_inDir.Text.Trim(), _outDir.Text.Trim());
                string path = File.Exists(_xlsxPath)
                    ? _xlsxPath
                    : Path.Combine(reportDir, BatchProcessor.CsvFileName);

                if (!File.Exists(path)) { Ui.Warn("还没有结果表：先跑一次批量处理"); return; }

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,   // 交给系统默认程序（装了 Excel 就用 Excel 打开）
                });
            }
            catch (Exception ex) { Ui.Error("打不开结果表：" + ex.Message); }
        }

        private void OpenReportDir()
        {
            try
            {
                string dir = _reportPath.Length > 0
                    ? Path.GetDirectoryName(_reportPath)
                    : BatchProcessor.ResolveReportDir(_inDir.Text.Trim(), _outDir.Text.Trim());
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) { Ui.Warn("还没有报告目录"); return; }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex) { Ui.Error(ex.Message); }
        }
    }
}
