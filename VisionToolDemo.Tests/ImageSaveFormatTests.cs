using System;
using System.IO;
using OpenCvSharp;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 结果图存盘格式的契约：默认 JPEG q90、扩展名跟随设置、PNG/JPEG 都能编码、
    /// 质量做边界钳制、空图不抛异常、设置能持久化（写盘与读回一致）。
    ///
    /// 注意：ImageSaveFormat 是全局静态设置，测试必须把配置路径 override 到临时目录，
    /// 否则跑一遍测试就把现场真机的存图格式覆盖掉（与 AccessControl 的测试约定一致）。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class ImageSaveFormatTests : IDisposable
    {
        private readonly string _tmpDir;

        // 备份原值，测试结束后还原：别的测试/后续用例不该被这里的设置影响
        private readonly ImageSaveFormat.Kind _oldKind = ImageSaveFormat.Current;
        private readonly int _oldQuality = ImageSaveFormat.JpegQuality;
        private readonly string _oldOverride = ImageSaveFormat.ConfigPathOverride;

        public ImageSaveFormatTests()
        {
            _tmpDir = Path.Combine(Path.GetTempPath(), "vtd-imsave-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tmpDir);
            ImageSaveFormat.ConfigPathOverride = Path.Combine(_tmpDir, "imagesave.json");
            ImageSaveFormat.Current = ImageSaveFormat.Kind.Jpeg;
            ImageSaveFormat.JpegQuality = 90;
        }

        public void Dispose()
        {
            ImageSaveFormat.ConfigPathOverride = _oldOverride;
            ImageSaveFormat.Current = _oldKind;
            ImageSaveFormat.JpegQuality = _oldQuality;
            ImageSaveFormat.Initialize();     // 让后续用例重新读真实配置
            try { Directory.Delete(_tmpDir, true); } catch { }
        }

        private static Mat SampleImage()
        {
            // 渐变 + 两个实心块：接近"真实场景"的图，PNG 能压得动、JPEG 也有正常体积
            var m = new Mat(240, 320, MatType.CV_8UC3);
            for (int y = 0; y < m.Rows; y++)
            {
                for (int x = 0; x < m.Cols; x++)
                    m.Set(y, x, new Vec3b((byte)(x % 256), (byte)(y % 256), 128));
            }
            Cv2.Rectangle(m, new Rect(20, 20, 90, 60), new Scalar(30, 60, 200), -1);
            Cv2.Rectangle(m, new Rect(180, 120, 100, 80), new Scalar(200, 40, 40), -1);
            return m;
        }

        [Fact]
        public void Default_IsJpegQ90()
        {
            Assert.Equal(ImageSaveFormat.Kind.Jpeg, ImageSaveFormat.Current);
            Assert.Equal(90, ImageSaveFormat.JpegQuality);
            Assert.Equal(".jpg", ImageSaveFormat.Extension);
        }

        [Fact]
        public void TryEncode_BothFormats_ProduceBytes_AndJpegIsSmaller()
        {
            using var m = SampleImage();

            Assert.True(ImageSaveFormat.TryEncode(m, ImageSaveFormat.Kind.Png, 90, out byte[] png), "PNG 编码应成功");
            Assert.True(ImageSaveFormat.TryEncode(m, ImageSaveFormat.Kind.Jpeg, 90, out byte[] jpg), "JPEG 编码应成功");
            Assert.True(png.Length > 0 && jpg.Length > 0, "两种格式都应有输出字节");
            Assert.True(jpg.Length < png.Length,
                "JPEG q90 应比 PNG 小，实际 jpg=" + jpg.Length + " png=" + png.Length);
        }

        [Fact]
        public void TrySave_FollowsCurrentFormat()
        {
            using var m = SampleImage();
            string basePath = Path.Combine(_tmpDir, "结果图");

            ImageSaveFormat.Current = ImageSaveFormat.Kind.Jpeg;
            Assert.True(ImageSaveFormat.TrySave(m, basePath, out string jpg), "JPEG 存盘应成功");
            Assert.Equal(".jpg", Path.GetExtension(jpg));
            Assert.True(new FileInfo(jpg).Length > 0, "写出的文件不能是 0 字节");

            ImageSaveFormat.Current = ImageSaveFormat.Kind.Png;
            Assert.True(ImageSaveFormat.TrySave(m, basePath, out string png), "PNG 存盘应成功");
            Assert.Equal(".png", Path.GetExtension(png));
            Assert.NotEqual(jpg, png);
        }

        [Fact]
        public void Quality_IsClamped()
        {
            ImageSaveFormat.JpegQuality = 0;
            Assert.Equal(1, ImageSaveFormat.JpegQuality);
            ImageSaveFormat.JpegQuality = 999;
            Assert.Equal(100, ImageSaveFormat.JpegQuality);
        }

        [Fact]
        public void TryEncode_EmptyOrNull_ReturnsFalseWithoutThrowing()
        {
            Assert.False(ImageSaveFormat.TryEncode(null, out _));
            using var empty = new Mat();
            Assert.False(ImageSaveFormat.TryEncode(empty, out _));
            Assert.False(ImageSaveFormat.TrySave(null, Path.Combine(_tmpDir, "x"), out _));
        }

        [Fact]
        public void Settings_ArePersisted()
        {
            ImageSaveFormat.Current = ImageSaveFormat.Kind.Png;
            ImageSaveFormat.JpegQuality = 85;

            // 模拟下次启动：重新读配置
            ImageSaveFormat.Initialize();

            Assert.Equal(ImageSaveFormat.Kind.Png, ImageSaveFormat.Current);
            Assert.Equal(85, ImageSaveFormat.JpegQuality);
        }
    }
}
