using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// "给人看的结果图"存盘格式（全局设置，设置页可切换；默认 JPEG q90）。
    ///
    /// 适用范围（体量大、只看一眼的图）：
    ///   · 自动化每节点结果图  captures\node*.jpg
    ///   · 批量处理结果图      *_结果.jpg
    ///
    /// **永远不走本类、固定 PNG 无损**的地方（有损会直接毁掉算法精度，改动等于制造故障）：
    ///   · 算子模板 base64（OperatorChain.EncodeTemplate、VisionHelper）
    ///   · Tesseract 的输入图（TesseractEngine）
    ///   · 训练集与增强图（TrainAugmentor）
    ///   · 判定留证原图 final.png（RunRecorder）
    ///
    /// 为什么默认 JPEG：同机 OpenCV 4.11 实测（7 次中位数）
    ///   1920x1080 真实感图：PNG 14.3ms / 0.38MB → JPG q90 3.0ms / 0.13MB
    ///   3840x2160 真实感图：PNG 44.2ms / 0.76MB → JPG q90 11.3ms / 0.27MB
    ///   3840x2160 噪声图  ：PNG 150.3ms / 23.8MB → JPG q90 33.4ms / 7.1MB
    /// 注意：OpenCV 的 JPEG 后端本来就是 libjpeg-turbo，换别的库不会再有量级收益，
    /// 所以这里只做"格式/质量/并行"，不引入新依赖。
    /// </summary>
    public static class ImageSaveFormat
    {
        /// <summary>结果图格式</summary>
        public enum Kind
        {
            /// <summary>JPEG（有损，快、体积小）</summary>
            Jpeg,

            /// <summary>PNG（无损，慢、体积大）</summary>
            Png,
        }

        private static readonly object _lock = new object();

        private static Kind _kind = Kind.Jpeg;      // 默认：JPEG
        private static int _quality = 90;           // 默认质量：q90 是速度/体积/画质的甜点
        private static bool _loaded;

        /// <summary>当前格式（赋值即持久化）</summary>
        public static Kind Current
        {
            get { lock (_lock) { EnsureLoaded(); return _kind; } }
            set
            {
                lock (_lock) { EnsureLoaded(); _kind = value; }
                Save();
            }
        }

        /// <summary>JPEG 质量 1~100（仅 JPEG 生效，赋值即持久化）</summary>
        public static int JpegQuality
        {
            get { lock (_lock) { EnsureLoaded(); return _quality; } }
            set
            {
                int q = Math.Clamp(value, 1, 100);
                lock (_lock) { EnsureLoaded(); _quality = q; }
                Save();
            }
        }

        /// <summary>当前格式对应的扩展名（".jpg" / ".png"）</summary>
        public static string Extension => Current == Kind.Jpeg ? ".jpg" : ".png";

        /// <summary>界面显示用的一行描述</summary>
        public static string Describe
        {
            get
            {
                return Current == Kind.Jpeg
                    ? string.Format("JPEG q{0}（快，体积小；有损）", JpegQuality)
                    : "PNG（无损；编码慢、体积大）";
            }
        }

        /// <summary>测试/多实例用：把配置文件指到临时目录，别覆盖现场真机的设置</summary>
        public static string ConfigPathOverride { get; set; }

        /// <summary>配置文件路径（%APPDATA%\VisionToolDemo\imagesave.json，与 access.json/capture.json 同目录）</summary>
        public static string ConfigPath()
        {
            if (!string.IsNullOrEmpty(ConfigPathOverride)) return ConfigPathOverride;
            string dir;
            try { dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionToolDemo"); }
            catch { dir = AppContext.BaseDirectory; }
            return Path.Combine(dir, "imagesave.json");
        }

        /// <summary>启动时读一次；文件不存在/损坏都按默认（JPEG q90），不阻塞启动</summary>
        public static void Initialize()
        {
            lock (_lock)
            {
                _loaded = false;
                EnsureLoaded();
            }
        }

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;      // 先置位：下面的解析失败也不能反复重试
            try
            {
                string p = ConfigPath();
                if (!File.Exists(p)) return;
                var o = JObject.Parse(File.ReadAllText(p));
                string kind = (string)o["kind"];
                if (string.Equals(kind, "png", StringComparison.OrdinalIgnoreCase)) _kind = Kind.Png;
                else if (string.Equals(kind, "jpeg", StringComparison.OrdinalIgnoreCase)) _kind = Kind.Jpeg;
                int? q = (int?)o["quality"];
                if (q.HasValue) _quality = Math.Clamp(q.Value, 1, 100);
            }
            catch
            {
                // 配置坏了：按默认继续。存图格式错了只是体积/画质问题，不该让程序起不来。
            }
        }

        private static void Save()
        {
            try
            {
                Kind kind;
                int q;
                lock (_lock) { kind = _kind; q = _quality; }
                string p = ConfigPath();
                string dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var o = new JObject
                {
                    ["kind"] = kind == Kind.Jpeg ? "jpeg" : "png",
                    ["quality"] = q,
                };
                // 原子写：配置写一半会让下次启动读到坏文件（与 access.json/capture.json 同一套做法）
                SafeFile.WriteAllText(p, o.ToString(Formatting.Indented));
            }
            catch (Exception ex)
            {
                AppLog.Warn("保存结果图格式设置失败（本次运行仍按内存里的设置生效）", ex);
            }
        }

        // ==================== 编码 / 落盘 ====================

        /// <summary>按当前设置编码到内存；空图/失败返回 false（不抛）</summary>
        public static bool TryEncode(Mat src, out byte[] buf)
        {
            Kind kind;
            int q;
            lock (_lock) { EnsureLoaded(); kind = _kind; q = _quality; }
            return TryEncode(src, kind, q, out buf);
        }

        /// <summary>指定格式编码到内存；线程安全（每次调用独立缓冲，不共享状态）</summary>
        public static bool TryEncode(Mat src, Kind kind, int quality, out byte[] buf)
        {
            buf = null;
            if (src == null || src.Empty()) return false;
            try
            {
                if (kind == Kind.Jpeg)
                {
                    int q = Math.Clamp(quality, 1, 100);
                    // ImEncode 是 void + out 形式（OpenCvSharp 4.10），成不成看缓冲有没有内容
                    Cv2.ImEncode(".jpg", src, out buf, new ImageEncodingParam(ImwriteFlags.JpegQuality, q));
                }
                else
                {
                    Cv2.ImEncode(".png", src, out buf);
                }
                return buf != null && buf.Length > 0;
            }
            catch (Exception ex)
            {
                AppLog.Warn("结果图编码失败（格式=" + kind + "）", ex);
                return false;
            }
        }

        /// <summary>
        /// 按当前设置存盘。pathWithoutExt 不用带扩展名（带了也会按当前格式替换），
        /// 返回实际写出的完整路径；失败返回 false 并记日志（存图失败不该让整轮运行崩）。
        /// </summary>
        public static bool TrySave(Mat src, string pathWithoutExt, out string written)
        {
            written = null;
            if (src == null || src.Empty() || string.IsNullOrWhiteSpace(pathWithoutExt)) return false;
            if (!TryEncode(src, out byte[] buf) || buf == null || buf.Length == 0) return false;
            try
            {
                string path = Path.ChangeExtension(pathWithoutExt, Extension);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(path, buf);
                written = path;
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Warn("结果图保存失败：" + pathWithoutExt, ex);
                return false;
            }
        }
    }
}
