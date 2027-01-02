using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;
using VisionToolDemo.Vision.Monitor;
using VisionToolDemo.Vision.Production;
using VisionToolDemo.Wpf.Mvvm;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 自动化工作流页 ViewModel（MVVM 第 3 批：自动化页整体迁移）。
    ///
    /// 这里承载节点工作台的全部业务：
    ///  - 节点图数据（AutomationGraph）、节点增删、连线、位置、参数/文本/模板写入；
    ///  - 节点库数据与筛选（搜索防抖、分类计数）；
    ///  - 校验、运行/干跑/单步/停止（执行器在后台线程，编辑入口联锁由 View 订阅运行状态实现）；
    ///  - 运行结果（统计四格、判定配色键、预览图）、运行记录列表；
    ///  - 节点图 JSON 导入导出、900ms 防抖自动备份、配方保存/套用。
    ///
    /// 仍留在 View（AutomationPage）的是"长得像界面"的那部分：画布绘制与命中测试、节点卡片生成、
    /// 实例属性控件生成、工具栏与节点库控件生成、文件对话框、JSON/示例/配方/帮助窗口。
    /// </summary>
    public sealed class AutomationViewModel : ViewModelBase
    {
        // ==================== 依赖与定时器 ====================
        private readonly AutomationGraph _graph = new();
        private readonly DispatcherTimer _backupTimer = new();
        private readonly DispatcherTimer _libSearchTimer = new();

        private AutomationRunResult _result;
        private volatile bool _stopRequested;
        private bool _running;
        private int _stepLimit;

        /// <summary>节点图（View 只读用于绘制；改图一律走本类的方法）</summary>
        public AutomationGraph Graph => _graph;

        public AutomationViewModel()
        {
            OpenRecDirCommand = new RelayCommand(OpenRecDir);
            RefreshRecCommand = new RelayCommand(RefreshRecords);

            _libSearchTimer.Interval = TimeSpan.FromMilliseconds(150);   // 每敲一个字都重建列表会卡
            _libSearchTimer.Tick += (_, _) => { _libSearchTimer.Stop(); RefreshLibrary(); };

            _backupTimer.Interval = TimeSpan.FromMilliseconds(900);
            _backupTimer.Tick += (_, _) => { _backupTimer.Stop(); AutoBackupGraph(); };

            SeedGraph();            // 空图先放 开始 → 结束，画布不至于一片空白
            RefreshRecords();
            DryRun = true;          // 自动化页默认干跑：通信也不真发/真写
            RefreshLibrary();
        }

        // ==================== 给 View 的信号 ====================

        /// <summary>节点图结构变了（增删节点、连线、导入、自动布局）：请重建画布与检查器</summary>
        public event Action GraphChanged;

        /// <summary>只有连线变了：请只重画连线（节点视觉不动）</summary>
        public event Action EdgesChanged;

        /// <summary>某个节点的摘要文本变了（改参数/改文本）：请只更新那一张卡片</summary>
        public event Action<int> NodeSummaryChanged;

        /// <summary>选中节点变了：请更新边框/接线点颜色</summary>
        public event Action SelectionVisualsChanged;

        /// <summary>需要重建"实例属性"面板（选中变化或参数变化）</summary>
        public event Action InspectorInvalidated;

        /// <summary>运行开始/结束：View 据此锁定或放开改图入口</summary>
        public event Action<bool> RunStateChanged;

        /// <summary>日志缓冲已刷进 LogText：View 据此滚到末尾</summary>
        public event Action LogFlushed;

        /// <summary>出错提示（View 负责弹窗，VM 不直接碰 UI）</summary>
        public event Action<string> ErrorReported;

        private void RaiseGraph()
        {
            ScheduleAutoBackup();
            GraphChanged?.Invoke();
        }

        // ==================== 状态栏 ====================

        private string _statusText = "就绪";
        public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

        private void SetStatus(string s) => StatusText = s ?? "";

        private void Error(string message)
        {
            SetStatus("出错：" + message);
            ErrorReported?.Invoke(message);
        }

        // ==================== 选中节点 ====================

        private int _selectedId = -1;

        /// <summary>当前选中节点（-1=未选中）。改选中只动视觉，不重建画布。</summary>
        public int SelectedId
        {
            get => _selectedId;
            set
            {
                if (_selectedId == value) return;
                _selectedId = value;
                OnPropertyChanged(nameof(SelectedId));
                SelectionVisualsChanged?.Invoke();
                InspectorInvalidated?.Invoke();
                RefreshPreviewForSelection();
            }
        }

        // ==================== 节点库 ====================

        private readonly List<CatalogItem> _allItems = new();

        private List<CatalogItem> _libraryItems = new();
        /// <summary>节点库当前展示的条目（已按搜索词与分类过滤）</summary>
        public List<CatalogItem> LibraryItems { get => _libraryItems; private set => Set(ref _libraryItems, value); }

        private List<CategoryChip> _libraryCategories = new();
        /// <summary>分类 chips（名称 + 命中数量 + 是否当前分类）</summary>
        public List<CategoryChip> LibraryCategories { get => _libraryCategories; private set => Set(ref _libraryCategories, value); }

        /// <summary>节点库分类 chip 的数据（View 只负责把每个 chip 画成一个按钮）</summary>
        public sealed class CategoryChip
        {
            public string Name { get; set; } = "";
            public int Count { get; set; }
            public bool Selected { get; set; }
            public string Text => Name + " " + Count;
        }

        private string _libraryCategory = "全部";
        /// <summary>当前分类（"全部" 或具体分类名）</summary>
        public string LibraryCategory
        {
            get => _libraryCategory;
            set
            {
                if (_libraryCategory == (value ?? "全部")) return;
                _libraryCategory = value ?? "全部";
                OnPropertyChanged();
                RefreshLibrary();
            }
        }

        private string _librarySearch = "";
        /// <summary>搜索词（150ms 防抖后再刷新列表）</summary>
        public string LibrarySearch
        {
            get => _librarySearch;
            set
            {
                if (!Set(ref _librarySearch, value ?? "")) return;
                _libSearchTimer.Stop();
                _libSearchTimer.Start();
            }
        }

        /// <summary>按搜索词 + 分类重算节点库列表与分类 chips</summary>
        public void RefreshLibrary()
        {
            if (_allItems.Count == 0) _allItems.AddRange(NodeCatalog.All);
            string q = (_librarySearch ?? "").Trim();
            var filtered = _allItems
                .Where(i => q.Length == 0 || (i.SearchKey ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            var chips = new List<CategoryChip>
            {
                new CategoryChip { Name = "全部", Count = filtered.Count, Selected = _libraryCategory == "全部" },
            };
            foreach (string c in NodeCatalog.CategoryOrder)
            {
                int count = filtered.Count(i => i.Category == c);
                if (count == 0) continue;
                chips.Add(new CategoryChip { Name = c, Count = count, Selected = _libraryCategory == c });
            }
            // 当前分类没有命中（搜索换了词）：退回「全部」，否则列表会空着让人以为节点库没了
            if (!chips.Any(x => x.Name == _libraryCategory))
            {
                _libraryCategory = "全部";
                foreach (var chip in chips) chip.Selected = chip.Name == "全部";
                OnPropertyChanged(nameof(LibraryCategory));
            }
            LibraryCategories = chips;

            LibraryItems = filtered
                .Where(i => _libraryCategory == "全部" || i.Category == _libraryCategory)
                .OrderBy(i => Array.IndexOf(NodeCatalog.CategoryOrder, i.Category))
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .Take(400).ToList();
        }

        // ==================== 节点增删改 ====================

        /// <summary>新节点的落点：所有节点最右侧再往右</summary>
        public Point NextFreeSpot()
        {
            double maxX = 40;
            foreach (var n in _graph.Nodes) maxX = Math.Max(maxX, n.X + 240);
            return new Point(maxX, 60);
        }

        /// <summary>从节点库添加一个节点（返回新节点 id；失败 -1）</summary>
        public int AddNode(CatalogItem item, double x, double y)
        {
            if (item == null) return -1;
            AutoNode node;
            if (item.Kind.HasValue) node = _graph.Add(item.Kind.Value, (float)x, (float)y);
            else
            {
                node = _graph.Add(AutoNodeKind.VisionOp, (float)x, (float)y);
                _graph.SetNodeOp(node.Id, item.OpName);
            }
            _selectedId = node.Id;                 // 新节点直接选中（画布重建时高亮）
            OnPropertyChanged(nameof(SelectedId));
            RaiseGraph();
            SetStatus(string.Format("已添加节点 #{0} {1}", node.Id, AutoNodeInfo.Title(node.Kind)));
            return node.Id;
        }

        /// <summary>删除节点（Delete 键 / 实例属性里的"删除该节点"）</summary>
        public void RemoveNode(int id)
        {
            if (id < 0) return;
            _graph.Remove(id);
            if (_selectedId == id)
            {
                _selectedId = -1;
                OnPropertyChanged(nameof(SelectedId));
            }
            RaiseGraph();
        }

        /// <summary>移动节点（画布拖动每帧调用；只改数据，View 自己挪控件与连线）</summary>
        public void MoveNode(int id, float x, float y)
        {
            var n = _graph.Get(id);
            if (n == null) return;
            n.X = x;
            n.Y = y;
        }

        /// <summary>把 from 的主出口连到 to（画布上"点源节点右侧圆点 → 点目标节点"）</summary>
        public void Connect(int from, int to)
        {
            var n = _graph.Get(from);
            if (n == null) return;
            n.NextId = to;
            EdgesChanged?.Invoke();
            SetStatus(string.Format("已连线 #{0} → #{1}（需要走“否”分支时，把副出口改到条件/循环节点上）", from, to));
        }

        /// <summary>改某个出口（实例属性里的下拉）：alt=true 改副出口</summary>
        public void SetExit(int nodeId, bool alt, int targetId)
        {
            var n = _graph.Get(nodeId);
            if (n == null) return;
            if (alt) n.AltNextId = targetId;
            else n.NextId = targetId;
            RaiseGraph();
        }

        /// <summary>写某个字符串槽（实例属性输入框）</summary>
        public void SetNodeString(int id, int slot, string text)
        {
            _graph.SetNodeString(id, slot, text);
            NodeSummaryChanged?.Invoke(id);
        }

        /// <summary>把节点参数数组补齐到该节点应有的长度（参数 schema 变了、或导入的旧图短一截时）</summary>
        public void NormalizeParams() => _graph.NormalizeParams();

        /// <summary>写某个参数值（检查器滑块/输入框）</summary>
        public void SetNodeParam(int id, int index, int value)
        {
            _graph.NormalizeParams();
            var n = _graph.Get(id);
            if (n?.Params == null || index >= n.Params.Length) return;
            n.Params[index] = value;
            NodeSummaryChanged?.Invoke(id);
        }

        /// <summary>写"变量引用"的两个参数（节点 id + 结果项）</summary>
        public void SetSetVarRef(int id, int refNodeId, int refItem)
        {
            _graph.NormalizeParams();
            var n = _graph.Get(id);
            if (n?.Params == null || n.Params.Length < 3) return;
            n.Params[1] = refNodeId;
            n.Params[2] = Math.Max(0, refItem);
        }

        /// <summary>导入模板图（读盘 + 写入节点）</summary>
        public bool SetNodeTemplate(int id, string imagePath)
        {
            try
            {
                using (var mat = VisionHelper.ImReadUnicode(imagePath, OpenCvSharp.ImreadModes.Color))
                {
                    if (mat == null || mat.Empty())
                    {
                        Error("这张图读不出来：" + imagePath);
                        return false;
                    }
                    _graph.SetNodeTemplate(id, mat);
                    SetStatus(string.Format("节点 #{0} 已导入模板 {1}x{2}", id, mat.Cols, mat.Rows));
                }
                RaiseGraph();
                return true;
            }
            catch (Exception ex)
            {
                Error(ex.Message);
                return false;
            }
        }

        /// <summary>清除模板图</summary>
        public void ClearNodeTemplate(int id)
        {
            _graph.SetNodeTemplate(id, null);
            RaiseGraph();
        }

        // ==================== 节点卡片文本 ====================

        /// <summary>这个节点是否用到模板图（卡片缩略图与"模板图"栏是否需要）</summary>
        public static bool NodeUsesTemplate(AutoNode n)
        {
            if (n == null) return false;
            if (n.Kind == AutoNodeKind.Match) return true;
            if (n.Kind == AutoNodeKind.WaitCondition)
                return n.Params == null || n.Params.Length == 0 || n.Params[0] == 1;   // 条件=模板命中
            if (n.Kind == AutoNodeKind.VisionOp && !string.IsNullOrWhiteSpace(n.OpName))
                return AutomationSupport.NeedsTemplate(VisionTaskRegistry.GetTask(n.OpName));
            return false;
        }

        /// <summary>画布上的一行摘要：关键内容 + 上次运行的耗时</summary>
        public string CanvasSummary(AutoNode n)
        {
            if (n == null) return "";
            string text;
            switch (n.Kind)
            {
                case AutoNodeKind.Capture:
                    text = _graph.GetNodeText(n.Id).Length > 0 ? "存图 → " + _graph.GetNodeText(n.Id) : "全屏截图";
                    break;
                case AutoNodeKind.CameraGrab:
                    {
                        // 画布上一眼看出"抓一帧"还是"抓一帧并存图去哪"：现场选错这一步，
                        // 监视墙就一直空着，而日志里只写"相机取图成功"，很难看出是没开存图
                        bool saveFrame = n.Params != null && n.Params.Length > 0 && n.Params[0] == 1;
                        string saveDir = _graph.GetNodeText(n.Id);
                        text = saveFrame
                            ? "存图 → " + (saveDir.Length > 0 ? saveDir : "程序目录\\运行记录")
                            : "抓一帧（不存图）";
                        break;
                    }
                case AutoNodeKind.Roi:
                    {
                        if (n.Params != null && n.Params.Length > 0 && n.Params[0] == 1)
                            text = "区域 ← 变量 " + (_graph.GetNodeText(n.Id).Length > 0 ? _graph.GetNodeText(n.Id) : "（未填）");
                        else if (n.Params != null && n.Params.Length >= 5)
                            text = string.Format("区域 {0},{1} {2}x{3}", n.Params[1], n.Params[2], n.Params[3], n.Params[4]);
                        else text = "区域（未设置）";
                        break;
                    }
                case AutoNodeKind.Match:
                    {
                        var t = _graph.GetNodeTemplate(n.Id);
                        string thr = n.Params != null && n.Params.Length > 0 ? n.Params[0] + "%" : "?";
                        text = string.Format("模板 {0}  阈值 {1}",
                            t == null || t.Empty() ? "（未导入）" : t.Cols + "x" + t.Rows, thr);
                        break;
                    }
                case AutoNodeKind.Ocr:
                    text = _graph.GetNodeText(n.Id).Length > 0 ? "→ " + _graph.GetNodeText(n.Id) : "识别文字进变量";
                    break;
                case AutoNodeKind.Click:
                    {
                        int src = n.Params != null && n.Params.Length > 0 ? n.Params[0] : 0;
                        text = src == 0 ? "来源：上次检测"
                            : string.Format("固定 ({0},{1})",
                                n.Params != null && n.Params.Length > 1 ? n.Params[1] : 0,
                                n.Params != null && n.Params.Length > 2 ? n.Params[2] : 0);
                        break;
                    }
                case AutoNodeKind.Key:
                    text = _graph.GetNodeText(n.Id).Length > 0 ? "\"" + Cut(_graph.GetNodeText(n.Id), 20) + "\"" : "（用全局文本槽）";
                    break;
                case AutoNodeKind.SetVar:
                    text = _graph.GetNodeText(n.Id).Length > 0 ? _graph.GetNodeText(n.Id) + " ← ..." : "（未填变量名）";
                    break;
                default:
                    {
                        var slots = AutoNodeInfo.StringSlots(n.Kind);
                        if (slots.Length > 0)
                        {
                            string s0 = _graph.GetNodeString(n.Id, 0) ?? "";
                            text = s0.Length > 0 ? Cut(s0, 26) : slots[0].Name + "（未填）";
                        }
                        else
                        {
                            text = n.Params == null || n.Params.Length == 0 ? ""
                                : string.Join("  ", n.Params.Take(2).Select(p => p.ToString(CultureInfo.InvariantCulture)));
                        }
                        break;
                    }
            }
            if (_result != null && _result.NodeTimes.TryGetValue(n.Id, out long elapsedMs))
            {
                text = string.Format("{0}   [{1}ms]", text, elapsedMs);
            }
            return text;
        }

        /// <summary>节点卡片 ToolTip：上一次该节点的处理结果摘要</summary>
        public string NodeTooltip(AutoNode n)
        {
            if (n == null) return "";
            string summary = _result != null && _result.NodeSummaries.TryGetValue(n.Id, out string s) ? s : "（还没运行过）";
            return string.Format("#{0} {1}\n\n上次结果：{2}", n.Id, AutoNodeInfo.Title(n.Kind), summary);
        }

        private static string Cut(string s, int len)
        {
            s = (s ?? "").Replace("\n", " ").Trim();
            return s.Length <= len ? s : s.Substring(0, len) + "…";
        }

        /// <summary>某个节点的卡片摘要文本（View 在"只更新一张卡片"时用）</summary>
        public string SummaryOf(int id)
        {
            var n = _graph.Get(id);
            return n == null ? "" : CanvasSummary(n);
        }

        // ==================== 图文件 / 自动布局 / 种子 ====================

        /// <summary>空图放 开始 → 结束，画布不至于一片空白</summary>
        public void SeedGraph()
        {
            if (_graph.Nodes.Count > 0) return;
            var st = _graph.Add(AutoNodeKind.Start, 60, 60);
            var en = _graph.Add(AutoNodeKind.End, 60, 200);
            st.NextId = en.Id;
        }

        /// <summary>按"从开始节点做广度分层"自动布局（悬空节点排最后）</summary>
        public void AutoLayout()
        {
            var start = _graph.Nodes.FirstOrDefault(n => n.Kind == AutoNodeKind.Start);
            if (start == null) { Error("没有“开始”节点，无法自动布局"); return; }

            var level = new Dictionary<int, int> { [start.Id] = 0 };
            var order = new List<int>();
            var q = new Queue<int>();
            q.Enqueue(start.Id);
            while (q.Count > 0)
            {
                int id = q.Dequeue();
                order.Add(id);
                var n = _graph.Get(id);
                if (n == null) continue;
                foreach (int nx in new[] { n.NextId, n.AltNextId })
                {
                    if (nx < 0 || _graph.Get(nx) == null) continue;
                    int lv = level[id] + 1;
                    if (!level.TryGetValue(nx, out int old) || lv > old) level[nx] = lv;
                    if (!order.Contains(nx)) q.Enqueue(nx);
                }
            }
            // 悬空节点放到最后
            foreach (var n in _graph.Nodes.Where(x => !level.ContainsKey(x.Id)))
            {
                level[n.Id] = level.Values.DefaultIfEmpty(0).Max() + 1;
                order.Add(n.Id);
            }

            var perLevel = new Dictionary<int, int>();
            foreach (int id in order)
            {
                var n = _graph.Get(id);
                if (n == null) continue;
                int lv = level.TryGetValue(id, out int l) ? l : 0;
                perLevel.TryGetValue(lv, out int row);
                perLevel[lv] = row + 1;
                n.X = 60 + lv * 270;
                // 行距必须大于节点高度（70）+ 连线可见的间隙：96 时上下节点只差 26px，
                // 折线挤在两个框之间，看起来像一堆叠起的方块（实机复现）
                n.Y = 60 + row * 112;
            }
            RaiseGraph();
            SetStatus("已按拓扑分层自动布局");
        }

        /// <summary>导出节点图 JSON（与旧版编辑器格式一致，保证与已有 .autograph.json 互通）</summary>
        public string ExportJson() => AutomationGraphIO.Export(_graph);

        /// <summary>保存节点图到指定路径（原子写 + 审计留痕）</summary>
        public bool SaveGraphTo(string path)
        {
            try
            {
                SafeFile.WriteAllText(path, ExportJson());
                AuditLog.Write("保存节点图", path + " / " + _graph.Nodes.Count + " 个节点");
                SetStatus("已保存：" + path);
                return true;
            }
            catch (Exception ex)
            {
                Error("保存失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>从指定路径加载节点图（替换当前图）</summary>
        public bool LoadGraphFrom(string path)
        {
            try
            {
                ImportJson(File.ReadAllText(path), null);
                SetStatus("已加载：" + path);
                return true;
            }
            catch (Exception ex)
            {
                Error("加载失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 把一段节点图 JSON 载入画布（内置示例 / 粘贴的 JSON 共用）；title 非空时按"载入示例"提示。
        /// 载入后立即校验一次，校验结果就在抽屉里，不用再点「校验」。
        /// </summary>
        public void ImportJson(string json, string title)
        {
            AutomationGraphIO.Import(_graph, json);
            _selectedId = -1;
            OnPropertyChanged(nameof(SelectedId));
            RaiseGraph();
            Validate();
            SetStatus(title == null
                ? "已载入节点图"
                : "已载入内置示例：" + title + "（干跑可安全试运行，真实执行会操作鼠标键盘）");
        }

        // ==================== 配方 ====================

        /// <summary>把所有节点的参数与输入内容存成配方文件</summary>
        public bool SaveRecipeTo(string path)
        {
            try
            {
                var data = new Dictionary<string, object>();
                foreach (var n in _graph.Nodes)
                {
                    data[n.Id.ToString(CultureInfo.InvariantCulture)] = new
                    {
                        kind = n.Kind.ToString(),
                        op = n.OpName,
                        @params = n.Params,
                        text = _graph.GetNodeText(n.Id),
                        key = _graph.GetNodeKey(n.Id),
                        s2 = _graph.GetNodeString(n.Id, 2),
                        s3 = _graph.GetNodeString(n.Id, 3),
                    };
                }
                SafeFile.WriteAllText(path,
                    Newtonsoft.Json.JsonConvert.SerializeObject(data, Newtonsoft.Json.Formatting.Indented));
                AuditLog.Write("保存配方", path);
                SetStatus("配方已保存：" + path);
                return true;
            }
            catch (Exception ex)
            {
                Error("配方保存失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>套用配方：按节点 id 匹配，批量覆盖参数/文本/键/槽</summary>
        public bool ApplyRecipeFrom(string path)
        {
            // 套用配方会批量覆盖节点参数：这是"把线调坏"的入口，必须工程师
            if (!AccessControl.IsEngineer)
            {
                AuditLog.Write("操作员被拦截", "套用配方");
                SetStatus("当前是「操作员」角色：套用配方需要工程师权限（到「设置」页切换）");
                return false;
            }
            try
            {
                var data = Newtonsoft.Json.JsonConvert
                    .DeserializeObject<Dictionary<string, Newtonsoft.Json.Linq.JObject>>(File.ReadAllText(path));
                int applied = 0;
                foreach (var kv in data)
                {
                    if (!int.TryParse(kv.Key, out int id)) continue;
                    var n = _graph.Get(id);
                    if (n == null) continue;
                    var p = kv.Value["params"]?.ToObject<int[]>();
                    if (p != null) n.Params = p;
                    string text = kv.Value.Value<string>("text");
                    string key = kv.Value.Value<string>("key");
                    if (text != null) _graph.SetNodeText(id, text);
                    if (key != null) _graph.SetNodeKey(id, key);
                    string s2 = kv.Value.Value<string>("s2");
                    string s3 = kv.Value.Value<string>("s3");
                    if (s2 != null) _graph.SetNodeString(id, 2, s2);
                    if (s3 != null) _graph.SetNodeString(id, 3, s3);
                    applied++;
                }
                RaiseGraph();
                SetStatus(string.Format("配方已套用：命中 {0} 个节点（按节点 id 匹配，结构不同时只套用同 id 的节点）", applied));
                return true;
            }
            catch (Exception ex)
            {
                Error("配方套用失败：" + ex.Message);
                return false;
            }
        }

        // ==================== 图编辑防抖自动备份 ====================

        /// <summary>改完图 900ms 不动就存一份到「图自动备份」，防止误操作丢图（只留最近 20 份）</summary>
        private void ScheduleAutoBackup()
        {
            _backupTimer.Stop();
            _backupTimer.Start();
        }

        private void AutoBackupGraph()
        {
            try
            {
                if (_graph.Nodes.Count == 0) return;      // 空图不备份
                string dir = Path.Combine(AppContext.BaseDirectory, "图自动备份");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "自动备份_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".json");
                SafeFile.WriteAllText(file, AutomationGraphIO.Export(_graph), new System.Text.UTF8Encoding(false));
                var old = Directory.GetFiles(dir, "自动备份_*.json")
                    .OrderByDescending(f => f, StringComparer.Ordinal).Skip(20).ToArray();
                foreach (var f in old)
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }   // 备份失败不影响编辑
        }

        // ==================== 校验 ====================

        /// <summary>一条校验结果（原来用匿名类型 + 反射取 NodeId，现在强类型）</summary>
        public sealed class IssueRow
        {
            public string TagText { get; set; } = "";
            public string Message { get; set; } = "";
            public int NodeId { get; set; }
        }

        private List<IssueRow> _issues = new();
        /// <summary>校验结果（绑定"校验结果"列表）</summary>
        public List<IssueRow> Issues { get => _issues; private set => Set(ref _issues, value); }

        private bool _hasErrors;
        /// <summary>本次校验是否有错误级问题（View 据此切到"校验结果"页签）</summary>
        public bool HasErrors { get => _hasErrors; private set => Set(ref _hasErrors, value); }

        private int _errorCount;
        public int ErrorCount { get => _errorCount; private set => Set(ref _errorCount, value); }

        /// <summary>跑一次校验：更新 Issues 与状态文本；返回 true=可以运行</summary>
        public bool Validate()
        {
            var issues = _graph.ValidateAll();
            Issues = issues.Select(i => new IssueRow
            {
                TagText = i.NodeId > 0 ? string.Format("[{0}] #{1}", i.LevelText, i.NodeId) : "[" + i.LevelText + "]",
                Message = i.Message,
                NodeId = i.NodeId,
            }).ToList();

            var errors = issues.Where(i => i.IsError).ToList();
            HasErrors = errors.Count > 0;
            ErrorCount = errors.Count;
            if (errors.Count > 0)
            {
                SetStatus(string.Format("校验不通过：{0} 条错误 —— 见下方校验结果", errors.Count));
                return false;
            }
            if (issues.Count > 0)
                SetStatus(string.Format("校验通过（另有 {0} 条提醒）", issues.Count));
            return true;
        }

        /// <summary>「校验」按钮：只校验并把结果写进抽屉</summary>
        public void ValidateNow()
        {
            if (Validate()) SetStatus("校验通过：可以直接运行");
        }

        // ==================== 运行 ====================

        /// <summary>干跑（只记日志，不真点鼠标/不发报文）</summary>
        private bool _dryRun = true;
        public bool DryRun
        {
            get => _dryRun;
            set
            {
                if (!Set(ref _dryRun, value)) return;
                AutomationContext.DryRun = value;
                CommHub.CommDryRun = value;   // 通信跟干跑一致：干跑期间不发报文、不写 PLC/OPC
            }
        }

        /// <summary>本轮是否在跑（等待期间会泵消息，用户可能再点一次「运行」）</summary>
        public bool IsRunning { get => _running; private set => Set(ref _running, value); }

        /// <summary>停止当前这轮运行：运行器每个节点开始前问一次，命中就退出</summary>
        public void StopRun()
        {
            if (!_running)
            {
                SetStatus("当前没有在运行");
                return;
            }
            _stopRequested = true;
            SetStatus("已请求停止：当前节点跑完就退出（等待中的节点会立即被打断）");
            AppLog.Info("自动化：用户点了「停止」");
        }

        /// <summary>单步：累加步数上限再跑（每点一次多跑一步）</summary>
        public void StepOnce()
        {
            _stepLimit = _stepLimit <= 0 ? 1 : _stepLimit + 1;
            SetStatus(string.Format("单步：本轮限制执行 {0} 步（再点“运行”恢复跑到底）", _stepLimit));
            _ = RunAsync(DryRun, _stepLimit);
        }

        /// <summary>
        /// 运行节点图（干跑/真实执行）。执行器在后台线程，界面保持可操作；
        /// 运行期由 View 订阅 RunStateChanged 锁掉所有会改图的入口（停止按钮除外）。
        /// </summary>
        public async Task RunAsync(bool dry, int stepLimit = 0)
        {
            // 重入会让一次运行套进另一次运行 —— 清日志、BeginRound、结果对象全被搅在一起
            if (_running)
            {
                SetStatus("正在运行，已忽略这次点击（等这一轮跑完再点）");
                return;
            }
            if (!Validate())
            {
                HasErrors = true;      // View 据此切到"校验结果"页签
                return;
            }
            if (stepLimit <= 0) _stepLimit = 0;

            _running = true;
            _stopRequested = false;     // 上一轮按的「停止」不能延续到这一轮
            IsRunning = true;
            RunStateChanged?.Invoke(true);
            try
            {
                ClearLog();
                AutomationContext.DryRun = dry;
                CommHub.CommDryRun = dry;
                AutomationContext.BeginRound();
                RunRecorder.Begin();
                // 等待期间（等待条件/重试间隔/鼠标稳定）也能被「停止」打断：钩子指向本轮的停止标志
                UiWait.ShouldAbort = () => _stopRequested;

                SetStatus(dry ? "干跑中…（界面可正常操作，改图入口已锁定）" : "★真实执行中★ 点「停止」可中止（改图入口已锁定）");
                // 让状态栏先画出来，再开始跑
                Application.Current?.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);

                // 节点图在后台线程执行：失败/中止都通过 result 带回，日志走线程安全的缓冲
                // stepLimit>0 表示这次是「单步」限步：到上限是暂停，执行器不能再报成"死循环"
                bool stepMode = stepLimit > 0;
                var result = await Task.Run(() => AutomationRunner.Run(_graph,
                    stepMode ? stepLimit : 2000, AppendLog, () => _stopRequested, stepMode));
                _result?.DisposeImages();
                MatImage.ResetCache();          // 上一轮的图已释放，位图缓存不能继续引用它
                _result = result;

                UpdateStats(result);
                UpdatePreview(result);
                foreach (var n in _graph.Nodes) NodeSummaryChanged?.Invoke(n.Id);   // 结构没变：只刷摘要

                // 留档要写 graph/trace/event/final.png + 每节点 PNG（PNG 编码是重活）。
                // 放后台线程做，并等它写完再收尾。图形对象仍归 result 所有，下一轮开头才 Dispose。
                double mmPerPixel = AutomationContext.MmPerPixel;
                var lines = result.Lines.ToArray();
                string dir = await Task.Run(() => RunRecorder.Save(_graph, result, lines, mmPerPixel));
                RefreshRecords();

                // 本轮结果图（含每节点 PNG）已落盘：通知监视墙自动刷新，
                // 生产时墙上就能看到这一轮的定位图/AOI 图，不需要人去点「刷新」。
                // 信号内部吞掉订阅方异常，刷墙失败不会影响本轮运行结论。
                MontageRefreshSignal.Raise("工作流");

                // 用户按「停止」结束的，不能报成"完成"也不能报成"中止+错误文本"
                bool stoppedByUser = result.Error == "已按「停止」中止";
                // 单步到上限是"暂停"：不进"中止"分支（否则状态栏读起来像流程连错了）
                bool stepPaused = stepMode && result.Error != null && result.Error.StartsWith("单步：", StringComparison.Ordinal);
                SetStatus(string.Format("{0}：{1} 步 / {2} 个动作 / {3}ms{4}   记录：{5}",
                    stepPaused ? "单步暂停" : stoppedByUser ? "已停止" : (dry ? "干跑完成" : "真实执行完成"),
                    result.Steps, result.Actions, result.TotalMs,
                    stoppedByUser || stepPaused || string.IsNullOrEmpty(result.Error) ? "" : "  中止：" + result.Error,
                    dir));
            }
            catch (Exception ex)
            {
                // 执行器内部已把算子异常转成 result.Error；能漏到这里的都是运行级故障（OOM/线程状态错乱等）
                SetStatus("运行失败：" + ex.Message);
                AppendLog("!! 运行失败：" + ex.Message);
                AppLog.Error("自动化：本轮运行抛出未处理异常", ex);
            }
            finally
            {
                // 摘掉停止钩子：下一轮/其它流程别看到上一轮的标志
                UiWait.ShouldAbort = null;
                FlushLog();
                _running = false;
                IsRunning = false;
                RunStateChanged?.Invoke(false);
            }
        }

        // ==================== 运行结果 ====================

        private string _statVerdict = "—";
        /// <summary>统计：总判定</summary>
        public string StatVerdict { get => _statVerdict; private set => Set(ref _statVerdict, value); }

        private string _verdictBrushKey = "FgDim";
        /// <summary>判定文字该用的资源键（"Ok"/"Ng"/"FgDim"），View 据此设颜色</summary>
        public string VerdictBrushKey { get => _verdictBrushKey; private set => Set(ref _verdictBrushKey, value); }

        private string _statMs = "—";
        /// <summary>统计：总耗时</summary>
        public string StatMs { get => _statMs; private set => Set(ref _statMs, value); }

        private string _statSteps = "—";
        /// <summary>统计：步数 / 动作</summary>
        public string StatSteps { get => _statSteps; private set => Set(ref _statSteps, value); }

        private string _statSkip = "—";
        /// <summary>统计：跳过 / 失败</summary>
        public string StatSkip { get => _statSkip; private set => Set(ref _statSkip, value); }

        private string _statNote = "";
        /// <summary>统计补充说明</summary>
        public string StatNote { get => _statNote; private set => Set(ref _statNote, value); }

        private string _previewCaption = "选中节点后显示它的处理结果";
        /// <summary>预览区标题（选中节点后显示它的处理结果）</summary>
        public string PreviewCaption { get => _previewCaption; private set => Set(ref _previewCaption, value); }

        private ImageSource _previewImage;
        /// <summary>预览图（绑定 Image.Source）</summary>
        public ImageSource PreviewImage { get => _previewImage; private set => Set(ref _previewImage, value); }

        private void UpdateStats(AutomationRunResult r)
        {
            string verdict = AutomationContext.FinalVerdict;
            // 单步到上限是"跑一步停下"，不是出错：判定卡不能写"中止"、失败计数不能记 1
            bool stepPaused = r.Error != null && r.Error.StartsWith("单步：", StringComparison.Ordinal);
            StatVerdict = verdict.Length == 0
                ? (stepPaused ? "已暂停" : (r.Ok ? "未判定" : "中止"))
                : verdict;
            VerdictBrushKey = stepPaused ? "FgDim"
                : verdict == "NG" || !r.Ok ? "Ng" : verdict == "OK" ? "Ok" : "FgDim";
            StatMs = r.TotalMs + " ms";
            StatSteps = string.Format("{0} / {1}", r.Steps, r.Actions);
            StatSkip = string.Format("{0} / {1}", r.SkippedActions, r.Ok || stepPaused ? 0 : 1);
            StatNote = string.IsNullOrEmpty(r.Error)
                ? string.Format("规则 {0} 条，不通过 {1} 条；变量 {2} 个",
                    AutomationContext.RuleResults.Count,
                    AutomationContext.RuleResults.Count(x => !x.Ok),
                    AutomationContext.Variables.Count)
                // 单步暂停的说明本身就以「单步：」开头，别再叠一个「暂停：」
                : (stepPaused
                    ? (r.Error.StartsWith("单步：", StringComparison.Ordinal) ? "" : "暂停：")
                    : "中止原因：") + r.Error;
        }

        /// <summary>取结果图：选中节点优先（看它自己的处理结果），否则最终结果图/输入图</summary>
        private void UpdatePreview(AutomationRunResult r)
        {
            if (r == null)
            {
                PreviewImage = null;
                PreviewCaption = "还没运行";
                return;
            }
            OpenCvSharp.Mat src;
            string what;
            if (_selectedId > 0 && r.NodeImages.TryGetValue(_selectedId, out var nodeImg))
            {
                src = nodeImg;
                what = string.Format("节点 #{0} 的处理结果", _selectedId);
            }
            else
            {
                src = r.FinalImage ?? r.InputImage;
                what = r.FinalImage != null ? "最终结果图" : "输入图像";
            }
            PreviewImage = MatImage.ToBitmapSource(src);
            PreviewCaption = src == null
                ? "这张图取不到"
                : string.Format("{0}  {1}x{2}", what, src.Cols, src.Rows);
        }

        /// <summary>选中节点变化后刷新预览（看该节点上次的处理结果）</summary>
        public void RefreshPreviewForSelection() => UpdatePreview(_result);

        // ==================== 运行记录 ====================

        /// <summary>一条运行记录（原来用匿名类型 + 反射取 Dir，现在强类型）</summary>
        public sealed class RecordRow
        {
            public string Title { get; set; } = "";
            public string Sub { get; set; } = "";
            public string Dir { get; set; } = "";
        }

        private List<RecordRow> _records = new();
        /// <summary>运行记录列表（只列目录：解析 event.json 要读几十个文件，放每轮运行后会卡）</summary>
        public List<RecordRow> Records { get => _records; private set => Set(ref _records, value); }

        /// <summary>刷新运行记录列表</summary>
        public void RefreshRecords()
        {
            try
            {
                Records = RunRecorder.ListFast(80).Select(r => new RecordRow
                {
                    // 没有摘要的老记录如实写"未记录"：显示"0ms 0 步"会与状态栏的真实步数矛盾
                    Title = string.Format("{0}  {1}  {2}",
                        r.Time.ToString("MM-dd HH:mm:ss"),
                        r.Verdict.Length > 0 ? r.Verdict
                            : r.Error != null && r.Error.StartsWith("单步：", StringComparison.Ordinal) ? "已暂停"
                            : (r.Ok ? "完成" : "失败"),
                        r.Steps > 0 || r.TotalMs > 0
                            ? string.Format("{0}ms  {1} 步", r.TotalMs, r.Steps)
                            : "步数未记录"),
                    Sub = r.Dir,
                    Dir = r.Dir,
                }).ToList();
            }
            catch (Exception ex)
            {
                AppLog.Warn("读取运行记录失败", ex);
            }
        }

        /// <summary>打开运行记录根目录</summary>
        private void OpenRecDir()
        {
            try
            {
                Directory.CreateDirectory(RunRecorder.RootDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = RunRecorder.RootDir,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex) { Error(ex.Message); }
        }

        /// <summary>在资源管理器里打开一条运行记录目录（View 的双击调用）</summary>
        public void OpenRecordDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex) { Error(ex.Message); }
        }

        // ==================== 日志 ====================

        private string _logText = "";
        /// <summary>运行日志（TextBox 绑定，由 VM 按帧整体刷新）</summary>
        public string LogText { get => _logText; set => Set(ref _logText, value); }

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
            LogFlushed?.Invoke();
            return true;
        }

        /// <summary>清空日志（新一轮开始前）：缓冲与显示一起清，别让上一轮残留半截</summary>
        public void ClearLog()
        {
            lock (_logLock) _logBuf.Clear();
            LogText = "";
        }

        // ==================== 命令 ====================

        /// <summary>打开运行记录目录</summary>
        public System.Windows.Input.ICommand OpenRecDirCommand { get; }

        /// <summary>刷新运行记录列表</summary>
        public System.Windows.Input.ICommand RefreshRecCommand { get; }
    }
}
