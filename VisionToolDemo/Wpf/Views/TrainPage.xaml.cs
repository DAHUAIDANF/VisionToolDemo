using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using VisionToolDemo.Vision.Train;
using System.Windows.Media;

namespace VisionToolDemo.Wpf.Views
{
    /// <summary>
    /// 训练页面：小样本图像分类训练（纯 C# CNN，无第三方训练框架）。
    /// 流程：选训练集目录（子文件夹=类别）→ 扫描统计 → 调参数 → 训练（后台线程可停止）
    /// → 验证单张图 → 导出 ONNX（供「深度学习推理」算子直接加载）。
    /// </summary>
    /// <summary>
    /// 文件路径 → 缩略图（标注图片列表用）。
    /// 只按 44px 高解码（不是解整张原图），并按"路径+修改时间"缓存最近 200 张：
    /// 列表开了虚拟化后，来回滚动会把同一个缩略图反复要一遍，没有缓存就等于每次都重解码。
    /// </summary>
    public sealed class FileToImageConverter : System.Windows.Data.IValueConverter
    {
        private const int ThumbHeight = 44;
        private const int CacheCapacity = 200;

        private static readonly Vision.Train.LruCache<string, System.Windows.Media.Imaging.BitmapImage> Cache
            = new(CacheCapacity);

        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var path = value as string;
            if (string.IsNullOrEmpty(path)) return null;
            string key = path;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return null;
                // 缓存键带修改时间：同名文件被覆盖后不会拿到旧缩略图
                key = path + "|" + fi.LastWriteTimeUtc.Ticks;
            }
            catch { return null; }

            if (Cache.TryGet(key, out var cached)) return cached;
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.DecodePixelHeight = ThumbHeight;
                using (var fs = File.OpenRead(path))
                {
                    bmp.StreamSource = fs;   // 用流读：不长期占用文件句柄
                    bmp.EndInit();
                }
                bmp.Freeze();
                Cache.Set(key, bmp);
                return bmp;
            }
            catch { return null; }
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            => throw new NotSupportedException();
    }

    public partial class TrainPage : UserControl
    {
        /// <summary>训练器实例（页面参数每次训练都会重建，保持干净状态）</summary>
        private DeepTrainer _trainer;

        /// <summary>当前训练出的模型（训练完成、导出/验证共用）</summary>
        private DeepTrainer.TrainedModel _model;

        /// <summary>后台训练任务（用于取消/等待）</summary>
        private Task _trainTask;

        /// <summary>训练进行中标记（按钮状态/停止按钮联动）</summary>
        private volatile bool _training;

        /// <summary>训练监控：每轮 loss/acc 历史（曲线用）与计时</summary>
        private readonly List<float> _lossHist = new();
        private readonly List<float> _accHist = new();
        private System.Diagnostics.Stopwatch _trainWatch = new();

        /// <summary>标注条目：图片文件名 + 框（像素） + 标签名</summary>
        private sealed record AnnotItem(string Image, int X, int Y, int W, int H, string Label);

        /// <summary>
        /// 标注图片的解码缓存（最多 4 张）：翻上一张/下一张不再重读重解码；
        /// 由后台线程解码（frozen 位图），界面线程直接取用。
        /// </summary>
        private readonly Vision.Train.LruCache<string, BitmapSource> _annotImgCache = new(4);

        /// <summary>切图请求序号：解码是异步的，回到界面时用它判断"用户已经切到别的图了"</summary>
        private int _annotImgToken;

        /// <summary>日志缓冲：高频日志攒起来由定时器一次写入，避免每行整串重设 TextBox</summary>
        private readonly System.Text.StringBuilder _logBuf = new();
        private System.Windows.Threading.DispatcherTimer _logTimer;

        /// <summary>本次训练会话的日志文件（每次点「开始训练」换一个新文件；落盘失败时为 null）</summary>
        private Vision.Train.TrainLogFile _logFile;

        /// <summary>中断后自动续训开关（配置持久化）</summary>
        private bool _autoResume = true;

        /// <summary>上次未完成的训练断点（打开页面时读一次）</summary>
        private Vision.Train.TrainCheckpoint _ckpt;
        private DeepTrainer.TrainedModel _ckptModel;

        /// <summary>续训起点：这次训练是"从第几轮接着跑"（0=从头开始），断点里记录的完成轮数要加上它</summary>
        private int _resumeBase;

        /// <summary>本次训练用的目录/模式（训练中被用户改了控件也不会让断点记到别的训练集上）</summary>
        private string _runDir = "";
        private bool _runAnnotated;

        /// <summary>当前目录已标注的全部条目（内存态；「保存标注」写 标注.json）</summary>
        private readonly List<AnnotItem> _annotItems = [];

        /// <summary>当前预览的图片文件名（相对训练目录）</summary>
        private string _annotCurImg = "";

        /// <summary>拖框起点/终点（AnnotOverlay 显示坐标）</summary>
        private Point _annotDragStart;
        private Point _annotDragEnd;
        private bool _annotDragging;

        /// <summary>拖框得到的图像像素矩形（显示坐标换算后；0 尺寸=无）</summary>
        private OpenCvSharp.Rect _annotDraftPx;

        /// <summary>人脸辅助：勾选后切换图片自动检测人脸预填框</summary>
        private bool _annotFaceAuto;

        /// <summary>人脸预填框（像素坐标；Overlay 显示半透明黄框，待「添加全部预填」入库）</summary>
        private readonly List<OpenCvSharp.Rect> _annotFaceDrafts = [];

        /// <summary>当前图已入库标注框的选中下标（-1=未选中；图上高亮/移动/缩放/删除用）</summary>
        private int _annotSel = -1;

        /// <summary>图上编辑状态：None=空闲 / Draw=拖新框 / Move=移动选中框 / Resize=缩放选中框</summary>
        private enum AnnotEditMode { None, Draw, Move, Resize }
        private AnnotEditMode _annotEditMode = AnnotEditMode.None;

        /// <summary>缩放中的角点：0=左上 1=右上 2=左下 3=右下</summary>
        private int _annotResizeCorner;

        /// <summary>移动/缩放开始时的显示坐标与原始像素矩形（拖拽期间基准）</summary>
        private Point _annotEditStart;
        private OpenCvSharp.Rect _annotEditStartRect;

        /// <summary>标签池（历史标签去重；下拉可选，手输新标签自动加入）</summary>
        private readonly List<string> _annotLabelPool = [];

        /// <summary>列表选中 ↔ 图上选中同步时的递归抑制</summary>
        private bool _suppressAnnotSync;

        /// <summary>训练集加载方式：true=从 标注.json 加载（标注框+标签）；false=目录分类</summary>
        private bool _useAnnotated;

        /// <summary>当前这份"加载方式"是给哪个目录选的（换目录就作废，避免旧模式套到新数据上）</summary>
        private string _modeDir = "";

        /// <summary>ViewModel：命令与状态（标注画布/曲线绘制/训练线程等视图与服务交互留在本类）</summary>
        internal readonly ViewModels.TrainViewModel Vm = new();

        public TrainPage()
        {
            InitializeComponent();
            DataContext = Vm;
            Vm.TrainRequested += () => BtnTrain_Click(null, null);
            Vm.StopRequested += () => BtnStop_Click(null, null);
            Vm.ValidateRequested += () => BtnValidate_Click(null, null);
            Vm.ExportRequested += () => BtnExport_Click(null, null);
            Vm.SaveModelRequested += () => BtnSaveModel_Click(null, null);
            Vm.LoadModelRequested += () => BtnLoadModel_Click(null, null);
            Vm.BrowseDirRequested += () => BtnBrowseDir_Click(null, null);
            Vm.ScanDirRequested += () => BtnScanDir_Click(null, null);
            Vm.PickAnnotRequested += () => BtnPickAnnotImg_Click(null, null);
            Vm.RefreshAnnotRequested += () => BtnRefreshAnnotList_Click(null, null);
            Vm.SaveAnnotRequested += () => BtnSaveAnnot_Click(null, null);
            Vm.ClearAnnotRequested += () => BtnClearAnnot_Click(null, null);
            Vm.AddAnnotRequested += () => BtnAddAnnot_Click(null, null);
            Vm.DelAnnotRequested += () => BtnDelAnnot_Click(null, null);
            Vm.DetectFacesRequested += () => BtnDetectFaces_Click(null, null);
            Vm.AddFaceDraftsRequested += () => BtnAddFaceDrafts_Click(null, null);
            // 人脸辅助勾选状态 → 视图逻辑（勾选且当前有图则立即检测预填）
            Vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ViewModels.TrainViewModel.FaceAuto)) FaceAutoChanged();
                if (e.PropertyName == nameof(ViewModels.TrainViewModel.LogText)) TrainLog.ScrollToEnd();
            };
            InitThemeDots();
            BuildConfusion(null, null);   // 空态提示（尚未训练）
            ThemeManager.RegisterPage(this);

            // 日志按 200ms 合并写入：训练时每轮 2~3 行、进度回调更密，
            // 逐行赋值等于每行都把几万字符的 TextBox 整串重排一次。
            _logTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(200),
            };
            _logTimer.Tick += (_, _) => FlushLog();
            _logTimer.Start();

            ApplyTrainConfig(Vision.Train.TrainConfig.Load());   // 恢复上次的训练参数
            LoadCheckpointHint();                                // 有未完成训练就在状态栏提示
            // 用户改了训练集目录（手输/浏览）→ 上一份目录选的加载方式作废，退回"子文件夹=类别"。
            // 不这样，改完目录还带着上次的标注模式，点开始训练就报"没有 标注.json"。
            TrainDirBox.TextChanged += (_, _) =>
            {
                string now = TrainDirBox.Text.Trim();
                if (string.Equals(now, _modeDir, StringComparison.OrdinalIgnoreCase)) return;
                _modeDir = now;
                _useAnnotated = false;
                RefreshModeInfo();
            };
            // 页面是导航宿主里的 UserControl：切走会 Unloaded、切回来会再次 Loaded。
            // 日志定时器必须在 Loaded 时重新起来（只在构造里 Start 的话，切一次页面日志就不刷了）。
            Loaded += (_, _) => _logTimer?.Start();
            Unloaded += (_, _) =>
            {
                _logTimer?.Stop();
                FlushLog();              // 定时器停了缓冲区会攒着，先把界面刷完
                _logFile?.Flush();       // 文件不关：训练可能还在跑，关了后面那段日志就写不进去了；
                                         // 下次点「开始训练」会换新文件并把旧的关掉
                SaveTrainConfig();   // 离开页面时把当前参数记下来
            };
        }

        /// <summary>把配置套到控件上（缺字段用默认；目录不存在就不填，避免指向已删除的目录）</summary>
        private void ApplyTrainConfig(Vision.Train.TrainConfig cfg)
        {
            if (cfg == null) cfg = new Vision.Train.TrainConfig();
            SideBox.Text = cfg.InputSide.ToString();
            EpochsBox.Text = cfg.Epochs.ToString();
            LrBox.Text = cfg.Lr.ToString(System.Globalization.CultureInfo.InvariantCulture);
            BatchBox.Text = cfg.Batch.ToString();
            SeedBox.Text = cfg.Seed.ToString();
            AugCheck.IsChecked = cfg.Augment;
            AutoResumeCheck.IsChecked = cfg.AutoResume;
            _autoResume = cfg.AutoResume;
            if (!string.IsNullOrWhiteSpace(cfg.Dir) && Directory.Exists(cfg.Dir)) TrainDirBox.Text = cfg.Dir;
            // TextChanged 会把模式退回"子文件夹=类别"，所以恢复标注模式要在它之后赋值，
            // 并且只在"标注.json 真在"时才恢复：否则下次点「开始训练」会直接报"没有 标注.json"。
            _modeDir = TrainDirBox.Text.Trim();
            _useAnnotated = cfg.UseAnnotated
                && !string.IsNullOrWhiteSpace(_modeDir)
                && Vision.Train.TrainMode.HasAnnotations(_modeDir);
            RefreshModeInfo();
        }

        /// <summary>刷新"当前模式"提示：模式不能是隐藏字段，用户得一眼看出这次会按哪种方式加载</summary>
        private void RefreshModeInfo()
        {
            if (ModeInfo == null) return;
            ModeInfo.Text = Vision.Train.TrainMode.Describe(_useAnnotated);
        }

        /// <summary>把控件上的参数记成配置（空目录也照记，用户下次回来还能看到自己填的路径）</summary>
        private void SaveTrainConfig()
        {
            var cfg = new Vision.Train.TrainConfig
            {
                Dir = TrainDirBox.Text.Trim(),
                Augment = AugCheck.IsChecked == true,
                UseAnnotated = _useAnnotated,
                AutoResume = AutoResumeCheck.IsChecked == true,
            };
            // 数字框里可能是手输的非法值：能解析就记，解析不了保留上一次的值
            var old = Vision.Train.TrainConfig.Load();
            cfg.InputSide = int.TryParse(SideBox.Text.Trim(), out int side) ? side : old.InputSide;
            cfg.Epochs = int.TryParse(EpochsBox.Text.Trim(), out int epochs) ? epochs : old.Epochs;
            cfg.Lr = float.TryParse(LrBox.Text.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float lr) ? lr : old.Lr;
            cfg.Batch = int.TryParse(BatchBox.Text.Trim(), out int batch) ? batch : old.Batch;
            cfg.Seed = long.TryParse(SeedBox.Text.Trim(), out long seed) ? seed : old.Seed;
            cfg.Save();
        }

        // ============================== 日志落盘 / 断点续训 ==============================

        /// <summary>
        /// 打开页面时看一眼有没有未完成的训练断点：有就在状态栏写清楚"第几轮/共几轮、点开始即续训"。
        /// 只提示、不自动开训（偷偷跑十几分钟不是用户想要的行为）。
        /// </summary>
        private void LoadCheckpointHint()
        {
            try
            {
                _ckptModel = null;
                _ckpt = Vision.Train.TrainCheckpoint.TryLoad(out DeepTrainer.TrainedModel model);
                if (_ckpt == null || !_autoResume) return;
                _ckptModel = model;
                TrainStatus.Text = string.Format("上次训练未完成（第 {0}/{1} 轮）：点「开始训练」自动接着跑（不想续训就取消勾选「中断后自动续训」）",
                    _ckpt.DoneEpochs, _ckpt.TargetEpochs);
            }
            catch { _ckpt = null; _ckptModel = null; }
        }

        /// <summary>换一个日志文件（每次点「开始训练」一个文件，方便对上"那次训练"）</summary>
        private void StartLogFile()
        {
            _logFile?.Dispose();
            _logFile = Vision.Train.TrainLogFile.TryCreate(DateTime.Now);
            LogFileInfo.Text = _logFile == null
                ? "日志文件写入失败（只能看界面日志）"
                : "日志文件：" + Path.GetFileName(_logFile.Path);
        }

        /// <summary>打开日志目录（没生成过就先建出来，点开是空的也比点不开强）</summary>
        private void BtnOpenLogDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = Vision.Train.TrainLogFile.Folder;
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + dir + "\"",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                AppendLog("[错误] 打开日志目录失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 存一份训练断点（元信息里记的是"累计轮数"：这次续训的起点 + 本次已跑轮数）。
        /// 失败只写日志，不打断训练。
        /// </summary>
        private void SaveCheckpoint(DeepTrainer.TrainedModel model, DeepTrainer trainer, string dir, bool annotated, int doneThisRun)
        {
            if (model == null || trainer == null) return;
            var meta = new Vision.Train.TrainCheckpoint
            {
                Dir = dir,
                Mode = annotated ? "annot" : "folder",
                Labels = new List<string>(model.Labels ?? trainer.Labels),
                InputSide = model.InputSide,
                TargetEpochs = _resumeBase + trainer.Epochs,
                DoneEpochs = doneThisRun,   // 累计轮号（trainer.EpochOffset 已经算进去了）
                SampleCount = trainer.Samples.Count,
            };
            string err = Vision.Train.TrainCheckpoint.Save(model, meta);
            if (err != null)
            {
                AppendLog("[警告] " + err);
                return;
            }
            _ckpt = meta;
            _ckptModel = model;
        }

        /// <summary>顶栏主题色点：颜色取各主题强调色，当前主题用粗边框高亮（与全软件统一）</summary>
        private void InitThemeDots()            => ThemeUi.RefreshDots(ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);

        /// <summary>主题色点点击：应用主题并刷新高亮</summary>
        private void ThemeDot_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
            => ThemeUi.ApplyFromClick(sender as Border, ThemeDot0, ThemeDot1, ThemeDot2, ThemeDot3, ThemeDot4);



        /// <summary>浏览选择训练集目录（.NET 8 自带文件夹选择器）</summary>
        private void BtnBrowseDir_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "选择训练集目录（子文件夹=类别）" };
            if (dlg.ShowDialog() == true) TrainDirBox.Text = dlg.FolderName;
        }

        /// <summary>扫描目录：统计类别与样本数，校验是否满足训练条件</summary>
        private void BtnScanDir_Click(object sender, RoutedEventArgs e)
        {
            var dir = TrainDirBox.Text.Trim();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                ScanInfo.Text = "目录不存在：" + dir;
                return;
            }
            try
            {
                var stats = new DeepTrainer().CountFolder(dir);   // 只数文件，不解码（否则上千张要冻结几十秒）
                // 扫描子文件夹 = 明确切换到「子文件夹=类别」模式，退出标注模式（_useAnnotated=false）。
                // 之前点过「从标注训练集加载」的话，不重置这里会一直按标注模式训练（这就是"取消不了"的根因）。
                _useAnnotated = false;
                _modeDir = dir;
                RefreshModeInfo();
                if (stats.Count == 0)
                {
                    ScanInfo.Text = "该目录下没有子文件夹（子文件夹=类别，支持 png/jpg/jpeg/bmp/webp/tif/tiff）";
                    return;
                }
                if (stats.Values.Sum() == 0)
                {
                    ScanInfo.Text = "该目录的子文件夹里没有找到任何图片（子文件夹=类别，支持 png/jpg/jpeg/bmp/webp/tif/tiff）";
                    return;
                }
                ScanInfo.Text = "已切换到「子文件夹=类别」模式（取消标注）。类别 " + stats.Count + " 个，共 " + stats.Values.Sum() + " 张："
                    + string.Join("，", stats.Select(kv => kv.Key + "×" + kv.Value));
                var bad = stats.Where(kv => kv.Value < 2).Select(kv => kv.Key).ToList();
                if (bad.Count > 0) ScanInfo.Text += "\n注意：以下类别不足 2 张，训练会失败：" + string.Join("、", bad);
            }
            catch (Exception ex)
            {
                ScanInfo.Text = "扫描失败：" + ex.Message;
            }
        }

        // ============================== 参数读取 ==============================

        /// <summary>
        /// 从界面读取参数并构造训练器（只读参数、不加载数据）。
        /// 加载数据集要解码成百上千张图，几十秒起步，必须放后台线程 ——
        /// 以前是在这里同步 LoadFolder，点「开始训练」后整个窗口直接假死，还没任何提示。
        /// </summary>
        private DeepTrainer ReadTrainerSettings()
        {
            var t = new DeepTrainer();
            if (!int.TryParse(SideBox.Text.Trim(), out int side)) throw new InvalidOperationException("输入边长必须是整数");
            if (!int.TryParse(EpochsBox.Text.Trim(), out int epochs)) throw new InvalidOperationException("训练轮数必须是整数");
            if (!float.TryParse(LrBox.Text.Trim(), out float lr)) throw new InvalidOperationException("学习率必须是数字");
            if (!int.TryParse(BatchBox.Text.Trim(), out int batch)) throw new InvalidOperationException("批大小必须是整数");
            if (!long.TryParse(SeedBox.Text.Trim(), out long seed)) throw new InvalidOperationException("随机种子必须是整数");
            t.InputSide = side;
            t.Epochs = epochs;
            t.Lr = lr;
            t.Batch = Math.Max(1, batch);
            t.Seed = seed;
            // 数据增强开关（默认关：实测表面纹理数据通常负收益，用户可打开对比）；
            // 学习率余弦衰减默认开（固定 lr 后期震荡不收敛，实测 72%→91%）
            t.Augment = AugCheck.IsChecked == true;
            t.Log = m => Ui(() => AppendLog(m));
            // 校验：输入边长必须是偶数（网络按 /2 下采样两次）
            if (t.InputSide < 16 || t.InputSide > 256 || t.InputSide % 2 != 0)
                throw new InvalidOperationException("输入边长需为 16~256 的偶数（默认 32）");
            if (t.Epochs < 1 || t.Epochs > 100000) throw new InvalidOperationException("训练轮数需在 1~100000");
            if (t.Lr <= 0 || t.Lr > 1) throw new InvalidOperationException("学习率需在 (0,1]");
            var dir = TrainDirBox.Text.Trim();
            if (!Directory.Exists(dir)) throw new InvalidOperationException("训练集目录不存在：" + dir);
            return t;
        }

        /// <summary>按当前模式加载数据集（标注框 / 子文件夹分类），供后台线程调用</summary>
        private void LoadDataset(DeepTrainer t, string dir, bool annotated)
        {
            if (annotated)
            {
                // 标注模式：从 标注.json 加载（框选目标+标签，人像姓名/产品NG类型识别用）
                t.LoadAnnotated(dir);
                if (t.Labels.Count < 2) throw new InvalidOperationException("至少需要 2 个标签（如 张三/李四，或 良品/划痕）");
            }
            else
            {
                t.LoadFolder(dir);
                if (t.Labels.Count < 2) throw new InvalidOperationException("至少需要 2 个类别（子文件夹）");
            }
        }

        // ============================== 训练 ==============================

        /// <summary>开始训练：数据集在后台加载（有进度、可停止），加载完再进训练线程，日志实时回流</summary>
        private async void BtnTrain_Click(object sender, RoutedEventArgs e)
        {
            if (_training) return;
            // 训练会覆盖断点/模型（现场跑着的链会立刻受影响），属于工程师操作
            if (!NeedEngineer("开始训练")) return;
            DeepTrainer trainer;
            try { trainer = ReadTrainerSettings(); }
            catch (Exception ex) { TrainStatus.Text = "参数错误：" + ex.Message; AppendLog("[错误] " + ex.Message); return; }

            string dir = TrainDirBox.Text.Trim();
            bool annotated = _useAnnotated;
            // 标注模式但目录里没有 标注.json：直接拦在这里说清楚怎么办，
            // 而不是让后台加载抛异常、状态栏只留一句"数据加载失败"。
            if (annotated && !Vision.Train.TrainMode.HasAnnotations(dir))
            {
                const string msg = "当前是「标注训练集」模式，但这个目录里没有 标注.json";
                TrainStatus.Text = msg + "：先在「2 标注」区框选并点「保存标注」，或点「扫描统计」切回子文件夹=类别";
                AppendLog("[错误] " + msg + "：" + dir);
                AppendLog("       处理办法：① 在「2 标注」区框选目标 → 填标签 → 保存标注，再点开始训练；"
                    + "② 或用子文件夹分好类 → 点「扫描统计」切回「子文件夹=类别」模式。");
                return;
            }
            SaveTrainConfig();      // 参数校验通过了就记下来，下次打开还是这套
            _autoResume = AutoResumeCheck.IsChecked == true;
            _trainer = trainer;
            _training = true;
            Vm.IsTrainRunning = true;
            Vm.IsModelReady = false;
            _resumeBase = 0;
            _runDir = dir;
            _runAnnotated = annotated;
            StartLogFile();          // 本次训练另起一个日志文件（旧的关掉）
            // _model 保持（加载过 .vtmodel 时=继续训练的种子）；首次训练为空=从头开始
            AppendLog(annotated
                ? "==== 加载标注训练集：" + dir + " ===="
                : "==== 加载训练集：" + dir + " ====");

            // 加载阶段：进度条改成"张数"，停止按钮同样可用（加载器每张检查一次停止标记）
            trainer.OnLoadProgress = (done, total) => Ui(() =>
            {
                TrainStatus.Text = string.Format("正在加载样本 {0}/{1}…（可点停止）", done, total);
                TrainProgress.Maximum = Math.Max(1, total);
                TrainProgress.Value = done;
                ProgText.Text = done + "/" + total;
            });
            TrainStatus.Text = "正在加载样本…";
            try
            {
                await Task.Run(() => LoadDataset(trainer, dir, annotated));
            }
            catch (OperationCanceledException)
            {
                ResetAfterLoadCancel("已取消加载（未进入训练）");
                return;
            }
            catch (Exception ex)
            {
                _training = false;
                Vm.IsTrainRunning = false;
                TrainStatus.Text = "数据加载失败：" + ex.Message;
                VisionToolDemo.Vision.AppLog.Error("训练数据加载失败：" + ex.Message, ex);
                AppendLog("[错误] 数据加载失败：" + ex.Message);
                return;
            }
            finally
            {
                trainer.OnLoadProgress = null;
            }

            // 加载完成 → 进入训练。停止标记可能是在加载阶段被点下的
            if (trainer.StopRequested)
            {
                ResetAfterLoadCancel("已停止（加载完成前点了停止）");
                return;
            }

            // ===== 断点续训判定 =====
            // 类别/样本数要等数据集加载完才知道，所以匹配放在加载之后：
            // 目录、加载方式、输入边长、标签集、样本数五项全对才算"同一个训练集"，
            // 否则拿别的数据的权重接着练没有任何意义。
            DeepTrainer.TrainedModel seed = _model;   // 手动「加载模型继续训练」优先，用户显式选择压过自动续训
            if (seed == null && _autoResume && _ckpt != null && _ckptModel != null)
            {
                string why = _ckpt.Mismatch(dir, annotated ? "annot" : "folder",
                    trainer.InputSide, trainer.Labels, trainer.Samples.Count);
                if (why == null)
                {
                    _resumeBase = Math.Min(_ckpt.DoneEpochs, trainer.Epochs);
                    int remain = Math.Max(1, trainer.Epochs - _resumeBase);
                    seed = _ckptModel;
                    trainer.Epochs = remain;
                    trainer.EpochOffset = _resumeBase;   // 进度条/日志按累计轮号显示：40/100 而不是 1/60
                    AppendLog(string.Format("发现未完成训练（断点第 {0}/{1} 轮）：从断点续训，本次跑 {2} 轮，累计到 {3} 轮",
                        _ckpt.DoneEpochs, _ckpt.TargetEpochs, trainer.Epochs, _resumeBase + trainer.Epochs));
                }
                else
                {
                    AppendLog("[提示] 上次断点不能用（" + why + "），本次从头训练");
                }
            }
            else if (seed != null && !_autoResume)
            {
                AppendLog("[提示] 本次以「加载模型继续训练」选的权重为起点（已关闭自动续训）");
            }

            TrainStatus.Text = _resumeBase > 0
                ? string.Format("训练中…（续训：从第 {0} 轮起，本次跑 {1} 轮）", _resumeBase + 1, trainer.Epochs)
                : "训练中…（轮数 " + trainer.Epochs + "，学习率 " + trainer.Lr + "）";
            // 训练监控初始化：清空曲线、进度条按总轮数、摘要重置、开始计时
            int totalEpochs = trainer.Epochs + trainer.EpochOffset;
            _lossHist.Clear();
            _accHist.Clear();
            ChartLoss.Children.Clear();
            ChartAcc.Children.Clear();
            TrainProgress.Maximum = totalEpochs;
            TrainProgress.Value = trainer.EpochOffset;
            ProgText.Text = trainer.EpochOffset + "/" + totalEpochs;
            SumAcc.Text = "训练中…";
            SumLoss.Text = "—";
            SumTime.Text = "—";
            SumData.Text = "—";
            _trainWatch.Restart();
            // 每轮回调：进度条 + loss/acc 曲线实时刷新（轮号已是累计值）
            trainer.OnEpoch = (ep, loss, acc) => Ui(() =>
            {
                _lossHist.Add(loss);
                _accHist.Add(acc);
                TrainProgress.Value = ep;
                ProgText.Text = ep + "/" + totalEpochs;
                DrawChart(ChartLoss, _lossHist, Color.FromRgb(240, 101, 67));   // 红橙=loss
                DrawChart(ChartAcc, _accHist, Color.FromRgb(52, 168, 83));      // 绿=acc
            });
            // 轮内进度：大样本一轮要跑很久，只按轮回调时进度条会长时间不动（像卡死）。
            // 每轮最多刷 20 次，避免 Dispatcher 队列被进度回调淹掉。
            trainer.OnBatch = (ep, done, total) =>
            {
                int every = Math.Max(1, total / 20);
                if (done != total && done % every != 0) return;
                Ui(() => ProgText.Text = string.Format("{0}/{1} · 批 {2}/{3}", ep, totalEpochs, done, total));
            };
            AppendLog("==== 开始训练：类别 " + string.Join("/", trainer.Labels)
                + "，样本 " + trainer.Samples.Count + "，边长 " + trainer.InputSide + " ====");

            // 断点：每若干轮把权重快照存到 %APPDATA%\VisionToolDemo\resume（训练线程里回调，权重已克隆）。
            // 存的不只是"应急"，点过停止也算断点，下次接着跑不用从第 1 轮重来。
            trainer.CheckpointEvery = Math.Max(1, Math.Min(20, Math.Max(1, trainer.Epochs / 5)));
            trainer.OnCheckpoint = (ep, snap) => SaveCheckpoint(snap, trainer, dir, annotated, ep);
            AppendLog("断点：每 " + trainer.CheckpointEvery + " 轮保存一次（" + Vision.Train.TrainCheckpoint.Folder + "）");

            _trainTask = Task.Run(() =>
            {
                try
                {
                    // seed：手动加载的模型 > 自动续训的断点 > null（从头初始化）
                    var model = trainer.Train(seed);
                    return model;
                }
                catch (Exception ex)
                {
                    VisionToolDemo.Vision.AppLog.Error("训练失败：" + ex.Message, ex);
                Ui(() => { TrainStatus.Text = "训练失败：" + ex.Message; AppendLog("[错误] " + ex.Message); });
                    return null;
                }
            }).ContinueWith(prev =>
            {
                var model = prev.Status == TaskStatus.RanToCompletion ? prev.Result : null;
                Ui(() => OnTrainDone(model));
            }, TaskScheduler.Default);
        }

        /// <summary>加载阶段被取消/停止时的统一收尾（还没进训练线程，按钮状态要自己恢复）</summary>
        private void ResetAfterLoadCancel(string message)
        {
            _training = false;
            Vm.IsTrainRunning = false;
            TrainStatus.Text = message;
            AppendLog("[提示] " + message);
        }

        /// <summary>训练结束（成功或失败）统一收尾：更新状态、恢复按钮</summary>
        private void OnTrainDone(DeepTrainer.TrainedModel model)
        {
            _training = false;
            Vm.IsTrainRunning = false;
            if (model != null)
            {
                _model = model;
                Vm.IsModelReady = true;
                TrainStatus.Text = string.Format("训练完成：第 {0} 轮，训练集准确率 {1:P0}，loss {2:F4}",
                    model.FinalEpoch, model.TrainAcc, model.FinalLoss);
                _trainWatch.Stop();
                SumAcc.Text = string.Format("{0:P1}", model.TrainAcc);
                SumLoss.Text = string.Format("{0:F4}", model.FinalLoss);
                SumTime.Text = string.Format("{0:F1} 秒", _trainWatch.Elapsed.TotalSeconds);
                SumData.Text = string.Format("{0} / {1}", _trainer?.Samples.Count ?? 0, model.Labels.Count);
                BuildConfusion(model.Confusion, model.Labels);
                AppendLog(string.Format("==== 训练完成：第 {0} 轮，准确率 {1:P0}，loss {2:F4} ====",
                    model.FinalEpoch, model.TrainAcc, model.FinalLoss));

                // 断点收尾：正常跑完（含提前收敛）就把断点清掉，下次重新练；
                // 被停止/半轮打断就把这次的权重留成断点，下次「开始训练」接着跑。
                bool completed = _trainer == null || _trainer.LastRunCompleted;
                if (completed)
                {
                    Vision.Train.TrainCheckpoint.Clear();
                    _ckpt = null;
                    _ckptModel = null;
                }
                else if (model.FinalEpoch < 1)
                {
                    // 第一轮都没跑完就停了：没东西可续，别写一个"第 0 轮"的假断点
                    TrainStatus.Text = "已停止（还没跑完一轮，未生成断点）";
                    AppendLog("[提示] 已停止：还没跑完一轮，不生成续训断点");
                }
                else
                {
                    SaveCheckpoint(model, _trainer, _runDir, _runAnnotated, model.FinalEpoch);
                    // model.FinalEpoch 已是累计轮号（trainer.EpochOffset 算在里面），不再叠加起点
                    int total = _resumeBase + (_trainer?.Epochs ?? model.FinalEpoch);
                    TrainStatus.Text = string.Format("已停止：第 {0}/{1} 轮（断点已保存，下次点「开始训练」接着跑）",
                        model.FinalEpoch, total);
                    AppendLog("[提示] 已保存训练断点（第 " + model.FinalEpoch + "/" + total
                        + " 轮），下次对同一训练集点「开始训练」会自动续训");
                }
            }
            else
            {
                TrainStatus.Text = "训练已停止或失败";
            }
        }

        /// <summary>请求停止训练（加载阶段每张图检查一次；训练阶段每批检查一次，不用等整轮跑完）</summary>
        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            if (_trainer != null) _trainer.StopRequested = true;
            AppendLog("[提示] 已请求停止：加载阶段立即生效，训练阶段在当前批结束后生效");
        }

        // ============================== 验证 ==============================

        /// <summary>选择一张图片用当前模型预测，显示各类别概率</summary>
        private void BtnValidate_Click(object sender, RoutedEventArgs e)
        {
            if (_model == null) return;
            var dlg = new OpenFileDialog
            {
                Title = "选择一张验证图片",
                Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.webp"
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var rgb = DeepTrainer.LoadImageAsRgb(dlg.FileName, _model.InputSide);
                if (rgb == null) { AppendLog("[错误] 图片读取失败（非常规尺寸？）" + dlg.FileName); return; }
                var probs = _model.Predict(rgb);
                var lines = new List<string>();
                for (int i = 0; i < probs.Length; i++)
                    lines.Add(string.Format("  {0}（{1}）：{2:P1}", _model.Labels[i], i, probs[i]));
                lines.Insert(0, "验证 " + Path.GetFileName(dlg.FileName) + " → 预测类别：" + _model.Labels[ArgMax(probs)]);
                AppendLog(string.Join("\n", lines));
            }
            catch (Exception ex)
            {
                AppendLog("[错误] 验证失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 能力闸门：训练会覆盖断点/模型，导出会覆盖现场正在加载的 model.onnx，
        /// 保存标注会改写训练集——三件事都归工程师，操作员只能看、只能标完不落盘。
        /// </summary>
        private bool NeedEngineer(string what)
        {
            if (VisionToolDemo.Vision.Production.AccessControl.IsEngineer) return true;
            VisionToolDemo.Vision.Production.AuditLog.Write("操作员被拦截", what);
            TrainStatus.Text = "当前是「操作员」角色：" + what + " 需要工程师权限（到「设置」页切换角色）";
            AppendLog("[错误] 操作员角色不允许" + what);
            return false;
        }

        /// <summary>最大概率下标（预测类别）</summary>
        private static int ArgMax(float[] a)
        {
            int bi = 0;
            for (int i = 1; i < a.Length; i++) if (a[i] > a[bi]) bi = i;
            return bi;
        }

        // ============================== 导出 ONNX ==============================

        /// <summary>导出 ONNX + labels.txt：默认输出到 程序目录\train_output\，可自选目录</summary>
        private void BtnExport_Click(object sender, RoutedEventArgs e)
        {
            if (_model == null) return;
            if (!NeedEngineer("导出模型")) return;
            var dlg = new OpenFolderDialog
            {
                Title = "选择导出目录（将写入 model.onnx 与 labels.txt）",
                InitialDirectory = Path.Combine(AppContext.BaseDirectory, "train_output")
            };
            string outDir = dlg.ShowDialog() == true ? dlg.FolderName
                : Path.Combine(AppContext.BaseDirectory, "train_output");
            Directory.CreateDirectory(outDir);
            try
            {
                string onnxPath = Path.Combine(outDir, "model.onnx");
                // Export 内部已经落盘（原子写），这里不再重复写一遍：
                // 之前是"写完再覆盖写一次"，等于白写一次盘，还会在导出目录被占用时抛错。
                TrainOnnxExporter.Export(_model, onnxPath);
                VisionToolDemo.Vision.SafeFile.WriteAllText(
                    Path.Combine(outDir, "labels.txt"), string.Join("\n", _model.Labels) + "\n");
                AppendLog("[导出成功] " + onnxPath + "\n  " + Path.Combine(outDir, "labels.txt"));
                TrainStatus.Text = "已导出：" + onnxPath;
            }
            catch (Exception ex)
            {
                VisionToolDemo.Vision.AppLog.Error("导出模型失败：" + ex.Message, ex);
                AppendLog("[错误] 导出失败：" + ex.Message);
                TrainStatus.Text = "导出失败：" + ex.Message;
            }
        }

        // ============================== 标注（人像/NG 类型识别） ==============================

        /// <summary>刷新图片列表：列出训练目录里的图片（排除隐藏/子目录）</summary>
        private void BtnRefreshAnnotList_Click(object sender, RoutedEventArgs e)
        {
            var dir = TrainDirBox.Text.Trim();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                ScanInfo.Text = "目录不存在：" + dir;
                return;
            }
            var files = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => DeepTrainer.IsImageExt(Path.GetExtension(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(Path.GetFileName)
                .ToList();
            AnnotImgList.ItemsSource = files;
            LoadAnnotItems(dir);   // 刷新后从 标注.json 载入历史标注（自动保存→刷新不丢）
            AnnotList.ItemsSource = null;
            if (files.Count == 0)
            {
                ScanInfo.Text = "目录里没有图片，无法标注";
            }
            else
            {
                ScanInfo.Text = "标注：目录里有 " + files.Count + " 张图，点选缩略图开始框选标注";
            }
        }

        /// <summary>
        /// 选择一张图片开始标注：弹文件选择器；若所选图片不在训练目录，自动复制进去
        /// （标注.json 里的 image 字段是相对训练目录的文件名，复制后「从标注训练集加载」才能读到）。
        /// </summary>
        private void BtnPickAnnotImg_Click(object sender, RoutedEventArgs e)
        {
            var dir = TrainDirBox.Text.Trim();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                ScanInfo.Text = "先在上方「训练集目录」填好目录（标注图片会自动复制进去）";
                return;
            }
            var dlg = new OpenFileDialog
            {
                Title = "选择要标注的图片（自动复制到训练目录）",
                Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*",
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                if (!DeepTrainer.IsImageExt(ext)) { ScanInfo.Text = "不支持该图片格式：" + ext; return; }
                // 若不在训练目录则复制（重名自动加序号）
                string name = Path.GetFileName(dlg.FileName);
                string dest = Path.Combine(dir, name);
                if (!string.Equals(Path.GetFullPath(dlg.FileName), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                {
                    int i = 1;
                    while (File.Exists(dest))
                    {
                        name = Path.GetFileNameWithoutExtension(dlg.FileName) + "_" + (i++) + ext;
                        dest = Path.Combine(dir, name);
                    }
                    File.Copy(dlg.FileName, dest);
                }
                _useAnnotated = true;   // 正在做标注：后续训练按标注模式走
                _modeDir = dir;
                RefreshModeInfo();
                // 刷新列表并选中该图
                BtnRefreshAnnotList_Click(sender, e);
                var files = AnnotImgList.ItemsSource as System.Collections.IEnumerable;
                if (files != null)
                {
                    foreach (var f in files)
                    {
                        if ((string)f == name)
                        {
                            AnnotImgList.SelectedItem = f;
                            break;
                        }
                    }
                }
                ScanInfo.Text = "已加载标注图片：" + name + "（图上拖框 → 填标签 → 添加标注）";
            }
            catch (Exception ex)
            {
                ScanInfo.Text = "选择图片失败：" + ex.Message;
            }
        }

        /// <summary>选图：先自动保存上一张的标注（参考 labelimage 切图即存），再显示新图并清空拖框</summary>
        private void AnnotImgList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            AutoSaveAnnot();   // 切图自动保存上一张（有标注才写）
            _annotSel = -1;
            _annotEditMode = AnnotEditMode.None;
            _annotCurImg = AnnotImgList.SelectedItem as string ?? "";
            AnnotCurImgName.Text = string.IsNullOrEmpty(_annotCurImg) ? "（未选图）" : Path.GetFileName(_annotCurImg);
            _annotDraftPx = default;
            _annotFaceDrafts.Clear();
            AnnotStaticLayer.Children.Clear();
            AnnotDynLayer.Children.Clear();
            AnnotDraftInfo.Text = "未框选";
            AnnotFaceStat.Text = "预填 0 框";
            if (string.IsNullOrEmpty(_annotCurImg)) { AnnotImgToken(); AnnotImg.Source = null; AnnotList.ItemsSource = null; return; }
            ShowAnnotImage(AnnotImgFullPath(_annotCurImg));
        }

        /// <summary>当前标注图的完整路径（标注.json 里存的是相对训练目录的文件名）</summary>
        private string AnnotImgFullPath(string name) => Path.Combine(TrainDirBox.Text.Trim(), name);

        /// <summary>作废在途的异步解码（切图/清空时调，避免旧图晚到覆盖新图）</summary>
        private void AnnotImgToken() => _annotImgToken = unchecked(_annotImgToken + 1);

        /// <summary>
        /// 显示一张标注图：命中缓存直接上屏，否则后台解码（大图解码几十毫秒，放 UI 线程会顿）。
        /// 同时预读前后各一张，翻页时基本不用等。
        /// </summary>
        private void ShowAnnotImage(string path)
        {
            int token = unchecked(++_annotImgToken);
            if (_annotImgCache.TryGet(path, out BitmapSource cached))
            {
                ApplyAnnotImage(cached);
                PrefetchAnnotNeighbours();
                return;
            }

            AnnotImg.Source = null;
            AnnotDraftInfo.Text = "正在加载图片…";
            Task.Run(() => LoadAnnotBitmap(path)).ContinueWith(t => Ui(() =>
            {
                if (token != _annotImgToken) return;   // 用户已经切到别的图了，这张丢弃
                if (t.Result == null)
                {
                    AnnotDraftInfo.Text = "图片读取失败：" + Path.GetFileName(path);
                    return;
                }
                _annotImgCache.Set(path, t.Result);
                ApplyAnnotImage(t.Result);
            }), TaskScheduler.Default);
            PrefetchAnnotNeighbours();
        }

        /// <summary>图到手之后的统一后续：上屏 → 刷新该图标注框 → 重画 → 人脸预填</summary>
        private void ApplyAnnotImage(BitmapSource src)
        {
            AnnotImg.Source = src;
            if (_annotDraftPx.Width <= 0) AnnotDraftInfo.Text = "未框选";
            RefreshAnnotList();   // 显示该图已有标注框（来自内存/标注.json）
            RedrawOverlay();
            // 人脸辅助勾选时：切图自动检测人脸并预填框
            if (_annotFaceAuto) DetectFacesAndPrefill();
        }

        /// <summary>后台解码并冻结（frozen 位图可跨线程使用）；失败返回 null</summary>
        private static BitmapSource LoadAnnotBitmap(string path)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                using (var fs = File.OpenRead(path))
                {
                    bmp.StreamSource = fs;   // 用流：图被占用/覆盖时也不会锁住文件
                    bmp.EndInit();
                }
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        /// <summary>预读前后各一张（只填缓存，不动界面）</summary>
        private void PrefetchAnnotNeighbours()
        {
            int sel = AnnotImgList.SelectedIndex;
            if (sel < 0) return;
            string dir = TrainDirBox.Text.Trim();
            foreach (int off in new[] { 1, -1 })
            {
                int idx = sel + off;
                if (idx < 0 || idx >= AnnotImgList.Items.Count) continue;
                if (!(AnnotImgList.Items[idx] is string name) || string.IsNullOrEmpty(name)) continue;
                string path = Path.Combine(dir, name);
                if (_annotImgCache.TryGet(path, out _)) continue;
                Task.Run(() => LoadAnnotBitmap(path)).ContinueWith(t =>
                {
                    if (t.Result != null) _annotImgCache.Set(path, t.Result);
                }, TaskScheduler.Default);
            }
        }

        /// <summary>
        /// Overlay 按下（参考 labelimage 标注交互）：
        /// 1) 命中选中框角点 → 缩放；2) 命中已入库框 → 选中+移动；3) 空白 → 拖新框。
        /// </summary>
        private void AnnotOverlay_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (AnnotImg.Source == null) return;
            AnnotOverlay.Focus();
            var pos = e.GetPosition(AnnotOverlay);
            var items = CurAnnotItems();
            // 1) 选中框的四角手柄 → 缩放
            if (_annotSel >= 0 && _annotSel < items.Count && HitResizeHandle(pos, out int corner))
            {
                _annotEditMode = AnnotEditMode.Resize;
                _annotResizeCorner = corner;
                _annotEditStart = pos;
                _annotEditStartRect = ItemRect(items[_annotSel]);
                AnnotOverlay.CaptureMouse();
                e.Handled = true;
                return;
            }
            // 2) 命中某个已入库框 → 选中并准备移动
            int hit = HitAnnotItem(pos);
            if (hit >= 0)
            {
                _annotSel = hit;
                _annotEditMode = AnnotEditMode.Move;
                _annotEditStart = pos;
                _annotEditStartRect = ItemRect(items[hit]);
                _annotDraftPx = default;   // 开始移动选中框：未落定草稿不再显示
                RefreshAnnotList();
                RedrawOverlay();
                AnnotOverlay.CaptureMouse();
                e.Handled = true;
                return;
            }
            // 3) 空白处 → 拖新框（同时取消选中）
            _annotSel = -1;
            RefreshAnnotList();
            _annotEditMode = AnnotEditMode.Draw;
            _annotDragging = true;
            _annotDragStart = pos;
            _annotDragEnd = pos;
            _annotDraftPx = default;
            RedrawOverlay();
            AnnotOverlay.CaptureMouse();
            e.Handled = true;
        }

        /// <summary>Overlay 拖动：按当前编辑状态更新（拖新框 / 移动 / 缩放）</summary>
        private void AnnotOverlay_MouseMove(object sender, MouseEventArgs e)
        {
            var pos = e.GetPosition(AnnotOverlay);
            // 性能：MouseMove 每帧只更新动态层（1-2 个元素），不重建静态层（2n 个元素）
            if (_annotEditMode == AnnotEditMode.Draw && _annotDragging)
            {
                _annotDragEnd = pos;
                UpdateDynLayer();
                e.Handled = true;
                return;
            }
            if (_annotEditMode == AnnotEditMode.Move && _annotSel >= 0)
            {
                var items = CurAnnotItems();
                if (_annotSel >= items.Count) { _annotSel = -1; return; }
                var r = _annotEditStartRect;
                if (DisplayDeltaToPixel(pos.X - _annotEditStart.X, pos.Y - _annotEditStart.Y, out int dx, out int dy))
                {
                    var nr = ClampRect(new OpenCvSharp.Rect(r.X + dx, r.Y + dy, r.Width, r.Height));
                    UpdateAnnotItem(_annotSel, nr);
                    UpdateDynLayer();
                }
                e.Handled = true;
                return;
            }
            if (_annotEditMode == AnnotEditMode.Resize && _annotSel >= 0)
            {
                var items = CurAnnotItems();
                if (_annotSel >= items.Count) { _annotSel = -1; return; }
                var r = _annotEditStartRect;
                if (DisplayDeltaToPixel(pos.X - _annotEditStart.X, pos.Y - _annotEditStart.Y, out int dx, out int dy))
                {
                    var nr = ResizeRect(r, dx, dy, _annotResizeCorner);
                    if (nr.Width >= 4 && nr.Height >= 4)
                    {
                        UpdateAnnotItem(_annotSel, nr);
                        UpdateDynLayer();
                    }
                }
                e.Handled = true;
                return;
            }
        }

        /// <summary>Overlay 松手：按编辑状态收尾（拖框 → 生成草稿；移动/缩放 → 落定）</summary>
        private void AnnotOverlay_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_annotEditMode == AnnotEditMode.Draw && _annotDragging)
            {
                _annotEditMode = AnnotEditMode.None;
                _annotDragging = false;
                AnnotOverlay.ReleaseMouseCapture();
                _annotDragEnd = e.GetPosition(AnnotOverlay);
                RedrawOverlay();
                if (DisplayToPixel(_annotDragStart, out int x0, out int y0)
                    && DisplayToPixel(_annotDragEnd, out int x1, out int y1))
                {
                    int x = Math.Min(x0, x1), y = Math.Min(y0, y1);
                    int w = Math.Abs(x1 - x0), h = Math.Abs(y1 - y0);
                    if (w >= 4 && h >= 4)
                    {
                        _annotDraftPx = new OpenCvSharp.Rect(x, y, w, h);
                        AnnotDraftInfo.Text = string.Format("已框选 ({0},{1}) {2}x{3}px，选标签后点「添加标注」", x, y, w, h);
                    }
                    else
                    {
                        _annotDraftPx = default;
                        AnnotDraftInfo.Text = "框太小（至少 4x4px），重新拖";
                    }
                }
                else
                {
                    _annotDraftPx = default;
                    AnnotDraftInfo.Text = "框超出了图片范围，重新拖";
                }
                e.Handled = true;
                return;
            }
            if (_annotEditMode == AnnotEditMode.Move || _annotEditMode == AnnotEditMode.Resize)
            {
                _annotEditMode = AnnotEditMode.None;
                AnnotOverlay.ReleaseMouseCapture();
                RefreshAnnotList();
                RedrawOverlay();
                AnnotDraftInfo.Text = "已更新框位置/大小（可拖角点微调，Delete 或「删除选中」移除）";
                e.Handled = true;
            }
        }

        /// <summary>Overlay 键盘：Delete 删除选中框</summary>
        private void AnnotOverlay_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete && _annotSel >= 0)
            {
                DeleteSelectedAnnot();
                e.Handled = true;
            }
        }

        /// <summary>黄框矩形（显示坐标）</summary>
        private static System.Windows.Shapes.Rectangle MakeAnnotRect(Point a, Point b)
        {
            double x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
            var r = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(1, Math.Abs(b.X - a.X)),
                Height = Math.Max(1, Math.Abs(b.Y - a.Y)),
                Stroke = System.Windows.Media.Brushes.Yellow,
                StrokeThickness = 1.5,
            };
            Canvas.SetLeft(r, x);
            Canvas.SetTop(r, y);
            return r;
        }

        /// <summary>当前视图变换：适应窗口=Uniform 居中；1:1=左上角对齐（与 BtnViewFit 联动）</summary>
        private (double Scale, double Ox, double Oy) ViewTransform(BitmapSource bs)
        {
            double ow = AnnotOverlay.ActualWidth, oh = AnnotOverlay.ActualHeight;
            if (BtnViewFit.IsChecked == true)
            {
                double scale = Math.Min(ow / bs.PixelWidth, oh / bs.PixelHeight);
                return (scale, (ow - bs.PixelWidth * scale) / 2.0, (oh - bs.PixelHeight * scale) / 2.0);
            }
            return (1.0, 0.0, 0.0);
        }

        /// <summary>Overlay 显示坐标 → 图像像素坐标（适应当前视图：Uniform 或 1:1）</summary>
        private bool DisplayToPixel(Point d, out int px, out int py)
        {
            px = py = 0;
            if (AnnotImg.Source is not BitmapSource bs || bs.PixelWidth <= 0 || bs.PixelHeight <= 0) return false;
            if (AnnotOverlay.ActualWidth <= 1 || AnnotOverlay.ActualHeight <= 1) return false;
            var (scale, ox, oy) = ViewTransform(bs);
            if (scale <= 0) return false;
            double fx = (d.X - ox) / scale, fy = (d.Y - oy) / scale;
            if (fx < -2 || fy < -2 || fx > bs.PixelWidth + 2 || fy > bs.PixelHeight + 2) return false;
            px = (int)Math.Round(fx); py = (int)Math.Round(fy);
            return true;
        }

        /// <summary>图像像素坐标 → Overlay 显示坐标（与 DisplayToPixel 相反，画已入库框用）</summary>
        private bool PixelToDisplay(int px, int py, out double dx, out double dy)
        {
            dx = dy = 0;
            if (AnnotImg.Source is not BitmapSource bs || bs.PixelWidth <= 0 || bs.PixelHeight <= 0) return false;
            if (AnnotOverlay.ActualWidth <= 1 || AnnotOverlay.ActualHeight <= 1) return false;
            var (scale, ox, oy) = ViewTransform(bs);
            dx = ox + px * scale; dy = oy + py * scale;
            return true;
        }

        /// <summary>显示坐标位移 → 像素位移（按当前缩放换算）</summary>
        private bool DisplayDeltaToPixel(double dxD, double dyD, out int dx, out int dy)
        {
            dx = dy = 0;
            if (AnnotImg.Source is not BitmapSource bs || bs.PixelWidth <= 0) return false;
            var (scale, _, _) = ViewTransform(bs);
            if (scale <= 0) return false;
            dx = (int)Math.Round(dxD / scale); dy = (int)Math.Round(dyD / scale);
            return true;
        }

        /// <summary>当前图已入库标注框（与 _annotSel 同序）</summary>
        private List<AnnotItem> CurAnnotItems() => _annotItems.Where(a => a.Image == _annotCurImg).ToList();

        /// <summary>AnnotItem → 像素矩形</summary>
        private static OpenCvSharp.Rect ItemRect(AnnotItem a) => new(a.X, a.Y, a.W, a.H);

        /// <summary>更新当前图第 idx 个标注框的矩形（保持 Image/Label 不变）</summary>
        private void UpdateAnnotItem(int idx, OpenCvSharp.Rect r)
        {
            var items = CurAnnotItems();
            if (idx < 0 || idx >= items.Count) return;
            var a = items[idx];
            int at = _annotItems.IndexOf(a);
            if (at < 0) return;
            _annotItems[at] = new AnnotItem(a.Image, r.X, r.Y, r.Width, r.Height, a.Label);
        }

        /// <summary>把矩形限制在图像范围内</summary>
        private OpenCvSharp.Rect ClampRect(OpenCvSharp.Rect r)
        {
            if (AnnotImg.Source is not BitmapSource bs) return r;
            int pw = bs.PixelWidth, ph = bs.PixelHeight;
            int x = Math.Clamp(r.X, 0, Math.Max(0, pw - 1)), y = Math.Clamp(r.Y, 0, Math.Max(0, ph - 1));
            int w = Math.Min(r.Width, pw - x), h = Math.Min(r.Height, ph - y);
            return new OpenCvSharp.Rect(x, y, Math.Max(0, w), Math.Max(0, h));
        }

        /// <summary>按角点缩放矩形：0=左上 1=右上 2=左下 3=右下（拖拽位移 = 对角点位移）</summary>
        private static OpenCvSharp.Rect ResizeRect(OpenCvSharp.Rect r, int dx, int dy, int corner)
        {
            int x0 = r.X, y0 = r.Y, x1 = r.X + r.Width, y1 = r.Y + r.Height;
            switch (corner)
            {
                case 0: x0 += dx; y0 += dy; break;
                case 1: x1 += dx; y0 += dy; break;
                case 2: x0 += dx; y1 += dy; break;
                case 3: x1 += dx; y1 += dy; break;
            }
            int x = Math.Min(x0, x1), y = Math.Min(y0, y1);
            return new OpenCvSharp.Rect(x, y, Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        }

        /// <summary>命中测试：显示坐标点落在哪个已入库框内（返回当前图下标；-1=未命中）</summary>
        private int HitAnnotItem(Point pos)
        {
            if (!DisplayToPixel(pos, out int px, out int py)) return -1;
            var items = CurAnnotItems();
            for (int i = 0; i < items.Count; i++)
            {
                var r = ItemRect(items[i]);
                if (px >= r.X && px <= r.X + r.Width && py >= r.Y && py <= r.Y + r.Height) return i;
            }
            return -1;
        }

        /// <summary>命中测试：显示坐标点是否落在选中框的角点手柄（8px）上</summary>
        private bool HitResizeHandle(Point pos, out int corner)
        {
            corner = -1;
            var items = CurAnnotItems();
            if (_annotSel < 0 || _annotSel >= items.Count) return false;
            var r = ItemRect(items[_annotSel]);
            if (!PixelToDisplay(r.X, r.Y, out double x0, out double y0)
                || !PixelToDisplay(r.X + r.Width, r.Y + r.Height, out double x1, out double y1)) return false;
            double h = 8;
            (double X, double Y)[] corners = [(x0, y0), (x1, y0), (x0, y1), (x1, y1)];
            for (int i = 0; i < corners.Length; i++)
                if (Math.Abs(pos.X - corners[i].X) <= h && Math.Abs(pos.Y - corners[i].Y) <= h) { corner = i; return true; }
            return false;
        }

        /// <summary>给选中框画四角缩放手柄（实心方块）</summary>
        private void AddResizeHandles(AnnotItem a)
        {
            var r = ItemRect(a);
            if (!PixelToDisplay(r.X, r.Y, out double x0, out double y0)
                || !PixelToDisplay(r.X + r.Width, r.Y + r.Height, out double x1, out double y1)) return;
            var handle = (double x, double y) => new System.Windows.Shapes.Rectangle
            {
                Width = 8, Height = 8,
                Fill = FindResource("Accent") as Brush ?? Brushes.OrangeRed,
                Stroke = Brushes.White, StrokeThickness = 1,
            };
            foreach (var (cx, cy) in new[] { (x0, y0), (x1, y0), (x0, y1), (x1, y1) })
            {
                var h = handle(cx, cy);
                Canvas.SetLeft(h, cx - 4); Canvas.SetTop(h, cy - 4);
                AnnotOverlay.Children.Add(h);
            }
        }

        /// <summary>左上角标签文字（半透明黑底白字，参考 labelimage 框上标签）</summary>
        private System.Windows.Controls.Border MakeAnnotLabel(string label, OpenCvSharp.Rect r)
        {
            if (!PixelToDisplay(r.X, r.Y, out double x0, out double y0)) return null;
            var tb = new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(2, 0, 2, 0) };
            var b = new System.Windows.Controls.Border
            {
                Child = tb,
                Background = new SolidColorBrush(Color.FromArgb(170, 20, 20, 20)),
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 0, 2),
            };
            Canvas.SetLeft(b, x0); Canvas.SetTop(b, Math.Max(0, y0 - 18));
            return b;
        }

        /// <summary>标签加入标签池（去重，排序稳定）</summary>
        private void AddLabelToPool(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return;
            if (!_annotLabelPool.Contains(label)) _annotLabelPool.Add(label);
            RefreshLabelPool();
        }

        /// <summary>刷新标签池下拉（历史标签；无标签时显示空）</summary>
        private void RefreshLabelPool()
        {
            if (AnnotLabelBox == null) return;
            var cur = AnnotLabelBox.Text ?? "";
            var old = AnnotLabelBox.SelectedItem as string;
            AnnotLabelBox.ItemsSource = _annotLabelPool.ToList();
            if (_annotLabelPool.Contains(cur)) AnnotLabelBox.Text = cur;
            else if (old != null && _annotLabelPool.Contains(old)) AnnotLabelBox.SelectedItem = old;
        }

        /// <summary>上一张图片（缩略图条联动）</summary>
        private void BtnPrevAnnot_Click(object sender, RoutedEventArgs e)
        {
            if (AnnotImgList.SelectedIndex > 0)
            {
                AnnotImgList.SelectedIndex--;
                ScrollAnnotSelIntoView();
            }
        }

        /// <summary>下一张图片（缩略图条联动）</summary>
        private void BtnNextAnnot_Click(object sender, RoutedEventArgs e)
        {
            int n = AnnotImgList.Items.Count;
            if (n > 0 && AnnotImgList.SelectedIndex < n - 1)
            {
                AnnotImgList.SelectedIndex++;
                ScrollAnnotSelIntoView();
            }
        }

        /// <summary>
        /// 把当前选中缩略图滚进可视区。缩略图条是虚拟化的（不虚拟化时上千张图会全部实例化+解码），
        /// 虚拟化之后不主动滚动，"上一张/下一张"翻到可视区外用户就看不到自己选的是哪张了。
        /// </summary>
        private void ScrollAnnotSelIntoView()
        {
            try
            {
                if (AnnotImgList.SelectedItem != null) AnnotImgList.ScrollIntoView(AnnotImgList.SelectedItem);
            }
            catch { }
        }

        /// <summary>视图切换：适应窗口 ↔ 1:1 实际像素（Image 对齐与坐标换算联动）</summary>
        private void BtnViewFit_Changed(object sender, RoutedEventArgs e)
        {
            // XAML 加载期 IsChecked="True" 会先于 AnnotImg 创建触发 Checked，必须跳过
            if (AnnotImg == null) return;
            bool fit = BtnViewFit.IsChecked == true;
            AnnotImg.Stretch = fit ? System.Windows.Media.Stretch.Uniform : System.Windows.Media.Stretch.None;
            AnnotImg.HorizontalAlignment = fit ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            AnnotImg.VerticalAlignment = fit ? VerticalAlignment.Center : VerticalAlignment.Top;
            _annotSel = -1;   // 视图变化后命中坐标失效，取消选中
            RefreshAnnotList();
            RedrawOverlay();
        }

        /// <summary>标注列表选中 → 图上选中联动（单击列表项高亮图上框）</summary>
        private void AnnotList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressAnnotSync) return;
            _annotSel = AnnotList.SelectedIndex;
            RedrawOverlay();
        }

        /// <summary>删除当前图选中的标注框（列表/图上/键盘 Delete 共用）</summary>
        private void DeleteSelectedAnnot()
        {
            if (_annotSel < 0) { AnnotDraftInfo.Text = "先单击选中一个框再删除"; return; }
            var items = CurAnnotItems();
            if (_annotSel >= items.Count) { _annotSel = -1; return; }
            var a = items[_annotSel];
            _annotItems.Remove(a);
            _annotSel = -1;
            RefreshAnnotList();
            RedrawOverlay();
            AnnotDraftInfo.Text = "已删除标注：" + a.Label;
        }

        /// <summary>从 标注.json 载入全部标注到内存（刷新列表/启动时调用；无文件或解析失败保持空）</summary>
        private void LoadAnnotItems(string dir)
        {
            _annotItems.Clear();
            string annPath = Path.Combine(dir, "标注.json");
            if (!File.Exists(annPath)) return;
            try
            {
                var root = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(annPath));
                if (root["items"] is not Newtonsoft.Json.Linq.JArray arr) return;
                foreach (var t in arr)
                {
                    var img = t["image"]?.ToString() ?? "";
                    int x = (int)(t["x"] ?? 0), y = (int)(t["y"] ?? 0);
                    int w = (int)(t["w"] ?? 0), h = (int)(t["h"] ?? 0);
                    var label = t["label"]?.ToString() ?? "";
                    if (img.Length > 0 && w > 0 && h > 0)
                    {
                        _annotItems.Add(new AnnotItem(img, x, y, w, h, label));
                        if (label.Length > 0 && !_annotLabelPool.Contains(label)) _annotLabelPool.Add(label);
                    }
                }
            }
            catch { /* 标注文件损坏时忽略，保持空态可重新标注 */ }
        }

        /// <summary>
        /// 自动保存（切图时调用）：当前图有标注才写 标注.json（参考 labelimage 切图即存）。
        ///
        /// 操作员角色必须跳过：否则"保存标注需要工程师"这道闸门形同虚设 ——
        /// 操作员随手框一个目标再切个图，训练集照样被改写。这里只提示一次，不弹窗刷屏。
        /// </summary>
        private void AutoSaveAnnot()
        {
            try
            {
                if (string.IsNullOrEmpty(_annotCurImg)) return;
                var dir = TrainDirBox.Text.Trim();
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                if (!_annotItems.Any(a => a.Image == _annotCurImg)) return;
                if (!VisionToolDemo.Vision.Production.AccessControl.IsEngineer)
                {
                    if (!_annotBlockedHinted)
                    {
                        _annotBlockedHinted = true;   // 一次运行只提示/记一次
                        ScanInfo.Text = "当前是「操作员」角色：切图不会自动写入 标注.json（改训练集需要工程师）";
                        VisionToolDemo.Vision.Production.AuditLog.Write("操作员被拦截", "自动保存标注（切图）");
                        AppendLog("[提示] 操作员角色：切图自动保存已跳过，标注未写入训练集");
                    }
                    return;
                }
                SaveAnnotNow(dir, quiet: true);
            }
            catch (Exception ex) { VisionToolDemo.Vision.AppLog.Warn("切图自动保存标注失败（标注仍在界面上）", ex); }
        }

        /// <summary>操作员被拦过自动保存提示没有（避免每次切图都刷提示与审计）</summary>
        private bool _annotBlockedHinted;

        /// <summary>添加标注：当前框 + 标签名 入列表</summary>
        private void BtnAddAnnot_Click(object sender, RoutedEventArgs e)
        {
            if (_annotDraftPx.Width < 4 || _annotDraftPx.Height < 4) { AnnotDraftInfo.Text = "先在图上拖一个框"; return; }
            string label = AnnotLabelBox.Text.Trim();
            if (string.IsNullOrEmpty(label)) { AnnotDraftInfo.Text = "先填标签名（如 张三 / 划痕）"; return; }
            if (string.IsNullOrEmpty(_annotCurImg)) { AnnotDraftInfo.Text = "先选一张图"; return; }
            _annotItems.Add(new AnnotItem(_annotCurImg, _annotDraftPx.X, _annotDraftPx.Y, _annotDraftPx.Width, _annotDraftPx.Height, label));
            AddLabelToPool(label);
            RefreshAnnotList();
            _annotDraftPx = default;
            _annotSel = CurAnnotItems().Count - 1;   // 选中刚添加的框（图上高亮+可编辑）
            RedrawOverlay();
            AnnotDraftInfo.Text = "已添加 1 条：" + label;
        }

        /// <summary>刷新标注列表显示（类别+坐标；当前图统计行同步更新；标签池同步下拉）</summary>
        private void RefreshAnnotList()
        {
            var items = CurAnnotItems();
            // 重建 ItemsSource 会触发 SelectionChanged 把选中清空：整段抑制，再恢复图上选中
            _suppressAnnotSync = true;
            AnnotList.ItemsSource = items
                .Select(a => string.Format("{0}  ({1},{2} {3}x{4})", a.Label, a.X, a.Y, a.W, a.H))
                .ToList();
            int want = Math.Min(_annotSel, items.Count - 1);
            if (_annotSel >= 0 && want >= 0 && AnnotList.SelectedIndex != want)
                AnnotList.SelectedIndex = want;
            _suppressAnnotSync = false;
            AnnotStat.Text = $"当前图 {items.Count} 框 · 共 {_annotItems.Count} 框";
            RefreshLabelPool();
        }

        /// <summary>删除选中的标注条目（列表选中或图上选中均可）</summary>
        private void BtnDelAnnot_Click(object sender, RoutedEventArgs e)
            => DeleteSelectedAnnot();

        /// <summary>清除全部标注：清空列表、当前框与草稿（加错了想重新标，一键取消）</summary>
        private void BtnClearAnnot_Click(object sender, RoutedEventArgs e)
        {
            if (_annotItems.Count == 0) { AnnotDraftInfo.Text = "还没有标注条目"; return; }
            _annotItems.Clear();
            _annotDraftPx = default;
            _annotFaceDrafts.Clear();
            _annotSel = -1;
            AnnotFaceStat.Text = "预填 0 框";
            RedrawOverlay();
            RefreshAnnotList();
            AnnotDraftInfo.Text = "已清除全部标注（可重新框选标注）";
        }

        /// <summary>检测当前图所有人脸并预填标注框（Haar 级联；多人脸各一框，Overlay 显示半透明黄框）</summary>
        private void DetectFacesAndPrefill()
        {
            _annotFaceDrafts.Clear();
            if (string.IsNullOrEmpty(_annotCurImg)) { AnnotDraftInfo.Text = "先选一张图片"; return; }
            string path = Path.Combine(TrainDirBox.Text.Trim(), _annotCurImg);
            using var mat = OpenCvSharp.Cv2.ImRead(path, OpenCvSharp.ImreadModes.Color);
            if (mat == null || mat.Empty()) { AnnotDraftInfo.Text = "图片读取失败，无法检测人脸"; return; }
            var faces = VisionToolDemo.Vision.FaceDetector.Detect(mat);
            _annotFaceDrafts.AddRange(faces);
            RefreshAnnotFace();
            AnnotDraftInfo.Text = faces.Length > 0
                ? string.Format("已检测到 {0} 张人脸并预填（黄框），点「添加全部预填」入库（标签=当前标签框）", faces.Length)
                : "未检测到人脸（模型文件缺失或图中无人脸；可关闭人脸辅助手动拖框）";
        }

        /// <summary>刷新人脸预填框显示与统计</summary>
        private void RefreshAnnotFace()
        {
            AnnotFaceStat.Text = $"预填 {_annotFaceDrafts.Count} 框";
            RedrawOverlay();
        }

        /// <summary>人脸辅助勾选状态变化（绑定 FaceAuto → 本方法）：勾选且当前有图则立即检测预填</summary>
        private void FaceAutoChanged()
        {
            _annotFaceAuto = Vm.FaceAuto;
            if (_annotFaceAuto && !string.IsNullOrEmpty(_annotCurImg) && AnnotImg.Source != null)
                DetectFacesAndPrefill();
        }

        /// <summary>「检测人脸预填框」：手动检测当前图人脸并预填</summary>
        private void BtnDetectFaces_Click(object sender, RoutedEventArgs e)
            => DetectFacesAndPrefill();

        /// <summary>「添加全部预填」：把全部人脸预填框按当前标签入库</summary>
        private void BtnAddFaceDrafts_Click(object sender, RoutedEventArgs e)
        {
            if (_annotFaceDrafts.Count == 0) { AnnotDraftInfo.Text = "还没有预填框，先点「检测人脸预填框」"; return; }
            string label = AnnotLabelBox.Text.Trim();
            if (string.IsNullOrEmpty(label)) { AnnotDraftInfo.Text = "先填标签名（如 张三 / 划痕）"; return; }
            if (string.IsNullOrEmpty(_annotCurImg)) { AnnotDraftInfo.Text = "先选一张图片"; return; }
            int n = _annotFaceDrafts.Count;
            foreach (var r in _annotFaceDrafts)
                _annotItems.Add(new AnnotItem(_annotCurImg, r.X, r.Y, r.Width, r.Height, label));
            AddLabelToPool(label);
            _annotFaceDrafts.Clear();
            RefreshAnnotFace();
            RefreshAnnotList();
            AnnotDraftInfo.Text = string.Format("已入库 {0} 条人脸标注（标签={1}），可继续拖框补充", n, label);
        }

        /// <summary>重绘标注覆盖层：人脸预填框（半透明黄）+ 当前拖框（黄实线）</summary>
        /// <summary>
        /// 全量重绘标注覆盖层（性能：静态层=已入库框/标签/人脸预填，仅状态变化重建；
        /// 动态层=拖拽中的框/选中高亮/手柄，MouseMove 每帧只更新动态层）。
        /// </summary>
        private void RedrawOverlay()
        {
            RebuildStaticLayer();
            UpdateDynLayer();
        }

        /// <summary>重建静态层：已入库框（黄实线+左上角标签）+ 人脸预填框（半透明）。状态变化时调用。</summary>
        private void RebuildStaticLayer()
        {
            AnnotStaticLayer.Children.Clear();
            var items = CurAnnotItems();
            for (int i = 0; i < items.Count; i++)
            {
                // 选中框完全由动态层画（高亮+手柄）：静态层跳过，避免拖拽移动/缩放时旧位置黄框重影
                if (i == _annotSel) continue;
                var a = items[i];
                var r = ItemRect(a);
                AnnotStaticLayer.Children.Add(MakeAnnotRectPx(r, 0.85));
                var tag = MakeAnnotLabel(a.Label, r);
                if (tag != null) AnnotStaticLayer.Children.Add(tag);
            }
            foreach (var r in _annotFaceDrafts)
                AnnotStaticLayer.Children.Add(MakeAnnotRectPx(r, 0.45));
        }

        /// <summary>更新动态层：拖拽中的框/草稿 + 选中框高亮与四角手柄。MouseMove 每帧只调这个（1-2 个元素）。</summary>
        private void UpdateDynLayer()
        {
            AnnotDynLayer.Children.Clear();
            var items = CurAnnotItems();
            bool hasSel = _annotSel >= 0 && _annotSel < items.Count;
            // 1) 拖拽中的选中框（Move/Resize）：实时位置高亮框 + 标签 + 四角手柄（优先）
            if ((_annotEditMode == AnnotEditMode.Move || _annotEditMode == AnnotEditMode.Resize) && hasSel)
            {
                var r = ItemRect(items[_annotSel]);
                var hl = MakeAnnotRectPx(r, 1.0);
                hl.Stroke = FindResource("Accent") as Brush ?? Brushes.OrangeRed;
                hl.StrokeThickness = 2.2;
                AnnotDynLayer.Children.Add(hl);
                var tag = MakeAnnotLabel(items[_annotSel].Label, r);
                if (tag != null) AnnotDynLayer.Children.Add(tag);
                AddResizeHandles(items[_annotSel]);
                return;
            }
            // 2) 拖框草稿（显示坐标，实时跟随）
            if (_annotEditMode == AnnotEditMode.Draw && _annotDragging)
            {
                AnnotDynLayer.Children.Add(MakeAnnotRect(_annotDragStart, _annotDragEnd));
                return;
            }
            // 3) 已落定的草稿（等待添加）
            if (_annotDraftPx.Width > 0 && _annotDraftPx.Height > 0)
            {
                AnnotDynLayer.Children.Add(MakeAnnotRectPx(_annotDraftPx, 0.9));
                return;
            }
            // 4) 空闲但选中了框：静态层已跳过该框，动态层补高亮框 + 标签 + 手柄
            if (hasSel && _annotEditMode == AnnotEditMode.None)
            {
                var r = ItemRect(items[_annotSel]);
                var hl = MakeAnnotRectPx(r, 1.0);
                hl.Stroke = FindResource("Accent") as Brush ?? Brushes.OrangeRed;
                hl.StrokeThickness = 2.2;
                AnnotDynLayer.Children.Add(hl);
                var tag = MakeAnnotLabel(items[_annotSel].Label, r);
                if (tag != null) AnnotDynLayer.Children.Add(tag);
                AddResizeHandles(items[_annotSel]);
            }
        }

        /// <summary>像素矩形 → 覆盖层黄框（显示坐标，带透明度，预填框半透明可区分）</summary>
        private System.Windows.Shapes.Rectangle MakeAnnotRectPx(OpenCvSharp.Rect r, double opacity)
        {
            var rect = new System.Windows.Shapes.Rectangle
            {
                Stroke = System.Windows.Media.Brushes.Yellow,
                StrokeThickness = 1.5,
                Opacity = opacity,
            };
            if (PixelToDisplay(r.X, r.Y, out double x0, out double y0)
                && PixelToDisplay(r.X + r.Width, r.Y + r.Height, out double x1, out double y1))
            {
                rect.Width = Math.Max(1, x1 - x0);
                rect.Height = Math.Max(1, y1 - y0);
                Canvas.SetLeft(rect, x0);
                Canvas.SetTop(rect, y0);
            }
            return rect;
        }

        /// <summary>保存标注到 标注.json（训练目录内；覆盖旧文件前保留 .bak）</summary>
        private void BtnSaveAnnot_Click(object sender, RoutedEventArgs e)
        {
            if (!NeedEngineer("保存标注（会改写训练集）")) return;
            var dir = TrainDirBox.Text.Trim();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { ScanInfo.Text = "目录不存在：" + dir; return; }
            if (_annotItems.Count == 0) { ScanInfo.Text = "还没有标注条目，先添加再保存"; return; }
            SaveAnnotNow(dir, quiet: false);
        }

        /// <summary>写 标注.json（手动保存 / 切图自动保存共用）；quiet=true 时不刷新 ScanInfo</summary>
        private void SaveAnnotNow(string dir, bool quiet)
        {
            if (_annotItems.Count == 0) return;
            string annPath = Path.Combine(dir, "标注.json");
            if (File.Exists(annPath)) File.Copy(annPath, annPath + ".bak", true);
            var j = new Newtonsoft.Json.Linq.JObject
            {
                ["format"] = "vision-annotations-v1",
                ["items"] = new Newtonsoft.Json.Linq.JArray(_annotItems.Select(a =>
                    new Newtonsoft.Json.Linq.JObject
                    {
                        ["image"] = a.Image, ["x"] = a.X, ["y"] = a.Y,
                        ["w"] = a.W, ["h"] = a.H, ["label"] = a.Label,
                    })),
            };
            // 标注是人工一小时一小时标出来的，必须原子写：写一半就整份作废（现场最不能接受的一种丢失）
            VisionToolDemo.Vision.SafeFile.WriteAllText(annPath, j.ToString(Newtonsoft.Json.Formatting.Indented));
            // 保存标注后即进入标注模式（后续「开始训练」按 标注.json 加载），避免用户标完却按文件夹模式训练
            _useAnnotated = true;
            _modeDir = dir;
            RefreshModeInfo();
            if (!quiet) ScanInfo.Text = $"已保存 {_annotItems.Count} 条标注到 标注.json，已切换到标注模式（直接点「开始训练」即可）";
        }

        /// <summary>
        /// 从标注训练集加载：按标注框+标签构建样本，可直接训练。
        /// 加载要按框裁图（每个框一次缩放），几千个框也是几十秒 —— 放后台跑，别冻住界面。
        /// </summary>
        private async void BtnLoadAnnot_Click(object sender, RoutedEventArgs e)
        {
            var dir = TrainDirBox.Text.Trim();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { ScanInfo.Text = "目录不存在：" + dir; return; }
            if (_training) { ScanInfo.Text = "训练进行中，先停下再加载标注训练集"; return; }

            var trainer = new DeepTrainer();
            _training = true;                     // 借这个标记挡住重复点击（不是训练，但没有它加载期间按钮还能再点）
            Vm.IsTrainRunning = true;
            ScanInfo.Text = "正在加载标注训练集…";
            trainer.OnLoadProgress = (done, total) => Ui(() =>
                ScanInfo.Text = string.Format("正在加载标注训练集 {0}/{1}…", done, total));
            try
            {
                var stats = await Task.Run(() => trainer.LoadAnnotated(dir));
                _useAnnotated = true;
                _modeDir = dir;
                RefreshModeInfo();
                ScanInfo.Text = "标注训练集：标签 " + stats.Count + " 个，样本 " + stats.Values.Sum() + " 个："
                    + string.Join("，", stats.Select(kv => kv.Key + "×" + kv.Value))
                    + "\n识别时：视觉页「深度学习推理」任务类型选 2=滑窗多人/多目标识别";
            }
            catch (Exception ex)
            {
                ScanInfo.Text = "加载标注训练集失败：" + ex.Message;
            }
            finally
            {
                trainer.OnLoadProgress = null;
                _training = false;
                Vm.IsTrainRunning = false;
            }
        }

        // ============================== 模型检查点（继续训练） ==============================

        /// <summary>保存当前模型为 .vtmodel（之后可「加载模型继续训练」，不用每次从头训）</summary>
        private void BtnSaveModel_Click(object sender, RoutedEventArgs e)
        {
            if (_model == null) return;
            var dlg = new SaveFileDialog
            {
                Title = "保存模型检查点（.vtmodel）",
                Filter = "模型检查点|*.vtmodel",
                FileName = "model.vtmodel",
                InitialDirectory = Path.Combine(AppContext.BaseDirectory, "train_output"),
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                DeepTrainer.SaveModel(_model, dlg.FileName);
                AppendLog("[保存成功] " + dlg.FileName);
                TrainStatus.Text = "模型已保存：" + dlg.FileName + "（以后可加载继续训练）";
            }
            catch (Exception ex)
            {
                VisionToolDemo.Vision.AppLog.Error("保存标注失败：" + ex.Message, ex);
                AppendLog("[错误] 保存失败：" + ex.Message);
            }
        }

        /// <summary>加载 .vtmodel 作继续训练种子：显示已训轮数，点「开始训练」即接着跑</summary>
        private void BtnLoadModel_Click(object sender, RoutedEventArgs e)
        {
            if (_training) return;
            var dlg = new OpenFileDialog
            {
                Title = "选择模型检查点（.vtmodel，本软件训练页保存的）",
                Filter = "模型检查点|*.vtmodel|所有文件|*.*",
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var m = DeepTrainer.LoadModel(dlg.FileName);
                _model = m;
                Vm.IsModelReady = true;
                if (_trainer != null && _trainer.Labels.Count > 0 && _trainer.Labels.Count != m.Labels.Count)
                    TrainStatus.Text = "注意：加载模型的类别数与当前训练集不一致，点「开始训练」会从头训";
                else
                    TrainStatus.Text = string.Format("已加载模型（{0} 轮，acc {1:P0}）：点「开始训练」继续训练，不重头开始。",
                        m.FinalEpoch, m.TrainAcc);
                AppendLog("[加载模型] " + dlg.FileName + "（已训 " + m.FinalEpoch + " 轮，类别："
                    + string.Join("/", m.Labels) + "）");
            }
            catch (Exception ex)
            {
                AppendLog("[错误] 加载模型失败：" + ex.Message);
                TrainStatus.Text = "加载模型失败：" + ex.Message;
            }
        }

        // ============================== 工具 ==============================

        /// <summary>切到 UI 线程执行（训练日志从后台线程回流）</summary>
        private void Ui(Action a) => Dispatcher.BeginInvoke(a, DispatcherPriority.Background);

        /// <summary>追加一行日志（自动滚动到底部）</summary>
        /// <summary>构建混淆矩阵表格：corner + 类别表头 + NxN 色块格（对角绿/少量混淆黄/明显混淆橙红，色深按计数归一化）。
        /// 结构格（corner/表头/行标签/零值格）跟随主题背景与文字色；数据格保留语义色（对角绿/混淆黄/橙红）+ 白字。</summary>
        private void BuildConfusion(int[][] conf, List<string> labels)
        {
            CmGrid.Children.Clear();
            CmGrid.RowDefinitions.Clear();
            CmGrid.ColumnDefinitions.Clear();
            int n = conf?.Length ?? 0;
            // 表头行与首列：corner + 类别名
            CmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            for (int c = 0; c < Math.Max(1, n); c++)
                CmGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int r = 0; r <= n; r++)
                CmGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // 结构格背景/文字跟随当前主题（亮色主题=浅底黑字，深色主题=深底白字）
            Brush panelBg = (Brush)FindResource("PanelBg") ?? Brushes.Transparent;
            Brush fg = (Brush)FindResource("Fg") ?? Brushes.Black;

            void Cell(int row, int col, string text, Brush bg, Brush fgColor, bool diag = false)
            {
                var b = new Border
                {
                    Background = bg,
                    CornerRadius = new CornerRadius(3),
                    Margin = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = text,
                        FontSize = 12,
                        FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = fgColor,
                        Margin = new Thickness(0, 6, 0, 6),
                        TextWrapping = TextWrapping.Wrap,          // 长标签/空态提示自动换行，防横向裁剪
                        TextAlignment = TextAlignment.Center,
                    },
                };
                if (diag) b.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(82, 192, 138));
                if (diag) b.BorderThickness = new Thickness(2);
                Grid.SetRow(b, row);
                Grid.SetColumn(b, col);
                CmGrid.Children.Add(b);
            }

            // 空态提示
            if (conf == null || labels == null || n == 0)
            {
                Cell(0, 0, "（尚未训练，训练完成后自动生成各类别混淆统计）", panelBg, fg);
                return;
            }

            // corner + 类别表头 + 行标签：结构格跟随主题
            Cell(0, 0, "真实 预测", panelBg, fg);
            for (int c = 0; c < n; c++)
                Cell(0, c + 1, labels[c], panelBg, fg);
            for (int r = 0; r < n; r++)
            {
                Cell(r + 1, 0, labels[r], panelBg, fg);
                int total = 0;
                for (int c = 0; c < n; c++) total += conf[r][c];
                for (int c = 0; c < n; c++)
                {
                    int v = conf[r][c];
                    Brush bg;
                    if (v == 0) { bg = panelBg; Cell(r + 1, c + 1, "0", bg, fg); continue; }
                    else if (r == c)
                    {
                        float k = Math.Clamp(0.30f + 0.60f * v / Math.Max(1, total), 0.30f, 1f);
                        bg = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(70 * k + 40), (byte)(190 * k + 30), (byte)(130 * k + 40)));
                    }
                    else if (v <= 2)
                    {
                        float k = 0.30f + 0.30f * v;
                        bg = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(210 * k + 40), (byte)(150 * k + 40), (byte)(50 * k + 30)));
                    }
                    else
                    {
                        float k = Math.Min(1f, 0.45f + 0.30f * v / 5f);
                        bg = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(230 * k + 20), (byte)(80 * k + 30), (byte)(60 * k + 30)));
                    }
                    Cell(r + 1, c + 1, v.ToString(), bg, Brushes.White, r == c);
                }
            }
        }


        /// <summary>
        /// 在 Canvas 上画训练曲线：归一化折线 + 上界/下界/末值刻度文字。
        /// 点数超过上限时等间隔抽样（保留最后一个点）—— 曲线是每轮全量重画的，
        /// 不抽样的话跑 5000 轮时每轮都要串 5000 个点，越训越卡。
        /// </summary>
        private static void DrawChart(Canvas cv, List<float> hist, Color line)
        {
            cv.Children.Clear();
            if (hist.Count == 0) return;
            float w = (float)cv.ActualWidth, h = (float)cv.ActualHeight;
            if (w < 20 || h < 20) return;
            float mn = hist.Min(), mx = hist.Max();
            float span = Math.Max(1e-6f, mx - mn);
            int n = hist.Count;
            var pts = new PointCollection();
            foreach (int i in Vision.Train.ChartSampler.Indices(n))
            {
                double x = 8 + i * (w - 16) / Math.Max(1, n - 1);
                double y = h - 14 - (hist[i] - mn) / span * (h - 26);
                pts.Add(new Point(x, y));
            }
            cv.Children.Add(new System.Windows.Shapes.Polyline
            {
                Points = pts,
                Stroke = new SolidColorBrush(line),
                StrokeThickness = 2,
            });
            void Txt(string text, double x, double y)
            {
                var tb = new TextBlock { Text = text, FontSize = 10, Foreground = Brushes.Gray };
                Canvas.SetLeft(tb, x);
                Canvas.SetTop(tb, y);
                cv.Children.Add(tb);
            }
            Txt(mx.ToString(mx >= 10 ? "0.0" : "0.000"), 2, 0);
            Txt(mn.ToString(mn >= 10 ? "0.0" : "0.000"), 2, h - 13);
            Txt(hist[hist.Count - 1].ToString(hist[hist.Count - 1] >= 10 ? "0.0" : "0.000"), w - 46, 0);
        }

        /// <summary>
        /// 追加日志：进内存缓冲（O(1)，由 200ms 定时器合并写进 TextBox）+ 同时写日志文件。
        /// 以前每行都整串重设一次（最多 6 万字符）并 ScrollToEnd —— 训练到后期日志变长后，
        /// 每行都要重排整个 TextBox，日志面板本身成了卡顿来源。
        /// </summary>
        private void AppendLog(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            EnsureLogFile();          // 还没开日志文件就开一个（异常早于训练开始也能留下来）
            _logFile?.Write(text);    // 落盘：内部攒够一批才真正写，失败静默不影响界面
            lock (_logBuf)
            {
                _logBuf.Append(text).Append(Environment.NewLine);
                // 页面被切走时定时器停着，缓冲可能一直长（训练还在跑）；
                // 到 40 万字符就丢最老的 10 万，别把内存拖着往上涨
                if (_logBuf.Length > 400_000) _logBuf.Remove(0, 100_000);
            }
        }

        /// <summary>没有活动日志文件就开一个（只在界面线程建，训练线程只往里写）</summary>
        private void EnsureLogFile()
        {
            if (_logFile != null) return;
            if (!Dispatcher.CheckAccess()) return;
            _logFile = Vision.Train.TrainLogFile.TryCreate(DateTime.Now);
            LogFileInfo.Text = _logFile == null
                ? "日志文件写入失败（只能看界面日志）"
                : "日志文件：" + Path.GetFileName(_logFile.Path);
        }

        /// <summary>把缓冲的日志一次写进界面（自带换行，滚动由 LogText 变更订阅统一做）</summary>
        private void FlushLog()
        {
            _logFile?.Flush();   // 文件缓冲顺带刷一下（写失败也只丢一批，不抛）
            string block;
            lock (_logBuf)
            {
                if (_logBuf.Length == 0) return;
                block = _logBuf.ToString();
                _logBuf.Clear();
            }
            Vm.AppendText(block);
        }
    }
}
