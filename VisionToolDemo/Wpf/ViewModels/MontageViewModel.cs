using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using VisionToolDemo.Vision.External;
using VisionToolDemo.Vision.Monitor;
using VisionToolDemo.Wpf.Mvvm;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 监视墙一个格子。它只存"这一格该看什么"和"现在显示什么"，
    /// 取图/解码由 <see cref="MontageViewModel"/> 统一在后台做（格子不碰 IO，便于测试与避免重复读盘）。
    /// </summary>
    public class MontageCell : ViewModelBase
    {
        private string _label = "";
        private int _sourceIndex;
        private string _filter = "";
        private int _newest = 1;
        private string _filePath = "";
        private ImageSource _image;
        private string _info = "（未刷新）";
        private string _hint = "";
        private string _lastPath = "";
        private string _traySlot = "";
        private bool _labelReadOnly;
        private bool _cellSettingsOpen;

        public MontageCell(int index)
        {
            Index = index;
            Label = "格 " + index;
        }

        public int Index { get; }

        /// <summary>格子上方的名字（现场写「定位图」「AOI 图」「工位3」）</summary>
        public string Label { get => _label; set => Set(ref _label, value); }

        /// <summary>0=目录里第 N 新（生产时最常用）1=固定文件 2=相机实时帧</summary>
        public int SourceIndex { get => _sourceIndex; set { if (Set(ref _sourceIndex, value)) OnPropertyChanged(nameof(SourceText)); } }

        /// <summary>来源的中文说明（界面上只读显示，避免用户去猜数字含义）</summary>
        public string SourceText => _sourceIndex switch
        {
            1 => "固定文件",
            2 => "相机实时",
            _ => "目录第N新",
        };

        /// <summary>本格筛选（留空 = 用页面上的全局筛选）</summary>
        public string Filter { get => _filter; set => Set(ref _filter, value); }

        /// <summary>第几新（1 = 最新）；源=目录时用</summary>
        public int Newest { get => _newest; set => Set(ref _newest, Math.Clamp(value, 1, 50)); }

        /// <summary>源=固定文件时的完整路径</summary>
        public string FilePath { get => _filePath; set => Set(ref _filePath, value); }

        public ImageSource Image { get => _image; set { if (Set(ref _image, value)) OnPropertyChanged(nameof(HasImage)); } }

        /// <summary>文件名与时间（现场靠它判断"这是不是刚跑的那件"）</summary>
        public string Info { get => _info; set => Set(ref _info, value); }

        /// <summary>没图时的占位说明</summary>
        public string Hint { get => _hint; set { if (Set(ref _hint, value)) OnPropertyChanged(nameof(HasImage)); } }

        public bool HasImage => _image != null;

        /// <summary>托盘位号（托盘模式下自动算出，如 A3；空 = 不在托盘模式）。
        /// 这是"这一格是托盘哪个穴位"的唯一依据：取图、标签、信息行都用它，不另存一份。</summary>
        public string TraySlot { get => _traySlot; set => Set(ref _traySlot, value ?? ""); }

        /// <summary>标签是否只读：托盘模式下位号由布局算出来，不允许手改（手改就会与取图口径错位）</summary>
        public bool LabelReadOnly { get => _labelReadOnly; set => Set(ref _labelReadOnly, value); }

        /// <summary>这一格的设置面板是否展开（点 ⚙ 切换）。
        /// 只影响界面，不进配置文件：换班次重新打开还是干净的阵列。
        /// 用页内展开而不是 Popup：自绘标题栏窗口里 Popup 会被算成很小一块，点开后看不见内容。</summary>
        public bool CellSettingsOpen { get => _cellSettingsOpen; set => Set(ref _cellSettingsOpen, value); }

        /// <summary>这一格最近一次取到的图像文件路径（空 = 相机实时帧或没取到）。
        /// 双击放大时用它按原图重新解码：缩略图只有 640 像素，直接放大就糊了。</summary>
        public string LastPath { get => _lastPath; internal set => _lastPath = value ?? ""; }

        /// <summary>选固定文件（命令由宿主注入回调，避免格子里出现界面对话框）</summary>
        public System.Windows.Input.ICommand BrowseCommand { get; set; }

        /// <summary>只刷新这一格</summary>
        public System.Windows.Input.ICommand RefreshCommand { get; set; }

        /// <summary>打开这一格当前显示的图所在文件夹（现场要拿原图看细节时用）</summary>
        public System.Windows.Input.ICommand OpenFolderCommand { get; set; }

        internal void ShowImage(ImageSource image, string info, string hint, string path = "")
        {
            Image = image;
            Info = info;
            Hint = hint;
            LastPath = path;
        }

        internal MontageCellConfig ToConfig() => new()
        {
            Source = SourceIndex,
            Label = Label ?? "",
            Filter = Filter ?? "",
            Newest = Newest,
            FilePath = FilePath ?? "",
        };

        internal void FromConfig(MontageCellConfig c)
        {
            if (c == null) return;
            SourceIndex = Math.Clamp(c.Source, 0, 2);
            Label = c.Label ?? Label;
            Filter = c.Filter ?? "";
            Newest = Math.Clamp(c.Newest <= 0 ? 1 : c.Newest, 1, 50);
            FilePath = c.FilePath ?? "";
        }
    }

    /// <summary>
    /// 监视墙（图像墙）ViewModel：生产时把「定位图像」和「AOI 图像」按可编辑的阵列同屏刷新。
    ///
    /// 为什么需要这个界面（现场原话）：整链跑起来以后，人只能看结果面板上的数字，
    /// 定位框偏了、AOI 图上多了一块脏污、某一件图根本没存下来 —— 这些都要靠眼睛看。
    /// 但没有图像墙时，只能一张张去目录里点开，生产节拍一快就完全跟不上。
    ///
    /// 设计取舍（都为了"能用"而不是"好看"）：
    ///   · **取图口径只有一个**：目录里"第 N 新"（<see cref="MontagePicker"/>），
    ///     定位图与 AOI 图用同一套排序，不会出现"第 7 件定位配第 6 件 AOI"的错位；
    ///   · **阵列可编辑**：行 1~6 × 列 1~8，改了就重建格子并记住每格配置（换回原尺寸配置还在）；
    ///   · **每格可配来源**：目录第 N 新 / 固定文件 / 相机实时帧（调机时看实时画面最有用）；
    ///   · **刷新是手动的，也可定时**：默认不自动刷新（生产时乱刷会吃 CPU 与磁盘），
    ///     要看实时趋势再勾「自动刷新」；
    ///   · 缩略图按 640 像素解码：12 格 × 原图（5000×4000）会直接吃掉几个 G，界面必然卡死。
    /// </summary>
    public class MontageViewModel : ViewModelBase
    {
        /// <summary>每格缩略图的最大边长（像素）。按显示宽度 400 左右留了余量，放大时不糊。</summary>
        public const int ThumbMaxSide = 640;

        private readonly string _configPath;
        private DispatcherTimer _timer;
        private bool _busy;
        private int _rows = 2;
        private int _columns = 2;
        private string _rootDir = "";
        private string _fileFilter = "*.png;*.jpg;*.jpeg;*.bmp";
        private bool _includeSubDirs = true;
        private bool _autoRefresh;
        private int _intervalSeconds = 5;
        private bool _trayMode = true;
        private int _slotStyle = MontagePicker.SlotStyleLetterRow;
        private string _slotPrefix = "";
        private string _status = "就绪";
        private string _cellCountText = "";
        private int _productCount = 4;
        private bool _showSettings = true;
        private bool _followRun = true;
        private bool _visible;
        private bool _refreshQueued;      // 正在刷时又来了一轮流程：这一轮刷完再刷一次
        private bool _pendingRefresh;     // 页面不在前台时攒下的刷新请求

        public MontageViewModel() : this(MontageConfigFile.DefaultPath) { }

        /// <summary>
        /// 指定配置文件的构造（测试专用）：单测会改行/列触发 SaveConfig，
        /// 用现场路径就会把操作员的监视墙布局写坏，所以测试一律走临时文件。
        /// </summary>
        public MontageViewModel(string configPath)
        {
            _configPath = string.IsNullOrWhiteSpace(configPath) ? MontageConfigFile.DefaultPath : configPath;
            RefreshCommand = new RelayCommand(_ => RefreshAll());
            BrowseDirCommand = new RelayCommand(_ => BrowseDir());
            OpenRootCommand = new RelayCommand(_ => OpenRoot());
            ApplyToAllCommand = new RelayCommand(_ => ApplyFirstCellToAll());
            ClearImagesCommand = new RelayCommand(_ => ClearImages());
            ArrangeByProductCountCommand = new RelayCommand(_ => ArrangeByProductCount());

            _rootDir = DefaultRootDir();
            LoadConfig();
            RebuildCells();
            _cellCountText = DescribeCount();

            // 生产时墙要跟着流程走：工作流/流水线每跑完一轮发一次信号，这里自动取图。
            // 订阅挂在 VM 上（=页面实例=主窗口寿命），不需要取消；页面没创建过就没有订阅者，流程照跑。
            MontageRefreshSignal.RoundCompleted += OnRoundCompleted;
        }

        // ===================== 命令 =====================

        public System.Windows.Input.ICommand RefreshCommand { get; }

        public System.Windows.Input.ICommand BrowseDirCommand { get; }

        public System.Windows.Input.ICommand OpenRootCommand { get; }

        /// <summary>把第 1 格的来源/筛选/第几新应用到全部格子（成对布置定位图与 AOI 图时省事）</summary>
        public System.Windows.Input.ICommand ApplyToAllCommand { get; }

        public System.Windows.Input.ICommand ClearImagesCommand { get; }

        /// <summary>按「托盘里实际有几个产品」自动排阵列（行/列由软件算，现场不用试）</summary>
        public System.Windows.Input.ICommand ArrangeByProductCountCommand { get; }

        // ===================== 阵列与来源 =====================

        /// <summary>
        /// 托盘里的实际产品数（只用于「按产品数排布」，不参与取图）。
        /// 现场换托盘时只需改这个数：6 个产品自动排 2 行 3 列，7 个排 2 行 4 列，
        /// 而不是让人去猜"到底该填几行几列"。
        /// </summary>
        public int ProductCount
        {
            get => _productCount;
            set => Set(ref _productCount, Math.Clamp(value, 1, MontageConfigFile.MaxRows * MontageConfigFile.MaxColumns));
        }

        /// <summary>是否展开顶部设置条（关掉后阵列占满整页，纯粹当监视墙用）</summary>
        public bool ShowSettings
        {
            get => _showSettings;
            set => Set(ref _showSettings, value);
        }

        /// <summary>
        /// 托盘阵列模式（默认开）：格子标签 = 托盘位号（按布局自动算），取图 = "该位号最新一张"。
        ///
        /// 为什么默认开：生产上图像墙要回答的就是"托盘这一盘第 2 格的产品定位准不准"，
        /// 而不是"目录里第 7 新的图长什么样"。前者能直接对上机械手/贴标机的位号，
        /// 后者只是按时间顺序摆图，一旦缺一张，后面所有格子全会错位一格 —— 人眼看不出错位。
        /// </summary>
        public bool TrayMode
        {
            get => _trayMode;
            set
            {
                if (!Set(ref _trayMode, value)) return;
                ApplyTrayLayout();
                SaveConfig();
                Status = value ? "已切到托盘阵列：标签=位号，取图按位号匹配" : "已切回按时间取图（第 N 新）";
            }
        }

        /// <summary>位号样式：0=字母行+数字列(A1) 1=纯顺序号 2=数字行+字母列(1A)</summary>
        public int SlotStyle
        {
            get => _slotStyle;
            set
            {
                int v = Math.Clamp(value, 0, 2);
                if (!Set(ref _slotStyle, v)) return;
                ApplyTrayLayout();
                SaveConfig();
            }
        }

        /// <summary>位号前缀（文件名里位号前面固定带的词，如「位」「Pos」；也会拼进标签）</summary>
        public string SlotPrefix
        {
            get => _slotPrefix;
            set
            {
                if (!Set(ref _slotPrefix, value ?? "")) return;
                ApplyTrayLayout();
                SaveConfig();
            }
        }

        /// <summary>阵列行数（1~6）</summary>
        public int Rows
        {
            get => _rows;
            set
            {
                int v = Math.Clamp(value, 1, MontageConfigFile.MaxRows);
                if (!Set(ref _rows, v)) return;
                RebuildCells();
                // 走属性而不是直接赋字段：直接赋 _cellCountText 不触发 PropertyChanged，
                // 界面上的"N 行 × M 列 = K 格"就停在初始值，跟旁边的行/列输入框对不上
                CellCountText = DescribeCount();
                // 底部的"已刷新 x/y 格 · 缺位号…"是上一轮的结果，重排后必须作废，
                // 否则格子已经变成 10 个、状态栏还写着"0/8 格 · 缺位号 A1…D2"
                Status = string.Format("已按 {0} 行 × {1} 列重排 {2} 格，点「刷新」取图", _rows, _columns, Cells.Count);
                SaveConfig();
            }
        }

        /// <summary>阵列列数（1~8）</summary>
        public int Columns
        {
            get => _columns;
            set
            {
                int v = Math.Clamp(value, 1, MontageConfigFile.MaxColumns);
                if (!Set(ref _columns, v)) return;
                RebuildCells();
                CellCountText = DescribeCount();
                Status = string.Format("已按 {0} 行 × {1} 列重排 {2} 格，点「刷新」取图", _rows, _columns, Cells.Count);
                SaveConfig();
            }
        }

        /// <summary>格子集合（界面用 UniformGrid 按住行/列排布）</summary>
        public ObservableCollection<MontageCell> Cells { get; } = new();

        /// <summary>阵列说明（如「3 行 × 4 列 = 12 格」）</summary>
        public string CellCountText { get => _cellCountText; private set => Set(ref _cellCountText, value); }

        /// <summary>看图目录（生产时通常是批量结果图目录或运行记录目录）</summary>
        public string RootDir
        {
            get => _rootDir;
            set
            {
                if (!Set(ref _rootDir, value)) return;
                SaveConfig();
            }
        }

        /// <summary>全局文件名筛选（支持 `*.png;*.jpg` 与 `定位_*.png|AOI_*.png`）</summary>
        public string FileFilter
        {
            get => _fileFilter;
            set
            {
                if (!Set(ref _fileFilter, value)) return;
                SaveConfig();
            }
        }

        /// <summary>是否连子目录一起看（运行记录是按轮次分子目录的）</summary>
        public bool IncludeSubDirs
        {
            get => _includeSubDirs;
            set
            {
                if (!Set(ref _includeSubDirs, value)) return;
                SaveConfig();
            }
        }

        /// <summary>自动刷新开关（默认关：生产时定时刷会持续读盘）</summary>
        public bool AutoRefresh
        {
            get => _autoRefresh;
            set
            {
                if (!Set(ref _autoRefresh, value)) return;
                SyncTimer();
                SaveConfig();
            }
        }

        /// <summary>自动刷新间隔（秒，1~120）</summary>
        public int IntervalSeconds
        {
            get => _intervalSeconds;
            set
            {
                int v = Math.Clamp(value, 1, 120);
                if (!Set(ref _intervalSeconds, v)) return;
                SyncTimer();
                SaveConfig();
            }
        }

        /// <summary>
        /// 跟随流程刷新（默认开）：工作流/流水线每跑完一轮自动取图，生产时不用人去点。
        /// 关掉之后只有「刷新」按钮、每格 ↻ 与定时刷新会取图（调机时不想被刷就关）。
        /// </summary>
        public bool FollowRun
        {
            get => _followRun;
            set
            {
                if (!Set(ref _followRun, value)) return;
                SaveConfig();
                if (value)
                {
                    // 打开时把离开页面期间攒下的请求补一次，否则要等到下一轮才有图
                    if (_pendingRefresh)
                    {
                        _pendingRefresh = false;
                        if (_visible) RefreshAll();
                    }
                    Status = "已开启跟随流程：每跑完一轮自动刷新监视墙";
                }
                else
                {
                    Status = "已关闭跟随流程：只在点刷新或定时刷新时取图";
                }
            }
        }

        /// <summary>状态栏文字（刷新了什么、失败原因都写这里）</summary>
        public string Status { get => _status; private set => Set(ref _status, value); }

        /// <summary>页面说明（现场自解释，不要把用法写在说明书里就完事）</summary>
        public string HelpText =>
            "看生产时的定位图与 AOI 图：填目录与筛选（如 定位_*.png / AOI_*.png），点刷新即可同屏对比。\n" +
            "托盘阵列（默认开）：行/列就是托盘布局，每格标题自动是位号（A1、A2…），取「该位号最新一张」——\n" +
            "文件名里要带位号（如 定位_A3_0007.png），否则这一格会显示「没匹配到」，状态栏会点名缺哪几个位号。\n" +
            "换托盘时不用手算行列：填「产品数」点「排阵列」，6 个产品自动排 2 行 3 列。\n" +
            "每格右上角四个按钮：刷新本格 / 设置（来源·筛选·第几新·选文件）/ 看原图 / 打开该图文件夹；双击格子同样看原图（滚轮缩放、拖动平移）。\n" +
            "行 1~6、列 1~8；关掉顶部设置条可让阵列占满整页。默认不自动刷新，要盯趋势再勾。\n" +
            "「跟随流程刷新」（默认开）：工作流/流水线每跑完一轮，墙自动刷新一次，生产时不用人点；\n" +
            "页面不在前台时先攒着，切回来补刷一次；调机不想被刷就取消勾选。";

        // ===================== 生命周期 =====================

        /// <summary>页面被切换显示时调用（首次自动刷新 + 按需启动定时器 + 补刷离开期间攒下的轮次）</summary>
        public void OnShown()
        {
            _visible = true;
            if (_pendingRefresh && _followRun)
            {
                // 在别的页面时流程跑过几轮，切回来先补刷一次，不要让墙上停在旧图
                _pendingRefresh = false;
                RefreshAll();
            }
            else if (Cells.All(c => !c.HasImage))
            {
                RefreshAll();
            }
            SyncTimer();
        }

        /// <summary>页面离开时调用：停掉定时器，避免在别的页面上继续读盘</summary>
        public void OnHidden()
        {
            _visible = false;
            _timer?.Stop();
        }

        /// <summary>
        /// 流程跑完一轮（工作流 / 流水线）时的回调。
        /// 注意：这个回调可能在后台线程上，真正取图一律回到 UI 线程做。
        /// </summary>
        private void OnRoundCompleted(string source)
        {
            MontageRefreshAction action = MontageRefreshSignal.Decide(_followRun, _visible, _busy);
            switch (action)
            {
                case MontageRefreshAction.RefreshNow:
                    OnUi(() =>
                    {
                        Status = "流程跑完一轮（" + source + "），自动刷新…";
                        RefreshAll();
                    });
                    break;
                case MontageRefreshAction.Queue:
                    _refreshQueued = true;
                    break;
                case MontageRefreshAction.Defer:
                    _pendingRefresh = true;
                    break;
            }
        }

        // ===================== 格子构建 =====================

        private void RebuildCells()
        {
            int need = _rows * _columns;
            // 记住已有格子的配置：改阵列再改回来时不能丢现场配好的标签与筛选
            var old = Cells.Select(c => c.ToConfig()).ToList();

            Cells.Clear();
            for (int i = 0; i < need; i++)
            {
                var cell = new MontageCell(i + 1);
                if (i < old.Count) cell.FromConfig(old[i]);
                else ApplyDefaultLayout(cell, i);
                cell.BrowseCommand = new RelayCommand(_ => BrowseCellFile(cell));
                cell.RefreshCommand = new RelayCommand(_ => RefreshOne(cell));
                cell.OpenFolderCommand = new RelayCommand(_ => OpenCellFolder(cell));
                Cells.Add(cell);
            }
            ApplyTrayLayout();
        }

        /// <summary>
        /// 按当前布局重算每格的位号与标签。
        ///
        /// 只在"布局/样式/前缀/开关"变化时调用：托盘模式打开时标签一律由位号覆盖（只读），
        /// 关掉时保留现有文字但解禁编辑 —— 现场会先把托盘标签摆好，再切回按时间看图对比。
        /// </summary>
        private void ApplyTrayLayout()
        {
            int cols = Math.Max(1, _columns);
            for (int i = 0; i < Cells.Count; i++)
            {
                MontageCell c = Cells[i];
                if (!_trayMode)
                {
                    c.TraySlot = "";
                    c.LabelReadOnly = false;
                    continue;
                }
                c.TraySlot = MontagePicker.SlotLabel(i / cols, i % cols, cols, _slotStyle, _slotPrefix);
                c.Label = c.TraySlot;
                c.LabelReadOnly = true;
            }
        }

        /// <summary>
        /// 空白格的默认布置：奇数格=定位图、偶数格= AOI 图，第 1 新。
        /// 现场最常见的用法就是这两种图成对看，默认摆好能省一轮配置。
        /// </summary>
        private static void ApplyDefaultLayout(MontageCell cell, int index)
        {
            bool locate = index % 2 == 0;
            cell.Label = locate ? "定位图" : "AOI 图";
            cell.SourceIndex = 0;
            cell.Filter = "";
            cell.Newest = 1;
        }

        private string DescribeCount() => string.Format("{0} 行 × {1} 列 = {2} 格", _rows, _columns, _rows * _columns);

        /// <summary>
        /// 按产品数一次排好阵列：行/列只在这里统一改一次，
        /// 避免「先改行再改列」中间态建出一批错位的格子（中间态还会各存一次配置）。
        /// </summary>
        private void ArrangeByProductCount()
        {
            MontagePicker.BestGridFor(_productCount, MontageConfigFile.MaxRows, MontageConfigFile.MaxColumns,
                out int rows, out int cols);
            bool changed = false;
            if (rows != _rows)
            {
                _rows = rows;
                OnPropertyChanged(nameof(Rows));
                changed = true;
            }
            if (cols != _columns)
            {
                _columns = cols;
                OnPropertyChanged(nameof(Columns));
                changed = true;
            }
            if (changed)
            {
                RebuildCells();
                CellCountText = DescribeCount();
                SaveConfig();
            }
            string range = _trayMode && Cells.Count > 0
                ? string.Format("（位号 {0} … {1}）", Cells[0].TraySlot, Cells[Cells.Count - 1].TraySlot)
                : "";
            Status = string.Format("已按 {0} 个产品排成 {1} 行 × {2} 列{3}", _productCount, _rows, _columns, range);
        }

        // ===================== 刷新 =====================

        private void RefreshAll()
        {
            if (_busy) return;
            _busy = true;
            Status = "正在刷新 " + Cells.Count + " 格…";

            string root = RootDir;
            string globalFilter = FileFilter;
            bool sub = IncludeSubDirs;
            bool tray = _trayMode;
            var jobs = Cells.Select(c => new Job
            {
                Source = c.SourceIndex,
                Filter = string.IsNullOrWhiteSpace(c.Filter) ? globalFilter : c.Filter,
                Newest = c.Newest,
                File = c.FilePath,
                Slot = tray ? c.TraySlot : "",
            }).ToList();

            Task.Run(() =>
            {
                var results = new List<Loaded>(jobs.Count);
                foreach (Job j in jobs) results.Add(Load(j, root, sub));
                OnUi(() =>
                {
                    for (int i = 0; i < Cells.Count && i < results.Count; i++)
                        Cells[i].ShowImage(results[i].Image, results[i].Info, results[i].Hint, results[i].Path);
                    int ok = results.Count(r => r.Image != null);
                    // 托盘模式下把"哪几个位号没取到图"直接写进状态栏：
                    // 一盘漏拍一个穴位，屏幕上少一格很容易被当成"没排到"，必须点名说出来。
                    string missing = "";
                    if (tray)
                    {
                        string[] lack = Cells
                            .Where(c => !c.HasImage && !string.IsNullOrEmpty(c.TraySlot))
                            .Select(c => c.TraySlot)
                            .ToArray();
                        if (lack.Length > 0) missing = " · 缺位号：" + string.Join("、", lack);
                    }
                    Status = string.Format("已刷新 {0}/{1} 格{2} · {3:HH:mm:ss}", ok, results.Count, missing, DateTime.Now);
                    _busy = false;
                    // 这一轮刷的图可能是"上一轮之前"的产物：刷新期间流程又跑完了，就立刻再来一次，
                    // 保证生产时墙上的永远是最近一轮的图（节拍快于取图时也只是合并成一次，不会堆任务）。
                    if (_refreshQueued)
                    {
                        _refreshQueued = false;
                        RefreshAll();
                    }
                });
            });
        }

        private void RefreshOne(MontageCell cell)
        {
            if (_busy || cell == null) return;
            _busy = true;
            Status = "正在刷新「" + cell.Label + "」…";
            var job = new Job
            {
                Source = cell.SourceIndex,
                Filter = string.IsNullOrWhiteSpace(cell.Filter) ? FileFilter : cell.Filter,
                Newest = cell.Newest,
                File = cell.FilePath,
                Slot = _trayMode ? cell.TraySlot : "",
            };
            string root = RootDir;
            bool sub = IncludeSubDirs;
            Task.Run(() =>
            {
                Loaded r = Load(job, root, sub);
                OnUi(() =>
                {
                    cell.ShowImage(r.Image, r.Info, r.Hint, r.Path);
                    Status = string.Format("已刷新「{0}」· {1:HH:mm:ss}", cell.Label, DateTime.Now);
                    _busy = false;
                });
            });
        }

        private void ClearImages()
        {
            foreach (MontageCell c in Cells) c.ShowImage(null, "（未刷新）", "点「刷新」取图");
            Status = "已清空显示（不影响磁盘文件）";
        }

        private sealed class Job
        {
            public int Source;
            public string Filter = "";
            public int Newest = 1;
            public string File = "";

            /// <summary>托盘位号（非空 = 按位号取图；空 = 按第 N 新）</summary>
            public string Slot = "";
        }

        private sealed class Loaded
        {
            public ImageSource Image;
            public string Info = "";
            public string Hint = "";
            public string Path = "";
        }

        /// <summary>取一格的图（后台线程执行；任何失败都只写 Hint，不抛异常打断整墙刷新）</summary>
        private static Loaded Load(Job job, string root, bool includeSubDirs)
        {
            var r = new Loaded();
            try
            {
                if (job.Source == 2)
                {
                    ICameraSource cam = CommHub.CurrentCamera();
                    if (cam == null || !cam.IsOpen)
                    {
                        r.Info = "相机未连接";
                        r.Hint = "先在「采集」页连接相机";
                        return r;
                    }
                    using (OpenCvSharp.Mat mat = cam.Grab())
                    {
                        if (mat == null || mat.Empty())
                        {
                            r.Info = "取帧失败";
                            r.Hint = cam.Status ?? "相机没有返回画面";
                            return r;
                        }
                        BitmapSource bmp = MatImage.ToBitmapSource(mat);
                        if (bmp != null)
                        {
                            bmp.Freeze();
                            r.Image = bmp;
                            r.Path = "";
                            r.Info = "实时帧 · " + DateTime.Now.ToString("HH:mm:ss");
                            return r;
                        }
                    }
                    r.Info = "取帧失败";
                    r.Hint = "图像转换失败";
                    return r;
                }

                string path;
                if (job.Source == 1)
                {
                    path = (job.File ?? "").Trim();
                    if (path.Length == 0)
                    {
                        r.Info = "未选文件";
                        r.Hint = "这一格是「固定文件」，请点「选文件」";
                        return r;
                    }
                    if (!File.Exists(path))
                    {
                        r.Info = "文件不存在";
                        r.Hint = path;
                        return r;
                    }
                }
                else
                {
                    string[] files = includeSubDirs
                        ? SafeListAll(root)
                        : MontagePicker.ListFiles(root);
                    if (files.Length == 0)
                    {
                        r.Info = "目录里没有文件";
                        r.Hint = string.IsNullOrWhiteSpace(root) ? "请先填看图目录" : root;
                        return r;
                    }
                    bool bySlot = !string.IsNullOrEmpty(job.Slot);
                    path = bySlot
                        ? MontagePicker.PickBySlot(files, job.Filter, job.Slot, job.Newest)
                        : MontagePicker.Pick(files, job.Filter, job.Newest);
                    if (path == null)
                    {
                        r.Info = bySlot ? "位号 " + job.Slot + " 没有匹配的图" : "没有匹配的文件";
                        r.Hint = bySlot
                            ? "文件名里要带位号（如 定位_" + job.Slot + "_0007.png）；当前筛选：" + (job.Filter ?? "")
                            : "筛选：" + (job.Filter ?? "") + " · 第 " + job.Newest + " 新不存在";
                        return r;
                    }
                }

                BitmapSource img = Decode(path);
                if (img == null)
                {
                    r.Info = "图像解码失败";
                    r.Hint = Path.GetFileName(path) + "（可能正在写入或格式不支持）";
                    return r;
                }
                r.Image = img;
                r.Path = path;
                r.Info = (string.IsNullOrEmpty(job.Slot) ? "" : "位号 " + job.Slot + " · ")
                         + File.GetLastWriteTime(path).ToString("MM-dd HH:mm:ss") + " · " + Path.GetFileName(path);
                return r;
            }
            catch (Exception ex)
            {
                r.Info = "刷新异常";
                r.Hint = ex.Message;
                return r;
            }
        }

        /// <summary>连子目录列文件（批量结果图都在 <c>运行记录\yyyyMMdd_HHmmss\</c> 里）</summary>
        private static string[] SafeListAll(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return Array.Empty<string>();
            try
            {
                return Directory.Exists(root)
                    ? Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                    : Array.Empty<string>();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// 解码为可跨线程的缩略图。用流而不是路径：产线存图/覆盖同名文件很常见，
        /// 按路径打开会把文件锁住，导致存图那一侧报"文件被占用"。
        /// </summary>
        private static BitmapSource Decode(string path)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.DecodePixelWidth = ThumbMaxSide;
                using (FileStream fs = File.OpenRead(path))
                {
                    bmp.StreamSource = fs;
                    bmp.EndInit();
                }
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        // ===================== 配置 =====================

        private string DefaultRootDir()
        {
            // 默认指向"运行记录"（整链/批量都把结果图存在这里，按轮次分子目录）
            string runDir = Path.Combine(AppContext.BaseDirectory, "运行记录");
            return Directory.Exists(runDir) ? runDir : AppContext.BaseDirectory;
        }

        private void LoadConfig()
        {
            try
            {
                MontageConfig cfg = MontageConfigFile.Load(_configPath);
                _rows = Math.Clamp(cfg.Rows, 1, MontageConfigFile.MaxRows);
                _columns = Math.Clamp(cfg.Columns, 1, MontageConfigFile.MaxColumns);
                _rootDir = string.IsNullOrWhiteSpace(cfg.RootDir) ? _rootDir : cfg.RootDir;
                _fileFilter = string.IsNullOrWhiteSpace(cfg.Filter) ? _fileFilter : cfg.Filter;
                _includeSubDirs = cfg.IncludeSubDirs;
                _autoRefresh = cfg.AutoRefresh;
                _intervalSeconds = Math.Clamp(cfg.IntervalSeconds, 1, 120);
                _followRun = cfg.FollowRun;
                _trayMode = cfg.TrayMode;
                _slotStyle = Math.Clamp(cfg.SlotStyle, 0, 2);
                _slotPrefix = cfg.SlotPrefix ?? "";

                Cells.Clear();
                for (int i = 0; i < _rows * _columns; i++)
                {
                    var cell = new MontageCell(i + 1);
                    if (i < cfg.Cells.Count) cell.FromConfig(cfg.Cells[i]);
                    else ApplyDefaultLayout(cell, i);
                    cell.BrowseCommand = new RelayCommand(_ => BrowseCellFile(cell));
                    cell.RefreshCommand = new RelayCommand(_ => RefreshOne(cell));
                    Cells.Add(cell);
                }
                _productCount = _rows * _columns;
            }
            catch (Exception ex)
            {
                Status = "配置读取失败，已用默认值：" + ex.Message;
            }
            ApplyTrayLayout();
        }

        private void SaveConfig()
        {
            var cfg = new MontageConfig
            {
                Rows = _rows,
                Columns = _columns,
                RootDir = _rootDir,
                Filter = _fileFilter,
                IncludeSubDirs = _includeSubDirs,
                AutoRefresh = _autoRefresh,
                IntervalSeconds = _intervalSeconds,
                FollowRun = _followRun,
                TrayMode = _trayMode,
                SlotStyle = _slotStyle,
                SlotPrefix = _slotPrefix,
                Cells = Cells.Select(c => c.ToConfig()).ToList(),
            };
            if (!MontageConfigFile.Save(_configPath, cfg, out string err))
                Status = "配置保存失败：" + err;
        }

        private void SyncTimer()
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer();
                _timer.Tick += (_, _) => RefreshAll();
            }
            _timer.Stop();
            if (!_autoRefresh) return;
            _timer.Interval = TimeSpan.FromSeconds(Math.Clamp(_intervalSeconds, 1, 120));
            _timer.Start();
        }

        // ===================== 交互 =====================

        private void BrowseDir()
        {
            try
            {
                var dlg = new OpenFolderDialog { Title = "选择要监视的图像目录" };
                if (Directory.Exists(RootDir)) dlg.InitialDirectory = RootDir;
                if (dlg.ShowDialog() != true) return;
                RootDir = dlg.FolderName;
                RefreshAll();
            }
            catch (Exception ex)
            {
                Status = "选择目录失败：" + ex.Message;
            }
        }

        private void BrowseCellFile(MontageCell cell)
        {
            try
            {
                var dlg = new OpenFileDialog
                {
                    Title = "选择这一格显示的图像",
                    Filter = "图像文件|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|所有文件|*.*",
                };
                if (dlg.ShowDialog() != true) return;
                cell.SourceIndex = 1;
                cell.FilePath = dlg.FileName;
                SaveConfig();
                RefreshOne(cell);
            }
            catch (Exception ex)
            {
                Status = "选择文件失败：" + ex.Message;
            }
        }

        /// <summary>把第 1 格的"来源 / 筛选 / 第几新"复制到其余格（标签保留各自的）</summary>
        private void ApplyFirstCellToAll()
        {
            if (Cells.Count == 0) return;
            MontageCell first = Cells[0];
            for (int i = 1; i < Cells.Count; i++)
            {
                Cells[i].SourceIndex = first.SourceIndex;
                Cells[i].Filter = first.Filter;
                Cells[i].Newest = first.Newest;
                if (first.SourceIndex == 1) Cells[i].FilePath = first.FilePath;
            }
            SaveConfig();
            Status = "已把第 1 格设置应用到全部格子";
        }

        private void OpenRoot()
        {
            try
            {
                string dir = RootDir;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    Status = "目录不存在：" + dir;
                    return;
                }
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Status = "打开目录失败：" + ex.Message;
            }
        }

        /// <summary>打开这一格当前那张图所在的文件夹（没取到图时退回看图目录）</summary>
        private void OpenCellFolder(MontageCell cell)
        {
            if (cell == null) return;
            string dir = "";
            try
            {
                if (!string.IsNullOrWhiteSpace(cell.LastPath))
                    dir = Path.GetDirectoryName(cell.LastPath) ?? "";
                if (dir.Length == 0 || !Directory.Exists(dir)) dir = RootDir;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    Status = "这一格还没有图，看图目录也不存在：" + dir;
                    return;
                }
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
                Status = "已打开文件夹：" + dir;
            }
            catch (Exception ex)
            {
                Status = "打开文件夹失败：" + ex.Message;
            }
        }

        private static void OnUi(Action action)
        {
            Dispatcher d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) action();
            else d.Invoke(action);
        }
    }
}
