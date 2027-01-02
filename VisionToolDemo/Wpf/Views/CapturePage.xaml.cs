using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisionToolDemo.Wpf.ViewModels;

namespace VisionToolDemo.Wpf.Views
{
    /// <summary>
    /// 采集与通信页（View）。
    ///
    /// MVVM 边界（与设置页/历史页一致）：
    ///  - 业务与状态全在 <see cref="CaptureViewModel"/>：配置读写、权限闸门、连接/断开、
    ///    读写测试、收发解析、状态文本、每秒的共享状态刷新；
    ///  - 这里只留 View 自己的三件事：装配 DataContext、主题色点点击、PasswordBox 的密码中转
    ///    （WPF 的 PasswordBox.Password 出于安全设计不可绑定，只能在 View 侧同步到 ViewModel）。
    ///
    /// 页面切走时**不**断开任何连接：相机/PLC/MQTT/OPC 是全软件共享的生产链路，
    /// 视觉页取图、自动化页读写都靠它；断开只由「断开」按钮与程序退出负责。
    /// </summary>
    public partial class CapturePage : UserControl
    {
        private readonly CaptureViewModel _vm;

        public CapturePage()
        {
            InitializeComponent();
            _vm = new CaptureViewModel();
            DataContext = _vm;

            // PasswordBox 不能绑定：View 负责把密码框的值送进 ViewModel，
            // 以及在 ViewModel 侧改值（如「恢复默认」）时把界面同步回来。
            MqttPwdBox.PasswordChanged += (_, _) => _vm.MqttPassword = MqttPwdBox.Password;
            OpcPwdBox.PasswordChanged += (_, _) => _vm.OpcPassword = OpcPwdBox.Password;
            _vm.PropertyChanged += OnVmPropertyChanged;
            MqttPwdBox.Password = _vm.MqttPassword;
            OpcPwdBox.Password = _vm.OpcPassword;

            // 顶栏主题色点：按当前主题刷新高亮；切换主题后本页即时跟随
            ThemeUi.RefreshDots(ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);
            ThemeManager.RegisterPage(this);

            Loaded += OnPageLoaded;
            Unloaded += OnPageUnloaded;
        }

        private void OnVmPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(CaptureViewModel.MqttPassword):
                    if (MqttPwdBox.Password != _vm.MqttPassword) MqttPwdBox.Password = _vm.MqttPassword;
                    break;
                case nameof(CaptureViewModel.OpcPassword):
                    if (OpcPwdBox.Password != _vm.OpcPassword) OpcPwdBox.Password = _vm.OpcPassword;
                    break;
            }
        }

        private void OnPageLoaded(object sender, RoutedEventArgs e)
        {
            // 重新进入本页：把共享连接的真实状态贴回界面（不是重新建立连接）
            _vm.StartLiveRefresh();
        }

        private void OnPageUnloaded(object sender, RoutedEventArgs e)
        {
            _vm.StopLiveRefresh();   // 只停 UI 刷新，连接保持
        }

        /// <summary>顶栏主题色点点击：应用主题并刷新本页色点（全软件风格统一）</summary>
        private void ThemeDot_Click(object sender, MouseButtonEventArgs e)
        {
            ThemeUi.ApplyFromClick(sender as Border, ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);
        }
    }
}
