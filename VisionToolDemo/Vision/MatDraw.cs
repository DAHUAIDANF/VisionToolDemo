using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using OpenCvSharp;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// 在结果图上绘制文字的工具，**支持中文**。
    ///
    /// 背景：OpenCv 的 Cv2.PutText 只有 Hershey 字体，画不了中文（中文变成 ? 或乱码）。
    /// 这里用 GDI+（System.Drawing，本项目已依赖）把文字画到透明位图，再按 alpha 混合回 Mat。
    ///
    /// 两处曾经踩过的坑（改回来的时候注意）：
    ///  1) 字体名不能硬编码 "Microsoft YaHei UI"：精简系统/服务器核心版没有这个字体，
    ///     Font 构造抛异常会被外层 catch 吞掉 —— 现场看到的是"整块标注凭空消失"，
    ///     而不是"字体不好看"。所以走 ResolveFontName() 的回退链。
    ///  2) 不能按整图尺寸建位图：旧实现 new Bitmap(dst.Cols, dst.Rows, 32bppArgb) 在 4K 图上
    ///     是 33MB/次，一屏 6 行建议文本就是 200MB 临时分配。现在只建文字实际占用的框。
    ///
    /// 用法与 Cv2.PutText 对齐：就地修改 dst；x/y 是文字**左上角**（不是基线），color 是 BGR。
    /// </summary>
    public static class MatDraw
    {
        private static readonly object FontLock = new();
        private static string _resolvedFont;

        /// <summary>
        /// 解析一个能显示中文的字体名：微软雅黑 UI → 微软雅黑 → 黑体 → 宋体 → Noto/文泉驿 → 通用无衬线。
        /// 结果缓存，只在首次调用时探测（探测会枚举系统字体，不能每画一行都做）。
        /// </summary>
        public static string ResolveFontName()
        {
            if (_resolvedFont != null) return _resolvedFont;
            lock (FontLock)
            {
                if (_resolvedFont != null) return _resolvedFont;
                string[] candidates =
                {
                    "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "SimSun",
                    "Noto Sans CJK SC", "Source Han Sans CN", "WenQuanYi Micro Hei",
                };
                foreach (string name in candidates)
                {
                    try
                    {
                        using var family = new FontFamily(name);
                        if (!family.IsStyleAvailable(FontStyle.Regular)) continue;
                        _resolvedFont = name;
                        break;
                    }
                    catch
                    {
                        // 字体不存在会抛 ArgumentException，继续试下一个
                    }
                }
                _resolvedFont ??= FontFamily.GenericSansSerif.Name;
                return _resolvedFont;
            }
        }

        private static Font CreateFont(float px)
        {
            try { return new Font(ResolveFontName(), px, FontStyle.Regular, GraphicsUnit.Pixel); }
            catch { return new Font(FontFamily.GenericSansSerif, px, FontStyle.Regular, GraphicsUnit.Pixel); }
        }

        /// <summary>量出这段文字在给定字号下占的宽高（像素）。用于排版多行文本、留边距。</summary>
        public static SizeF Measure(string text, int fontPx = 14)
        {
            if (string.IsNullOrEmpty(text)) return SizeF.Empty;
            try
            {
                using var font = CreateFont(Math.Max(8, fontPx));
                using var mb = new Bitmap(1, 1);
                using var mg = Graphics.FromImage(mb);
                return mg.MeasureString(text, font);
            }
            catch
            {
                return new SizeF(text.Length * fontPx * 0.6f, fontPx);
            }
        }

        /// <summary>
        /// 在图上画文字（支持中文与任意 Unicode）。dst 就地修改；绘制失败不影响主流程。
        /// </summary>
        /// <param name="dst">目标图（3 通道 BGR 或 1 通道灰度）</param>
        /// <param name="text">要画的文字（空串直接返回）</param>
        /// <param name="x">左上角 X</param>
        /// <param name="y">左上角 Y</param>
        /// <param name="bgr">OpenCv 颜色（B,G,R）</param>
        /// <param name="fontPx">字号（像素，默认 14）</param>
        /// <param name="shadow">
        /// 是否先画一层 1px 黑色描边。默认开：工业图背景明暗不定，纯彩色字压在浅色金属/白色标签上会看不清，
        /// 描边后红字/绿字在任何底色上都能读（与 Halcon/VisionMaster 的标注一致）。
        /// 位图已预留 4px 边距，偏移 1px 不会把描边裁掉。
        /// </param>
        public static void DrawText(Mat dst, string text, int x, int y, Scalar bgr, int fontPx = 14, bool shadow = true)
        {
            if (dst == null || dst.Empty() || string.IsNullOrEmpty(text)) return;
            try
            {
                float px = Math.Max(8, fontPx);
                using var font = CreateFont(px);
                using var brush = new SolidBrush(Color.FromArgb(
                    (int)Math.Clamp(bgr.Val2, 0, 255),      // R
                    (int)Math.Clamp(bgr.Val1, 0, 255),      // G
                    (int)Math.Clamp(bgr.Val0, 0, 255)));    // B

                // 先量尺寸：只建"文字实际占的框"那么大的位图（见文件头第 2 条）
                float needW, needH;
                using (var mb = new Bitmap(1, 1))
                using (var mg = Graphics.FromImage(mb))
                {
                    var sz = mg.MeasureString(text, font);
                    needW = sz.Width;
                    needH = sz.Height;
                }

                int x0 = x - 2, y0 = y - 2;
                if (x0 >= dst.Cols || y0 >= dst.Rows) return;
                int w = (int)Math.Ceiling(needW) + 4;
                int h = (int)Math.Ceiling(needH) + 4;
                if (x0 < 0) { w += x0; x0 = 0; }            // 越过左/上边界：裁掉而不是放弃
                if (y0 < 0) { h += y0; y0 = 0; }
                w = Math.Min(w, dst.Cols - x0);
                h = Math.Min(h, dst.Rows - y0);
                if (w <= 0 || h <= 0) return;

                using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    // 位图原点对应图坐标 (x0,y0)：文字左上角在图上是 (x,y)，映射到位图就是 (x-x0, y-y0)
                    // （未裁剪时恰为 (2,2)，即上面留的边）
                    if (shadow)
                    {
                        // 先在右下 1px 处压一层黑字当描边，再在上面画本色字
                        using var shadowBrush = new SolidBrush(Color.FromArgb(235, 0, 0, 0));
                        g.DrawString(text, font, shadowBrush, x - x0 + 1, y - y0 + 1);
                    }
                    g.DrawString(text, font, brush, x - x0, y - y0);
                }

                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int ch = dst.Channels();
                    // 只处理 1/3/4 通道：其它通道数（如 16U 多通道）根本没有对应的 GDI+ 表现，宁可不画也不乱写内存
                    if (ch != 1 && ch != 3 && ch != 4) return;
                    unsafe
                    {
                        byte* src = (byte*)data.Scan0;
                        for (int row = 0; row < h; row++)
                        {
                            byte* srow = src + row * data.Stride;
                            // 逐行取行首指针（ROI/子矩阵也能正确按 step 前进，且避开逐像素 At/Set 的堆写风险）
                            byte* drow = (byte*)dst.Ptr(y0 + row).ToPointer();
                            for (int col = 0; col < w; col++)
                            {
                                // GDI+ 的透明像素 RGB 有时残留旧值，用阈值挡掉，否则文字周围会出现一圈黑边框
                                int alpha = srow[col * 4 + 3];
                                if (alpha < 8) continue;
                                double a = alpha / 255.0, inv = 1 - a;
                                byte* d = drow + (long)(x0 + col) * ch;
                                if (ch == 1)
                                {
                                    byte gray = (byte)Math.Round(
                                        srow[col * 4 + 0] * 0.114 + srow[col * 4 + 1] * 0.587 + srow[col * 4 + 2] * 0.299);
                                    d[0] = (byte)Math.Round(d[0] * inv + gray * a);
                                }
                                else
                                {
                                    // 3 通道 BGRA→BGR 顺序一致；4 通道只改 BGR，保留原 alpha
                                    d[0] = (byte)Math.Round(d[0] * inv + srow[col * 4 + 0] * a);
                                    d[1] = (byte)Math.Round(d[1] * inv + srow[col * 4 + 1] * a);
                                    d[2] = (byte)Math.Round(d[2] * inv + srow[col * 4 + 2] * a);
                                }
                            }
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }
            catch
            {
                // 绘制失败不能影响识别/检测主流程
            }
        }
    }
}
