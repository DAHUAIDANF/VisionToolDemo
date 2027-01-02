using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Production;
using VisionToolDemo.Vision.Train;
using VisionToolDemo.Wpf.Mvvm;

namespace VisionToolDemo.Wpf.ViewModels
{
    /// <summary>
    /// 训练页 ViewModel（MVVM 第 2 批：训练页整体迁移）。
    ///
    /// 这里承载训练页的全部业务：
    ///  - 训练集目录、模式（子文件夹=类别 / 标注训练集）与配置持久化（TrainConfig）；
    ///  - 训练执行（DeepTrainer：后台加载 → 训练 → 每轮曲线数据、停止、断点续训、日志落盘）；
    ///  - 验证 / 导出 ONNX / 保存与加载 .vtmodel；
    ///  - 标注数据（AnnotDataset：标注.json 读写、框增删改、标签池）与切图、自动保存、人脸预填。
    ///
    /// 仍留在 View（TrainPage.xaml.cs）的只有"长得像界面"的那部分：
    ///  画布坐标换算（显示↔像素）、命中测试、Canvas 画框/画曲线、混淆矩阵格子的构建、
    ///  缩略图滚动、主题色点。View 与这里通过属性/命令 + 四个"请重绘"事件交互，
    ///  不再用"VM 发事件 → View 里的 BtnXxx_Click 执行业务"那套伪 MVVM。
    /// </summary>
    public sealed class TrainViewModel : ViewModelBase
    {
        // ==================== 依赖 ====================
        private readonly AnnotDataset _annot = new();
        private readonly List<float> _lossHist = new();
        private readonly List<float> _accHist = new();

        /// <summary>标注图解码缓存（最多 4 张：上一张/下一张不重解码）</summary>
        private readonly LruCache<string, BitmapSource> _annotImgCache = new(4);

        /// <summary>切图请求序号：异步解码回到界面时判断"用户已经切到别的图了"</summary>
        private int _annotImgToken;

        // ==================== 训练状态 ====================
        private DeepTrainer _trainer;
        private DeepTrainer.TrainedModel _model;
        private volatile bool _training;
        private readonly System.Diagnostics.Stopwatch _trainWatch = new();
        private TrainLogFile _logFile;
        private TrainCheckpoint _ckpt;
        private DeepTrainer.TrainedModel _ckptModel;
        private int _resumeBase;
        private string _runDir = "";
        private bool _runAnnotated;

        // ==================== 标注状态 ====================
        private string _annotCurImg = "";
        private int _annotSel = -1;
        private bool _suppressSelSync;
        private bool _useAnnotated;
        private string _modeDir = "";
        private bool _annotBlockedHinted;
        private Rect _annotDraftPx;
        private readonly List<Rect> _annotFaceDrafts = new();

        /// <summary>日志缓冲：高频日志攒起来由 200ms 定时器一次写进界面</summary>
        private readonly System.Text.StringBuilder _logBuf = new();
        private readonly DispatcherTimer _logTimer;

        // ==================== 命令字段（供 CanExecute 刷新） ====================
        private readonly RelayCommand _train;
        private readonly RelayCommand _stop;
        private readonly RelayCommand _validate;
        private readonly RelayCommand _export;
        private readonly RelayCommand _saveModel;
        private readonly RelayCommand _loadModel;
        private readonly RelayCommand _browseDir;
        private readonly RelayCommand _scanDir;
        private readonly RelayCommand _loadAnnotDataset;
        private readonly RelayCommand _pickAnnot;
        private readonly RelayCommand _refreshAnnot;
        private readonly RelayCommand _saveAnnot;
        private readonly RelayCommand _clearAnnot;
        private readonly RelayCommand _addAnnot;
        private readonly RelayCommand _delAnnot;
        private readonly RelayCommand _prevAnnot;
        private readonly RelayCommand _nextAnnot;
        private readonly RelayCommand _detectFaces;
        private readonly RelayCommand _addFaceDrafts;
        private readonly RelayCommand _openLogDir;

        public TrainViewModel()
        {
            _train = new RelayCommand(async () => await TrainAsync(), () => !IsTrainRunning);
            _stop = new RelayCommand(StopTraining, () => IsTrainRunning);
            _validate = new RelayCommand(ValidateOne, () => IsModelReady);
            _export = new RelayCommand(ExportOnnx, () => IsModelReady);
            _saveModel = new RelayCommand(SaveModelFile, () => IsModelReady);
            _loadModel = new RelayCommand(LoadModelFile);
            _browseDir = new RelayCommand(BrowseDir);
            _scanDir = new RelayCommand(ScanDir);
            _loadAnnotDataset = new RelayCommand(LoadAnnotatedDataset);
            _pickAnnot = new RelayCommand(PickAnnotImage);
            _refreshAnnot = new RelayCommand(RefreshAnnotList);
            _saveAnnot = new RelayCommand(SaveAnnotManually);
            _clearAnnot = new RelayCommand(ClearAllAnnot);
            _addAnnot = new RelayCommand(AddAnnotFromDraft);
            _delAnnot = new RelayCommand(DeleteSelectedAnnot);
            _prevAnnot = new RelayCommand(PrevAnnotImage);
            _nextAnnot = new RelayCommand(NextAnnotImage);
            _detectFaces = new RelayCommand(DetectFacesAndPrefill);
            _addFaceDrafts = new RelayCommand(AddFaceDraftsToDataset);
            _openLogDir = new RelayCommand(OpenLogDir);

            // 初始值（原来写在 XAML 的 Text="..." 上，改绑定后必须在 VM 里给）
            _sideText = "32";
            _epochsText = "100";
            _lrText = "0.003";
            _batchText = "8";
            _seedText = "20260926";
            _scanInfoText = "尚未扫描：点「扫描统计」查看类别与样本数";
            _statusText = "就绪";
            _logFileInfoText = "日志同时写入文件（训练开始后生成）";
            _annotCurImgNameText = "（未选图）";
            _annotDraftInfoText = "未框选";
            _annotFaceStatText = "预填 0 框";
            _annotStatText = "共 0 框";
            _progText = "0/0";
            _sumAccText = "—";
            _sumLossText = "—";
            _sumTimeText = "—";
            _sumDataText = "—";

            ApplyTrainConfig(TrainConfig.Load());   // 恢复上次的训练参数
            LoadCheckpointHint();                   // 有未完成训练就在状态栏提示

            // 日志 200ms 合并写入（训练每轮回调很密，逐行整串重设 TextBox 会卡）
            _logTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(200),
            };
            _logTimer.Tick += (_, _) => FlushLog();
            _logTimer.Start();
        }

        // ==================== 给 View 的"请重绘"信号 ====================

        /// <summary>标注覆盖层需要重画（框增删、切图、选中变化、人脸预填变化）</summary>
        public event Action OverlayInvalidated;

        /// <summary>训练曲线需要重画（每轮一次）</summary>
        public event Action ChartsInvalidated;

        /// <summary>混淆矩阵需要重画（训练完成）</summary>
        public event Action ConfusionInvalidated;

        /// <summary>请把当前选中的缩略图滚进可视区（上一张/下一张）</summary>
        public event Action ScrollSelectedIntoViewRequested;

        private void RaiseOverlay() => OverlayInvalidated?.Invoke();

        // ==================== 训练参数 ====================

        private string _sideText;
        public string SideText { get => _sideText; set => Set(ref _sideText, value); }

        private string _epochsText;
        public string EpochsText { get => _epochsText; set => Set(ref _epochsText, value); }

        private string _lrText;
        public string LrText { get => _lrText; set => Set(ref _lrText, value); }

        private string _batchText;
        public string BatchText { get => _batchText; set => Set(ref _batchText, value); }

        private string _seedText;
        public string SeedText { get => _seedText; set => Set(ref _seedText, value); }

        private bool _augment;
        /// <summary>数据增强开关（默认关：实测表面纹理数据通常负收益）</summary>
        public bool Augment { get => _augment; set => Set(ref _augment, value); }

        private bool _autoResume = true;
        /// <summary>中断后自动续训（写入配置）</summary>
        public bool AutoResume
        {
            get => _autoResume;
            set { if (Set(ref _autoResume, value)) SaveTrainConfig(); }
        }

        // ==================== 目录与模式 ====================

        private string _trainDir = "";
        /// <summary>
        /// 训练集目录。用户改了目录（手输/浏览）→ 上一份目录选的加载方式作废，退回"子文件夹=类别"。
        /// 不这样，改完目录还带着上次的标注模式，点开始训练就报"目录里没有 标注.json"
        /// ——那就是现场遇到过的 InvalidOperationException。
        /// </summary>
        public string TrainDir
        {
            get => _trainDir;
            set
            {
                if (!Set(ref _trainDir, value)) return;
                string now = (value ?? "").Trim();
                if (string.Equals(now, _modeDir, StringComparison.OrdinalIgnoreCase)) return;
                _modeDir = now;
                _useAnnotated = false;
                RefreshModeInfo();
            }
        }

        private string _scanInfoText;
        public string ScanInfoText { get => _scanInfoText; private set => Set(ref _scanInfoText, value); }

        private string _modeInfoText = "";
        public string ModeInfoText { get => _modeInfoText; private set => Set(ref _modeInfoText, value); }

        private void RefreshModeInfo() => ModeInfoText = TrainMode.Describe(_useAnnotated);

        private void BrowseDir()
        {
            var dlg = new OpenFolderDialog { Title = "选择训练集目录（子文件夹=类别）" };
            if (dlg.ShowDialog() == true) TrainDir = dlg.FolderName;
        }

        /// <summary>扫描目录：统计类别与样本数，校验是否满足训练条件（同时切回"子文件夹=类别"模式）</summary>
        private void ScanDir()
        {
            string dir = (TrainDir ?? "").Trim();
            if (dir.Length == 0 || !Directory.Exists(dir))
            {
                ScanInfoText = "目录不存在：" + dir;
                return;
            }
            try
            {
                Dictionary<string, int> stats = new DeepTrainer().CountFolder(dir);   // 只数文件，不解码
                // 扫描子文件夹 = 明确切换到「子文件夹=类别」模式（之前点过「加载标注」的话不重置会一直按标注训练）
                _useAnnotated = false;
                _modeDir = dir;
                RefreshModeInfo();
                if (stats.Count == 0)
                {
                    ScanInfoText = "该目录下没有子文件夹（子文件夹=类别，支持 png/jpg/jpeg/bmp/webp/tif/tiff）";
                    return;
                }
                int total = stats.Values.Sum();
                if (total == 0)
                {
                    ScanInfoText = "该目录的子文件夹里没有找到任何图片（子文件夹=类别，支持 png/jpg/jpeg/bmp/webp/tif/tiff）";
                    return;
                }
                ScanInfoText = "已切换到「子文件夹=类别」模式（取消标注）。类别 " + stats.Count + " 个，共 " + total + " 张："
                    + string.Join("，", stats.Select(kv => kv.Key + "×" + kv.Value));
                List<string> bad = stats.Where(kv => kv.Value < 2).Select(kv => kv.Key).ToList();
                if (bad.Count > 0) ScanInfoText += "\n注意：以下类别不足 2 张，训练会失败：" + string.Join("、", bad);
            }
            catch (Exception ex)
            {
                ScanInfoText = "扫描失败：" + ex.Message;
            }
        }

        // ==================== 训练监控状态 ====================

        private bool _isTrainRunning;
        /// <summary>训练是否进行中（控制 停止/验证/导出/保存 按钮可用）</summary>
        public bool IsTrainRunning
        {
            get => _isTrainRunning;
            private set
            {
                if (!Set(ref _isTrainRunning, value)) return;
                _train?.RaiseCanExecuteChanged();
                _stop?.RaiseCanExecuteChanged();
            }
        }

        private bool _isModelReady;
        /// <summary>模型是否已训练/加载就绪（验证/导出/保存可用）</summary>
        public bool IsModelReady
        {
            get => _isModelReady;
            private set
            {
                if (!Set(ref _isModelReady, value)) return;
                _validate?.RaiseCanExecuteChanged();
                _export?.RaiseCanExecuteChanged();
                _saveModel?.RaiseCanExecuteChanged();
            }
        }

        private string _statusText;
        public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

        private double _progressMaximum = 100;
        public double ProgressMaximum { get => _progressMaximum; private set => Set(ref _progressMaximum, value); }

        private double _progressValue;
        public double ProgressValue { get => _progressValue; private set => Set(ref _progressValue, value); }

        private string _progText;
        public string ProgText { get => _progText; private set => Set(ref _progText, value); }

        private string _sumAccText;
        public string SumAccText { get => _sumAccText; private set => Set(ref _sumAccText, value); }

        private string _sumLossText;
        public string SumLossText { get => _sumLossText; private set => Set(ref _sumLossText, value); }

        private string _sumTimeText;
        public string SumTimeText { get => _sumTimeText; private set => Set(ref _sumTimeText, value); }

        private string _sumDataText;
        public string SumDataText { get => _sumDataText; private set => Set(ref _sumDataText, value); }

        /// <summary>loss / acc 历史（View 画曲线用；只读，避免外部改动）</summary>
        public IReadOnlyList<float> LossHistory => _lossHist;
        public IReadOnlyList<float> AccHistory => _accHist;

        private int _epochTick;
        /// <summary>每轮自增：View 靠它触发重画曲线（不必把 List 做成可观察集合）</summary>
        public int EpochTick { get => _epochTick; private set => Set(ref _epochTick, value); }

        private int[][] _confusion;
        public int[][] Confusion { get => _confusion; private set => Set(ref _confusion, value); }

        private IReadOnlyList<string> _confusionLabels = Array.Empty<string>();
        public IReadOnlyList<string> ConfusionLabels { get => _confusionLabels; private set => Set(ref _confusionLabels, value); }

        // ==================== 日志 ====================

        private string _logText = "";
        public string LogText { get => _logText; set => Set(ref _logText, value); }

        private string _logFileInfoText;
        public string LogFileInfoText { get => _logFileInfoText; private set => Set(ref _logFileInfoText, value); }

        /// <summary>界面日志窗口上限：超过 24000 字符只留最近 12000（全量已落盘）</summary>
        private const int LogTextMax = 24_000;
        private const int LogTextKeep = 12_000;

        /// <summary>追加一整段文本（自带换行）</summary>
        public void AppendText(string block)
        {
            if (string.IsNullOrEmpty(block)) return;
            if (LogText.Length > LogTextMax) LogText = LogText.Substring(LogText.Length - LogTextKeep);
            LogText += block;
        }

        /// <summary>追加一行日志（进内存缓冲由 200ms 定时器合并写入；同时落盘）</summary>
        private void AppendLog(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            EnsureLogFile();          // 还没开日志文件就开一个（异常早于训练开始也能留下来）
            _logFile?.Write(text);    // 落盘：内部攒够一批才真正写，失败静默不影响界面
            lock (_logBuf)
            {
                _logBuf.Append(text).Append(Environment.NewLine);
                // 页面被切走时定时器停着，缓冲可能一直长（训练还在跑）：到 40 万字符丢最老的 10 万
                if (_logBuf.Length > 400_000) _logBuf.Remove(0, 100_000);
            }
        }

        /// <summary>没有活动日志文件就开一个（只在界面线程建，后台线程只往里写）</summary>
        private void EnsureLogFile()
        {
            if (_logFile != null) return;
            if (!OnUiThread()) return;
            _logFile = TrainLogFile.TryCreate(DateTime.Now);
            LogFileInfoText = _logFile == null
                ? "日志文件写入失败（只能看界面日志）"
                : "日志文件：" + Path.GetFileName(_logFile.Path);
        }

        /// <summary>换一个日志文件（每次点「开始训练」一个文件，方便对上"那次训练"）</summary>
        private void StartLogFile()
        {
            _logFile?.Dispose();
            _logFile = TrainLogFile.TryCreate(DateTime.Now);
            LogFileInfoText = _logFile == null
                ? "日志文件写入失败（只能看界面日志）"
                : "日志文件：" + Path.GetFileName(_logFile.Path);
        }

        /// <summary>把缓冲的日志一次写进界面（滚动由 View 监听 LogText 变更统一做）</summary>
        public void FlushLog()
        {
            _logFile?.Flush();
            string block;
            lock (_logBuf)
            {
                if (_logBuf.Length == 0) return;
                block = _logBuf.ToString();
                _logBuf.Clear();
            }
            AppendText(block);
        }

        /// <summary>打开日志目录（没生成过就先建出来，点开空的也比点不开强）</summary>
        private void OpenLogDir()
        {
            try
            {
                string dir = TrainLogFile.Folder;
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

        // ==================== 配置持久化 ====================

        /// <summary>把配置套到属性上（缺字段用默认；目录不存在就不填，避免指向已删除的目录）</summary>
        private void ApplyTrainConfig(TrainConfig cfg)
        {
            if (cfg == null) cfg = new TrainConfig();
            SideText = cfg.InputSide.ToString();
            EpochsText = cfg.Epochs.ToString();
            LrText = cfg.Lr.ToString(System.Globalization.CultureInfo.InvariantCulture);
            BatchText = cfg.Batch.ToString();
            SeedText = cfg.Seed.ToString();
            Augment = cfg.Augment;
            AutoResume = cfg.AutoResume;
            if (!string.IsNullOrWhiteSpace(cfg.Dir) && Directory.Exists(cfg.Dir)) TrainDir = cfg.Dir;
            // 恢复标注模式必须在目录赋值之后，且只在"标注.json 真在"时才恢复：
            // 否则下次点「开始训练」会直接报"目录里没有 标注.json"
            _modeDir = (TrainDir ?? "").Trim();
            _useAnnotated = cfg.UseAnnotated
                && !string.IsNullOrWhiteSpace(_modeDir)
                && TrainMode.HasAnnotations(_modeDir);
            RefreshModeInfo();
        }

        /// <summary>把属性记成配置（空目录也照记，用户下次回来还能看到自己填的路径）</summary>
        public void SaveTrainConfig()
        {
            var old = TrainConfig.Load();
            var cfg = new TrainConfig
            {
                Dir = (TrainDir ?? "").Trim(),
                Augment = Augment,
                UseAnnotated = _useAnnotated,
                AutoResume = AutoResume,
            };
            // 数字框里可能是手输的非法值：能解析就记，解析不了保留上一次的值
            cfg.InputSide = int.TryParse((SideText ?? "").Trim(), out int side) ? side : old.InputSide;
            cfg.Epochs = int.TryParse((EpochsText ?? "").Trim(), out int epochs) ? epochs : old.Epochs;
            cfg.Lr = float.TryParse((LrText ?? "").Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float lr) ? lr : old.Lr;
            cfg.Batch = int.TryParse((BatchText ?? "").Trim(), out int batch) ? batch : old.Batch;
            cfg.Seed = long.TryParse((SeedText ?? "").Trim(), out long seed) ? seed : old.Seed;
            string err = cfg.Save();
            if (err != null) AppendLog("[警告] 训练配置保存失败：" + err);
        }

        // ==================== 断点续训 ====================

        /// <summary>打开页面时看一眼有没有未完成的训练断点：有就在状态栏写清楚，只提示不自动开训</summary>
        private void LoadCheckpointHint()
        {
            try
            {
                _ckptModel = null;
                _ckpt = TrainCheckpoint.TryLoad(out DeepTrainer.TrainedModel model);
                if (_ckpt == null || !AutoResume) return;
                _ckptModel = model;
                StatusText = string.Format("上次训练未完成（第 {0}/{1} 轮）：点「开始训练」自动接着跑（不想续训就取消勾选「中断后自动续训」）",
                    _ckpt.DoneEpochs, _ckpt.TargetEpochs);
            }
            catch { _ckpt = null; _ckptModel = null; }
        }

        /// <summary>存一份训练断点（元信息记累计轮数）。失败只写日志，不打断训练</summary>
        private void SaveCheckpoint(DeepTrainer.TrainedModel model, DeepTrainer trainer, string dir, bool annotated, int doneThisRun)
        {
            if (model == null || trainer == null) return;
            var meta = new TrainCheckpoint
            {
                Dir = dir,
                Mode = annotated ? "annot" : "folder",
                Labels = new List<string>(model.Labels ?? trainer.Labels),
                InputSide = model.InputSide,
                TargetEpochs = _resumeBase + trainer.Epochs,
                DoneEpochs = doneThisRun,   // 累计轮号（trainer.EpochOffset 已经算进去了）
                SampleCount = trainer.Samples.Count,
            };
            string err = TrainCheckpoint.Save(model, meta);
            if (err != null)
            {
                AppendLog("[警告] " + err);
                return;
            }
            _ckpt = meta;
            _ckptModel = model;
        }

        // ==================== 训练 ====================

        /// <summary>从界面属性读参数并构造训练器（只读参数、不加载数据）</summary>
        private DeepTrainer ReadTrainerSettings()
        {
            var t = new DeepTrainer();
            if (!int.TryParse((SideText ?? "").Trim(), out int side)) throw new InvalidOperationException("输入边长必须是整数");
            if (!int.TryParse((EpochsText ?? "").Trim(), out int epochs)) throw new InvalidOperationException("训练轮数必须是整数");
            if (!float.TryParse((LrText ?? "").Trim(), out float lr)) throw new InvalidOperationException("学习率必须是数字");
            if (!int.TryParse((BatchText ?? "").Trim(), out int batch)) throw new InvalidOperationException("批大小必须是整数");
            if (!long.TryParse((SeedText ?? "").Trim(), out long seed)) throw new InvalidOperationException("随机种子必须是整数");
            t.InputSide = side;
            t.Epochs = epochs;
            t.Lr = lr;
            t.Batch = Math.Max(1, batch);
            t.Seed = seed;
            t.Augment = Augment;
            t.Log = m => OnUi(() => AppendLog(m));
            if (t.InputSide < 16 || t.InputSide > 256 || t.InputSide % 2 != 0)
                throw new InvalidOperationException("输入边长需为 16~256 的偶数（默认 32）");
            if (t.Epochs < 1 || t.Epochs > 100000) throw new InvalidOperationException("训练轮数需在 1~100000");
            if (t.Lr <= 0 || t.Lr > 1) throw new InvalidOperationException("学习率需在 (0,1]");
            string dir = (TrainDir ?? "").Trim();
            if (!Directory.Exists(dir)) throw new InvalidOperationException("训练集目录不存在：" + dir);
            return t;
        }

        /// <summary>按当前模式加载数据集（标注框 / 子文件夹分类），供后台线程调用</summary>
        private static void LoadDataset(DeepTrainer t, string dir, bool annotated)
        {
            if (annotated)
            {
                t.LoadAnnotated(dir);
                if (t.Labels.Count < 2) throw new InvalidOperationException("至少需要 2 个标签（如 张三/李四，或 良品/划痕）");
            }
            else
            {
                t.LoadFolder(dir);
                if (t.Labels.Count < 2) throw new InvalidOperationException("至少需要 2 个类别（子文件夹）");
            }
        }

        /// <summary>
        /// 开始训练：数据集在后台加载（有进度、可停止），加载完再进训练线程，日志实时回流。
        /// 原来这是 View 里的 async void BtnTrain_Click（约 170 行），业务全部搬到这里。
        /// </summary>
        private async Task TrainAsync()
        {
            if (_training) return;
            // 训练会覆盖断点/模型（现场跑着的链会立刻受影响），属于工程师操作
            if (!NeedEngineer("开始训练")) return;

            DeepTrainer trainer;
            try { trainer = ReadTrainerSettings(); }
            catch (Exception ex)
            {
                StatusText = "参数错误：" + ex.Message;
                AppendLog("[错误] " + ex.Message);
                return;
            }

            string dir = (TrainDir ?? "").Trim();
            bool annotated = _useAnnotated;
            // 标注模式但目录里没有 标注.json：直接拦在这里说清楚怎么办，
            // 而不是让后台加载抛异常、状态栏只留一句"数据加载失败"
            if (annotated && !TrainMode.HasAnnotations(dir))
            {
                const string msg = "当前是「标注训练集」模式，但这个目录里没有 标注.json";
                StatusText = msg + "：先在「2 标注」区框选并点「保存标注」，或点「扫描统计」切回子文件夹=类别";
                AppendLog("[错误] " + msg + "：" + dir);
                AppendLog("       处理办法：① 在「2 标注」区框选目标 → 填标签 → 保存标注，再点开始训练；"
                    + "② 或用子文件夹分好类 → 点「扫描统计」切回「子文件夹=类别」模式。");
                return;
            }

            SaveTrainConfig();      // 参数校验通过了就记下来，下次打开还是这套
            _trainer = trainer;
            _training = true;
            IsTrainRunning = true;
            IsModelReady = false;
            _resumeBase = 0;
            _runDir = dir;
            _runAnnotated = annotated;
            StartLogFile();          // 本次训练另起一个日志文件（旧的关掉）
            AppendLog(annotated
                ? "==== 加载标注训练集：" + dir + " ===="
                : "==== 加载训练集：" + dir + " ====");

            // 加载阶段：进度条改成"张数"，停止按钮同样可用（加载器每张检查一次停止标记）
            trainer.OnLoadProgress = (done, total) => OnUi(() =>
            {
                StatusText = string.Format("正在加载样本 {0}/{1}…（可点停止）", done, total);
                ProgressMaximum = Math.Max(1, total);
                ProgressValue = done;
                ProgText = done + "/" + total;
            });
            StatusText = "正在加载样本…";
            try
            {
                await Task.Run(() => LoadDataset(trainer, dir, annotated)).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                ResetAfterLoadCancel("已取消加载（未进入训练）");
                return;
            }
            catch (Exception ex)
            {
                _training = false;
                IsTrainRunning = false;
                StatusText = "数据加载失败：" + ex.Message;
                AppLog.Error("训练数据加载失败：" + ex.Message, ex);
                AppendLog("[错误] 数据加载失败：" + ex.Message);
                return;
            }
            finally
            {
                trainer.OnLoadProgress = null;
            }

            if (trainer.StopRequested)
            {
                ResetAfterLoadCancel("已停止（加载完成前点了停止）");
                return;
            }

            // ===== 断点续训判定：目录/加载方式/边长/标签集/样本数五项全对才续 =====
            DeepTrainer.TrainedModel seed = _model;   // 手动「加载模型继续训练」优先，压过自动续训
            if (seed == null && AutoResume && _ckpt != null && _ckptModel != null)
            {
                string why = _ckpt.Mismatch(dir, annotated ? "annot" : "folder",
                    trainer.InputSide, trainer.Labels, trainer.Samples.Count);
                if (why == null)
                {
                    _resumeBase = Math.Min(_ckpt.DoneEpochs, trainer.Epochs);
                    int remain = Math.Max(1, trainer.Epochs - _resumeBase);
                    seed = _ckptModel;
                    trainer.Epochs = remain;
                    trainer.EpochOffset = _resumeBase;   // 进度条/日志按累计轮号显示
                    AppendLog(string.Format("发现未完成训练（断点第 {0}/{1} 轮）：从断点续训，本次跑 {2} 轮，累计到 {3} 轮",
                        _ckpt.DoneEpochs, _ckpt.TargetEpochs, trainer.Epochs, _resumeBase + trainer.Epochs));
                }
                else
                {
                    AppendLog("[提示] 上次断点不能用（" + why + "），本次从头训练");
                }
            }
            else if (seed != null && !AutoResume)
            {
                AppendLog("[提示] 本次以「加载模型继续训练」选的权重为起点（已关闭自动续训）");
            }

            StatusText = _resumeBase > 0
                ? string.Format("训练中…（续训：从第 {0} 轮起，本次跑 {1} 轮）", _resumeBase + 1, trainer.Epochs)
                : "训练中…（轮数 " + trainer.Epochs + "，学习率 " + trainer.Lr + "）";

            int totalEpochs = trainer.Epochs + trainer.EpochOffset;
            _lossHist.Clear();
            _accHist.Clear();
            ProgressMaximum = totalEpochs;
            ProgressValue = trainer.EpochOffset;
            ProgText = trainer.EpochOffset + "/" + totalEpochs;
            SumAccText = "训练中…";
            SumLossText = "—";
            SumTimeText = "—";
            SumDataText = "—";
            _trainWatch.Restart();
            ChartsInvalidated?.Invoke();   // 清掉旧曲线

            // 每轮回调：进度条 + loss/acc 曲线数据（轮号已是累计值）
            trainer.OnEpoch = (ep, loss, acc) => OnUi(() =>
            {
                _lossHist.Add(loss);
                _accHist.Add(acc);
                ProgressValue = ep;
                ProgText = ep + "/" + totalEpochs;
                EpochTick++;
                ChartsInvalidated?.Invoke();
            });
            // 轮内进度：大样本一轮要跑很久；每轮最多刷 20 次，避免 Dispatcher 队列被淹
            trainer.OnBatch = (ep, done, total) =>
            {
                int every = Math.Max(1, total / 20);
                if (done != total && done % every != 0) return;
                OnUi(() => ProgText = string.Format("{0}/{1} · 批 {2}/{3}", ep, totalEpochs, done, total));
            };
            AppendLog("==== 开始训练：类别 " + string.Join("/", trainer.Labels)
                + "，样本 " + trainer.Samples.Count + "，边长 " + trainer.InputSide + " ====");

            // 断点：每若干轮把权重快照存到 %APPDATA%\VisionToolDemo\resume（训练线程里回调，权重已克隆）
            trainer.CheckpointEvery = Math.Max(1, Math.Min(20, Math.Max(1, trainer.Epochs / 5)));
            trainer.OnCheckpoint = (ep, snap) => SaveCheckpoint(snap, trainer, dir, annotated, ep);
            AppendLog("断点：每 " + trainer.CheckpointEvery + " 轮保存一次（" + TrainCheckpoint.Folder + "）");

            DeepTrainer.TrainedModel model = null;
            try
            {
                model = await Task.Run(() => trainer.Train(seed)).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLog.Error("训练失败：" + ex.Message, ex);
                StatusText = "训练失败：" + ex.Message;
                AppendLog("[错误] " + ex.Message);
            }
            OnTrainDone(model);
        }

        /// <summary>请求停止训练（加载阶段每张图检查；训练阶段每批检查）</summary>
        private void StopTraining()
        {
            if (_trainer != null) _trainer.StopRequested = true;
            AppendLog("[提示] 已请求停止：加载阶段立即生效，训练阶段在当前批结束后生效");
        }

        /// <summary>加载阶段被取消/停止时的统一收尾（还没进训练线程，按钮状态要自己恢复）</summary>
        private void ResetAfterLoadCancel(string message)
        {
            _training = false;
            IsTrainRunning = false;
            StatusText = message;
            AppendLog("[提示] " + message);
        }

        /// <summary>训练结束（成功或失败）统一收尾：更新状态、恢复按钮、断点收尾</summary>
        private void OnTrainDone(DeepTrainer.TrainedModel model)
        {
            _training = false;
            IsTrainRunning = false;
            if (model == null)
            {
                StatusText = "训练已停止或失败";
                return;
            }

            _model = model;
            IsModelReady = true;
            StatusText = string.Format("训练完成：第 {0} 轮，训练集准确率 {1:P0}，loss {2:F4}",
                model.FinalEpoch, model.TrainAcc, model.FinalLoss);
            _trainWatch.Stop();
            SumAccText = string.Format("{0:P1}", model.TrainAcc);
            SumLossText = string.Format("{0:F4}", model.FinalLoss);
            SumTimeText = string.Format("{0:F1} 秒", _trainWatch.Elapsed.TotalSeconds);
            SumDataText = string.Format("{0} / {1}", _trainer?.Samples.Count ?? 0, model.Labels.Count);
            Confusion = model.Confusion;
            ConfusionLabels = model.Labels?.ToArray() ?? Array.Empty<string>();
            ConfusionInvalidated?.Invoke();
            AppendLog(string.Format("==== 训练完成：第 {0} 轮，准确率 {1:P0}，loss {2:F4} ====",
                model.FinalEpoch, model.TrainAcc, model.FinalLoss));

            // 断点收尾：正常跑完就把断点清掉；被停止/半轮打断就把权重留成断点，下次接着跑
            bool completed = _trainer == null || _trainer.LastRunCompleted;
            if (completed)
            {
                TrainCheckpoint.Clear();
                _ckpt = null;
                _ckptModel = null;
            }
            else if (model.FinalEpoch < 1)
            {
                // 第一轮都没跑完就停了：没东西可续，别写一个"第 0 轮"的假断点
                StatusText = "已停止（还没跑完一轮，未生成断点）";
                AppendLog("[提示] 已停止：还没跑完一轮，不生成续训断点");
            }
            else
            {
                SaveCheckpoint(model, _trainer, _runDir, _runAnnotated, model.FinalEpoch);
                int total = _resumeBase + (_trainer?.Epochs ?? model.FinalEpoch);
                StatusText = string.Format("已停止：第 {0}/{1} 轮（断点已保存，下次点「开始训练」接着跑）",
                    model.FinalEpoch, total);
                AppendLog("[提示] 已保存训练断点（第 " + model.FinalEpoch + "/" + total
                    + " 轮），下次对同一训练集点「开始训练」会自动续训");
            }
        }

        // ==================== 验证 / 导出 / 模型文件 ====================

        /// <summary>选择一张图片用当前模型预测，显示各类别概率</summary>
        private void ValidateOne()
        {
            if (_model == null) return;
            var dlg = new OpenFileDialog
            {
                Title = "选择一张验证图片",
                Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.webp",
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                float[] rgb = DeepTrainer.LoadImageAsRgb(dlg.FileName, _model.InputSide);
                if (rgb == null)
                {
                    AppendLog("[错误] 图片读取失败（非常规尺寸？）" + dlg.FileName);
                    return;
                }
                float[] probs = _model.Predict(rgb);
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

        /// <summary>最大概率下标（预测类别）</summary>
        private static int ArgMax(float[] a)
        {
            int bi = 0;
            for (int i = 1; i < a.Length; i++) if (a[i] > a[bi]) bi = i;
            return bi;
        }

        /// <summary>导出 ONNX + labels.txt：默认输出到 程序目录\train_output\，可自选目录</summary>
        private void ExportOnnx()
        {
            if (_model == null) return;
            if (!NeedEngineer("导出模型")) return;
            var dlg = new OpenFolderDialog
            {
                Title = "选择导出目录（将写入 model.onnx 与 labels.txt）",
                InitialDirectory = Path.Combine(AppContext.BaseDirectory, "train_output"),
            };
            string outDir = dlg.ShowDialog() == true ? dlg.FolderName
                : Path.Combine(AppContext.BaseDirectory, "train_output");
            Directory.CreateDirectory(outDir);
            try
            {
                string onnxPath = Path.Combine(outDir, "model.onnx");
                TrainOnnxExporter.Export(_model, onnxPath);   // 内部原子落盘并返回字节
                SafeFile.WriteAllText(Path.Combine(outDir, "labels.txt"),
                    string.Join("\n", _model.Labels) + "\n");
                AppendLog("[导出成功] " + onnxPath + "\n  " + Path.Combine(outDir, "labels.txt"));
                StatusText = "已导出：" + onnxPath;
            }
            catch (Exception ex)
            {
                AppLog.Error("导出模型失败：" + ex.Message, ex);
                AppendLog("[错误] 导出失败：" + ex.Message);
                StatusText = "导出失败：" + ex.Message;
            }
        }

        /// <summary>保存当前模型为 .vtmodel（之后可「加载模型继续训练」）</summary>
        private void SaveModelFile()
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
                StatusText = "模型已保存：" + dlg.FileName + "（以后可加载继续训练）";
            }
            catch (Exception ex)
            {
                AppLog.Error("保存模型失败：" + ex.Message, ex);
                AppendLog("[错误] 保存失败：" + ex.Message);
            }
        }

        /// <summary>加载 .vtmodel 作继续训练种子：显示已训轮数，点「开始训练」即接着跑</summary>
        private void LoadModelFile()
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
                DeepTrainer.TrainedModel m = DeepTrainer.LoadModel(dlg.FileName);
                _model = m;
                IsModelReady = true;
                if (_trainer != null && _trainer.Labels.Count > 0 && _trainer.Labels.Count != m.Labels.Count)
                    StatusText = "注意：加载模型的类别数与当前训练集不一致，点「开始训练」会从头训";
                else
                    StatusText = string.Format("已加载模型（{0} 轮，acc {1:P0}）：点「开始训练」继续训练，不重头开始。",
                        m.FinalEpoch, m.TrainAcc);
                AppendLog("[加载模型] " + dlg.FileName + "（已训 " + m.FinalEpoch + " 轮，类别："
                    + string.Join("/", m.Labels) + "）");
            }
            catch (Exception ex)
            {
                AppendLog("[错误] 加载模型失败：" + ex.Message);
                StatusText = "加载模型失败：" + ex.Message;
            }
        }

        // ==================== 标注：图片列表与切图 ====================

        private List<string> _annotImageNames = new();
        /// <summary>训练目录里的图片文件名（缩略图条）</summary>
        public List<string> AnnotImageNames { get => _annotImageNames; private set => Set(ref _annotImageNames, value); }

        private string _annotSelectedImage = "";
        /// <summary>当前标注的图片（缩略图条选中项，TwoWay）</summary>
        public string AnnotSelectedImage
        {
            get => _annotSelectedImage;
            set
            {
                string v = value ?? "";
                if (_annotSelectedImage == v) return;
                _annotSelectedImage = v;
                OnPropertyChanged(nameof(AnnotSelectedImage));
                SwitchAnnotImage(v);
            }
        }

        private ImageSource _annotImageSource;
        /// <summary>当前标注图（后台解码后回投 UI 线程；View 绑到 Image.Source）</summary>
        public ImageSource AnnotImageSource { get => _annotImageSource; private set => Set(ref _annotImageSource, value); }

        private string _annotCurImgNameText;
        public string AnnotCurImgNameText { get => _annotCurImgNameText; private set => Set(ref _annotCurImgNameText, value); }

        private string _annotDraftInfoText;
        public string AnnotDraftInfoText { get => _annotDraftInfoText; private set => Set(ref _annotDraftInfoText, value); }

        private string _annotStatText;
        public string AnnotStatText { get => _annotStatText; private set => Set(ref _annotStatText, value); }

        private string _annotFaceStatText;
        public string AnnotFaceStatText { get => _annotFaceStatText; private set => Set(ref _annotFaceStatText, value); }

        private List<string> _annotBoxRows = new();
        /// <summary>当前图的标注框列表文本（绑定 AnnotList）</summary>
        public List<string> AnnotBoxRows { get => _annotBoxRows; private set => Set(ref _annotBoxRows, value); }

        /// <summary>当前图选中的框下标（图上高亮/移动/缩放/删除；TwoWay）</summary>
        public int AnnotSelectedIndex
        {
            get => _annotSel;
            set
            {
                if (_suppressSelSync) return;      // 重建列表期间视图回写的 -1 不算用户选择
                if (_annotSel == value) return;
                _annotSel = value;
                OnPropertyChanged(nameof(AnnotSelectedIndex));
                RaiseOverlay();
            }
        }

        private string _annotLabelText = "";
        /// <summary>标签框文本（可编辑 ComboBox，TwoWay）</summary>
        public string AnnotLabelText { get => _annotLabelText; set => Set(ref _annotLabelText, value); }

        private List<string> _annotLabelPool = new();
        /// <summary>历史标签候选（ComboBox.ItemsSource）</summary>
        public List<string> AnnotLabelPool { get => _annotLabelPool; private set => Set(ref _annotLabelPool, value); }

        private bool _faceAuto;
        /// <summary>人脸自动辅助标注（勾选后切图自动检测预填框）</summary>
        public bool FaceAuto
        {
            get => _faceAuto;
            set
            {
                if (!Set(ref _faceAuto, value)) return;
                if (_faceAuto && !string.IsNullOrEmpty(_annotCurImg) && AnnotImageSource != null)
                    DetectFacesAndPrefill();
            }
        }

        /// <summary>拖框草稿（像素矩形；View 拖完写入，View 画草稿框时读取）</summary>
        public Rect DraftPixelRect => _annotDraftPx;

        /// <summary>人脸预填框（像素；View 画半透明黄框）</summary>
        public IReadOnlyList<Rect> FaceDraftRects => _annotFaceDrafts;

        /// <summary>当前图的全部标注框（View 命中测试用）</summary>
        public IReadOnlyList<AnnotBox> CurrentBoxes() => _annot.ForImage(_annotCurImg);

        /// <summary>删除当前选中框（View 的 Delete 键用；与「删除选中」按钮同一实现）</summary>
        public void DeleteSelected() => DeleteSelectedAnnot();

        /// <summary>刷新图片列表：列出训练目录里的图片（不含子目录），并从 标注.json 载入历史标注</summary>
        private void RefreshAnnotList()
        {
            string dir = (TrainDir ?? "").Trim();
            if (dir.Length == 0 || !Directory.Exists(dir))
            {
                ScanInfoText = "目录不存在：" + dir;
                return;
            }
            List<string> files = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => DeepTrainer.IsImageExt(Path.GetExtension(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();   // 存全路径：缩略图要按路径解码（FileToImageConverter 拿不到目录）
            AnnotImageNames = files;
            string err = _annot.Load(dir);   // 刷新后从 标注.json 载入历史标注（自动保存→刷新不丢）
            if (err != null) AppendLog("[警告] " + err);
            RebuildLabelPool();
            // 图片列表变了：当前选中可能已不存在
            if (!files.Contains(_annotSelectedImage))
            {
                _annotSelectedImage = "";
                OnPropertyChanged(nameof(AnnotSelectedImage));
                SwitchAnnotImage("");
            }
            ScanInfoText = files.Count == 0
                ? "目录里没有图片，无法标注"
                : "标注：目录里有 " + files.Count + " 张图，点选缩略图开始框选标注";
        }

        /// <summary>
        /// 选择一张图片开始标注：弹文件选择器；若所选图片不在训练目录，自动复制进去
        /// （标注.json 里 image 是相对训练目录的文件名，复制后「装载标注训练集」才读得到）
        /// </summary>
        private void PickAnnotImage()
        {
            string dir = (TrainDir ?? "").Trim();
            if (dir.Length == 0 || !Directory.Exists(dir))
            {
                ScanInfoText = "先在上方「训练集目录」填好目录（标注图片会自动复制进去）";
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
                if (!DeepTrainer.IsImageExt(ext)) { ScanInfoText = "不支持该图片格式：" + ext; return; }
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
                RefreshAnnotList();     // 刷新列表并选中该图
                AnnotSelectedImage = dest;   // 列表里存的是全路径
                ScanInfoText = "已加载标注图片：" + name + "（图上拖框 → 填标签 → 添加标注）";
            }
            catch (Exception ex)
            {
                ScanInfoText = "选择图片失败：" + ex.Message;
            }
        }

        /// <summary>切图：先自动保存上一张，再清状态、异步解码新图</summary>
        private void SwitchAnnotImage(string name)
        {
            AutoSaveAnnot();   // 切图自动保存上一张（有标注才写）
            _annotSel = -1;
            // 入参是全路径；标注.json 里的 image 存的是"相对训练目录的文件名"
            _annotCurImg = string.IsNullOrEmpty(name) ? "" : Path.GetFileName(name);
            AnnotCurImgNameText = string.IsNullOrEmpty(_annotCurImg) ? "（未选图）" : Path.GetFileName(_annotCurImg);
            _annotDraftPx = default;
            _annotFaceDrafts.Clear();
            AnnotDraftInfoText = "未框选";
            AnnotFaceStatText = "预填 0 框";
            if (string.IsNullOrEmpty(_annotCurImg))
            {
                _annotImgToken++;                 // 作废在途解码
                AnnotImageSource = null;
                AnnotBoxRows = new List<string>();
                OnPropertyChanged(nameof(AnnotSelectedIndex));
                RaiseOverlay();
                return;
            }
            ShowAnnotImage(name);
        }

        /// <summary>显示一张标注图：命中缓存直接上屏，否则后台解码（大图解码几十毫秒，放 UI 线程会顿）</summary>
        private void ShowAnnotImage(string path)
        {
            int token = unchecked(++_annotImgToken);
            if (_annotImgCache.TryGet(path, out BitmapSource cached))
            {
                ApplyAnnotImage(cached);
                PrefetchAnnotNeighbours();
                return;
            }
            AnnotImageSource = null;
            AnnotDraftInfoText = "正在加载图片…";
            Task.Run(() => LoadAnnotBitmap(path)).ContinueWith(t => OnUi(() =>
            {
                if (token != _annotImgToken) return;   // 用户已经切到别的图了，这张丢弃
                if (t.Result == null)
                {
                    AnnotDraftInfoText = "图片读取失败：" + Path.GetFileName(path);
                    return;
                }
                _annotImgCache.Set(path, t.Result);
                ApplyAnnotImage(t.Result);
            }), TaskScheduler.Default);
            PrefetchAnnotNeighbours();
        }

        /// <summary>图到手后的统一后续：上屏 → 刷新该图标注框 → 请 View 重画 → 人脸预填</summary>
        private void ApplyAnnotImage(BitmapSource src)
        {
            AnnotImageSource = src;
            if (_annotDraftPx.Width <= 0) AnnotDraftInfoText = "未框选";
            RefreshAnnotBoxRows();
            RaiseOverlay();
            if (_faceAuto) DetectFacesAndPrefill();
        }

        /// <summary>后台解码并冻结（frozen 位图可跨线程）；失败返回 null</summary>
        private static BitmapSource LoadAnnotBitmap(string path)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                using (FileStream fs = File.OpenRead(path))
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
            int sel = _annotSelectedImage.Length == 0 ? -1 : AnnotImageNames.IndexOf(_annotSelectedImage);
            if (sel < 0) return;
            foreach (int off in new[] { 1, -1 })
            {
                int idx = sel + off;
                if (idx < 0 || idx >= AnnotImageNames.Count) continue;
                string path = AnnotImageNames[idx];   // 列表里就是全路径
                if (string.IsNullOrEmpty(path)) continue;
                if (_annotImgCache.TryGet(path, out _)) continue;
                Task.Run(() => LoadAnnotBitmap(path)).ContinueWith(t =>
                {
                    if (t.Result != null) _annotImgCache.Set(path, t.Result);
                }, TaskScheduler.Default);
            }
        }

        private void PrevAnnotImage()
        {
            int idx = AnnotImageNames.IndexOf(_annotSelectedImage);
            if (idx > 0)
            {
                AnnotSelectedImage = AnnotImageNames[idx - 1];
                ScrollSelectedIntoViewRequested?.Invoke();
            }
        }

        private void NextAnnotImage()
        {
            int idx = AnnotImageNames.IndexOf(_annotSelectedImage);
            if (idx >= 0 && idx < AnnotImageNames.Count - 1)
            {
                AnnotSelectedImage = AnnotImageNames[idx + 1];
                ScrollSelectedIntoViewRequested?.Invoke();
            }
        }

        // ==================== 标注：增删改（供 View 的鼠标交互调用） ====================

        /// <summary>View 拖框结束：写入草稿矩形（像素），由 View 负责画草稿框</summary>
        public void SetDraftPixelRect(Rect pxRect)
        {
            _annotDraftPx = pxRect;
            AnnotDraftInfoText = pxRect.Width >= 4 && pxRect.Height >= 4
                ? string.Format("已框选 ({0},{1}) {2}x{3}px，选标签后点「添加标注」", (int)pxRect.X, (int)pxRect.Y, (int)pxRect.Width, (int)pxRect.Height)
                : "框太小（至少 4x4px），重新拖";
            RaiseOverlay();
        }

        /// <summary>View 拖框太小/超界：清草稿并给出提示</summary>
        public void ClearDraft(string reason)
        {
            _annotDraftPx = default;
            AnnotDraftInfoText = reason;
            RaiseOverlay();
        }

        /// <summary>图上点选某个框（View 命中测试后调用）：同步列表选中</summary>
        public void SelectBox(int index)
        {
            if (_annotSel != index)
            {
                _annotSel = index;
                OnPropertyChanged(nameof(AnnotSelectedIndex));
            }
            _suppressSelSync = true;              // 把选中推给列表，但不当作"用户改列表"
            try { OnPropertyChanged(nameof(AnnotSelectedIndex)); }
            finally { _suppressSelSync = false; }
            RaiseOverlay();
        }

        /// <summary>移动/缩放选中框（View 每帧算好新矩形后调用；不触发全量重绘，View 只更新动态层）</summary>
        public bool UpdateSelectedBox(Rect r)
        {
            var items = _annot.ForImage(_annotCurImg);
            if (_annotSel < 0 || _annotSel >= items.Count) return false;
            items[_annotSel].SetRect((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
            return true;
        }

        /// <summary>添加标注：当前草稿框 + 标签名入库</summary>
        private void AddAnnotFromDraft()
        {
            if (_annotDraftPx.Width < 4 || _annotDraftPx.Height < 4) { AnnotDraftInfoText = "先在图上拖一个框"; return; }
            string label = (AnnotLabelText ?? "").Trim();
            if (label.Length == 0) { AnnotDraftInfoText = "先填标签名（如 张三 / 划痕）"; return; }
            if (string.IsNullOrEmpty(_annotCurImg)) { AnnotDraftInfoText = "先选一张图"; return; }
            _annot.Add(new AnnotBox(_annotCurImg, (int)_annotDraftPx.X, (int)_annotDraftPx.Y,
                (int)_annotDraftPx.Width, (int)_annotDraftPx.Height, label));
            RebuildLabelPool();
            RefreshAnnotBoxRows();
            _annotDraftPx = default;
            _annotSel = _annot.ForImage(_annotCurImg).Count - 1;   // 选中刚添加的框
            OnPropertyChanged(nameof(AnnotSelectedIndex));
            RaiseOverlay();
            AnnotDraftInfoText = "已添加 1 条：" + label;
        }

        /// <summary>删除当前图选中的标注框（列表/图上/键盘 Delete 共用）</summary>
        private void DeleteSelectedAnnot()
        {
            if (_annotSel < 0) { AnnotDraftInfoText = "先单击选中一个框再删除"; return; }
            var items = _annot.ForImage(_annotCurImg);
            if (_annotSel >= items.Count) { _annotSel = -1; return; }
            AnnotBox a = items[_annotSel];
            _annot.Remove(a);
            _annotSel = -1;
            RefreshAnnotBoxRows();
            RaiseOverlay();
            AnnotDraftInfoText = "已删除标注：" + a.Label;
        }

        /// <summary>清除全部标注：清空列表、当前框与草稿（加错了想重新标，一键取消）</summary>
        private void ClearAllAnnot()
        {
            if (_annot.Count == 0) { AnnotDraftInfoText = "还没有标注条目"; return; }
            _annot.Clear();
            _annotDraftPx = default;
            _annotFaceDrafts.Clear();
            _annotSel = -1;
            AnnotFaceStatText = "预填 0 框";
            RefreshAnnotBoxRows();
            RaiseOverlay();
            AnnotDraftInfoText = "已清除全部标注（可重新框选标注）";
        }

        /// <summary>保存标注（手动）：改写训练集属工程师操作</summary>
        private void SaveAnnotManually()
        {
            if (!NeedEngineer("保存标注（会改写训练集）")) return;
            string dir = (TrainDir ?? "").Trim();
            if (dir.Length == 0 || !Directory.Exists(dir)) { ScanInfoText = "目录不存在：" + dir; return; }
            if (_annot.Count == 0) { ScanInfoText = "还没有标注条目，先添加再保存"; return; }
            SaveAnnotNow(dir, quiet: false);
        }

        /// <summary>写 标注.json（手动保存 / 切图自动保存共用）；quiet=true 时不刷新 ScanInfo</summary>
        private void SaveAnnotNow(string dir, bool quiet)
        {
            if (_annot.Count == 0) return;
            string err = _annot.Save(dir);
            if (err != null)
            {
                // 标注是人工标出来的：写失败必须显性报出来，不能"看起来保存成功"
                AppLog.Warn("保存标注失败：" + err, null);
                ScanInfoText = "保存标注失败：" + err;
                AppendLog("[错误] 保存标注失败：" + err);
                return;
            }
            // 保存标注后即进入标注模式（后续「开始训练」按 标注.json 加载）
            _useAnnotated = true;
            _modeDir = dir;
            RefreshModeInfo();
            if (!quiet)
                ScanInfoText = "已保存 " + _annot.Count + " 条标注到 标注.json，已切换到标注模式（直接点「开始训练」即可）";
        }

        /// <summary>
        /// 自动保存（切图时调用）：当前图有标注才写 标注.json。
        /// 操作员必须跳过：否则"保存标注需要工程师"这道闸门形同虚设——操作员随手框一个目标再切图，
        /// 训练集照样被改写。只提示一次，不刷屏。
        /// </summary>
        private void AutoSaveAnnot()
        {
            try
            {
                if (string.IsNullOrEmpty(_annotCurImg)) return;
                string dir = (TrainDir ?? "").Trim();
                if (dir.Length == 0 || !Directory.Exists(dir)) return;
                if (!_annot.HasAnyForImage(_annotCurImg)) return;
                if (!AccessControl.IsEngineer)
                {
                    if (!_annotBlockedHinted)
                    {
                        _annotBlockedHinted = true;   // 一次运行只提示/记一次
                        ScanInfoText = "当前是「操作员」角色：切图不会自动写入 标注.json（改训练集需要工程师）";
                        AuditLog.Write("操作员被拦截", "自动保存标注（切图）");
                        AppendLog("[提示] 操作员角色：切图自动保存已跳过，标注未写入训练集");
                    }
                    return;
                }
                SaveAnnotNow(dir, quiet: true);
            }
            catch (Exception ex)
            {
                AppLog.Warn("切图自动保存标注失败（标注仍在界面上）", ex);
            }
        }

        /// <summary>刷新当前图的标注框列表 + 统计 + 标签池（重建列表期间抑制视图回写）</summary>
        private void RefreshAnnotBoxRows()
        {
            var items = _annot.ForImage(_annotCurImg);
            _suppressSelSync = true;
            try
            {
                AnnotBoxRows = items.Select(a => a.ToString()).ToList();
                if (_annotSel >= items.Count) _annotSel = items.Count - 1;
                OnPropertyChanged(nameof(AnnotSelectedIndex));
            }
            finally { _suppressSelSync = false; }
            AnnotStatText = "当前图 " + items.Count + " 框 · 共 " + _annot.Count + " 框";
            RebuildLabelPool();
        }

        /// <summary>刷新标签下拉（历史标签；无标签时为空）</summary>
        private void RebuildLabelPool()
        {
            string cur = AnnotLabelText ?? "";
            AnnotLabelPool = _annot.LabelPool.ToList();
            // 重设 ItemsSource 可能把可编辑 ComboBox 的 Text 清掉：推回去
            AnnotLabelText = cur;
            OnPropertyChanged(nameof(AnnotLabelText));
        }

        // ==================== 标注：人脸预填 ====================

        /// <summary>检测当前图所有人脸并预填标注框（Haar；多人脸各一框，View 画半透明黄框）</summary>
        private void DetectFacesAndPrefill()
        {
            _annotFaceDrafts.Clear();
            if (string.IsNullOrEmpty(_annotCurImg)) { AnnotDraftInfoText = "先选一张图片"; return; }
            string path = Path.Combine((TrainDir ?? "").Trim(), _annotCurImg);
            try
            {
                using (OpenCvSharp.Mat mat = VisionHelper.ImReadUnicode(path, OpenCvSharp.ImreadModes.Color))
                {
                    if (mat == null || mat.Empty())
                    {
                        AnnotDraftInfoText = "图片读取失败，无法检测人脸";
                        RaiseOverlay();
                        return;
                    }
                    OpenCvSharp.Rect[] faces = FaceDetector.Detect(mat);
                    foreach (OpenCvSharp.Rect r in faces)
                        _annotFaceDrafts.Add(new Rect(r.X, r.Y, r.Width, r.Height));
                    AnnotFaceStatText = "预填 " + _annotFaceDrafts.Count + " 框";
                    RaiseOverlay();
                    AnnotDraftInfoText = faces.Length > 0
                        ? string.Format("已检测到 {0} 张人脸并预填（黄框），点「预填入库」入库（标签=当前标签框）", faces.Length)
                        : "未检测到人脸（模型文件缺失或图中无人脸；可关闭人脸辅助手动拖框）";
                }
            }
            catch (Exception ex)
            {
                AnnotDraftInfoText = "人脸检测失败：" + ex.Message;
                RaiseOverlay();
            }
        }

        /// <summary>「预填入库」：把全部人脸预填框按当前标签入库</summary>
        private void AddFaceDraftsToDataset()
        {
            if (_annotFaceDrafts.Count == 0) { AnnotDraftInfoText = "还没有预填框，先点「检测预填」"; return; }
            string label = (AnnotLabelText ?? "").Trim();
            if (label.Length == 0) { AnnotDraftInfoText = "先填标签名（如 张三 / 划痕）"; return; }
            if (string.IsNullOrEmpty(_annotCurImg)) { AnnotDraftInfoText = "先选一张图片"; return; }
            int n = _annotFaceDrafts.Count;
            foreach (Rect r in _annotFaceDrafts)
                _annot.Add(new AnnotBox(_annotCurImg, (int)r.X, (int)r.Y, (int)r.Width, (int)r.Height, label));
            _annotFaceDrafts.Clear();
            AnnotFaceStatText = "预填 0 框";
            RefreshAnnotBoxRows();
            RaiseOverlay();
            AnnotDraftInfoText = string.Format("已入库 {0} 条人脸标注（标签={1}），可继续拖框补充", n, label);
        }

        // ==================== 标注训练集加载 ====================

        /// <summary>
        /// 加载标注训练集：按标注框+标签构建样本（要按框裁图，几千个框几十秒 → 后台跑）。
        /// </summary>
        private async void LoadAnnotatedDataset()
        {
            string dir = (TrainDir ?? "").Trim();
            if (dir.Length == 0 || !Directory.Exists(dir)) { ScanInfoText = "目录不存在：" + dir; return; }
            if (_training) { ScanInfoText = "训练进行中，先停下再加载标注训练集"; return; }

            var trainer = new DeepTrainer();
            _training = true;                     // 借这个标记挡住重复点击
            IsTrainRunning = true;
            ScanInfoText = "正在加载标注训练集…";
            trainer.OnLoadProgress = (done, total) => OnUi(() =>
                ScanInfoText = string.Format("正在加载标注训练集 {0}/{1}…", done, total));
            try
            {
                // 前置检查：没有 标注.json 时直接说清楚，而不是让后台抛异常（现场踩过的那个异常）
                if (!TrainMode.HasAnnotations(dir))
                {
                    ScanInfoText = "这个目录里没有 标注.json：先在「2 标注」区框选并点「保存标注」，再点「加载标注」";
                    return;
                }
                Dictionary<string, int> stats = await Task.Run(() => trainer.LoadAnnotated(dir)).ConfigureAwait(true);
                _useAnnotated = true;
                _modeDir = dir;
                RefreshModeInfo();
                ScanInfoText = "标注训练集：标签 " + stats.Count + " 个，样本 " + stats.Values.Sum() + " 个："
                    + string.Join("，", stats.Select(kv => kv.Key + "×" + kv.Value))
                    + "\n识别时：视觉页「深度学习推理」任务类型选 2=滑窗多人/多目标识别";
            }
            catch (Exception ex)
            {
                ScanInfoText = "加载标注训练集失败：" + ex.Message;
            }
            finally
            {
                trainer.OnLoadProgress = null;
                _training = false;
                IsTrainRunning = false;
            }
        }

        // ==================== 页面生命周期（View 调） ====================

        /// <summary>页面显示：日志定时器起来（切走会 Stop，切回来必须重新起，否则日志不刷）</summary>
        public void OnPageLoaded() => _logTimer?.Start();

        /// <summary>页面被换出：停定时器、把缓冲刷完、配置落盘（不断训练、不关日志文件）</summary>
        public void OnPageUnloaded()
        {
            _logTimer?.Stop();
            FlushLog();
            // 文件不关：训练可能还在跑，关了后面那段日志就写不进去了；下次训练会换新文件并关旧的
            _logFile?.Flush();
            SaveTrainConfig();
        }

        // ==================== 权限闸门 ====================

        /// <summary>
        /// 能力闸门：训练会覆盖断点/模型，导出会覆盖现场正在加载的 model.onnx，保存标注会改写训练集，
        /// 三件事都归工程师；操作员只能看、只能标完不落盘。
        /// </summary>
        private bool NeedEngineer(string what)
        {
            if (AccessControl.IsEngineer) return true;
            AuditLog.Write("操作员被拦截", what);
            StatusText = "当前是「操作员」角色：" + what + " 需要工程师权限（到「设置」页切换角色）";
            AppendLog("[错误] 操作员角色不允许" + what);
            return false;
        }

        // ==================== 命令 ====================

        public System.Windows.Input.ICommand TrainCommand => _train;
        public System.Windows.Input.ICommand StopCommand => _stop;
        public System.Windows.Input.ICommand ValidateCommand => _validate;
        public System.Windows.Input.ICommand ExportCommand => _export;
        public System.Windows.Input.ICommand SaveModelCommand => _saveModel;
        public System.Windows.Input.ICommand LoadModelCommand => _loadModel;
        public System.Windows.Input.ICommand BrowseDirCommand => _browseDir;
        public System.Windows.Input.ICommand ScanDirCommand => _scanDir;
        public System.Windows.Input.ICommand LoadAnnotDatasetCommand => _loadAnnotDataset;
        public System.Windows.Input.ICommand PickAnnotCommand => _pickAnnot;
        public System.Windows.Input.ICommand RefreshAnnotCommand => _refreshAnnot;
        public System.Windows.Input.ICommand SaveAnnotCommand => _saveAnnot;
        public System.Windows.Input.ICommand ClearAnnotCommand => _clearAnnot;
        public System.Windows.Input.ICommand AddAnnotCommand => _addAnnot;
        public System.Windows.Input.ICommand DelAnnotCommand => _delAnnot;
        public System.Windows.Input.ICommand PrevAnnotCommand => _prevAnnot;
        public System.Windows.Input.ICommand NextAnnotCommand => _nextAnnot;
        public System.Windows.Input.ICommand DetectFacesCommand => _detectFaces;
        public System.Windows.Input.ICommand AddFaceDraftsCommand => _addFaceDrafts;
        public System.Windows.Input.ICommand OpenLogDirCommand => _openLogDir;

        // ==================== 线程工具 ====================

        /// <summary>是否在 UI 线程</summary>
        private static bool OnUiThread()
        {
            Dispatcher d = Application.Current?.Dispatcher;
            return d == null || d.CheckAccess();
        }

        /// <summary>切到 UI 线程执行（训练日志/每轮进度从后台线程回流）</summary>
        private static void OnUi(Action a)
        {
            Dispatcher d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) a();
            else d.BeginInvoke(a, DispatcherPriority.Background);
        }
    }
}
