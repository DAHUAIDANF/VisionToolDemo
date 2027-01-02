using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Params;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Tasks;
using VisionToolDemo.Wpf;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 参数面板的写回通道。由 <see cref="PipelineViewModel"/> 实现，
    /// 让参数面板的编辑逻辑（本类）不直接依赖页面与链对象的具体字段。
    /// </summary>
    public interface IParamEditHost
    {
        /// <summary>单个参数改值（链步或浏览器预览，VM 内部决定写哪儿）</summary>
        void SetStepValue(PipelineViewModel.ChainStep step, int index, int value);

        /// <summary>文本参数写入（链步 Texts / 浏览器算子的 NodeText）</summary>
        void SetStepText(PipelineViewModel.ChainStep step, IVisionTask task, int index, string text);

        /// <summary>整组参数换成新数组（短数组补齐后写回）</summary>
        void SetStepValues(PipelineViewModel.ChainStep step, int[] values);

        /// <summary>把补齐后的数组交给浏览器预览，保证面板显示与执行读的是同一份</summary>
        void SyncBrowserValues(int[] values);

        // ---------- 参数绑定（下游参数 ← 上游结果项） ----------

        /// <summary>这一步结构上能不能接上游结果（链里非第 1 步、且该行是数值槽位）</summary>
        bool CanBindStep(PipelineViewModel.ChainStep step);

        /// <summary>这一步可接的上游结果项（步骤下标 + 结果项名）；空表 = 上游还没跑出结果</summary>
        List<(int Step, string Key)> BindingCandidatesOf(PipelineViewModel.ChainStep step);

        /// <summary>某槽位的绑定显示文字（空 = 未绑定）</summary>
        string BindingTextOf(PipelineViewModel.ChainStep step, int index);

        /// <summary>某槽位的绑定对象（null = 未绑定）；面板读换算系数用</summary>
        ChainBinding BindingOf(PipelineViewModel.ChainStep step, int index);

        /// <summary>设置/替换绑定（返回 null = 成功，否则是给用户看的原因）</summary>
        string SetBinding(PipelineViewModel.ChainStep step, int index, int sourceStep, string key);

        /// <summary>改绑定换算（返回 null = 成功）</summary>
        string SetBindingScale(PipelineViewModel.ChainStep step, int index, double scale, double offset);

        /// <summary>取消某槽位的绑定</summary>
        bool ClearBinding(PipelineViewModel.ChainStep step, int index);
    }

    /// <summary>参数面板里的一行（可直接绑定到 DataTemplate）。</summary>
    public sealed class ParamRowViewModel : INotifyPropertyChanged
    {
        private readonly ParameterEditorViewModel _owner;

        public ParamRowViewModel(ParameterEditorViewModel owner, TaskParamDesc def, int index, string group, bool virtualRoi)
        {
            _owner = owner;
            Def = def ?? throw new ArgumentNullException(nameof(def));
            Index = index;
            Group = group ?? "常规";
            IsVirtualRoi = virtualRoi;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>参数定义（名字/范围/默认值/格式/提示都是它）</summary>
        public TaskParamDesc Def { get; }

        /// <summary>在参数数组里的槽位下标</summary>
        public int Index { get; }

        /// <summary>分组名（显式 Group 优先，否则按参数名前缀自动归组）</summary>
        public string Group { get; }

        /// <summary>true = 包装型算子级 ROI 虚拟追加的 5 行（ParamDescriptions 里没有）</summary>
        public bool IsVirtualRoi { get; }

        /// <summary>文本槽位（内容存 ChainStep.Texts，不进 int[]）</summary>
        public bool IsText => Def.TextDefault != null;

        public string Name => Def.ParamName;

        // ---------- 绑定给控件用 ----------

        /// <summary>参数名标签（含取值图例）</summary>
        public string Label => ParamDisplay.LabelText(Def);

        /// <summary>悬停说明（范围/默认/图例/算子提示，永远有内容）</summary>
        public string HelpText => ParamDisplay.HelpText(Def);

        /// <summary>当前值的人话（"形态学核 = 11"）</summary>
        public string ValueLineText => _owner != null ? _owner.ValueLine(this) : "";

        /// <summary>滑块范围（Slider 要 double）</summary>
        public double Min => Def.Min;
        public double Max => Def.Max;

        /// <summary>参数跨度大用输入框，小用滑块（与原来 >400 的分界一致）</summary>
        public bool IsSlider => !IsText && Def.Max - Def.Min <= 400;
        public bool IsWideInput => !IsText && !IsSlider;

        /// <summary>算子级 ROI 的「启用区域」行才显示"用图上框选填充"按钮</summary>
        public bool ShowRoiFill => !IsText && Def.ParamName != null && Def.ParamName.StartsWith("启用区域");

        // ---------- 参数绑定 ----------

        /// <summary>
        /// 这一行能不能显示"接上游"按钮：链里非第 1 步、且是数值槽位（文本槽位接不了数字）。
        /// 注意只看结构，不看上游有没有跑过 —— 上游没跑过也要能点，点了给一句"先跑一遍"，
        /// 否则按钮凭空消失，用户只会以为功能坏了。
        /// </summary>
        public bool CanBind => _owner != null && !IsText && _owner.CanBindStepOf(this);

        /// <summary>绑定摘要（"⇦ 第2步·中心X"）；空 = 未绑定</summary>
        public string BindingText => _owner != null ? _owner.BindingTextOf(this) : "";

        /// <summary>已绑定时才显示换算与"取消"</summary>
        public bool IsBound => BindingText.Length > 0;

        /// <summary>换算系数输入框（×结果）。改完立刻生效，面板与执行读同一份绑定。</summary>
        public string ScaleText
        {
            get => _owner != null ? _owner.ScaleTextOf(this) : "1";
            set
            {
                if (_owner == null || !IsBound) return;
                _owner.SetScaleOf(this, value, null);
                RaiseBindingChanged();
            }
        }

        /// <summary>换算偏移输入框（在 Scale 之后相加）</summary>
        public string OffsetText
        {
            get => _owner != null ? _owner.OffsetTextOf(this) : "0";
            set
            {
                if (_owner == null || !IsBound) return;
                _owner.SetScaleOf(this, null, value);
                RaiseBindingChanged();
            }
        }

        /// <summary>外部改了绑定（选好来源或取消）后刷新这一行</summary>
        public void RefreshBinding()
        {
            Raise(nameof(CanBind));
            RaiseBindingChanged();
        }

        private void RaiseBindingChanged()
        {
            Raise(nameof(BindingText));
            Raise(nameof(IsBound));
            Raise(nameof(ScaleText));
            Raise(nameof(OffsetText));
        }

        /// <summary>输入框里的文本（双向：写回走 owner.SetNumber，夹取后回显生效值）</summary>
        public string NumberText
        {
            get
            {
                int v = _owner != null && _owner.Values != null && Index >= 0 && Index < _owner.Values.Length
                    ? _owner.Values[Index] : Def.DefaultValue;
                return v.ToString(CultureInfo.InvariantCulture);
            }
            set
            {
                if (_owner == null || IsText) return;
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int raw)) return;
                _owner.SetNumber(this, raw);
                RaiseAll();
            }
        }

        /// <summary>滑块值（双向；夹取/取奇后回显生效值）</summary>
        public double SliderValue
        {
            get
            {
                int v = _owner != null && _owner.Values != null && Index >= 0 && Index < _owner.Values.Length
                    ? _owner.Values[Index] : Def.DefaultValue;
                return v;
            }
            set
            {
                if (_owner == null || IsText) return;
                _owner.SetNumber(this, (int)Math.Round(value));
                RaiseAll();
            }
        }

        /// <summary>文本槽位内容（双向：写回走 owner.SetText）</summary>
        public string Text
        {
            get => _owner != null ? _owner.TextOf(this) : (Def.TextDefault ?? "");
            set
            {
                if (_owner == null || !IsText) return;
                _owner.SetText(this, value);
                Raise(nameof(Text));
            }
        }

        /// <summary>值被夹取/改写后，界面要同步的三处</summary>
        private void RaiseAll()
        {
            Raise(nameof(NumberText));
            Raise(nameof(SliderValue));
            Raise(nameof(ValueLineText));
        }

        private void Raise(string name)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        /// <summary>外部（比如"用图上框选填充 ROI"）改了值之后让界面刷新</summary>
        public void Refresh() => RaiseAll();
    }

    /// <summary>
    /// 参数面板的编辑逻辑（U1）：行模型、分组、ROI 补位、取值夹取与取奇、写回。
    ///
    /// 为什么值得单独一层：面板原来在 <c>PipelinePage</c> 里自己做 <c>Math.Max(def.Min, Math.Min(def.Max, v))</c>，
    /// 而执行路径的规范化在 <c>ParamCodec</c>——两套规则各写一遍，迟早不一致（典型后果：
    /// 面板允许输入偶数核，执行时又被改成奇数，用户看到的值和实际用的值不一样）。
    /// 这里统一调 <see cref="ParamCodec.Normalize"/>，与执行路径同源。
    ///
    /// 控件（Slider/TextBox/按钮）仍然由 View 创建：本类只管"值该是多少、写到哪儿"。
    /// </summary>
    public sealed class ParameterEditorViewModel
    {
        private readonly IParamEditHost _host;
        private readonly List<ParamRowViewModel> _rows = new();
        private IVisionTask _task;
        private PipelineViewModel.ChainStep _step;

        public ParameterEditorViewModel(IParamEditHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// <summary>当前参数行（含虚拟 ROI 行），顺序即参数数组顺序</summary>
        public IReadOnlyList<ParamRowViewModel> Rows => _rows;

        /// <summary>当前参数数组（与链步 / 浏览器预览共享同一份引用）</summary>
        public int[] Values { get; private set; } = Array.Empty<int>();

        /// <summary>当前算子是否有参数可显示</summary>
        public bool HasParams => _rows.Count > 0;

        /// <summary>
        /// 载入某算子的参数：补齐短数组（含算子级 ROI 的 5 位）、按分组归并、追加虚拟 ROI 行。
        /// 返回行集合；补位后的数组通过 host 写回，保证"面板看到的"与"执行读到的"是同一份。
        /// </summary>
        public IReadOnlyList<ParamRowViewModel> Load(IVisionTask task, int[] values, PipelineViewModel.ChainStep step)
        {
            _task = task;
            _step = step;
            _rows.Clear();

            TaskParamDesc[] defs = task?.ParamDescriptions ?? Array.Empty<TaskParamDesc>();
            if (defs.Length == 0)
            {
                Values = values ?? Array.Empty<int>();
                return _rows;
            }

            int roiTotal = RoiRegion.RoiTotal(defs, task.GetType().Name);
            Values = PipelineViewModel.PadValues(task, values, defs.Length + roiTotal);

            // 短数组补齐后必须写回：否则面板编到补齐出来的 ROI 行，执行时读的仍是旧短数组
            bool padded = values == null || values.Length != Values.Length;
            if (padded)
            {
                if (step != null) _host.SetStepValues(step, Values);
                else _host.SyncBrowserValues(Values);
            }

            for (int i = 0; i < defs.Length; i++)
                _rows.Add(new ParamRowViewModel(this, defs[i], i, ParamGroups.GroupOf(defs[i]), false));

            // 包装型算子级 ROI：ParamDescriptions 里没有这 5 项，面板虚拟追加，位置在参数数组末尾
            if (roiTotal > 0 && !RoiRegion.HasBuiltInRoi(defs))
            {
                TaskParamDesc[] roiDefs = RoiRegion.ParamDescs();
                for (int k = 0; k < roiDefs.Length; k++)
                    _rows.Add(new ParamRowViewModel(this, roiDefs[k], defs.Length + k, "ROI 区域", true));
            }
            return _rows;
        }

        /// <summary>
        /// 数字参数改值：夹取到 [Min,Max]、ForceOdd 取奇，与执行路径同一套规则。
        /// 返回真正生效的值（被夹取过时与传入值不同，界面要按返回值回显）。
        /// </summary>
        public int SetNumber(ParamRowViewModel row, int raw)
        {
            if (row == null || row.IsText) return raw;
            int idx = row.Index;
            if (Values == null || idx < 0 || idx >= Values.Length) return raw;

            int applied = ParamCodec.Normalize(new[] { SlotOf(row) }, new[] { raw })[0];
            if (Values[idx] != applied)
            {
                Values[idx] = applied;
                _host.SetStepValue(_step, idx, applied);
            }
            return applied;
        }

        /// <summary>文本参数改值（不进 int[]，槽位值恒 0）。</summary>
        public void SetText(ParamRowViewModel row, string text)
        {
            if (row == null || !row.IsText) return;
            _host.SetStepText(_step, _task, row.Index, text ?? "");
        }

        /// <summary>
        /// 某个文本槽位的初始内容：链步已存的值 → 浏览器算子的 NodeText → 参数表默认文本。
        /// </summary>
        public string TextOf(ParamRowViewModel row)
        {
            if (row == null || !row.IsText) return "";
            string s = null;
            if (_step != null && _step.Texts != null && row.Index >= 0 && row.Index < _step.Texts.Length)
                s = _step.Texts[row.Index];
            if (string.IsNullOrEmpty(s) && _task is IStringParamTask sp) s = sp.NodeText;
            return string.IsNullOrEmpty(s) ? (row.Def.TextDefault ?? "") : s;
        }

        /// <summary>参数值的人话（"区域 = 0（全屏）"），面板第二行用。</summary>
        public string ValueLine(ParamRowViewModel row)
        {
            if (row == null) return "";
            int v = Values != null && row.Index >= 0 && row.Index < Values.Length ? Values[row.Index] : row.Def.DefaultValue;
            return ParamDisplay.NameOf(row.Def) + " = " + ParamDisplay.ValueText(row.Def, v);
        }

        /// <summary>参数名的可读标签（去掉尾部取值图例）。</summary>
        public string LabelOf(ParamRowViewModel row) => ParamDisplay.LabelText(row?.Def);

        // ==================== 参数绑定（面板 ← 链） ====================

        /// <summary>这一步结构上能不能接上游（链里非第 1 步；浏览器预览模式没有链，接不了）</summary>
        public bool CanBindStepOf(ParamRowViewModel row)
            => _step != null && row != null && !row.IsText && _host.CanBindStep(_step);

        /// <summary>可接的上游结果项（给"接上游"菜单列候选用）</summary>
        public List<(int Step, string Key)> BindingCandidatesOf(ParamRowViewModel row)
            => _step == null || row == null ? new List<(int, string)>() : _host.BindingCandidatesOf(_step);

        /// <summary>绑定摘要文字（面板小字）</summary>
        public string BindingTextOf(ParamRowViewModel row)
            => _step == null || row == null ? "" : (_host.BindingTextOf(_step, row.Index) ?? "");

        /// <summary>换算系数（显示用，去掉多余的 0）</summary>
        public string ScaleTextOf(ParamRowViewModel row)
        {
            ChainBinding b = _step == null || row == null ? null : _host.BindingOf(_step, row.Index);
            return (b?.Scale ?? 1.0).ToString("0.####", CultureInfo.InvariantCulture);
        }

        /// <summary>换算偏移（显示用）</summary>
        public string OffsetTextOf(ParamRowViewModel row)
        {
            ChainBinding b = _step == null || row == null ? null : _host.BindingOf(_step, row.Index);
            return (b?.Offset ?? 0.0).ToString("0.####", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 改换算。scaleText/offsetText 传 null 表示"这一项不动"（面板两个输入框各改各的）。
        /// 输入非法时保留原值并返回原因，面板随即回显生效值 —— 不能把 NaN 写进链文件。
        /// </summary>
        public string SetScaleOf(ParamRowViewModel row, string scaleText, string offsetText)
        {
            if (_step == null || row == null) return "只有算子链里的步骤才能接上游";
            ChainBinding b = _host.BindingOf(_step, row.Index);
            if (b == null) return "这个参数还没接上游";
            double scale = b.Scale, offset = b.Offset;
            if (scaleText != null)
            {
                if (!double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out scale))
                    return "换算系数不是有效数字";
            }
            if (offsetText != null)
            {
                if (!double.TryParse(offsetText, NumberStyles.Float, CultureInfo.InvariantCulture, out offset))
                    return "换算偏移不是有效数字";
            }
            return _host.SetBindingScale(_step, row.Index, scale, offset);
        }

        /// <summary>接一个上游结果项（菜单点选用）</summary>
        public string Bind(ParamRowViewModel row, int sourceStep, string key)
        {
            if (_step == null || row == null) return "只有算子链里的步骤才能接上游";
            return _host.SetBinding(_step, row.Index, sourceStep, key);
        }

        /// <summary>取消绑定，回到手填值</summary>
        public bool Unbind(ParamRowViewModel row)
        {
            if (_step == null || row == null) return false;
            return _host.ClearBinding(_step, row.Index);
        }

        /// <summary>悬停说明（范围/默认/取值图例/算子提示，永远有内容）。</summary>
        public string HelpOf(ParamRowViewModel row) => ParamDisplay.HelpText(row?.Def);

        private static ParamSlot SlotOf(ParamRowViewModel row) => new ParamSlot
        {
            Index = row.Index,
            Name = row.Def.ParamName,
            IsText = row.IsText,
            Min = row.Def.Min,
            Max = row.Def.Max,
            DefaultValue = row.Def.DefaultValue,
            ForceOdd = row.Def.ForceOdd,
        };
    }
}
