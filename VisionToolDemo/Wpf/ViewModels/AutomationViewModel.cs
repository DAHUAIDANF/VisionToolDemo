using System;
using System.Windows.Input;
using VisionToolDemo.Wpf.Mvvm;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 自动化工作流页 ViewModel：承载运行抽屉统计、日志、校验与记录区命令。
    ///
    /// MVVM 边界说明（重交互页）：节点画布的拖拽/连线/缩放/参数检查器动态构建属于视图专属交互，
    /// 保留在 AutomationPage；本类把顶部工具栏与记录区命令化（View 订阅命令事件执行），
    /// 并把统计/日志/预览标题等状态绑定化。
    /// </summary>
    public sealed class AutomationViewModel : ViewModelBase
    {
        private string _statusText = "就绪";
        private string _statVerdict = "—";
        private string _statMs = "—";
        private string _statSteps = "—";
        private string _statSkip = "—";
        private string _statNote = "";
        private string _previewCaption = "选中节点后显示它的处理结果";
        private string _logText = "";

        /// <summary>状态栏/页面提示（View 经 SetStatus 写入）</summary>
        public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

        /// <summary>统计：总判定</summary>
        public string StatVerdict { get => _statVerdict; set => Set(ref _statVerdict, value); }

        /// <summary>统计：总耗时</summary>
        public string StatMs { get => _statMs; set => Set(ref _statMs, value); }

        /// <summary>统计：步数 / 动作</summary>
        public string StatSteps { get => _statSteps; set => Set(ref _statSteps, value); }

        /// <summary>统计：跳过 / 失败</summary>
        public string StatSkip { get => _statSkip; set => Set(ref _statSkip, value); }

        /// <summary>统计补充说明</summary>
        public string StatNote { get => _statNote; set => Set(ref _statNote, value); }

        /// <summary>预览区标题（选中节点后显示它的处理结果）</summary>
        public string PreviewCaption { get => _previewCaption; set => Set(ref _previewCaption, value); }

        /// <summary>运行日志（TextBox 双向绑定，代码里 Append 后界面自动刷新）</summary>
        public string LogText { get => _logText; set => Set(ref _logText, value); }

        /// <summary>打开运行记录目录</summary>
        public ICommand OpenRecDirCommand { get; }

        /// <summary>刷新运行记录列表</summary>
        public ICommand RefreshRecCommand { get; }

        /// <summary>视图回调（View 订阅并执行实际逻辑）</summary>
        public event Action OpenRecDirRequested;
        public event Action RefreshRecRequested;

        public AutomationViewModel()
        {
            OpenRecDirCommand = new RelayCommand(() => OpenRecDirRequested?.Invoke());
            RefreshRecCommand = new RelayCommand(() => RefreshRecRequested?.Invoke());
        }

        /// <summary>日志缓冲（运行期只往这里追加，不碰绑定属性）</summary>
        private readonly System.Text.StringBuilder _logBuf = new();

        private readonly object _logLock = new();

        /// <summary>缓冲上限：超过就丢掉最老的一段（节点图死循环时日志会刷到几十万行）</summary>
        private const int LogBufferMax = 400_000;

        /// <summary>显示上限：Flush 进 LogText 的字符串也封顶，否则每 100ms 拼一次大字符串会越来越慢</summary>
        private const int LogTextMax = 200_000;

        /// <summary>
        /// 追加一行日志：**只进内存缓冲**，由界面按帧 FlushLog() 一次性写进 LogText。
        ///
        /// 原来每行都 LogText += line：一是 O(n²) 字符串拼接，二是每次 set 都触发绑定通知，
        /// TextBox 要把整块（几十 KB）文本重新排版重绘。节点图一轮几百步就是几百次全量重绘，
        /// 循环跑起来日志区会把 UI 线程吃满，界面越跑越卡。
        /// </summary>
        public void AppendLog(string line)
        {
            if (line == null) return;
            lock (_logLock)
            {
                _logBuf.Append(line).Append(Environment.NewLine);
                if (_logBuf.Length > LogBufferMax) _logBuf.Remove(0, LogBufferMax / 4);
            }
        }

        /// <summary>把缓冲一次性刷进 LogText（UI 线程调用）。返回 true 表示这次有新内容</summary>
        public bool FlushLog()
        {
            string chunk;
            lock (_logLock)
            {
                if (_logBuf.Length == 0) return false;
                chunk = _logBuf.ToString();
                _logBuf.Clear();
            }
            string text = _logText + chunk;
            if (text.Length > LogTextMax) text = text.Substring(text.Length - (LogTextMax * 3) / 4);
            LogText = text;   // 只在这里触发绑定通知：一次刷新一次重绘
            return true;
        }

        /// <summary>清空日志（新一轮开始前）：缓冲与显示一起清，别让上一轮残留半截</summary>
        public void ClearLog()
        {
            lock (_logLock) _logBuf.Clear();
            LogText = "";
        }
    }
}
