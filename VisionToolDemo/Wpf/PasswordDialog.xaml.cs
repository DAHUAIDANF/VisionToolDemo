using System.Windows;

namespace VisionToolDemo.Wpf
{
    /// <summary>
    /// 口令输入小窗：WPF 没有内置 InputBox，而工程师口令这类输入不能用 TextBox 明文显示。
    ///
    /// 两种用法：
    ///   · 单框（AskPassword）：切角色/校验旧口令；
    ///   · 双框（AskNewPassword）：改口令时"新口令 + 再输一遍"，两次不一致直接拦下——
    ///     产线上改错一个字符就再也进不去工程师，重装软件是唯一出路，必须当场发现。
    /// </summary>
    public partial class PasswordDialog : Window
    {
        private readonly bool _confirm;

        private PasswordDialog(string title, string hint, bool confirm)
        {
            InitializeComponent();
            Title = title;
            TitleText.Text = title;
            HintText.Text = hint;
            _confirm = confirm;
            if (confirm)
            {
                Label1.Text = "新口令（至少 4 位）";
                Label2.Visibility = Visibility.Visible;
                Pwd2.Visibility = Visibility.Visible;
            }
            Loaded += (_, _) => Pwd.Focus();
        }

        /// <summary>输入一个口令。返回 null = 用户取消。</summary>
        public static string AskPassword(Window owner, string title, string hint)
            => Run(owner, title, hint, false);

        /// <summary>输入新口令（含二次确认）。返回 null = 用户取消。</summary>
        public static string AskNewPassword(Window owner, string title, string hint)
            => Run(owner, title, hint, true);

        private static string Run(Window owner, string title, string hint, bool confirm)
        {
            var dlg = new PasswordDialog(title, hint, confirm) { Owner = owner };
            return dlg.ShowDialog() == true ? dlg.Pwd.Password : null;
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            string pwd = Pwd.Password ?? "";
            if (_confirm)
            {
                if (pwd.Length < 4) { ShowError("新口令至少 4 位"); return; }
                if (!string.Equals(pwd, Pwd2.Password, System.StringComparison.Ordinal))
                {
                    ShowError("两次输入不一致：请重新输入（改口令改错就再也进不去工程师）");
                    Pwd2.Clear();
                    Pwd2.Focus();
                    return;
                }
            }
            DialogResult = true;
        }

        private void ShowError(string msg)
        {
            ErrText.Text = msg;
            ErrText.Visibility = Visibility.Visible;
        }
    }
}
