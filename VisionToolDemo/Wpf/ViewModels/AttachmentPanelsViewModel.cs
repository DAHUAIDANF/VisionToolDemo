using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Media.Imaging;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Tasks;
using VisionToolDemo.Wpf;
using Mat = OpenCvSharp.Mat;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 附件面板里一个按钮的动作种类。
    /// 按钮的文案与出现条件由本 VM 决定，点击后具体做什么（弹文件对话框、写链里的模板/模型）由 View 分派。
    /// 这样"哪个算子该有哪些按钮"变成可单测的纯逻辑，View 里只剩一次 switch。
    /// </summary>
    public enum PanelActionKind
    {
        导入模板 = 0,
        用选区当模板 = 1,
        清除模板 = 2,
        选择模型 = 3,
        选择标签 = 4,
        清除模型 = 5,
        设主图为参考 = 6,
        清除参考 = 7,
        框选目标 = 8,
        重置目标 = 9,
        清除几何 = 10,
        清除掩膜 = 11,
        清除涂抹 = 12,
    }

    /// <summary>附件面板上的一个扁平按钮（文案 + 动作种类）。</summary>
    public sealed class PanelAction
    {
        public PanelAction(string text, PanelActionKind kind)
        {
            Text = text ?? "";
            Kind = kind;
        }

        public string Text { get; }

        public PanelActionKind Kind { get; }
    }

    /// <summary>
    /// 一个附件面板（模板 / 模型 / 跟踪）的显示状态：是否显示、状态文字、可选缩略图、按钮集合。
    /// </summary>
    public sealed class AttachmentPanel : INotifyPropertyChanged
    {
        private bool _visible;
        private string _statusText = "";
        private BitmapSource _thumbnail;
        private IReadOnlyList<PanelAction> _actions = Array.Empty<PanelAction>();

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>该算子要不要这个面板</summary>
        public bool Visible
        {
            get => _visible;
            private set => Set(ref _visible, value, nameof(Visible));
        }

        /// <summary>状态行文字（"模板已就绪：64x48" / "还没有加载模型"）</summary>
        public string StatusText
        {
            get => _statusText;
            private set => Set(ref _statusText, value, nameof(StatusText));
        }

        /// <summary>模板缩略图（只有模板面板有；其它面板恒 null）</summary>
        public BitmapSource Thumbnail
        {
            get => _thumbnail;
            private set => Set(ref _thumbnail, value, nameof(Thumbnail));
        }

        public bool HasThumbnail => _thumbnail != null;

        /// <summary>按钮集合（顺序即界面顺序）</summary>
        public IReadOnlyList<PanelAction> Actions
        {
            get => _actions;
            private set => Set(ref _actions, value, nameof(Actions));
        }

        /// <summary>面板收起：状态、缩略图、按钮一起清掉，切回该算子时不会残留上一个算子的按钮。</summary>
        public void Hide()
        {
            Visible = false;
            StatusText = "";
            Thumbnail = null;
            Actions = Array.Empty<PanelAction>();
        }

        /// <summary>面板展开并更新内容。</summary>
        public void Show(string statusText, BitmapSource thumbnail, IReadOnlyList<PanelAction> actions)
        {
            Visible = true;
            StatusText = statusText ?? "";
            Thumbnail = thumbnail;
            Actions = actions ?? Array.Empty<PanelAction>();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasThumbnail)));
        }

        private void Set<T>(ref T field, T value, string name)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// 参数区上方三块"附件面板"的状态逻辑：模板 / 模型 / 跟踪。
    /// 原来这三块各有一次 BuildXxxRow，在 code-behind 里手工建 Border/StackPanel/Button（共约 200 行）；
    /// 现在缩成一个 Load：决定"显示哪块、状态怎么写、该给哪些按钮"。
    /// 文件对话框与选区裁剪仍必须留在 View（需要窗口与交互状态）。
    /// </summary>
    public sealed class AttachmentPanelsViewModel
    {
        /// <summary>模板 / 参考图面板</summary>
        public AttachmentPanel Template { get; } = new AttachmentPanel();

        /// <summary>深度学习模型 / 标签面板</summary>
        public AttachmentPanel Model { get; } = new AttachmentPanel();

        /// <summary>模板跟踪目标框面板</summary>
        public AttachmentPanel Track { get; } = new AttachmentPanel();

        /// <summary>图上几何提示条（卡尺/圆/两线/种子/拟合…）</summary>
        public GeomHintViewModel Geom { get; } = new GeomHintViewModel();

        /// <summary>掩膜提示条（矩形/内切圆/笔刷三种模式共用）</summary>
        public AttachmentPanel Mask { get; } = new AttachmentPanel();

        /// <summary>涂抹提示条</summary>
        public AttachmentPanel Paint { get; } = new AttachmentPanel();

        /// <summary>按当前算子与链上步骤，刷新三块面板。</summary>
        public void Load(IVisionTask task, PipelineViewModel.ChainStep step)
        {
            LoadTemplate(task, step);
            LoadModel(task);
            LoadTrack(task);
            LoadMask(task);
            LoadPaint(task);
            Geom.Load(task);
        }

        private void LoadMask(IVisionTask task)
        {
            if (task is not MaskTask mask)
            {
                Mask.Hide();
                return;
            }

            bool any = mask.HasAny;
            Mask.Show(
                any
                    ? "掩膜已设置：模式 1/2 在「原图」上左键拖框（重新拖 = 换区域）；模式 3 按住左键涂抹；下方按钮可清除。"
                    : "未设置掩膜：在「原图」上左键拖框设置矩形/内切圆（模式 1/2），或按住左键自由涂抹（模式 3）。",
                null,
                any ? new[] { new PanelAction("清除掩膜（重新画）", PanelActionKind.清除掩膜) } : System.Array.Empty<PanelAction>());
        }

        private void LoadPaint(IVisionTask task)
        {
            if (task is not PaintBrushTask paint)
            {
                Paint.Hide();
                return;
            }

            bool any = paint.HasStroke;
            string text = any
                ? string.Format("已涂 {0} 笔：方式=0 时继续在「原图」上按住左键涂抹；方式=1 时填坐标 X/Y（每次运行涂一个圆）；下方按钮可清除。", paint.BrushStrokes.Count)
                : "未涂抹：方式=0 时在「原图」上按住左键拖动涂抹（颜色/半径在下面参数调）；方式=1 时填坐标 X/Y 即可。";
            Paint.Show(text, null,
                any ? new[] { new PanelAction("清除涂抹（重新涂）", PanelActionKind.清除涂抹) } : System.Array.Empty<PanelAction>());
        }

        private void LoadTemplate(IVisionTask task, PipelineViewModel.ChainStep step)
        {
            if (task == null || !AutomationSupport.NeedsTemplate(task))
            {
                Template.Hide();
                return;
            }

            Mat t = step?.Template;
            bool has = t != null && !t.Empty();
            var actions = new List<PanelAction>
            {
                new PanelAction("导入模板图…", PanelActionKind.导入模板),
                new PanelAction("用图上选区当模板", PanelActionKind.用选区当模板),
            };
            if (has) actions.Add(new PanelAction("清除模板", PanelActionKind.清除模板));

            Template.Show(
                has ? string.Format("模板已就绪：{0}x{1}", t.Cols, t.Rows) : "这个算子需要模板/参考图（还没有）",
                has ? MatImage.ToThumbnail(t, 180) : null,
                actions);
        }

        private void LoadModel(IVisionTask task)
        {
            if (task == null || !PipelineViewModel.NeedsModelRow(task))
            {
                Model.Hide();
                return;
            }

            bool isSim = task is DeepSimTask;
            var actions = new List<PanelAction>
            {
                new PanelAction(isSim ? "选择特征模型(.onnx)…" : "选择模型(.onnx)…", PanelActionKind.选择模型),
            };
            if (!isSim) actions.Add(new PanelAction("选择标签(.txt)…", PanelActionKind.选择标签));

            if (isSim)
            {
                // 深度学习相似度专属：设当前主图为参考 / 清除参考
                actions.Add(new PanelAction("设当前主图为参考", PanelActionKind.设主图为参考));
                actions.Add(new PanelAction("清除参考", PanelActionKind.清除参考));
            }
            else if (!string.IsNullOrWhiteSpace((task as DeepLearnTask)?.ModelPath))
            {
                actions.Add(new PanelAction("清除模型", PanelActionKind.清除模型));
            }

            Model.Show(PipelineViewModel.ModelStatusText(task), null, actions);
        }

        private void LoadTrack(IVisionTask task)
        {
            if (task == null || !PipelineViewModel.NeedsTrackRow(task))
            {
                Track.Hide();
                return;
            }

            Track.Show(PipelineViewModel.TrackStatusText(task), null, new List<PanelAction>
            {
                new PanelAction("框选目标", PanelActionKind.框选目标),
                new PanelAction("重置", PanelActionKind.重置目标),
            });
        }
    }
}
