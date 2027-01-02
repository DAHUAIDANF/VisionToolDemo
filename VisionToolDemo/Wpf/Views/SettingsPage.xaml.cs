using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VisionToolDemo.Wpf.ViewModels;
using AccessControl = VisionToolDemo.Vision.Production.AccessControl;
using AccessRole = VisionToolDemo.Vision.Production.AccessRole;
using AuditLog = VisionToolDemo.Vision.Production.AuditLog;

namespace VisionToolDemo.Wpf.Views
{
    /// <summary>
    /// 设置与自检页（MVVM）：数据与命令在 SettingsViewModel，
    /// 本文件只保留视图职责：
    ///   · 动态构建主题卡片（Border 依赖 Card 样式，是 View 行为）；
    ///   · 主题卡片高亮刷新（操作卡片 Border 外观）；
    ///   · 报告滚动到末尾、状态栏文字经 StatusRequested 事件转发给主窗口。
    /// </summary>
    public partial class SettingsPage : UserControl
    {
        private readonly SettingsViewModel _vm = new();

        public SettingsPage()
        {
            InitializeComponent();
            DataContext = _vm;
            ThemeManager.RegisterPage(this);
            BuildThemeCards();
            BuildImageFormatOptions();
            RefreshRoleInfo();

            // 状态栏文字：经 ViewModel 事件 → 主窗口 SetStatus
            _vm.StatusRequested += msg => (Window.GetWindow(this) as MainWindow)?.SetStatus(msg);
            // 主题切换后刷新卡片高亮
            _vm.ThemeSelectionChanged += RefreshThemeSelection;
            // 报告追加后滚动到底部（视图行为）
            _vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsViewModel.ReportText))
                    Report.ScrollToEnd();
            };
        }

        /// <summary>
        /// 存图格式下拉：一个下拉同时表达"格式 + 质量"，比"格式 + 质量"两个控件少一次点击。
        /// 选中项直接写 ImageSaveFormat（它自己持久化到 imagesave.json）。
        /// </summary>
        private sealed class FormatOption
        {
            public string Text;
            public VisionToolDemo.Vision.ImageSaveFormat.Kind Kind;
            public int Quality;
            public override string ToString() => Text;   // ComboBox 直接显示
        }

        private bool _imgFormatLoading;   // 填充/同步选中项时别触发"用户切换"的写盘

        private void BuildImageFormatOptions()
        {
            _imgFormatLoading = true;
            try
            {
                CmbImgFormat.Items.Clear();
                CmbImgFormat.Items.Add(new FormatOption { Text = "JPEG q95（最快，画质高）", Kind = VisionToolDemo.Vision.ImageSaveFormat.Kind.Jpeg, Quality = 95 });
                CmbImgFormat.Items.Add(new FormatOption { Text = "JPEG q90（默认，推荐）", Kind = VisionToolDemo.Vision.ImageSaveFormat.Kind.Jpeg, Quality = 90 });
                CmbImgFormat.Items.Add(new FormatOption { Text = "JPEG q80（更小，细节略糊）", Kind = VisionToolDemo.Vision.ImageSaveFormat.Kind.Jpeg, Quality = 80 });
                CmbImgFormat.Items.Add(new FormatOption { Text = "PNG（无损，最慢）", Kind = VisionToolDemo.Vision.ImageSaveFormat.Kind.Png, Quality = 90 });

                var cur = VisionToolDemo.Vision.ImageSaveFormat.Current;
                int curQ = VisionToolDemo.Vision.ImageSaveFormat.JpegQuality;
                int pick = cur == VisionToolDemo.Vision.ImageSaveFormat.Kind.Png ? 3
                    : curQ >= 95 ? 0 : curQ >= 90 ? 1 : 2;
                CmbImgFormat.SelectedIndex = pick;
                ImgFormatInfo.Text = "当前：" + VisionToolDemo.Vision.ImageSaveFormat.Describe;
            }
            finally { _imgFormatLoading = false; }
        }

        private void CmbImgFormat_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_imgFormatLoading) return;
            if (CmbImgFormat.SelectedItem is not FormatOption opt) return;
            VisionToolDemo.Vision.ImageSaveFormat.Current = opt.Kind;
            VisionToolDemo.Vision.ImageSaveFormat.JpegQuality = opt.Quality;
            ImgFormatInfo.Text = "当前：" + VisionToolDemo.Vision.ImageSaveFormat.Describe;
            (Window.GetWindow(this) as MainWindow)?.SetStatus(
                "结果图存盘格式已切换：" + VisionToolDemo.Vision.ImageSaveFormat.Describe
                + "（模板/OCR/训练集/判定原图不受影响，仍为 PNG 无损）");
        }

        /// <summary>生成主题选择卡片：每张卡片显示 5 色块预览 + 主题名，点击即应用并保存</summary>
        private void BuildThemeCards()
        {
            ThemeHost.Children.Clear();
            for (int i = 0; i < _vm.Themes.Length; i++)
            {
                var t = _vm.Themes[i];
                var card = new Border
                {
                    Style = (Style)FindResource("Card"),
                    Margin = new Thickness(0, 0, 12, 12),
                    Width = 186,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = Ui.Tip("点击应用「" + t.Name + "」主题，立即生效并保存"),
                };
                var sp = new StackPanel { Margin = new Thickness(12) };
                // 色板预览：背景/卡片/强调/正文/描边 5 个色块（ToolTip 说明各自含义）
                var preview = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
                string[] keys = { "Bg", "CardBg", "Accent", "Fg", "Line" };
                string[] keyTips = { "界面背景", "卡片底色", "强调色", "正文", "描边" };
                for (int j = 0; j < keys.Length; j++)
                {
                    if (!t.Colors.TryGetValue(keys[j], out var c)) continue;
                    preview.Children.Add(new Border
                    {
                        Width = 26,
                        Height = 26,
                        CornerRadius = new CornerRadius(4),
                        Margin = new Thickness(0, 0, 5, 0),
                        Background = new SolidColorBrush(c),
                        BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88)),
                        BorderThickness = new Thickness(1),
                        ToolTip = keyTips[j] + " " + c.ToString(),
                    });
                }
                sp.Children.Add(preview);
                sp.Children.Add(new TextBlock
                {
                    Text = t.Name,
                    Style = (Style)FindResource("CardTitle"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
                card.Child = sp;
                int idx = i;
                card.MouseLeftButtonDown += (_, _) => _vm.ApplyThemeCommand.Execute(idx);
                ThemeHost.Children.Add(card);
            }
            RefreshThemeSelection();
        }

        /// <summary>当前主题卡片用强调色粗边框高亮</summary>
        private void RefreshThemeSelection()
        {
            for (int i = 0; i < ThemeHost.Children.Count; i++)
            {
                if (ThemeHost.Children[i] is not Border card) continue;
                bool on = i == _vm.CurrentTheme;
                card.BorderBrush = new SolidColorBrush(on
                    ? _vm.Themes[i].Colors["Accent"]
                    : System.Windows.Media.Color.FromRgb(0x55, 0x5E, 0x6E));
                card.BorderThickness = new Thickness(on ? 3 : 1);
                card.ToolTip = on ? "当前主题（点击应用）" : "点击应用「" + _vm.Themes[i].Name + "」";
            }
        }

        // ================================================================ 操作权限

        /// <summary>刷新角色显示（还在用出厂口令时明确提示，避免产线一直用 admin）</summary>
        private void RefreshRoleInfo()
        {
            bool eng = AccessControl.IsEngineer;
            RoleInfo.Text = "当前角色：" + AccessControl.RoleText
                + (AccessControl.IsDefaultPassword ? "（仍在使用出厂口令 admin，请尽快修改）" : "");
            RoleInfo.Foreground = eng
                ? (TryFindResource("Accent") as Brush ?? RoleInfo.Foreground)
                : (TryFindResource("Warn") as Brush ?? RoleInfo.Foreground);
            BtnToEngineer.IsEnabled = !eng;
            BtnToOperator.IsEnabled = eng;
        }

        private void Status(string msg) => (Window.GetWindow(this) as MainWindow)?.SetStatus(msg);

        private void Say(string msg, string title = "操作权限")
            => MessageBox.Show(Window.GetWindow(this), msg, title, MessageBoxButton.OK, MessageBoxImage.Information);

        private void BtnToEngineer_Click(object sender, RoutedEventArgs e)
        {
            string pwd = PasswordDialog.AskPassword(Window.GetWindow(this), "切换为工程师",
                "改参数、改算子链、换模板/配方需要工程师权限。请输入工程师口令（出厂默认 admin）。");
            if (pwd == null) return;
            string err = AccessControl.TrySetRole(AccessRole.Engineer, pwd);
            if (err != null) { Say(err, "切换失败"); return; }
            RefreshRoleInfo();
            Status("已切换为工程师：参数与算子链可编辑");
        }

        private void BtnToOperator_Click(object sender, RoutedEventArgs e)
        {
            string err = AccessControl.TrySetRole(AccessRole.Operator, null);
            if (err != null) { Say(err, "切换失败"); return; }
            RefreshRoleInfo();
            Status("已切换为操作员：参数与算子链只读，只可开图/运行/看结果");
        }

        private void BtnChangePwd_Click(object sender, RoutedEventArgs e)
        {
            string oldPwd = PasswordDialog.AskPassword(Window.GetWindow(this), "修改工程师口令（第 1 步：旧口令）",
                "先验证旧口令，再设置新口令。出厂默认口令是 admin。");
            if (oldPwd == null) return;
            string newPwd = PasswordDialog.AskNewPassword(Window.GetWindow(this), "修改工程师口令（第 2 步：新口令）",
                "新口令至少 4 位，两次必须一致。改完请记牢：忘记后只能删 %APPDATA%\\VisionToolDemo\\access.json 重置。");
            if (newPwd == null) return;
            string err = AccessControl.ChangePassword(oldPwd, newPwd);
            if (err != null) { Say(err, "修改失败"); return; }
            RefreshRoleInfo();
            Status("工程师口令已更新（已写入审计日志）");
            Say("口令已更新，请记牢新口令。", "完成");
        }

        private void BtnLogDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = VisionToolDemo.Vision.AppLog.Dir;
                System.IO.Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true,
                });
                Status("日志目录：" + dir);
            }
            catch (Exception ex) { Say("打开日志目录失败：" + ex.Message, "打开失败"); }
        }

        private void BtnOpenAudit_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = AuditLog.Dir;
                System.IO.Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true,
                });
                Status("审计日志目录：" + dir);
            }
            catch (Exception ex) { Say("打开审计目录失败：" + ex.Message, "打开失败"); }
        }
    }
}
