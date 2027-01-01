using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
    ///
    /// 生产化要点（v2）：
    ///   · 批处理放到后台线程跑，界面不再"假死"（原来同步跑，几千张时窗口无法拖动/关闭）；
    ///   · 提供「停止」：跑错目录/参数可当场停，停止时已处理的结果与报告都保留；
    ///   · 「跳过已有结果」支持断点续跑；
    ///   · 报告落在输出目录（输入目录常是只读图库/网络盘）。
    /// </summary>
    public sealed class BatchWindow : Window
    {
        private readonly TextBox _inDir, _outDir;
        private readonly ComboBox _chainSource;
        private readonly TextBox _chainFile;
        private readonly ProgressBar _bar;
        private readonly TextBlock _status, _summary;
        private readonly ListBox _list;
        private readonly CheckBox _skipExisting;
        private readonly Button _startBtn, _stopBtn;
        private readonly List<ChainStepData> _currentChain;
        private readonly RawImageParams _rawParams;
        private string _reportPath = "";

        private CancellationTokenSource _cts;
        private bool _running;
        private bool _cancelRequested;

        /// <summary>currentChain = 视觉页当前那条链（可以直接批量跑它）</summary>
        public BatchWindow(List<ChainStepData> currentChain, RawImageParams rawParams)
        {
            _currentChain = currentChain ?? new List<ChainStepData>();
            _rawParams = rawParams;

            Ui.ApplyTheme(this);
            Title = "批量处理文件夹";
            Width = 760;
            Height = 620;

            _inDir = Ui.Input("");
            _outDir = Ui.Input("");
            _chainSource = Ui.Combo(new[] { "用视觉页当前的算子链", "用算子链文件…" }, 0);
            _chainFile = Ui.Input("");
            _chainFile.IsReadOnly = true;
            _bar = new ProgressBar { Height = 18, Minimum = 0, Maximum = 1, Value = 0, Margin = new Thickness(0, 6, 0, 6) };
            _status = Ui.Dim("选择输入文件夹后点「开始批量处理」。");
            _summary = Ui.Dim("");
            _list = new ListBox { MinHeight = 160, ItemTemplate = null };
            _skipExisting = Ui.Check("跳过已有结果（断点续跑）", false);
            _skipExisting.ToolTip = Ui.Tip("勾选后，输出目录里已有同名结果图的文件不再重复处理：\n几万张跑到一半中断，重跑时从这里接着走，不必从头再来。");

            var panel = new DockPanel { Margin = new Thickness(14) };

            // 顶部：目录与算子链
            var top = new StackPanel();
            top.Children.Add(Ui.Row("输入文件夹", MakeBrowseRow(_inDir, BrowseIn)));
            top.Children.Add(Ui.Row("输出文件夹", MakeBrowseRow(_outDir, BrowseOut)));
            top.Children.Add(Ui.Row("算子链", _chainSource));
            top.Children.Add(Ui.Row("链条文件", MakeBrowseRow(_chainFile, BrowseChain, "选择…")));
            top.Children.Add(_skipExisting);
            top.Children.Add(Ui.Dim("输出留空 = <输入文件夹>\\处理结果；报告与失败清单写在输出目录里（输入目录常是只读图库）。"));
            _chainSource.SelectionChanged += (_, _) => UpdateChainHint();
            UpdateChainHint();
            DockPanel.SetDock(top, Dock.Top);
            panel.Children.Add(top);

            // 底部：按钮与进度
            var bottom = new StackPanel();
            bottom.Children.Add(_bar);
            bottom.Children.Add(_status);
            bottom.Children.Add(_summary);
            var openReport = Ui.Btn("打开报告所在目录", OpenReportDir);
            var close = Ui.Btn("关闭", () => Close());
            _startBtn = Ui.Btn("开始批量处理", Start, true);
            _stopBtn = Ui.Btn("停止", Stop);
            _stopBtn.IsEnabled = false;
            var bar = Ui.Bar(_startBtn, _stopBtn, openReport, close);
            DockPanel.SetDock(bottom, Dock.Bottom);
            panel.Children.Add(bottom);
            panel.Children.Add(bottom.Children.Count > 0 ? new Border { Height = 0 } : new Border());

            // 中间：结果列表
            var mid = new DockPanel();
            var head = Ui.Dim("逐文件结果（成功/失败、耗时、摘要、结果图路径）");
            DockPanel.SetDock(head, Dock.Top);
            mid.Children.Add(head);
            mid.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list });
            panel.Children.Add(mid);

            // 关窗口时先停批处理，避免后台线程还在写文件、窗口已销毁
            Closing += (_, _) => { try { _cts?.Cancel(); } catch { } };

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

        private void BrowseIn()
        {
            var dlg = new OpenFolderDialog { Title = "选择要批量处理的图片文件夹" };
            if (dlg.ShowDialog(this) == true) _inDir.Text = dlg.FolderName;
        }

        private void BrowseOut()
        {
            var dlg = new OpenFolderDialog { Title = "选择结果输出文件夹（可留空）" };
            if (dlg.ShowDialog(this) == true) _outDir.Text = dlg.FolderName;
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

        private void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            _cancelRequested = true;
            _stopBtn.IsEnabled = false;
            _status.Text = "正在停止……（当前这张处理完即停，已出结果与报告都保留）";
        }

        private async void Start()
        {
            if (_running) return;

            string inDir = _inDir.Text.Trim();
            if (inDir.Length == 0) { Ui.Warn("先选输入文件夹"); return; }
            if (!Directory.Exists(inDir)) { Ui.Warn("输入文件夹不存在：" + inDir); return; }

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

            // 开跑前校验：缺模板/算子不存在会一次性指出是哪一步，避免跑几千张才发现全失败
            string chainError = OperatorChain.Validate(chain);
            if (chainError != null) { Ui.Warn("算子链检查不通过，未开始处理：\n" + chainError); return; }

            _list.Items.Clear();
            _bar.Maximum = 1;
            _bar.Value = 0;
            _status.Text = "处理中…";
            _summary.Text = "";

            _running = true;
            _startBtn.IsEnabled = false;
            _stopBtn.IsEnabled = true;
            _cts = new CancellationTokenSource();

            var options = new BatchOptions
            {
                Cancel = _cts.Token,
                SkipExisting = _skipExisting.IsChecked == true,
                ReportFlushEvery = 20,
            };

            string outDir = _outDir.Text.Trim();
            string report = "", reportPath = "";
            List<BatchRow> rows = null;
            Exception failed = null;

            try
            {
                rows = await Task.Run(() =>
                {
                    var result = BatchProcessor.Run(inDir, outDir, chain, _rawParams,
                        (done, total, current) =>
                        {
                            // 后台线程回调：只把最轻量的 UI 更新排进消息队列（BeginInvoke 不阻塞处理线程）
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                _bar.Maximum = Math.Max(1, total);
                                _bar.Value = Math.Min(done + 1, total);
                                _status.Text = string.Format(CultureInfo.InvariantCulture,
                                    "处理中… {0}/{1}  {2}", done, total, current);
                            }));
                        },
                        out string rep, out string path, options);
                    report = rep;
                    reportPath = path;
                    return result;
                });
            }
            catch (Exception ex)
            {
                failed = ex;
                AppLog.Error("批量处理：界面层异常", ex);
            }
            finally
            {
                _running = false;
                _startBtn.IsEnabled = true;
                _stopBtn.IsEnabled = false;
                try { _cts?.Dispose(); } catch { }
                _cts = null;
            }

            if (failed != null) { Ui.Error("批量处理失败：" + failed.Message); return; }
            if (rows == null) return;

            bool cancelled = _cancelRequested;
            _cancelRequested = false;
            _reportPath = reportPath;
            _bar.Value = _bar.Maximum;

            int ok = rows.Count(r => r.Ok && !r.Skipped);
            int skipped = rows.Count(r => r.Skipped);
            int bad = rows.Count(r => !r.Ok);
            _status.Text = string.Format(CultureInfo.InvariantCulture,
                "{0}：共 {1} 个，成功 {2}，跳过 {3}，失败 {4}{5}",
                cancelled ? "已停止（已处理部分保留）" : "完成", rows.Count, ok, skipped, bad,
                reportPath.Length > 0 ? "   报告：" + reportPath : "   （报告写入失败，详见日志）");
            _summary.Text = report.Length > 4000 ? report.Substring(0, 4000) + "…" : report;

            foreach (var r in rows)
                _list.Items.Add(string.Format(CultureInfo.InvariantCulture,
                    "[{0}] {1}  {2}ms{3}{4}",
                    r.Ok ? (r.Skipped ? "跳过" : "OK") : "NG", r.File, r.Ms,
                    r.Summary.Length > 0 ? "  " + r.Summary : "",
                    r.Error.Length > 0 ? "  ⚠ " + r.Error : ""));

            if (rows.Count == 0 && report.Length > 0) Ui.Warn(report);
        }

        private void OpenReportDir()
        {
            try
            {
                string dir = _reportPath.Length > 0 ? Path.GetDirectoryName(_reportPath) : _outDir.Text.Trim();
                if (string.IsNullOrWhiteSpace(dir)) dir = _inDir.Text.Trim();
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) { Ui.Warn("还没有报告目录"); return; }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex) { Ui.Error(ex.Message); }
        }
    }
}
