using System;
using System.IO;
using Newtonsoft.Json;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 训练页参数配置：JSON 持久化到 %APPDATA%\VisionToolDemo\train.json
    /// （与相机/PLC 配置同目录，见 CaptureConfig）。
    ///
    /// 为什么要有它：训练页的边长/轮数/学习率/批大小/种子/增强/训练集目录以前全在控件里，
    /// 关掉软件就丢，每次进来都要重填一遍 —— 而这些值恰恰是同一批数据反复调参时要复用的。
    ///
    /// 读取一律"坏文件当默认值"：配置坏了不能让训练页打不开。
    /// </summary>
    public sealed class TrainConfig
    {
        public string Dir { get; set; } = "";

        /// <summary>输入边长（16~256 的偶数）</summary>
        public int InputSide { get; set; } = 32;

        public int Epochs { get; set; } = 100;

        public float Lr { get; set; } = 0.003f;

        public int Batch { get; set; } = 8;

        public long Seed { get; set; } = 20260926;

        /// <summary>数据增强开关（默认关，实测表面纹理数据负收益）</summary>
        public bool Augment { get; set; }

        /// <summary>上次是否处于"标注训练集"模式</summary>
        public bool UseAnnotated { get; set; }

        /// <summary>中断后自动续训：同一个训练集下次点「开始训练」从断点接着跑（默认开）</summary>
        public bool AutoResume { get; set; } = true;

        /// <summary>测试用：把配置指向临时文件（生产环境保持 null）</summary>
        public static string ConfigPathOverride { get; set; }

        public static string ConfigPath()
        {
            if (!string.IsNullOrEmpty(ConfigPathOverride)) return ConfigPathOverride;
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(dir, "VisionToolDemo", "train.json");
        }

        /// <summary>加载配置；文件不存在/解析失败/字段缺失都退回默认值（缺的字段用默认）。</summary>
        public static TrainConfig Load()
        {
            try
            {
                string path = ConfigPath();
                if (File.Exists(path))
                {
                    var cfg = JsonConvert.DeserializeObject<TrainConfig>(File.ReadAllText(path));
                    if (cfg != null)
                    {
                        if (cfg.InputSide < 16 || cfg.InputSide > 256 || cfg.InputSide % 2 != 0) cfg.InputSide = 32;
                        if (cfg.Epochs < 1 || cfg.Epochs > 100000) cfg.Epochs = 100;
                        if (cfg.Lr <= 0f || cfg.Lr > 1f) cfg.Lr = 0.003f;
                        if (cfg.Batch < 1) cfg.Batch = 8;
                        return cfg;
                    }
                }
            }
            catch { }
            return new TrainConfig();
        }

        /// <summary>保存配置；返回错误文本，成功返回 null（调用方决定要不要提示）。</summary>
        public string Save()
        {
            try
            {
                string path = ConfigPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // 原子写：训练参数（epoch/学习率/类别）重填一次很费时间，不能因停电变半截 JSON
                SafeFile.WriteAllText(path, JsonConvert.SerializeObject(this, Formatting.Indented));
                return null;
            }
            catch (Exception ex)
            {
                AppLog.Warn("保存训练配置失败", ex);
                return "保存训练配置失败：" + ex.Message;
            }
        }
    }
}
