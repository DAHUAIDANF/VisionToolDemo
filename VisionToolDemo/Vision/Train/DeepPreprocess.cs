using System;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 深度学习预处理：训练采样、验证、算子推理必须共用这一份。
    ///
    /// 为什么单独抽出来：原来训练页验证用「整图拉伸 + Area」，而「深度学习推理」算子
    /// 用「letterbox 等比 + 114 灰边 + Linear」。同一个模型、同一张人脸，
    /// 验证页给 yes 95.7%，算子给 no 52.5% —— 预测类别都相反，不是模型算错，是输入形状不同。
    /// 640×480 的图 letterbox 到 32×32 后只有 32×24 是图像，底部 8 行纯灰 = 25% 输入是常数，
    /// 小网络直接判反；而训练集是用拉伸方式造的，所以「拉伸」才是与训练一致的推理方式。
    /// letterbox 只属于外部 YOLO 检测/分割（坐标映射需要它）。
    /// </summary>
    public static class DeepPreprocess
    {
        /// <summary>
        /// 任意图 → 模型输入（NCHW、RGB、0~1）。
        /// stretch=true：整图直接拉伸到 side×side，与 DeepTrainer.MatToRgb 完全一致（自研分类模型用它）；
        /// stretch=false：letterbox 等比缩放 + 114 灰边补齐（YOLO 检测/分割用它）。
        /// padRatio = 原图边长 / 输入边长（检测框映射回原图用）。
        /// </summary>
        public static float[] ToNchwRgb(Mat src, int side, bool stretch, out float padRatio)
        {
            padRatio = 1f;
            if (src == null || src.Empty() || side <= 0) return null;

            // 统一成 3 通道再读：灰度图按 3 通道取会读到下一行的字节（画面呈斜条纹，结果无意义）
            Mat bgr = src;
            if (src.Channels() == 1) { bgr = new Mat(); Cv2.CvtColor(src, bgr, ColorConversionCodes.GRAY2BGR); }
            else if (src.Channels() == 4) { bgr = new Mat(); Cv2.CvtColor(src, bgr, ColorConversionCodes.BGRA2BGR); }
            try
            {
                using var canvas = new Mat(side, side, MatType.CV_8UC3, new Scalar(114, 114, 114));
                if (stretch)
                {
                    padRatio = Math.Max((float)bgr.Cols / side, (float)bgr.Rows / side);
                    // Area：缩小几十倍时双线性会走样（漏掉细节像素），Area 是区域平均，与训练采样一致
                    Cv2.Resize(bgr, canvas, new OpenCvSharp.Size(side, side), 0, 0, InterpolationFlags.Area);
                }
                else
                {
                    float scale = Math.Min((float)side / bgr.Cols, (float)side / bgr.Rows);
                    int nw = Math.Max(1, (int)Math.Round(bgr.Cols * scale));
                    int nh = Math.Max(1, (int)Math.Round(bgr.Rows * scale));
                    padRatio = 1f / scale;
                    using var resized = new Mat();
                    Cv2.Resize(bgr, resized, new OpenCvSharp.Size(nw, nh), 0, 0, InterpolationFlags.Linear);
                    resized.CopyTo(canvas[new OpenCvSharp.Rect(0, 0, nw, nh)]);
                }
                return ReadNchw(canvas, side);
            }
            finally
            {
                if (!ReferenceEquals(bgr, src)) bgr.Dispose();
            }
        }

        /// <summary>BGR 画布 → NCHW RGB float（0~1）。OpenCV Mat 行连续，按步长逐行读。</summary>
        private static unsafe float[] ReadNchw(Mat canvas, int side)
        {
            float[] data = new float[side * side * 3];
            byte* p = (byte*)canvas.Data;
            int step = (int)canvas.Step();
            int idx = 0;
            for (int y = 0; y < side; y++)
            {
                byte* row = p + y * step;
                for (int x = 0; x < side; x++)
                {
                    int b = row[x * 3 + 0];
                    int g = row[x * 3 + 1];
                    int r = row[x * 3 + 2];
                    data[idx] = r / 255f;
                    data[idx + side * side] = g / 255f;
                    data[idx + side * side * 2] = b / 255f;
                    idx++;
                }
            }
            return data;
        }
    }
}
