using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Train;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 深度学习预处理一致性。
    ///
    /// 这组测试锁的是一类真实故障：训练页验证与算子各写一套预处理，
    /// 同一张人脸验证页给 yes 95.7%、算子给 no 52.5%（预测类别都相反）。
    /// 现在两边都走 DeepPreprocess，靠"拉伸"这一个开关决定形状，
    /// 所以这里必须确认：拉伸与 letterbox 确实是两种输入、尺寸/归一化正确、通道不会越界。
    /// </summary>
    public class DeepPreprocessTests
    {
        private static Mat Uniform(int w, int h, Scalar color) => new Mat(h, w, MatType.CV_8UC3, color);

        [Fact]
        public void 拉伸与letterbox在非方图上产出不同输入()
        {
            using var img = Uniform(64, 48, new Scalar(10, 60, 200));   // 宽 64 高 48

            var stretch = DeepPreprocess.ToNchwRgb(img, 16, true, out float stretchRatio);
            var box = DeepPreprocess.ToNchwRgb(img, 16, false, out float padRatio);

            Assert.Equal(16 * 16 * 3, stretch.Length);
            Assert.Equal(16 * 16 * 3, box.Length);

            // 纯色图：拉伸后整幅都是同一个颜色；letterbox 后底部是灰边（16×12 图像 + 4 行灰）
            // r 平面第 0 行第 0 列：拉伸=200/255，letterbox 也=200/255；底部行才有差别
            int bottomRow = 15 * 16;
            Assert.Equal(200 / 255f, stretch[bottomRow], 3);        // 拉伸：底部仍是图像内容
            Assert.Equal(114 / 255f, box[bottomRow], 3);            // letterbox：底部是 114 灰边

            Assert.NotEqual(stretch[bottomRow], box[bottomRow]);
            Assert.Equal(64f / 16, stretchRatio, 3);
            Assert.Equal(64f / 16, padRatio, 3);
        }

        [Fact]
        public void 灰度图不会越界读到下一行()
        {
            using var gray = new Mat(100, 200, MatType.CV_8UC1, new Scalar(128));

            var d = DeepPreprocess.ToNchwRgb(gray, 16, true, out _);

            // 越界读的典型症状是画面变成斜条纹（每个像素取到别的行），这里要求整幅恒定
            Assert.Equal(16 * 16 * 3, d.Length);
            Assert.All(d, v => Assert.InRange(v, 0.49f, 0.51f));
        }

        [Fact]
        public void 训练用MatToRgb与拉伸模式完全一致()
        {
            using var img = Uniform(37, 91, new Scalar(1, 2, 3));   // 故意用奇数、非方尺寸

            var a = DeepTrainer.MatToRgb(img, 20);
            var b = DeepPreprocess.ToNchwRgb(img, 20, true, out _);

            Assert.Equal(a.Length, b.Length);
            for (int i = 0; i < a.Length; i++) Assert.Equal(a[i], b[i], 6);
        }

        [Fact]
        public void 空图或非法边长返回空()
        {
            using var empty = new Mat();
            Assert.Null(DeepPreprocess.ToNchwRgb(empty, 16, true, out _));
            Assert.Null(DeepPreprocess.ToNchwRgb(null, 16, true, out _));
            using var img = Uniform(8, 8, Scalar.All(0));
            Assert.Null(DeepPreprocess.ToNchwRgb(img, 0, true, out _));
        }

        [Fact]
        public void 方形图两种模式等价()
        {
            using var img = Uniform(50, 50, new Scalar(20, 120, 220));

            var a = DeepPreprocess.ToNchwRgb(img, 24, true, out _);
            var b = DeepPreprocess.ToNchwRgb(img, 24, false, out _);

            // 正方形图 letterbox 不需要填充，形状与拉伸一致（滑窗窗口就是这种情形）
            for (int i = 0; i < a.Length; i++) Assert.Equal(a[i], b[i], 3);
        }
    }
}
