using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.ML.OnnxRuntime;   // 加载模型时构造 InferenceSession 做"能不能打开"的当场验证
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Monitor;
using VisionToolDemo.Vision.Production;
using VisionToolDemo.Vision.Tasks;
using VisionToolDemo.Wpf.Mvvm;
using Mat = OpenCvSharp.Mat;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 视觉流水线页 ViewModel（MVVM 第 4 批：视觉流水线页整体迁移，全项目最大的一页）。
    ///
    /// 这里承载流水线页的全部业务：
    ///  - 算子库数据与筛选（搜索防抖、分类计数、无命中退回「全部」）；
    ///  - 算子链数据（ChainStep：算子名/参数/文本/模板/输入输出图/耗时/摘要）与增删移位；
    ///  - 参数数组的防御归一（PadValues：旧链/导入链缺位补齐，含算子级 ROI 的 5 位）；
    ///  - 整条链运行（后台线程、逐步进度、按步中止）、结果面板（结构化行 + 判定 + 节拍）、班次统计；
    ///  - 输入图与各步输出图的所有权（换图/清链/释放都走这里，Mat 生命周期只在本类管）；
    ///  - 算子链导出/导入、班次报表导出；
    ///  - 工程师权限闸门与运行期闸门。
    ///
    /// 仍留在 View（PipelinePage）的是"长得像界面"的那部分：参数/模板/模型/跟踪/几何提示控件的生成、
    /// 画布鼠标交互（框选/卡尺/笔刷/缩放/平移）、图像位图渲染与缩放、文件对话框与弹窗。
    /// </summary>
    public sealed class PipelineViewModel : ViewModelBase, IParamEditHost
    {
        // ==================== 链步数据模型 ====================

        /// <summary>算子链里的一步</summary>
        public sealed class ChainStep
        {
            public string OpName = "";
            /// <summary>缓存的算子实例：掩膜/卡尺/圆卡尺等状态型算子把外部状态（框选区域、笔刷轨迹、
            /// 测量线、模板）存在实例上；每次执行都新建实例会让这些状态丢失（掩膜设置了等于没设）。
            /// 首次用到时惰性创建，之后一直复用。</summary>
            public IVisionTask Task;
            public int[] Values = Array.Empty<int>();
            /// <summary>文本参数值（与 Values 槽位一一对应；仅 TextDefault 参数槽位有值，其余 null）。
            /// 执行时经 IStringParamTask.NodeText 注入算子（二维码内容等）。</summary>
            public string[] Texts = Array.Empty<string>();
            public Mat Template;               // 需要模板的算子（可空）
            public Mat Input;                  // 本步输入（= 上一步的输出；第 1 步 = 原图）。只引用不拥有，不 Dispose
            public Mat Output;                 // 上次运行的输出（可空）
            public long Ms;
            public string Summary = "";

            /// <summary>
            /// 参数绑定：本步的数值参数直接引用上游步骤的结果项（如"中心X""匹配分数"）。
            /// 空表 = 全部手填 —— 与没有这个功能之前完全一致，旧链文件导入后也是空表。
            /// </summary>
            public List<ChainBinding> Bindings = new List<ChainBinding>();

            /// <summary>最近一次运行的结构化结果项（参数绑定选上游结果项、结果面板导出都用它）</summary>
            public List<ResultItem> Results = new List<ResultItem>();

            /// <summary>本次运行里这一步是否真的成功跑过（参数绑定只允许接"跑成功"的上游）</summary>
            public bool Ran;

            public string Title => OpName;

            public string Sub
            {
                get
                {
                    string t = MatAlive(Template)
                        ? string.Format("模板 {0}x{1}", Template.Cols, Template.Rows) : "";
                    string res = MatAlive(Output)
                        ? string.Format("{0}x{1}", Output.Cols, Output.Rows) : "";
                    string ms = Ms > 0 ? Ms + "ms" : "";
                    string s = string.Join("  ", new[] { t, res, ms }.Where(x => x.Length > 0));
                    if (Summary.Length > 0) s = (s.Length > 0 ? s + "  " : "") + Cut(Summary, 34);
                    return s.Length > 0 ? s : "（还没运行）";
                }
            }
        }

        // ==================== 内部状态 ====================

        private readonly List<CatalogItem> _ops = new();
        private readonly List<ChainStep> _chain = new();
        private readonly List<long> _recentTotals = new List<long>();

        private ChainStep _selected;
        private CatalogItem _browserItem;               // 算子库里当前选中的条目（OpName 取自它）
        private IVisionTask _browserTask;               // 算子库里当前选中的算子的预览实例
        private int[] _browserValues = Array.Empty<int>();
        private Mat _srcMat;
        private string _lastInputName = "";
        private RawImageParams _rawParams;              // 最近一次裸 RAW 参数（同一批 raw 共用，批量也用它）
        private bool _showSource;
        private int _ngStep = -1;
        private bool _chainRunning;                     // 整条链是否正在后台运行（防重入）
        private volatile bool _chainAbort;              // 中止请求：后台线程每步开头检查一次

        /// <summary>最近一次裸 RAW 参数（批量处理同一批 raw 共用；View 打开批量窗口时读取）</summary>
        public RawImageParams RawParams => _rawParams;

        /// <summary>当前输入图文件名（深度学习相似度"设参考图"的标签用）</summary>
        public string LastInputName => _lastInputName;

        /// <summary>当前输入图（只读；View 用于坐标换算与显示）</summary>
        public Mat SourceMat => _srcMat;

        /// <summary>链本体（只读；只看不改，改链请走本类方法）</summary>
        public IReadOnlyList<ChainStep> Chain => _chain;

        /// <summary>链里当前有几步</summary>
        public int ChainCount => _chain.Count;

        /// <summary>浏览器预览实例（View 生成参数控件时读它）</summary>
        public IVisionTask BrowserTask => _browserTask;

        /// <summary>浏览器预览的参数值（View 就地改这个数组，与旧行为一致）</summary>
        public int[] BrowserValues => _browserValues;

        /// <summary>
        /// 参数面板补齐短数组后，把同一份数组交给浏览器预览（IParamEditHost）。
        /// 必须共享引用：面板改了值、执行时读的是另一个数组的话，预览就是旧参数。
        /// </summary>
        public void SyncBrowserValues(int[] values) => _browserValues = values ?? Array.Empty<int>();

        // ==================== 给 View 的信号 ====================

        /// <summary>链列表内容变了（增删/换序/摘要刷新）：View 重设 ItemsSource</summary>
        public event Action ChainChanged;

        /// <summary>选中的步骤变了（step=null 表示正在浏览算子库里的算子）：View 重建参数/模板/模型/跟踪面板</summary>
        public event Action<ChainStep> StepSelected;

        /// <summary>输入图换了（或已释放）：View 清选区、重置视图并重绘</summary>
        public event Action InputChanged;

        /// <summary>显示内容变了（切页签/运行完/释放）：View 重绘图像</summary>
        public event Action DisplayInvalidated;

        /// <summary>运行开始/结束：View 锁链列表与启用"中止"</summary>
        public event Action<bool> RunStateChanged;

        /// <summary>结果面板要清空（新一轮开始、失败提前返回）</summary>
        public event Action ResultCleared;

        /// <summary>提示（View 负责弹窗：Ui.Notice）</summary>
        public event Action<string> WarnRequested;

        /// <summary>「加入选中算子」：View 提供当前选区（裁剪矩形要用它预填），没有则传 null</summary>
        public event Action<OpenCvSharp.Rect?> AddStepRequested;

        /// <summary>「打开图片」：View 弹文件对话框后回调 LoadImageFile</summary>
        public event Action OpenImageRequested;

        /// <summary>「重置视图」：缩放在 View，VM 只转发</summary>
        public event Action ResetViewRequested;

        /// <summary>「运行整条链」：View 先算好"用选区做 ROI"的像素矩形，再调 RunAsync</summary>
        public event Action RunRequested;

        private void Warn(string message)
        {
            SetStatus("提示：" + message);
            WarnRequested?.Invoke(message);
        }

        // ==================== 状态栏 ====================

        private string _statusText = "就绪";
        /// <summary>状态栏/页面提示文字</summary>
        public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

        /// <summary>写状态栏（View 里换图/导入等操作也走它，保证只有一处出口）</summary>
        public void SetStatus(string s) => StatusText = s ?? "";

        // ==================== 算子库 ====================

        private List<CatalogItem> _operatorItems = new();
        /// <summary>算子库当前展示的条目（已按搜索词与分类过滤，最多 300 条）</summary>
        public List<CatalogItem> OperatorItems { get => _operatorItems; private set => Set(ref _operatorItems, value); }

        private List<OperatorChip> _operatorCategories = new();
        /// <summary>分类 chips（名称 + 命中数量 + 是否当前分类）</summary>
        public List<OperatorChip> OperatorCategories { get => _operatorCategories; private set => Set(ref _operatorCategories, value); }

        /// <summary>算子库分类 chip（View 只负责把每个 chip 画成一个按钮）</summary>
        public sealed class OperatorChip
        {
            public string Name { get; set; } = "";
            public int Count { get; set; }
            public bool Selected { get; set; }
            public string Text => Name + " " + Count;
        }

        private string _operatorCategory = "全部";
        /// <summary>当前分类（"全部" 或具体分类名）</summary>
        public string OperatorCategory
        {
            get => _operatorCategory;
            set
            {
                if (_operatorCategory == (value ?? "全部")) return;
                _operatorCategory = value ?? "全部";
                OnPropertyChanged();
                RefreshOperators();
            }
        }

        private string _operatorSearch = "";
        /// <summary>搜索词（150ms 防抖后再刷新列表：逐字重建 chips + 列表会卡顿）</summary>
        public string OperatorSearch
        {
            get => _operatorSearch;
            set
            {
                if (!Set(ref _operatorSearch, value ?? "")) return;
                _opSearchTimer.Stop();
                _opSearchTimer.Start();
            }
        }

        private readonly DispatcherTimer _opSearchTimer = new DispatcherTimer();

        /// <summary>按搜索词 + 分类重算算子库列表与分类 chips</summary>
        public void RefreshOperators()
        {
            if (_ops.Count == 0)
                _ops.AddRange(NodeCatalog.All.Where(i => !string.IsNullOrEmpty(i.OpName)));

            string q = (_operatorSearch ?? "").Trim();
            var filtered = _ops
                .Where(i => q.Length == 0 || (i.SearchKey ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            var chips = new List<OperatorChip>
            {
                new OperatorChip { Name = "全部", Count = filtered.Count, Selected = _operatorCategory == "全部" },
            };
            foreach (string c in NodeCatalog.CategoryOrder)
            {
                int count = filtered.Count(i => i.Category == c);
                if (count == 0) continue;
                chips.Add(new OperatorChip { Name = c, Count = count, Selected = _operatorCategory == c });
            }
            // 当前分类没命中（搜索换了词）：退回「全部」，否则列表空着像"算子库没了"
            if (!chips.Any(x => x.Name == _operatorCategory))
            {
                _operatorCategory = "全部";
                foreach (var chip in chips) chip.Selected = chip.Name == "全部";
                OnPropertyChanged(nameof(OperatorCategory));
            }
            OperatorCategories = chips;

            OperatorItems = filtered
                .Where(i => _operatorCategory == "全部" || i.Category == _operatorCategory)
                .OrderBy(i => i.Category)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .Take(300).ToList();
        }

        /// <summary>算子库选了一个算子：建预览实例与默认参数，参数面板切到"未加入链"模式</summary>
        public void SelectOperator(CatalogItem item)
        {
            if (item == null) return;
            _browserItem = item;
            _browserTask = VisionTaskRegistry.GetTask(item.OpName);
            _browserValues = _browserTask == null
                ? Array.Empty<int>()
                : _browserTask.ParamDescriptions.Select(d => d.DefaultValue).ToArray();
            _selected = null;
            OnPropertyChanged(nameof(SelectedStep));
            OpTitle = _browserTask == null ? item.OpName + "（取不到）" : item.OpName + "（未加入链）";
            StepSelected?.Invoke(null);      // null = 浏览器模式
            ChainChanged?.Invoke();          // 让 View 取消链列表选中
            SetStatus("已在算子库选中：" + item.OpName);
        }

        // ==================== 算子链 ====================

        private List<ChainStep> _chainItems = new();
        /// <summary>算子链（供 ChainList 绑定；内容变了整体替换，简单可靠）</summary>
        public List<ChainStep> ChainItems { get => _chainItems; private set => Set(ref _chainItems, value); }

        /// <summary>当前正在编辑参数的链步（null = 在编辑算子库里的算子）</summary>
        public ChainStep SelectedStep
        {
            get => _selected;
            set
            {
                if (ReferenceEquals(_selected, value)) return;
                _selected = value;
                OnPropertyChanged();
                if (value == null) return;
                OpTitle = string.Format("{0}（链里第 {1} 步）", value.OpName, _chain.IndexOf(value) + 1);
                StepSelected?.Invoke(value);
                SetStatus(string.Format("正在编辑链里第 {0} 步：{1}", _chain.IndexOf(value) + 1, value.OpName));
            }
        }

        private string _opTitle = "";
        /// <summary>当前参数区标题（算子名 + 是否在链里）</summary>
        public string OpTitle { get => _opTitle; private set => Set(ref _opTitle, value); }

        /// <summary>
        /// 从浏览器预览算子构建链步文本参数数组（仅 TextDefault 槽位取当前 NodeText，其余 null）。
        /// </summary>
        public static string[] BuildStepTexts(IVisionTask task)
        {
            var defs = task?.ParamDescriptions;
            if (defs == null || defs.Length == 0) return Array.Empty<string>();
            var texts = new string[defs.Length];
            for (int i = 0; i < defs.Length; i++)
                if (defs[i].TextDefault != null)
                    texts[i] = (task as IStringParamTask)?.NodeText ?? defs[i].TextDefault;
            return texts;
        }

        /// <summary>
        /// 把浏览器里选中的算子加入链。
        /// selection = 视觉页当前选区（原图像素矩形，可为 null）：
        /// 「裁剪矩形」会用它直接把 X/Y/宽/高填好——"在图上选一块 → 裁剪 → 继续处理"三步就齐了。
        /// </summary>
        public bool AddStepFromBrowser(OpenCvSharp.Rect? selection)
        {
            if (_browserTask == null || _browserItem == null) { SetStatus("先在左侧选一个算子"); return false; }
            if (BlockedWhileRunning("加入算子")) return false;
            if (!NeedEngineer("加入算子到链")) return false;

            var step = new ChainStep
            {
                OpName = _browserItem.OpName,
                Task = _browserTask,                     // 复用浏览器里的实例：掩膜/卡尺这类状态型算子把框选/笔迹带进链
                Values = (int[])_browserValues.Clone(),
                Texts = BuildStepTexts(_browserTask),
            };

            string prefilled = "";
            if (step.OpName == "裁剪矩形" && selection.HasValue && step.Values.Length >= 5)
            {
                var sel = selection.Value;
                step.Values[0] = 0;                      // 模式 = 固定坐标
                step.Values[1] = sel.X;
                step.Values[2] = sel.Y;
                step.Values[3] = sel.Width;
                step.Values[4] = sel.Height;
                prefilled = string.Format("，并已按选区填好 X={0} Y={1} 宽={2} 高={3}（原图坐标）",
                    sel.X, sel.Y, sel.Width, sel.Height);
            }

            _chain.Add(step);
            RefreshChain();
            SelectedStep = null;                         // 先清空再设，保证即便"选中同一实例"也会重播
            SelectedStep = step;
            SetStatus(string.Format("已加入算子链：{0}（共 {1} 步）{2}", step.OpName, _chain.Count, prefilled));
            return true;
        }

        /// <summary>链结构变了：整体替换 ChainItems 并通知 View</summary>
        public void RefreshChain()
        {
            ChainItems = new List<ChainStep>(_chain);
            OnPropertyChanged(nameof(ChainCount));
            ChainChanged?.Invoke();
        }

        /// <summary>清空整条链（释放输出与模板）</summary>
        public bool ClearChain()
        {
            if (BlockedWhileRunning("清空算子链")) return false;
            if (_chain.Count > 0 && !NeedEngineer("清空算子链")) return false;
            foreach (var s in _chain) { s.Output?.Dispose(); s.Template?.Dispose(); s.Input = null; }
            _chain.Clear();
            _selected = null;
            OnPropertyChanged(nameof(SelectedStep));
            OpTitle = "";
            RefreshChain();
            DisplayInvalidated?.Invoke();
            SetStatus("算子链已清空");
            return true;
        }

        /// <summary>上移/下移选中步骤（delta = -1 / +1）</summary>
        public bool MoveStep(int delta)
        {
            if (_selected == null) { SetStatus("先在链里选中一步"); return false; }
            if (BlockedWhileRunning("调整步骤顺序")) return false;
            if (!NeedEngineer("调整步骤顺序")) return false;
            int i = _chain.IndexOf(_selected);
            int j = i + delta;
            if (i < 0 || j < 0 || j >= _chain.Count) return false;
            (_chain[i], _chain[j]) = (_chain[j], _chain[i]);
            RefreshChain();
            var keep = _selected;
            _selected = null;
            SelectedStep = keep;    // 重新播报"第 N 步"
            return true;
        }

        /// <summary>移除选中步骤（释放它的输出与模板）</summary>
        public bool RemoveSelectedStep()
        {
            if (_selected == null) { SetStatus("先在链里选中一步"); return false; }
            if (BlockedWhileRunning("移除步骤")) return false;
            if (!NeedEngineer("移除步骤")) return false;
            _selected.Output?.Dispose();
            _selected.Template?.Dispose();
            _chain.Remove(_selected);
            _selected = null;
            OnPropertyChanged(nameof(SelectedStep));
            RefreshChain();
            DisplayInvalidated?.Invoke();
            return true;
        }

        // ==================== 参数数组防御 ====================

        /// <summary>
        /// 参数防御：链文件/导入链的 Values 可能缺失（null/短数组），统一用默认值补足；
        /// 支持算子级 ROI 的算子额外补 5 个 ROI 参数位（默认 0=整图处理，与旧链兼容）。
        /// </summary>
        public static int[] PadValues(IVisionTask task, int[] values, int? need = null)
        {
            var desc = task?.ParamDescriptions;
            if (desc == null || desc.Length == 0) return values ?? Array.Empty<int>();
            int len = need ?? (desc.Length + RoiRegion.RoiTotal(desc, task.GetType().Name));
            if (values != null && values.Length == len) return values;
            var r = new int[len];
            for (int i = 0; i < len; i++)
                r[i] = (values != null && i < values.Length)
                    ? values[i]
                    : (i < desc.Length ? desc[i].DefaultValue : RoiRegion.DefaultValues[i - desc.Length]);
            return r;
        }

        /// <summary>把某步的参数数组换成新数组（View 重建参数行后写回）</summary>
        public void SetStepValues(ChainStep step, int[] values)
        {
            if (step == null) return;
            step.Values = values ?? Array.Empty<int>();
        }

        /// <summary>
        /// 单个参数改值 —— View 里滑块/输入框的**唯一写入口**。
        /// step 非空写该步的参数数组；step 为空（算子库里预览、还没入链的算子）写浏览器值数组，
        /// 让"改参数"在两种模式下走同一条路，不会出现"链里改了、预览没改"或反过来的分叉。
        /// 数组缺失或下标越界直接忽略（控件初始化回填时会打到这里）。
        /// </summary>
        public void SetStepValue(ChainStep step, int index, int value)
        {
            int[] arr = step != null ? step.Values : _browserValues;
            if (arr == null || index < 0 || index >= arr.Length) return;
            arr[index] = value;
        }

        /// <summary>文本参数写入（链步的 Texts[index]；浏览器模式写算子自己的 NodeText 以实时预览）</summary>
        public void SetStepText(ChainStep step, IVisionTask task, int index, string text)
        {
            if (step != null)
            {
                int n = task?.ParamDescriptions?.Length ?? 0;
                if (step.Texts == null || step.Texts.Length != n) step.Texts = new string[n];
                if (index >= 0 && index < step.Texts.Length) step.Texts[index] = text;
                return;
            }
            if (task is IStringParamTask sp) sp.NodeText = text;
        }

        // ==================== 参数绑定（下游参数 ← 上游结果项） ====================

        /// <summary>
        /// 某步可接的上游结果项：每项是（上游步骤下标, 结果项名）。
        /// 只列"本步之前、最近一次运行成功、且值确实是数字"的项 —— 把「OK」这种文字项接到数值参数上，
        /// 现场只会得到一句看不懂的执行失败，不如一开始就不给它出现在菜单里。
        /// 返回空表时调用方应提示"先跑一遍"。
        /// </summary>
        public List<(int Step, string Key)> BindingCandidates(int stepIndex)
        {
            var list = new List<(int, string)>();
            if (stepIndex <= 0 || stepIndex > _chain.Count) return list;
            for (int i = 0; i < stepIndex; i++)
            {
                ChainStep s = _chain[i];
                if (s?.Results == null) continue;
                foreach (ResultItem it in s.Results)
                {
                    if (it == null || string.IsNullOrWhiteSpace(it.Name)) continue;
                    if (!double.TryParse((it.Value ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;
                    list.Add((i, it.Name.Trim()));
                }
            }
            return list;
        }

        /// <summary>该参数槽位上的绑定（没有则 null）</summary>
        public ChainBinding GetBinding(ChainStep step, int paramIndex)
            => step?.Bindings?.FirstOrDefault(b => b != null && b.Param == paramIndex);

        // ---------- IParamEditHost 的参数绑定部分（参数面板只认这些，不直接碰链对象） ----------

        /// <summary>这一步能不能接上游：链里第 1 步之前没有结果，接不了</summary>
        public bool CanBindStep(ChainStep step) => step != null && _chain.IndexOf(step) > 0;

        /// <summary>这一步可接的上游结果项（按本步下标算，只列本步之前）</summary>
        public List<(int Step, string Key)> BindingCandidatesOf(ChainStep step)
            => BindingCandidates(step == null ? -1 : _chain.IndexOf(step));

        /// <summary>某槽位的绑定摘要文字（面板小字用）</summary>
        public string BindingTextOf(ChainStep step, int paramIndex) => BindingText(step, paramIndex);

        /// <summary>某槽位的绑定对象（面板读换算系数用）</summary>
        public ChainBinding BindingOf(ChainStep step, int paramIndex) => GetBinding(step, paramIndex);

        /// <summary>
        /// 某步能接参数的数值槽位（下标 + 参数名）。结果面板点「⇦ 接参数」时用它列目标菜单。
        /// 文本槽位不列：文字参数接数字没有意义；包装型 ROI 的 5 个虚拟槽位列进去（用上游坐标定 ROI 是常见用法）。
        /// </summary>
        public static List<(int Index, string Label)> NumericParamSlots(ChainStep step)
        {
            var list = new List<(int, string)>();
            IVisionTask task = step?.Task;
            var defs = task?.ParamDescriptions;
            if (step == null || defs == null) return list;

            int[] vals = PadValues(task, step.Values);
            for (int i = 0; i < defs.Length && i < vals.Length; i++)
            {
                if (defs[i].TextDefault != null) continue;      // 文本槽位
                list.Add((i, defs[i].ParamName));
            }

            // 包装型算子的 ROI 5 位（ParamDescriptions 里没有，面板是虚拟追加的）
            int roiTotal = RoiRegion.RoiTotal(defs, task.GetType().Name);
            if (roiTotal > 0 && !RoiRegion.HasBuiltInRoi(defs))
            {
                var roiDefs = RoiRegion.ParamDescs();
                for (int k = 0; k < roiDefs.Length && defs.Length + k < vals.Length; k++)
                    list.Add((defs.Length + k, roiDefs[k].ParamName));
            }
            return list;
        }

        /// <summary>
        /// 把一个参数槽位接到上游结果项上（同槽位只保留一条）。
        /// 返回 null=成功，否则是给用户看的原因。
        /// 换算（Scale/Offset）保持该槽位原有的值，避免"重新选一次结果项就把 px→mm 抹成 1"。
        /// </summary>
        public string SetBinding(ChainStep step, int paramIndex, int sourceStep, string key)
        {
            if (step == null) return "先在链里选中一步";
            if (BlockedWhileRunning("改参数绑定")) return "正在运行，等这一轮跑完再改";
            int idx = _chain.IndexOf(step);
            if (idx <= 0) return "第 1 步没有上游，接不了结果";
            if (sourceStep < 0 || sourceStep >= idx)
                return string.Format("只能接本步（第 {0} 步）之前的结果", idx + 1);
            if (string.IsNullOrWhiteSpace(key)) return "先选一个结果项";
            if (paramIndex < 0) return "参数下标不对";

            ChainBinding old = GetBinding(step, paramIndex);
            double scale = old?.Scale ?? 1.0;
            double offset = old?.Offset ?? 0.0;
            step.Bindings.RemoveAll(b => b == null || b.Param == paramIndex);
            step.Bindings.Add(new ChainBinding
            {
                Param = paramIndex,
                SourceStep = sourceStep,
                Key = key.Trim(),
                Scale = scale,
                Offset = offset,
            });
            SetStatus(string.Format("第 {0} 步的「{1}」已接到第 {2} 步的「{3}」",
                idx + 1, ParamNameOf(step, paramIndex), sourceStep + 1, key.Trim()));
            return null;
        }

        /// <summary>改绑定的换算（结果 × scale + offset），用于 px→mm 之类的单位换算</summary>
        public string SetBindingScale(ChainStep step, int paramIndex, double scale, double offset)
        {
            ChainBinding b = GetBinding(step, paramIndex);
            if (b == null) return "这个参数还没接上游";
            if (BlockedWhileRunning("改参数绑定")) return "正在运行，等这一轮跑完再改";
            if (double.IsNaN(scale) || double.IsInfinity(scale) || scale == 0)
                return "换算系数不能是 0 或非数字（填 1 表示原样传值）";
            if (double.IsNaN(offset) || double.IsInfinity(offset)) return "偏移不是有效数字";
            b.Scale = scale;
            b.Offset = offset;
            SetStatus(string.Format("换算已改为 ×{0}{1}", scale, offset == 0 ? "" : (offset > 0 ? " +" + offset : " " + offset)));
            return null;
        }

        /// <summary>取消某槽位的绑定（回到手填值）</summary>
        public bool ClearBinding(ChainStep step, int paramIndex)
        {
            if (step?.Bindings == null) return false;
            if (BlockedWhileRunning("改参数绑定")) { SetStatus("正在运行，等这一轮跑完再改"); return false; }
            int n = step.Bindings.RemoveAll(b => b == null || b.Param == paramIndex);
            if (n > 0) SetStatus("已取消「" + ParamNameOf(step, paramIndex) + "」的上游绑定，改回手填值");
            return n > 0;
        }

        /// <summary>绑定的显示文字（无绑定 = 空串）。给参数行下面那行小字用。</summary>
        public string BindingText(ChainStep step, int paramIndex)
        {
            ChainBinding b = GetBinding(step, paramIndex);
            if (b == null) return "";
            string s = string.Format("⇦ 第{0}步·{1}", b.SourceStep + 1, b.Key);
            if (Math.Abs(b.Scale - 1.0) > 1e-9 || Math.Abs(b.Offset) > 1e-9)
                s += string.Format("  ×{0}{1}", b.Scale.ToString("0.####", CultureInfo.InvariantCulture),
                    b.Offset == 0 ? "" : ((b.Offset > 0 ? " +" : " ") + b.Offset.ToString("0.####", CultureInfo.InvariantCulture)));
            return s;
        }

        /// <summary>
        /// 把链上前 stepIndex 步的结果包装成 ChainStepResult，交给 OperatorChain.ApplyBindings。
        /// "来源步骤跑成功了没有、结果项在不在、值是不是数字"只有一个实现，
        /// 界面执行与批量执行就不会各写一套、各错一处。
        /// </summary>
        private List<ChainStepResult> ChainResultsBefore(int stepIndex)
        {
            var list = new List<ChainStepResult>(Math.Max(0, stepIndex));
            for (int i = 0; i < stepIndex && i < _chain.Count; i++)
            {
                ChainStep s = _chain[i];
                list.Add(new ChainStepResult
                {
                    OpName = s.OpName,
                    Ok = s.Ran,
                    Results = s.Results ?? new List<ResultItem>(),
                });
            }
            return list;
        }

        /// <summary>参数名（提示与状态文字里用，取不到就给下标）</summary>
        private static string ParamNameOf(ChainStep step, int paramIndex)        {
            var descs = step?.Task?.ParamDescriptions;
            if (descs != null && paramIndex >= 0 && paramIndex < descs.Length) return descs[paramIndex].ParamName;
            return "参数" + paramIndex;
        }

        /// <summary>
        /// 把图上框选区域写入某步算子的 ROI 参数（启用 + X/Y/宽/高，位于参数数组末尾 5 个）。
        /// 返回 null=成功，否则是给用户看的原因。
        /// </summary>
        public string FillRoiOnStep(ChainStep step, OpenCvSharp.Rect rect)
        {
            if (step?.Task == null) return "先在链里选中一个算子";
            if (rect.Width < 2 || rect.Height < 2) return "选区太小或超出图片";
            int[] vals = PadValues(step.Task, step.Values);      // 补足到最新参数长度（含 5 个 ROI 参数）
            int n = vals.Length;
            if (n < 5) return "该算子不支持 ROI 参数";
            vals[n - 5] = 1;                                      // 启用
            vals[n - 4] = rect.X;
            vals[n - 3] = rect.Y;
            vals[n - 2] = rect.Width;
            vals[n - 1] = rect.Height;
            step.Values = vals;
            SetStatus(string.Format("已把框选区域 ({0},{1} {2}x{3}) 写入该算子的 ROI（框内处理，框外保持原样）",
                rect.X, rect.Y, rect.Width, rect.Height));
            return null;
        }

        /// <summary>把选区裁成模板套到某步上（rect 为原图像素矩形，source 为原图）</summary>
        public bool SetTemplateFromSelection(ChainStep step, Mat source, OpenCvSharp.Rect rect, string originNote = null)
        {
            if (step == null) { Warn("先在链里选中一个需要模板的算子（例如「模板匹配」）"); return false; }
            var task = step.Task ??= VisionTaskRegistry.GetTask(step.OpName);
            if (task == null || !AutomationSupport.NeedsTemplate(task))
            {
                Warn(step.OpName + " 不需要模板；需要模板的是 模板匹配/模板差分/特征匹配/几何定位/形状匹配/图像拼接 这类算子");
                return false;
            }
            if (source == null || source.Empty()) { Warn("先打开一张图片"); return false; }
            if (rect.Width < 4 || rect.Height < 4) { Warn("选区太小或超出图片"); return false; }
            using (var patch = new Mat(source, rect))
            {
                step.Template?.Dispose();
                step.Template = patch.Clone();
            }
            RefreshChain();
            SetStatus(string.Format("已把选区 {0}x{1} 设为「{2}」的模板{3}", rect.Width, rect.Height, step.OpName,
                string.IsNullOrEmpty(originNote) ? "" : "（" + originNote + "）"));
            return true;
        }

        /// <summary>
        /// 取"用图上选区当模板"该从哪张图裁像素。
        ///
        /// 为什么要拦一道：选区是在当前**显示图**上画的，而显示图常常是某一步的结果图 ——
        /// 上面已经被前一步烧进了框线、十字、命中点。直接把这块带标注的图存成模板，
        /// 等于让下一步去自己的搜索图里找"上一步那次检测留下的标注位置"：
        /// 同一张图上当然配得上（标注就在同一个地方），换成下一张图、标注位置一挪就配不上，
        /// 表现为"同一套参数换张图分数掉一半"。模板必须是干净像素。
        ///
        /// 干净像素只存在于真正的原图（_srcMat）里：各步的 Input/Output 都是"原图 + 前序标注"的链条。
        /// 所以显示图与原图同尺寸时，改从原图的同一矩形裁（坐标系统一致，这套链没有改变几何）；
        /// 尺寸不同（链里有裁剪/缩放/拼接）时坐标映射不成立，只能退回显示图。
        /// </summary>
        /// <param name="clean">出参：返回的图是否确定不含标注（供状态栏如实提示，不虚报也不必虚警）</param>
        public Mat CleanTemplateSource(Mat displayed, out bool clean)
        {
            clean = true;
            if (!MatAlive(displayed)) return displayed;
            if (ReferenceEquals(displayed, _srcMat)) return displayed;      // 显示的就是原图，本来就干净
            if (MatAlive(_srcMat) && _srcMat.Cols == displayed.Cols && _srcMat.Rows == displayed.Rows)
                return _srcMat;                                             // 同尺寸：坐标一一对应，换成原图的同一块
            clean = false;                                                  // 尺寸变了：没法映射，只能带标注
            return displayed;
        }

        /// <summary>导入模板图文件到某步</summary>
        public bool ImportTemplate(ChainStep step, string path)
        {
            if (step == null) { Warn("先在链里选中一个算子"); return false; }
            try
            {
                using (var mat = VisionHelper.ImReadUnicode(path, OpenCvSharp.ImreadModes.Color))
                {
                    if (mat == null || mat.Empty()) { Warn("这张图读不出来：" + path); return false; }
                    step.Template?.Dispose();
                    step.Template = mat.Clone();
                }
                RefreshChain();
                SetStatus(string.Format("已导入模板 {0}x{1}", step.Template.Cols, step.Template.Rows));
                return true;
            }
            catch (Exception ex) { Warn("导入模板失败：" + ex.Message); return false; }
        }

        /// <summary>清除某步的模板</summary>
        public void ClearTemplate(ChainStep step)
        {
            if (step == null) return;
            step.Template?.Dispose();
            step.Template = null;
            RefreshChain();
        }

        // ==================== 深度学习模型 / 参考图 / 目标跟踪 ====================

        /// <summary>这个算子是否需要"模型行"（深度学习 / 深度学习相似度）</summary>
        public static bool NeedsModelRow(IVisionTask task) => task != null && AutomationSupport.NeedsModel(task);

        /// <summary>这个算子是否需要"跟踪行"</summary>
        public static bool NeedsTrackRow(IVisionTask task) => task is TrackTask;

        /// <summary>
        /// 模型状态文案：模型文件名 + 标签数 + 前几个标签；深度学习相似度额外显示参考图状态。
        /// 只读算子实例上的状态字段，不改任何东西（面板每次重建都调它）。
        /// </summary>
        public static string ModelStatusText(IVisionTask task)
        {
            if (task is DeepSimTask sim)
            {
                bool hasModel = !string.IsNullOrWhiteSpace(sim.FeatureModelPath);
                return hasModel
                    ? string.Format("特征模型：{0}\n参考图：{1}",
                        Path.GetFileName(sim.FeatureModelPath),
                        sim.HasReference ? "已设置（" + (SimRefLabel(sim) ?? "当前图") + "）" : "未设置")
                    : "这个算子需要特征 .onnx 模型 + 一张参考图（还没配）";
            }
            var dl = task as DeepLearnTask;
            if (dl == null || string.IsNullOrWhiteSpace(dl.ModelPath))
                return "这个算子需要 .onnx 模型 + 标签文件（还没加载）";
            return string.Format("模型：{0}\n标签：{1} 类（{2}）",
                Path.GetFileName(dl.ModelPath), dl.Labels.Count,
                string.Join("/", dl.Labels.Take(4)) + (dl.Labels.Count > 4 ? "…" : ""));
        }

        /// <summary>
        /// 加载 .onnx 模型：**当场验证能加载**（构造 InferenceSession 即解析计算图），
        /// 失败立刻提示而不是拖到运行；并读出输入元数据（输入名/元素类型/形状）便于核对模型与参数。
        /// 返回 false 表示失败（原因已提示）。
        /// </summary>
        public bool LoadDeepModel(ChainStep step, string path)
        {
            if (step == null || string.IsNullOrWhiteSpace(path)) return false;
            var task = step.Task ??= VisionTaskRegistry.GetTask(step.OpName);
            try
            {
                string info;
                using (var probe = new InferenceSession(path))
                {
                    var m = probe.InputMetadata.FirstOrDefault();
                    info = m.Key != null && m.Value != null
                        ? string.Format("输入: {0} 类型:{1} 形状:[{2}]",
                            m.Key, m.Value.ElementDataType, string.Join("x", m.Value.Dimensions))
                        : "输入元数据为空（模型可能异常）";
                }
                if (task is DeepSimTask sim) { sim.FeatureModelPath = path; sim.UnloadModel(); }
                else if (task is DeepLearnTask dl) { dl.ModelPath = path; dl.UnloadModel(); }
                else { Warn(step.OpName + " 不需要深度学习模型"); return false; }

                RefreshChain();
                SetStatus("已加载模型：" + path + "（" + info + "）");
                return true;
            }
            catch (Exception ex)
            {
                Warn("这个 .onnx 模型打不开：\n" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 加载标签文件：兼容直接粘贴 coco.yaml / 带序号 / 带引号的常见格式
        /// （"names:" 行、注释、"0: person"、"person"、"\'person\'""、"- person" 都能正确解析）。
        /// 返回 false 表示失败（原因已提示）。
        /// </summary>
        public bool LoadDeepLabels(ChainStep step, string path)
        {
            if (step == null || string.IsNullOrWhiteSpace(path)) return false;
            var task = step.Task ??= VisionTaskRegistry.GetTask(step.OpName);
            if (task is not DeepLearnTask dl) { Warn(step.OpName + " 不需要标签文件"); return false; }
            try
            {
                var lines = File.ReadAllLines(path)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith("names:") && !l.StartsWith("---") && !l.StartsWith("#"))
                    .Select(l => l.StartsWith("- ") ? l.Substring(2).Trim() : l)
                    .Select(l => (l.Length >= 2 && l[0] == '"' && l[l.Length - 1] == '"')
                              || (l.Length >= 2 && l[0] == '\'' && l[l.Length - 1] == '\'') ? l.Substring(1, l.Length - 2) : l)
                    .Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"^\d+\s*[:：]?\s*", ""))
                    .Where(l => l.Length > 0)
                    .ToList();
                if (lines.Count == 0) { Warn("标签文件里没有内容"); return false; }
                dl.Labels.Clear();
                dl.Labels.AddRange(lines);
                SetStatus(string.Format("已加载标签 {0} 类：{1}", lines.Count, string.Join("/", lines.Take(6))));
                return true;
            }
            catch (Exception ex)
            {
                Warn("标签文件读不了：\n" + ex.Message);
                return false;
            }
        }

        /// <summary>清除深度模型（路径与标签一起清，并卸载已加载的会话）</summary>
        public void ClearDeepModel(ChainStep step)
        {
            var task = step?.Task;   // 清除只看已建好的实例（还没建过就等于没配过，无需处理）
            if (task is DeepSimTask sim) { sim.FeatureModelPath = ""; sim.UnloadModel(); SetStatus("已清除特征模型"); }
            else if (task is DeepLearnTask dl) { dl.ModelPath = ""; dl.Labels.Clear(); dl.UnloadModel(); SetStatus("已清除深度学习模型"); }
            RefreshChain();
        }

        /// <summary>把当前主图设为深度学习相似度的参考图（特征要能提出来，否则当场说原因）</summary>
        public bool SetDeepReference(ChainStep step)
        {
            if (step?.Task is not DeepSimTask sim) return false;
            if (!MatAlive(_srcMat)) { Warn("先打开一张图片作为参考图"); return false; }
            if (!sim.SetReferenceFrom(_srcMat, Path.GetFileName(_lastInputName)))
            {
                Warn("参考图特征提取失败：\n" + SimLastError(sim));
                return false;
            }
            SetStatus("已设参考图：相似度算子将对后续输入与它比较");
            return true;
        }

        /// <summary>清除参考图</summary>
        public void ClearDeepReference(ChainStep step)
        {
            if (step?.Task is not DeepSimTask sim) return;
            sim.ClearReference();
            SetStatus("已清除参考图");
        }

        /// <summary>跟踪状态文案（已框选的目标框 + 累计帧数）</summary>
        public static string TrackStatusText(IVisionTask task)
        {
            if (task is not TrackTask tr) return "";
            return tr.LastBox != null
                ? string.Format("目标跟踪：已框选（{0},{1} {2}x{3}），累计 {4} 帧",
                    tr.LastBox.Value.X, tr.LastBox.Value.Y,
                    tr.LastBox.Value.Width, tr.LastBox.Value.Height, tr.FrameCount)
                : "先在主图上用鼠标拖一个框框住目标，再点「框选目标」开始跟踪";
        }

        /// <summary>
        /// 用主图上的选区初始化跟踪器（rect 是原图像素矩形）。
        /// 跟踪类型取该步参数第 0 位（与运行期一致），失败原因从算子内部提示里取。
        /// </summary>
        public bool TrackSetTarget(ChainStep step, OpenCvSharp.Rect rect)
        {
            if (step?.Task is not TrackTask tr) return false;
            if (!MatAlive(_srcMat)) { Warn("先在主图上用鼠标拖一个框框住目标（左键拖动），再点这里"); return false; }
            if (rect.Width < 4 || rect.Height < 4) { Warn("选区太小或超出图片"); return false; }
            int type = step.Values != null && step.Values.Length > 0 ? step.Values[0] : 0;
            if (!tr.SetTarget(_srcMat, rect, type))
            {
                Warn("框选失败：" + TrackLastHint(tr));
                return false;
            }
            SetStatus("目标跟踪已初始化：后续帧将自动跟踪并画框");
            return true;
        }

        /// <summary>重置跟踪器（重新框选才能继续跟踪）</summary>
        public void TrackReset(ChainStep step)
        {
            if (step?.Task is not TrackTask tr) return;
            tr.ResetTracking();
            SetStatus("目标跟踪已重置，请重新框选");
        }

        /// <summary>深度学习相似度：参考图说明（内部字段 _refLabel 取不到就显示"当前图"）</summary>
        private static string SimRefLabel(DeepSimTask sim)
        {
            var f = typeof(DeepSimTask).GetField("_refLabel",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return f?.GetValue(sim) as string;
        }

        /// <summary>深度学习相似度：最近一次参考特征提取失败原因（内部字段 _loadError）</summary>
        private static string SimLastError(DeepSimTask sim)
        {
            var f = typeof(DeepSimTask).GetField("_loadError",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (f?.GetValue(sim) as string) ?? "未知原因";
        }

        /// <summary>目标跟踪：最近一次失败提示（内部字段 _hint）</summary>
        private static string TrackLastHint(TrackTask tr)
        {
            var f = typeof(TrackTask).GetField("_hint",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (f?.GetValue(tr) as string) ?? "未知原因";
        }

        // ==================== 显示 / 输入图 ====================

        /// <summary>当前显示的是不是"原图"页签（不是则说明在放某一步的结果/小图）</summary>
        public bool ShowSource
        {
            get => _showSource;
            set
            {
                if (_showSource == value) return;
                _showSource = value;
                OnPropertyChanged();
                DisplayInvalidated?.Invoke();
            }
        }

        /// <summary>当前该显示哪张图：原图页签优先取选中步的输入，结果页签取选中步结果/最后一个有结果的步</summary>
        public Mat DisplayMat
        {
            get
            {
                if (_showSource)
                {
                    // "原图"页签：选中链中某步时显示**该步的输入**（= 上一步的结果；第 1 步输入 = 原图），
                    // 没选中步骤或该步还没有输入时退回真正的原图。
                    if (_selected != null && MatAlive(_selected.Input)) return _selected.Input;
                    return MatAlive(_srcMat) ? _srcMat : null;
                }
                if (_selected != null && MatAlive(_selected.Output)) return _selected.Output;
                for (int i = _chain.Count - 1; i >= 0; i--)
                    if (MatAlive(_chain[i].Output)) return _chain[i].Output;
                return MatAlive(_srcMat) ? _srcMat : null;
            }
        }

        /// <summary>Mat 是否仍可用：非 null、未释放、非空。
        /// 步骤的 Input 是上一步 Output 的引用别名，Output 一旦被释放（重跑/切页/清链），
        /// 别的字段还可能指着它；直接 .Empty() 会抛 ObjectDisposedException，统一用这个判断。</summary>
        public static bool MatAlive(Mat m)
        {
            if (m == null) return false;
            try { return !m.IsDisposed && !m.Empty(); }
            catch (ObjectDisposedException) { return false; }
        }

        private static string Cut(string s, int n)
        {
            s = (s ?? "").Replace("\n", " ").Trim();
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }

        /// <summary>
        /// 把一张图设为当前输入：释放旧图、清掉上一轮所有步骤输出、回到"原图"页签。
        /// 之后 View 会收到 InputChanged（清选区 + 重置视图 + 重绘）。
        /// </summary>
        public void SetInputImage(Mat mat, string label)
        {
            if (mat == null) return;
            _lastInputName = label ?? "";
            foreach (var s in _chain) { s.Output?.Dispose(); s.Output = null; s.Input = null; s.Ms = 0; s.Summary = ""; }
            _srcMat?.Dispose();
            _srcMat = mat;
            _ngStep = -1;
            _showSource = true;
            OnPropertyChanged(nameof(ShowSource));
            RefreshChain();
            // 换图必须把上一轮的结果清掉：结果表和统计还挂着"上一张图"的数值时，
            // 操作员很容易把旧结论当成这张新图的结论（实机切相机取帧后复现过）
            ResultRows = new List<ResultRow>();
            ResultStats = "运行一次后显示判定与节拍";
            InputChanged?.Invoke();
            SetStatus(string.Format("已打开 {0}（{1}x{2}）：双击左侧算子加入链，再点「运行整条链」",
                label, mat.Cols, mat.Rows));
        }

        /// <summary>打开图片文件（图片/裸 RAW；视频走 LoadVideo）。解码统一委托 BatchProcessor。</summary>
        public bool LoadImageFile(string path)
        {
            if (BlockedWhileRunning("换图片")) return false;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { Warn("文件不存在：" + path); return false; }
            if (!BatchProcessor.TryLoadImage(path, _rawParams, out Mat mat, out string err)
                || mat == null || mat.Empty())
            {
                Warn("这张图读不出来：" + (err ?? "未知原因") + "\n" + path);
                return false;
            }
            SetInputImage(mat, Path.GetFileName(path));
            return true;
        }

        /// <summary>视频抽帧：帧落盘到"<视频名>_视频抽帧"，并载入第一帧作为当前输入</summary>
        public bool LoadVideo(string path, double startSeconds, double intervalSeconds, int maxFrames)
        {
            if (BlockedWhileRunning("换视频")) return false;
            string dir = VideoImporter.DefaultFrameDir(path);
            var frames = VideoImporter.Grab(path, startSeconds, intervalSeconds, maxFrames,
                intervalSeconds > 0 ? dir : null, out string err);
            if (frames == null || frames.Count == 0) { Warn("视频抽帧失败：" + (err ?? "没取到任何帧")); return false; }

            // 除第一帧外全部释放（这一批只是"落盘供批量处理"，不需要都留在内存里）
            var first = frames[0];
            for (int i = 1; i < frames.Count; i++) frames[i].Dispose();

            SetInputImage(first, Path.GetFileName(path));
            SetStatus(frames.Count > 1
                ? string.Format("已从视频抽 {0} 帧（落盘：{1}）；当前输入是第一帧，可对该目录跑「批量处理」做时域分析",
                    frames.Count, dir)
                : string.Format("已取视频 1 帧（{0:0.###}s）", startSeconds));
            return true;
        }

        /// <summary>记住裸 RAW 参数（同一批 raw 共用）</summary>
        public void SetRawParams(RawImageParams p) { if (p != null) _rawParams = p; }

        /// <summary>释放大图与链上缓存（切走页面/关闭时调用）</summary>
        public void ReleaseImages()
        {
            MatImage.ResetCache();
            _srcMat?.Dispose();
            _srcMat = null;
            // Input 是上一步 Output 的引用别名：释放 Output 后必须一起清 Input，
            // 否则下次访问 _selected.Input.Empty() 会抛 ObjectDisposedException
            foreach (var s in _chain) { s.Output?.Dispose(); s.Output = null; s.Input = null; }
            DisplayInvalidated?.Invoke();
        }

        // ==================== 闸门 ====================

        /// <summary>当前是否工程师（操作员角色下参数/模板/模型区只读）</summary>
        public bool IsEngineer => AccessControl.IsEngineer;

        /// <summary>运行中禁止改链/换图：后台线程正在用这些 Mat 与步骤对象，动它们就是堆损坏</summary>
        public bool BlockedWhileRunning(string what)
        {
            if (!_chainRunning) return false;
            Warn("整条链正在后台运行：先点「中止」再" + what);
            return true;
        }

        /// <summary>
        /// 工程师权限闸门：改链/改参数/换配方/批量处理这些"能把线调坏"的操作必须工程师。
        /// 返回 true = 放行。被拦时既提示又落审计。
        /// </summary>
        public bool NeedEngineer(string what)
        {
            if (AccessControl.IsEngineer) return true;
            Warn("当前是「操作员」角色：" + what + " 需要工程师权限。\n到「设置」页 → 操作权限，输入口令切换成工程师。");
            AuditLog.Write("操作员被拦截", what);
            return false;
        }

        // ==================== 运行 ====================

        private sealed class ChainRunOutcome
        {
            public bool Aborted;           // 用户点了「中止」（已完成步骤的结果保留）
            public int NgStep = -1;        // 失败步下标（-1 = 没有失败步）
            public string ErrorStep = "";  // 失败步的算子名
            public string ErrorMessage;    // 失败原因（原样给用户看）
        }

        /// <summary>整条链是否在跑</summary>
        public bool IsRunning => _chainRunning;

        /// <summary>参数区上方三块附件面板（模板 / 模型 / 跟踪）的显示状态与按钮集合（U2：从 code-behind 搬到 VM）</summary>
        public AttachmentPanelsViewModel Panels { get; } = new AttachmentPanelsViewModel();

        private List<ResultRow> _resultRows = new();
        /// <summary>结果面板的行（DataGrid 绑定）</summary>
        public List<ResultRow> ResultRows { get => _resultRows; private set => Set(ref _resultRows, value); }

        private string _resultStats = "运行一次后显示判定与节拍";
        /// <summary>结果面板顶部一行（判定 + 节拍）</summary>
        public string ResultStats { get => _resultStats; private set => Set(ref _resultStats, value); }

        private string _resultBrushKey = "CardSubFg";
        /// <summary>结果文字该用的资源键（"Warn"=NG / "CardSubFg"=正常）</summary>
        public string ResultBrushKey { get => _resultBrushKey; private set => Set(ref _resultBrushKey, value); }

        private bool _resultHasNg;
        /// <summary>本轮是否有 NG</summary>
        public bool ResultHasNg { get => _resultHasNg; private set => Set(ref _resultHasNg, value); }

        /// <summary>静默重跑整条链（掩膜框选/笔刷/清除后刷新结果图）：失败原因写状态栏，不弹窗</summary>
        public void RunSilently(OpenCvSharp.Rect? chainRoi)
        {
            if (!MatAlive(_srcMat) || _chain.Count == 0) return;
            // 正在跑（用户在涂抹过程中点了运行）就直接放弃这次静默重跑：
            // 静默重跑的意义是"顺手刷新结果图"，不该弹窗打断手上的操作。
            if (_chainRunning) return;
            try { _ = RunAsync(chainRoi); }
            catch (Exception ex) { SetStatus("重跑失败: " + ex.Message); }
        }

        /// <summary>
        /// 运行整条链：**算子执行在后台线程**，UI 只负责进度、中止与结果。
        /// chainRoi 非空表示"用选区做 ROI"（已在 View 换算成原图像素矩形）。
        /// </summary>
        public async Task RunAsync(OpenCvSharp.Rect? chainRoi)
        {
            if (_chainRunning) { Warn("整条链正在运行：先点「中止」再重新运行"); return; }
            if (!MatAlive(_srcMat)) { Warn("先打开一张图片"); return; }
            if (_chain.Count == 0) { Warn("算子链是空的：先在左侧双击算子加入链"); return; }

            Mat current = _srcMat;
            OpenCvSharp.Rect roi = chainRoi ?? default;
            bool useChainRoi = chainRoi.HasValue;

            // 上一轮的输出统一在这里释放（后台线程也要用这些 Mat，所以必须在启动前做）
            foreach (var s in _chain)
            {
                s.Output?.Dispose(); s.Output = null; s.Input = null; s.Ms = 0; s.Summary = "";
                s.Ran = false;                        // 成功标记必须清：不清的话这一轮没跑到第 3 步，
                s.Results = new List<ResultItem>();   // 第 4 步还能接到第 3 步的旧结果项
            }

            _ngStep = -1;
            // 先清空结果面板：本次运行若中途失败提前返回，用户看到的是运行中，
            // 而不是上一轮的结果（宁可什么都不显示，也不能把旧结果当新结果报 OK）。
            ResultRows = new List<ResultRow>();
            ResultCleared?.Invoke();
            RefreshChain();
            ResultStats = "运行中…";
            ResultBrushKey = "CardSubFg";

            _chainAbort = false;
            _chainRunning = true;
            RunStateChanged?.Invoke(true);
            var totalWatch = System.Diagnostics.Stopwatch.StartNew();
            ChainRunOutcome outcome;
            try
            {
                outcome = await Task.Run(() => RunChainCore(current, roi, useChainRoi));
            }
            catch (Exception ex)
            {
                outcome = new ChainRunOutcome { ErrorMessage = ex.Message };
            }
            finally
            {
                totalWatch.Stop();
                _chainRunning = false;
                RunStateChanged?.Invoke(false);
                // NG / 中止 / 成功都汇到这里：整链一轮结束，通知监视墙刷新。
                // 放在 finally 是为了 NG 提前返回也能刷到（生产的 NG 图恰恰最需要看）。
                MontageRefreshSignal.Raise("流水线");
            }

            if (outcome.ErrorMessage != null && outcome.NgStep < 0)
            {
                // 后台线程整体崩了（不是某一步的业务失败）
                AppLog.Error("整链运行异常：" + outcome.ErrorMessage);
                RefreshChain();
                DisplayInvalidated?.Invoke();
                ResultStats = "NG · 运行异常";
                ResultBrushKey = "Warn";
                SetStatus("运行异常：" + outcome.ErrorMessage);
                Warn("运行异常：" + outcome.ErrorMessage);
                return;
            }

            if (outcome.NgStep >= 0)
            {
                _ngStep = outcome.NgStep;
                // NG 也要计入班次：良率就是靠"每张图都记一条"算出来的
                RecordShift(false, totalWatch.ElapsedMilliseconds);
                // 整链某步失败必须落日志：现场问"这张图为什么 NG"时，日志里要有算子名与原因
                AppLog.Warn(string.Format("整链第 {0}/{1} 步失败（{2}）：{3}",
                    outcome.NgStep + 1, _chain.Count, outcome.ErrorStep, outcome.ErrorMessage));
                // 失败必须落到结果面板：否则界面永久停在"运行中…"，看不出这一轮已 NG
                ResultStats = string.Format("NG · 第 {0} 步失败（{1}）", outcome.NgStep + 1, outcome.ErrorStep);
                ResultBrushKey = "Warn";
                ResultHasNg = true;
                RefreshChain();
                DisplayInvalidated?.Invoke();
                Warn(string.Format("第 {0} 步（{1}）执行失败：\n{2}",
                    outcome.NgStep + 1, outcome.ErrorStep, outcome.ErrorMessage));
                return;
            }

            // 走完整条链（没中止、没失败步）算一次有效产出：计入班次统计
            RecordShift(true, totalWatch.ElapsedMilliseconds);
            ShowResultPanel(totalWatch.ElapsedMilliseconds);
            ShowSource = false;      // 显示结果图（会触发 DisplayInvalidated）

            if (outcome.Aborted)
            {
                int done = 0;
                foreach (var s in _chain) if (s.Output != null) done++;
                ResultStats = string.Format("已中止 · 完成 {0}/{1} 步", done, _chain.Count);
                ResultBrushKey = "Warn";
                AppLog.Info(string.Format("整链被中止：完成 {0}/{1} 步", done, _chain.Count));
                RefreshChain();   // 运行期不逐帧刷新，这里补一次，让已完成的步骤显示耗时与摘要
                SetStatus(string.Format("已中止：已完成 {0}/{1} 步，结果图保留在界面上（重跑点「运行整条链」）", done, _chain.Count));
                return;
            }

            RefreshChain();   // 同上：运行期不做逐帧刷新，跑完统一刷一次
            var last = _chain.LastOrDefault();
            SetStatus(string.Format("算子链执行完成：{0} 步 / {1}ms{2}", _chain.Count, totalWatch.ElapsedMilliseconds,
                last != null && last.Summary.Length > 0 ? "  最后一步：" + Cut(last.Summary, 60) : ""));
        }

        /// <summary>「中止」：置位给后台线程，每步开头检查（正在执行的算子不能打断）</summary>
        public void Abort()
        {
            if (!_chainRunning) { SetStatus("当前没有在运行"); return; }
            _chainAbort = true;
            SetStatus("已请求中止：当前这一步跑完就停（正在执行的算子不能打断）");
        }

        /// <summary>后台线程 → UI 线程的进度投递：只更新状态栏文字</summary>
        /// <remarks>
        /// 这里**刻意不做** RefreshChain()：每步刷新会重置 ItemsSource，选中项变化又会触发参数面板
        /// 整套重建一次；一条 6 步的链就是 6 次全量控件重建，纯属把 UI 线程耗在"重画同一块面板"上。
        /// </remarks>
        private void PublishStep(int index)
        {
            try
            {
                var d = System.Windows.Application.Current?.Dispatcher;
                if (d == null) return;
                d.BeginInvoke(new Action(() =>
                {
                    if (!_chainRunning) return;
                    SetStatus(string.Format("运行中…第 {0}/{1} 步完成", index + 1, _chain.Count));
                }));
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("进度投递失败：" + ex.Message); }
        }

        /// <summary>
        /// 整条链的实际执行（**后台线程**调用）：只碰 Mat 与算子，绝不碰控件。
        /// 进度经 PublishStep 投递回 UI；每步开头检查 _chainAbort 以便中止。
        /// </summary>
        private ChainRunOutcome RunChainCore(Mat current, OpenCvSharp.Rect chainRoi, bool useChainRoi)
        {
            var outcome = new ChainRunOutcome();

            for (int i = 0; i < _chain.Count; i++)
            {
                if (_chainAbort)
                {
                    outcome.Aborted = true;
                    return outcome;
                }
                var step = _chain[i];
                var task = step.Task ??= VisionTaskRegistry.GetTask(step.OpName);   // 缓存实例：掩膜/卡尺状态跨次执行保留
                if (task == null)
                {
                    step.Summary = "找不到算子：" + step.OpName;
                    outcome.NgStep = i;
                    outcome.ErrorStep = step.OpName;
                    outcome.ErrorMessage = "算子取不到（可能来自更高版本的链文件）";
                    return outcome;
                }
                try
                {
                    // 记录本步输入：= 上一步的输出（第 1 步 = 原图）。
                    // 链级 ROI 不裁剪图片，current 始终是完整尺寸图，Input 即完整图（引用别名，不拥有、不 Dispose）。
                    step.Input = current;

                    if (AutomationSupport.NeedsTemplate(task))
                    {
                        if (!MatAlive(step.Template))
                        {
                            // 可选参考图的算子（枯叶噪声/镜头阴影校正）缺模板不阻断；
                            // 必需模板的算子缺模板才报错，提示右侧导入或图上选区裁
                            if (AutomationSupport.TemplateRequired(task))
                                throw new InvalidOperationException("这个算子需要模板图，但还没有设（右侧可导入或用图上选区裁）");
                        }
                        else
                        {
                            AutomationSupport.ApplyTemplate(task, step.Template);
                        }
                    }
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    // 文本参数注入：把链步的文本值写入算子 NodeText（二维码内容等）；
                    // 导入的旧链 Texts 为 null 时按空文本处理，算子内部有默认值兜底。
                    if (task is IStringParamTask sp)
                    {
                        var defs = task.ParamDescriptions;
                        int ti = -1;
                        for (int j = 0; j < (defs?.Length ?? 0); j++)
                            if (defs[j].TextDefault != null) { ti = j; break; }
                        sp.NodeText = (ti >= 0 && step.Texts != null && ti < step.Texts.Length && step.Texts[ti] != null)
                            ? step.Texts[ti] : "";
                    }
                    // 参数防御：链文件/模板导入后 Values 可能缺失（null/短数组），
                    // 直接 Execute 会 paramValues[0] 越界。统一用默认值补足到 ParamDescriptions 长度
                    //（支持算子级 ROI 的算子再多补 5 个 ROI 参数位，未启用=整图处理，兼容旧链）。
                    int[] stepValues = PadValues(task, step.Values);
                    // 参数绑定：把上游结果项写进本步参数，再执行。
                    // 与 OperatorChain.Run（批量/无人值守）共用同一份写入逻辑 —— 两条执行路径如果各写一套，
                    // 就会出现"界面跑出来 OK、无人值守跑出来 NG"这种最难查的分叉。
                    // FillParams 在长度够时返回同一引用，所以绑定值写进去就是执行时读的那一份。
                    stepValues = VisionHelper.FillParams(task, stepValues);
                    string bindError = OperatorChain.ApplyBindings(
                        step.Bindings, ChainResultsBefore(i), i, stepValues, out int boundCount, out string bindNote);
                    if (bindError != null)
                        throw new InvalidOperationException("参数绑定失败：" + bindError);
                    string roiNote = null;      // ROI 的摘要后缀（框选尺寸）
                    Mat output;
                    if (useChainRoi)
                    {
                        // 链级 ROI（勾选"用选区做ROI"）= 不裁剪图片，只在框内作业：
                        // 支持包装的逐像素/局部算子 → 框内计算后贴回完整图（框外原样）；
                        // 内置 ROI 参数的算子（二值化系列）→ 把链级选区写入其 ROI 参数，由算子自己框内处理；
                        // 其余算子（深度学习/几何测量等不适合局部切割）→ 保持整图处理并注明。
                        // 矩形先与当前输入图求交：链中某步改变尺寸时不会越界。
                        var roiOnThis = chainRoi & new OpenCvSharp.Rect(0, 0, current.Cols, current.Rows);
                        if (roiOnThis.Width < 1 || roiOnThis.Height < 1)
                        {
                            output = task.Execute(current, VisionHelper.FillParams(task, stepValues));
                            roiNote = "（该步输入尺寸变化，ROI 越界，按整图处理）";
                        }
                        else if (RoiRegion.NeedsWrap(task.ParamDescriptions, task.GetType().Name))
                        {
                            using Mat sub = new Mat(current, roiOnThis);     // ROI 子视图（不拷贝像素）
                            Mat outSub = task.Execute(sub, VisionHelper.FillParams(task, stepValues));
                            if (outSub == null || outSub.Empty())
                                throw new InvalidOperationException("在框选区域内处理失败（无输出图）");
                            output = current.Clone();                        // 完整尺寸结果：框外保持原样
                            RoiRegion.PasteAny(output, outSub, roiOnThis);   // 通道自适应贴回
                            if (!ReferenceEquals(outSub, sub)) outSub.Dispose();
                            roiNote = string.Format("（框内作业 {0}x{1}）", roiOnThis.Width, roiOnThis.Height);
                        }
                        else if (RoiRegion.HasBuiltInRoi(task.ParamDescriptions) && stepValues.Length >= 5)
                        {
                            // 内置 ROI 的算子：把链级选区写入其 ROI 参数（尾 5 位：启用/X/Y/宽/高）
                            stepValues[stepValues.Length - 5] = 1;
                            stepValues[stepValues.Length - 4] = roiOnThis.X;
                            stepValues[stepValues.Length - 3] = roiOnThis.Y;
                            stepValues[stepValues.Length - 2] = roiOnThis.Width;
                            stepValues[stepValues.Length - 1] = roiOnThis.Height;
                            output = task.Execute(current, VisionHelper.FillParams(task, stepValues));
                            roiNote = string.Format("（框内作业 {0}x{1}）", roiOnThis.Width, roiOnThis.Height);
                        }
                        else
                        {
                            output = task.Execute(current, VisionHelper.FillParams(task, stepValues));
                            roiNote = "（该算子不支持框内作业，按整图处理）";
                        }
                    }
                    else if (RoiRegion.NeedsWrap(task.ParamDescriptions, task.GetType().Name)
                             && RoiRegion.TryGet(current, stepValues, out OpenCvSharp.Rect wrapRoi))
                    {
                        // 算子级 ROI（通用包装）：只在框选区域内做处理，区域外保持原图不变。
                        // 二值化系列已把 ROI 内置进算子（ParamDescriptions 含"启用区域"），不在这里重复包装。
                        using Mat sub = new Mat(current, wrapRoi);           // ROI 子视图（不拷贝像素）
                        Mat outSub = task.Execute(sub, VisionHelper.FillParams(task, stepValues));
                        if (outSub == null || outSub.Empty())
                            throw new InvalidOperationException("在框选区域内处理失败（无输出图）");
                        output = current.Clone();
                        RoiRegion.PasteAny(output, outSub, wrapRoi);         // 通道自适应贴回，框外原样
                        if (!ReferenceEquals(outSub, sub)) outSub.Dispose();
                        roiNote = string.Format("（框选 {0}x{1}）", wrapRoi.Width, wrapRoi.Height);
                    }
                    else
                    {
                        output = task.Execute(current, VisionHelper.FillParams(task, stepValues));
                    }
                    sw.Stop();
                    step.Ms = sw.ElapsedMilliseconds;
                    // 防"共享引用"：若算子把输入原样返回（个别算子对无操作分支可能这样做），
                    // 会让两步的 Output 指向同一个 Mat——重跑释放一次后另一处字段就悬垂。
                    // 强制成独立对象，链里每个步骤的输出都自持一份。
                    if (output != null && ReferenceEquals(output, current))
                        output = output.Clone();
                    step.Output = output;
                    step.Summary = (task as IResultReporter)?.LastSummary + (roiNote ?? "") ?? "";
                    if (boundCount > 0)
                        step.Summary = string.IsNullOrEmpty(step.Summary)
                            ? string.Format("{0} 个参数由上游传入（{1}）", boundCount, bindNote)
                            : string.Format("{0}；{1} 个参数由上游传入", step.Summary, boundCount);
                    // 本步结果项缓存：参数绑定选上游结果项、也供面板复用
                    step.Results = OperatorChain.CollectResults(task, output, step.Input);
                    step.Ran = true;
                    // 注意：**不要**释放 current —— 它就是上一步的 Output，界面上还要显示它。
                    // 每一步的输出都留在 step.Output 里，下一轮运行或切换图片时统一释放。
                    current = output;
                }
                catch (Exception ex)
                {
                    step.Summary = "失败：" + ex.Message;
                    step.Ran = false;
                    step.Results = new List<ResultItem>();
                    outcome.NgStep = i;
                    outcome.ErrorStep = step.OpName;
                    outcome.ErrorMessage = ex.Message;
                    return outcome;
                }
                PublishStep(i);        // 后台 → UI 的进度（不在这里碰控件）
            }
            return outcome;
        }

        /// <summary>
        /// 把本次运行拍平成结果面板：逐项一行 + OK/NG 计数 + 节拍。
        /// 判定口径由 ResultReport 统一（任何一步失败/任何一项 NG 都算 NG）。
        /// </summary>
        private void ShowResultPanel(long totalMs)
        {
            try
            {
                var rows = new List<ChainStepResult>(_chain.Count);
                for (int i = 0; i < _chain.Count; i++)
                {
                    var s = _chain[i];
                    rows.Add(new ChainStepResult
                    {
                        OpName = s.OpName,
                        Ms = s.Ms,
                        Ok = i != _ngStep,
                        Summary = s.Summary ?? "",
                        Results = OperatorChain.CollectResults(s.Task, s.Output, s.Input),
                    });
                }

                // 平均节拍只统计最近 20 次：开机那一两次冷启动耗时会把平均拉偏，
                // 现场看这个数字是为了判断节拍有没有变慢，不是要历史总平均。
                _recentTotals.Add(totalMs);
                if (_recentTotals.Count > 20) _recentTotals.RemoveAt(0);
                long sum = 0;
                for (int i = 0; i < _recentTotals.Count; i++) sum += _recentTotals[i];
                double avg = _recentTotals.Count > 0 ? sum / (double)_recentTotals.Count : 0;

                var rep = ResultReport.Build(rows, avg, totalMs);
                ResultRows = rep.Rows;
                ResultStats = rep.StatsText;
                ResultHasNg = rep.HasNg;
                ResultBrushKey = rep.HasNg ? "Warn" : "CardSubFg";
            }
            catch (Exception ex)
            {
                // 面板刷新失败不能影响运行结果本身
                System.Diagnostics.Debug.WriteLine("结果面板刷新失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 班次统计：每跑完一张图记一条（落盘 运行记录\班次-yyyyMMdd.csv）。
        /// 关掉软件也不丢，交接班能导出"这一班跑了多少、良率多少、节拍稳不稳"。
        /// 统计本身失败只写日志，绝不影响判定与结果展示。
        /// </summary>
        private void RecordShift(bool ok, long ms)
        {
            try
            {
                var names = new System.Text.StringBuilder();
                for (int i = 0; i < _chain.Count; i++)
                {
                    if (i > 0) names.Append(" → ");
                    names.Append(_chain[i].OpName);
                }
                ShiftReport.Record(ok, ms, _chain.Count, names.ToString());
            }
            catch (Exception ex)
            {
                AppLog.Warn("班次统计失败（不影响运行）", ex);
            }
        }

        /// <summary>导出当天班次报表（HTML：总数/OK/NG/良率/平均与最大节拍 + 按小时明细）</summary>
        public string ExportShiftReport()
        {
            try
            {
                string path = ShiftReport.ExportHtml(DateTime.Now, out string err);
                if (path == null) { Warn("生成班次报表失败：" + (err ?? "今天还没有运行记录")); return null; }
                AuditLog.Write("导出班次报表", path);
                SetStatus("班次报表已生成：" + path);
                return path;
            }
            catch (Exception ex) { Warn("导出班次报表失败：" + ex.Message); return null; }
        }

        // ==================== 图像保存（右键「是否保存当前图像」） ====================

        /// <summary>
        /// 把当前显示的图存到用户选的路径。返回 null=成功，否则是给用户看的原因。
        ///
        /// 为什么不直接用全局「结果图存盘格式」：这里是用户在另存对话框里**亲手选了扩展名**，
        /// 必须尊重选择；全局设置只用于批量/自动化那种"程序自己起名"的场景。
        /// 但编码仍复用 ImageSaveFormat.TryEncode（JPEG 走 libjpeg-turbo、PNG 无损），
        /// 避免各页面各写一套 ImWrite 参数（质量不统一、日志口径不统一）。
        /// </summary>
        public string SaveDisplayImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "没有指定保存路径";
            var mat = DisplayMat;
            if (!MatAlive(mat)) return "当前没有可保存的图像";
            bool isSource = ReferenceEquals(mat, _srcMat);
            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();

            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (ext == ".jpg" || ext == ".jpeg" || ext == ".png")
                {
                    var kind = ext == ".png" ? ImageSaveFormat.Kind.Png : ImageSaveFormat.Kind.Jpeg;
                    int q = ext == ".png" ? 90 : 95;      // 另存给人看：JPEG 给 q95，PNG 质量参数不生效
                    if (!ImageSaveFormat.TryEncode(mat, kind, q, out byte[] buf) || buf == null || buf.Length == 0)
                        return "编码失败（" + ext + "）";
                    File.WriteAllBytes(path, buf);
                }
                else
                {
                    // bmp/tif 等：交给 ImWrite 按扩展名选编码器
                    if (!VisionHelper.ImWriteUnicode(path, mat)) return "编码失败（" + ext + "）";
                }

                AuditLog.Write("保存图像", path + (isSource ? " / 原图" : " / 结果图"));
                SetStatus("图像已保存：" + path);
                return null;
            }
            catch (Exception ex)
            {
                AppLog.Warn("保存图像失败：" + path, ex);
                return ex.Message;
            }
        }

        // ==================== 算子链导出 / 导入 ====================

        /// <summary>把界面上的链转成可序列化的算子链（模板转 base64 PNG）</summary>
        public List<ChainStepData> BuildChainData()
        {
            var list = new List<ChainStepData>();
            foreach (var s in _chain)
                list.Add(new ChainStepData
                {
                    OpName = s.OpName,
                    Values = (int[])(s.Values ?? Array.Empty<int>()).Clone(),
                    Texts = s.Texts != null && s.Texts.Length > 0 ? (string[])s.Texts.Clone() : null,
                    TemplatePngBase64 = OperatorChain.EncodeTemplate(s.Template),
                    Bindings = s.Bindings != null && s.Bindings.Count > 0
                        ? s.Bindings.Select(b => new ChainBinding
                        {
                            Param = b.Param, SourceStep = b.SourceStep, Key = b.Key,
                            Scale = b.Scale, Offset = b.Offset,
                        }).ToList()
                        : null,
                });
            return list;
        }

        /// <summary>用一份算子链数据替换当前链（导入/批量共用）</summary>
        public void ApplyChainData(List<ChainStepData> data)
        {
            foreach (var s in _chain) { s.Output?.Dispose(); s.Template?.Dispose(); s.Input = null; }
            _chain.Clear();
            if (data != null)
                foreach (var d in data)
                    _chain.Add(new ChainStep
                    {
                        OpName = d.OpName,
                        Values = d.Values ?? Array.Empty<int>(),
                        Texts = d.Texts ?? Array.Empty<string>(),
                        Template = OperatorChain.DecodeTemplate(d.TemplatePngBase64),
                        // 旧链文件没有 Bindings 字段（null）→ 空表，行为与加绑定前一致
                        Bindings = d.Bindings == null
                            ? new List<ChainBinding>()
                            : d.Bindings.Where(b => b != null).Select(b => new ChainBinding
                            {
                                Param = b.Param, SourceStep = b.SourceStep, Key = b.Key ?? "",
                                Scale = b.Scale, Offset = b.Offset,
                            }).ToList(),
                    });
            _selected = null;
            OnPropertyChanged(nameof(SelectedStep));
            RefreshChain();
            DisplayInvalidated?.Invoke();
        }

        /// <summary>导出算子链到文件（原子写 + 审计）</summary>
        public bool ExportChainTo(string path)
        {
            if (_chain.Count == 0) { Warn("算子链是空的：先加入几个算子"); return false; }
            try
            {
                SafeFile.WriteAllText(path, OperatorChain.ToJson(BuildChainData()));
                AuditLog.Write("导出算子链", path + " / " + _chain.Count + " 步");
                SetStatus("算子链已导出：" + path + "（可在「批量处理…」里选它，也可交给无人值守跑同名图）");
                return true;
            }
            catch (Exception ex) { Warn("导出失败：" + ex.Message); return false; }
        }

        /// <summary>从文件导入算子链（替换当前链；需工程师）</summary>
        public bool ImportChainFrom(string path)
        {
            if (BlockedWhileRunning("导入算子链")) return false;
            if (!NeedEngineer("导入算子链（会替换当前链）")) return false;
            try
            {
                var data = OperatorChain.FromJson(File.ReadAllText(path));
                ApplyChainData(data);
                AuditLog.Write("导入算子链", path + " / " + data.Count + " 步");
                SetStatus(string.Format("已导入算子链：{0} 步（模板随文件一起来）", data.Count));
                return true;
            }
            catch (Exception ex) { Warn("导入失败：" + ex.Message); return false; }
        }

        // ==================== 命令 ====================

        public ICommand AddStepCommand { get; }
        public ICommand OpenImageCommand { get; }
        public ICommand ClearChainCommand { get; }
        public ICommand MoveUpCommand { get; }
        public ICommand MoveDownCommand { get; }
        public ICommand RemoveStepCommand { get; }
        public ICommand RunChainCommand { get; }
        public ICommand ResetViewCommand { get; }
        public ICommand SelectTabCommand { get; }

        public PipelineViewModel()
        {
            _opSearchTimer.Interval = TimeSpan.FromMilliseconds(150);   // 逐字重建分类 chips + 算子列表会卡
            _opSearchTimer.Tick += (_, _) => { _opSearchTimer.Stop(); RefreshOperators(); };

            AddStepCommand = new RelayCommand(() => AddStepRequested?.Invoke(null));
            OpenImageCommand = new RelayCommand(() => OpenImageRequested?.Invoke());
            ClearChainCommand = new RelayCommand(() => ClearChain());
            MoveUpCommand = new RelayCommand(() => MoveStep(-1));
            MoveDownCommand = new RelayCommand(() => MoveStep(1));
            RemoveStepCommand = new RelayCommand(() => RemoveSelectedStep());
            RunChainCommand = new RelayCommand(() => RunRequested?.Invoke());
            ResetViewCommand = new RelayCommand(() => ResetViewRequested?.Invoke());
            // 页签切换只是"显示哪张图"，业务上是 VM 的 ShowSource
            SelectTabCommand = new RelayCommand(p => ShowSource = (p as string) == "input");

            RefreshOperators();
            RefreshChain();
        }
    }
}
