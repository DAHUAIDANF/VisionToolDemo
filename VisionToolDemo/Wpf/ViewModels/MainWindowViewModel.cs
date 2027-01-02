using System;
using System.Windows;
using System.Windows.Input;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.External;
using VisionToolDemo.Vision.Production;
using VisionToolDemo.Wpf.Mvvm;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 主窗口 ViewModel：承载导航、窗口控制与状态栏数据。
    ///
    /// MVVM 分层：
    ///   · 本类只暴露"状态 + 命令"，不引用任何 View 类型；
    ///   · 页面实例的懒加载缓存、PageHost 装配、标题栏拖拽等纯视图行为留在 MainWindow（View 层）；
    ///   · View 订阅 PageRequested / WindowAction 事件完成装配与窗口动作。
    /// </summary>
    public sealed class MainWindowViewModel : ViewModelBase
    {
        // ===================== 可绑定状态 =====================
        private string _title = "视觉流水线";
        private string _subTitle = "";
        private string _status = "就绪";
        private string _screenInfo = "";
        private string _pageKey = "pipeline";

        /// <summary>页面主标题（顶部大字）</summary>
        public string Title { get => _title; set => Set(ref _title, value); }

        /// <summary>页面副标题（顶部小字说明）</summary>
        public string SubTitle { get => _subTitle; set => Set(ref _subTitle, value); }

        /// <summary>状态栏左侧文字（切换页面、执行结果等）</summary>
        public string Status { get => _status; set => Set(ref _status, value); }

        /// <summary>状态栏右侧：屏幕/DPI/缩放/工作区客观数字</summary>
        public string ScreenInfo { get => _screenInfo; set => Set(ref _screenInfo, value); }

        /// <summary>当前页面标识（pipeline/automation/catalog/history/settings/train/help）</summary>
        public string CurrentPageKey { get => _pageKey; set => Set(ref _pageKey, value); }

        /// <summary>是否最大化（标题栏按钮/双击切换用）</summary>
        public bool IsMaximized { get; set; }

        // ===================== 命令 =====================

        /// <summary>左侧导航：CommandParameter = 页面标识</summary>
        public ICommand NavigateCommand { get; }

        /// <summary>标题栏系统按钮：CommandParameter = min / max / close</summary>
        public ICommand WindowCommand { get; }

        // ===================== 视图装配回调（View 订阅） =====================

        /// <summary>请求切换到某页面（View 侧懒加载实例并装配进 PageHost）</summary>
        public event Action<string> PageRequested;

        /// <summary>请求窗口动作（View 侧执行最小化/最大化/关闭）</summary>
        public event Action<string> WindowAction;

        public MainWindowViewModel()
        {
            NavigateCommand = new RelayCommand(p =>
            {
                string key = p as string;
                if (string.IsNullOrEmpty(key)) return;
                CurrentPageKey = key;
                ApplyPageTitles(key);
                PageRequested?.Invoke(key);
            });

            WindowCommand = new RelayCommand(p => WindowAction?.Invoke(p as string));
        }

        /// <summary>页面标题表：与 ShowPage 的页面实例一一对应（数据与视图分离）</summary>
        private static (string title, string sub) PageTitles(string key) => key switch
        {
            "pipeline" => ("视觉流水线", "挑算子 → 调参数 → 看结果（图像处理链）"),
            "capture" => ("采集与通信", "相机（USB/海康/大恒）与 PLC（Modbus TCP/RTU）连接与参数设置"),
            "automation" => ("自动化工作流（节点）", "节点库 → 画布 → 实例属性 → 运行抽屉"),
            "catalog" => ("算子与节点总览", "全部算子按分类列出，可搜索、可看参数"),
            "history" => ("运行记录", "每轮的 trace / 事件 / 结果图，可回看追溯"),
            "montage" => ("监视墙", "生产时同屏刷新定位图与 AOI 图：阵列可编辑、每格可选来源与第几新"),
            "settings" => ("设置", "坐标空间自检、鼠标定位自检、路径与默认值"),
            "train" => ("训练", "小样本图像分类训练：选目录 → 调参数 → 训练 → 导出 ONNX"),
            // 副标题给现场看，不写"旧界面"这类内部沿革（用户不知道哪个是旧界面）
            "help" => ("使用说明", "节点、算子、坐标与自检的完整说明"),
            _ => ("视觉检测台", ""),
        };

        private void ApplyPageTitles(string key)
        {
            var (title, sub) = PageTitles(key);
            Title = title;
            SubTitle = sub;
            Status = "已切换到：" + title;
        }

        /// <summary>状态栏右侧数值（View 只量数，拼文本的口径在 VM：现场排查"看到的不对"先看这一行）</summary>
        public void SetScreenInfo(string text) => ScreenInfo = text ?? "";

        /// <summary>
        /// 状态栏右侧的客观数字：屏幕物理分辨率、DPI/缩放、工作区 DIP、窗口尺寸。
        /// View 负责"怎么量"（PresentationSource / SystemParameters 是视图操作），
        /// 这里负责"怎么拼"——同一行文字在 5 个页面的状态栏都出现过，口径只该有一处。
        /// </summary>
        public void SetScreenMetrics(double dpi, double workAreaWidthDip, double workAreaHeightDip,
                                    double windowWidth, double windowHeight)
        {
            if (dpi <= 0) dpi = 96.0;                       // 取不到 DPI 时按 100% 显示，别输出 0
            double scale = dpi / 96.0;
            ScreenInfo = string.Format(
                "屏幕 {0}x{1}  DPI {2:F0} ({3:P0})  工作区 {4:F0}x{5:F0} DIP  窗口 {6:F0}x{7:F0}",
                Math.Round(workAreaWidthDip * scale), Math.Round(workAreaHeightDip * scale),
                dpi, scale, workAreaWidthDip, workAreaHeightDip, windowWidth, windowHeight);
        }

        /// <summary>取不到屏幕信息时清空（不显示过期数字）</summary>
        public void ClearScreenInfo() => ScreenInfo = "";

        /// <summary>
        /// 开窗尺寸策略（纯计算，可单测）：按工作区 92%×94%，上限 1680×1000，不小于最小尺寸，居中。
        /// 放在 VM 是因为它是"产品策略"而不是"窗口状态"——小屏笔记本与大屏工作站的开窗位置
        /// 都从这一处算，改动只需要改这里，不需要在 XAML 与 code-behind 里找。
        /// </summary>
        public static Rect PreferredWindowRect(double workLeft, double workTop, double workWidth, double workHeight,
                                              double minWidth, double minHeight,
                                              double maxWidth = 1680, double maxHeight = 1000)
        {
            if (workWidth <= 0 || workHeight <= 0)   // 取不到工作区：退回最小尺寸贴在原点
                return new Rect(0, 0, Math.Max(0, minWidth), Math.Max(0, minHeight));

            double w = Math.Max(minWidth, Math.Min(maxWidth, workWidth * 0.92));
            double h = Math.Max(minHeight, Math.Min(maxHeight, workHeight * 0.94));
            // 极端小屏（工作区比最小尺寸还小）时别算出负偏移
            double left = workLeft + Math.Max(0, (workWidth - w) / 2);
            double top = workTop + Math.Max(0, (workHeight - h) / 2);
            return new Rect(left, top, w, h);
        }

        private bool _shutdownDone;

        /// <summary>
        /// 程序退出前的收尾：断开相机/PLC/MQTT/OPC UA 等全部外部连接（幂等）。
        /// 切页签不断开——这些是产线共享连接；只有退出时才断，且必须断（不断会让 PLC 侧
        /// 连接槽位一直占着，下次启动连不上）。这里属于"业务收尾"，不是窗口动作。
        /// </summary>
        public void Shutdown()
        {
            if (_shutdownDone) return;
            _shutdownDone = true;
            try
            {
                CommHub.DisconnectAll();
                AuditLog.Write("程序退出", "断开全部外部连接");
            }
            catch (Exception ex)
            {
                AppLog.Warn("退出时断开外部连接失败（不影响退出）", ex);
            }
        }
    }
}
