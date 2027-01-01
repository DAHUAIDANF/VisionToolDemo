using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 训练断点：权重（.vtmodel）+ 元信息（json），存到 %APPDATA%\VisionToolDemo\resume\。
    ///
    /// 为什么要有它：一次 100 轮的训练可能要十几分钟，中途点「停止」、软件崩了、或者干脆关掉电脑，
    /// 之前的做法是全部作废、下次从第 1 轮重来。这里每若干轮存一次权重快照，
    /// 下次对同一个训练集点「开始训练」就自动接着跑。
    ///
    /// 只认"同一个训练集"：目录、加载模式（子文件夹/标注）、输入边长、标签集、样本数五项都对上才算续训，
    /// 否则续训等于拿别的数据的权重接着练，结果没意义。
    /// </summary>
    public sealed class TrainCheckpoint
    {
        /// <summary>训练集目录（绝对路径，比较时忽略大小写与末尾分隔符）</summary>
        public string Dir { get; set; } = "";

        /// <summary>加载模式：folder=子文件夹=类别 / annot=标注.json</summary>
        public string Mode { get; set; } = "folder";

        /// <summary>类别/标签（顺序即输出下标，必须完全一致）</summary>
        public List<string> Labels { get; set; } = new();

        public int InputSide { get; set; }

        /// <summary>这次训练的总目标轮数（用户填的"训练轮数"）</summary>
        public int TargetEpochs { get; set; }

        /// <summary>已经跑完的轮数（累计，含之前几次续训）</summary>
        public int DoneEpochs { get; set; }

        /// <summary>样本数（数据集换了也认不出来，所以记下来一起比）</summary>
        public int SampleCount { get; set; }

        public string SavedAt { get; set; } = "";

        /// <summary>还差多少轮（至少 1）</summary>
        [JsonIgnore]
        public int Remaining => Math.Max(1, TargetEpochs - DoneEpochs);

        /// <summary>测试用：把断点目录指到临时目录（生产环境保持 null）</summary>
        public static string FolderOverride { get; set; }

        public static string Folder
        {
            get
            {
                if (!string.IsNullOrEmpty(FolderOverride)) return FolderOverride;
                string root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                return Path.Combine(root, "VisionToolDemo", "resume");
            }
        }

        public static string ModelPath(string folder = null)
            => Path.Combine(string.IsNullOrEmpty(folder) ? Folder : folder, "last.vtmodel");

        public static string MetaPath(string folder = null)
            => Path.Combine(string.IsNullOrEmpty(folder) ? Folder : folder, "last.json");

        public static bool Exists(string folder = null)
            => File.Exists(ModelPath(folder)) && File.Exists(MetaPath(folder));

        /// <summary>
        /// 存断点：先写权重、再写元信息（元信息存在=这份断点可用，写到一半崩了也不会认成好的）。
        /// 返回错误文本，成功返回 null。
        /// </summary>
        public static string Save(DeepTrainer.TrainedModel model, TrainCheckpoint meta, string folder = null)
        {
            if (model == null || meta == null) return "断点内容为空";
            try
            {
                string dir = string.IsNullOrEmpty(folder) ? Folder : folder;
                Directory.CreateDirectory(dir);
                string modelPath = ModelPath(dir);
                string metaPath = MetaPath(dir);
                meta.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                // 先删旧元信息：中途失败时留下"有权重没元信息"，TryLoad 会当没有断点（而不是当坏的）
                if (File.Exists(metaPath)) File.Delete(metaPath);
                DeepTrainer.SaveModel(model, modelPath + ".tmp");
                File.Move(modelPath + ".tmp", modelPath, true);
                // 元信息用原子写：半截 JSON 会让 TryLoad 读到坏断点（这里配合"先删旧元信息"，
                // 顺序不变——中途失败仍然是"没有断点"，不会出现新权重配旧元信息）
                SafeFile.WriteAllText(metaPath, JsonConvert.SerializeObject(meta, Formatting.Indented));
                return null;
            }
            catch (Exception ex)
            {
                return "保存训练断点失败：" + ex.Message;
            }
        }

        /// <summary>
        /// 读断点：文件缺失/损坏/内容不全一律当"没有断点"（返回 null），不抛异常 ——
        /// 一个坏文件不该让训练页打不开或者训练点不动。
        /// </summary>
        public static TrainCheckpoint TryLoad(out DeepTrainer.TrainedModel model, string folder = null)
        {
            model = null;
            try
            {
                string dir = string.IsNullOrEmpty(folder) ? Folder : folder;
                string metaPath = MetaPath(dir);
                string modelPath = ModelPath(dir);
                if (!File.Exists(metaPath) || !File.Exists(modelPath)) return null;
                var meta = JsonConvert.DeserializeObject<TrainCheckpoint>(File.ReadAllText(metaPath));
                if (meta == null || meta.Labels == null || meta.Labels.Count < 2) return null;
                if (meta.InputSide < 16 || meta.InputSide > 256) return null;
                if (meta.DoneEpochs < 1 || meta.TargetEpochs < 1) return null;
                var m = DeepTrainer.LoadModel(modelPath);
                if (m.InputSide != meta.InputSide || m.Labels.Count != meta.Labels.Count) return null;
                model = m;
                return meta;
            }
            catch
            {
                model = null;
                return null;
            }
        }

        /// <summary>清掉断点（训练正常跑完/用户换数据集时调）</summary>
        public static void Clear(string folder = null)
        {
            try
            {
                string dir = string.IsNullOrEmpty(folder) ? Folder : folder;
                // 先删元信息：删到一半崩了，只剩权重文件不会被当成可用断点
                if (File.Exists(MetaPath(dir))) File.Delete(MetaPath(dir));
                if (File.Exists(ModelPath(dir))) File.Delete(ModelPath(dir));
            }
            catch { }
        }

        /// <summary>
        /// 这份断点是不是"当前这个训练集"的：对得上返回 null，对不上返回中文原因（直接进日志/状态栏）。
        /// </summary>
        public string Mismatch(string dir, string mode, int inputSide, IList<string> labels, int sampleCount)
        {
            string a = Normalize(dir);
            string b = Normalize(Dir);
            if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                return "训练集目录变了（断点：" + Dir + "）";
            if (!string.Equals(Mode ?? "", mode ?? "", StringComparison.OrdinalIgnoreCase))
                return "加载方式变了（断点是" + (Mode == "annot" ? "标注训练集" : "子文件夹分类") + "）";
            if (InputSide != inputSide)
                return "输入边长变了（断点 " + InputSide + "，现在 " + inputSide + "）";
            if (labels == null || labels.Count != Labels.Count
                || labels.Where((l, i) => !string.Equals(l, Labels[i], StringComparison.OrdinalIgnoreCase)).Any())
                return "类别/标签变了（断点：" + string.Join("/", Labels) + "）";
            if (SampleCount != sampleCount)
                return "样本数变了（断点 " + SampleCount + " 张，现在 " + sampleCount + " 张）";
            return null;
        }

        private static string Normalize(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return "";
            try { return Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return p.Trim(); }
        }
    }
}
