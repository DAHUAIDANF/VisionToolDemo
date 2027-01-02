using System;
using System.Collections.Generic;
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

        /// <summary>
        /// 量出这段文字在给定字号下占的宽高（像素）。用于排版多行文本、留边距。
        /// </summary>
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

        // ===================== Cv2.PutText 兼容层（全项目统一走 GDI+） =====================

        /// <summary>
        /// 逃生阀：false 时纯 ASCII 文字回落到 Cv2.PutText（只留作 GDI+ 在某些精简系统上异常时的手动开关）。
        /// 默认 true —— 全项目图上文字统一走 GDI+，观感、字体、中英文混排度量全部一致。
        /// </summary>
        public static bool UseGdiForAscii = true;

        /// <summary>字体名 + 字体族 + 缩放 三者决定换算结果，缓存起来避免每次都测量</summary>
        private static readonly Dictionary<(string font, HersheyFonts face, int scaleKey), (float px, float inkTop, float capHeight)> HersheyMetrics = new();
        private static readonly object MetricLock = new();

        /// <summary>纯 ASCII（含常见符号）才允许走 OpenCV，避免把中文喂给 Hershey</summary>
        private static bool IsAscii(string s)
        {
            foreach (char c in s) if (c > 127) return false;
            return true;
        }

        /// <summary>用 typographic 排版量"墨迹"框（不是布局框），拿真实字形高度与顶部留白</summary>
        private static (float w, float h, float top) InkBox(string text, Font font)
        {
            using var mb = new Bitmap(1, 1);
            using var mg = Graphics.FromImage(mb);
            mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var ranges = mg.MeasureCharacterRanges(text, font,
                new RectangleF(0, 0, 100000, 100000), StringFormat.GenericTypographic);
            if (ranges == null || ranges.Length == 0) return (0, 0, 0);
            RectangleF b = ranges[0].GetBounds(mg);
            return (b.Width, b.Height, b.Top);
        }

        private static float AscentPx(Font font)
        {
            try
            {
                var fam = font.FontFamily;
                int em = fam.GetEmHeight(font.Style);
                return em > 0 ? (float)(font.Size * fam.GetCellAscent(font.Style) / (double)em) : font.Size * 1.06f;
            }
            catch { return font.Size * 1.06f; }
        }

        /// <summary>
        /// 直接让 OpenCV 量一遍"大写 H"的墨迹高（含 thickness=1 的笔画）。
        ///
        /// 为什么不再写死"scale=1 → 12px"：那个经验值在部分平台上差近一倍（本机实测
        /// Simplex 的 scale=0.4/0.6/1.0 分别 9/14/22px，而 12 倍率只能算到 7px），
        /// 结果是 GDI+ 版本的字比原来的 Hershey 小一大截 —— 现场图上的标注字小到看不清。
        /// 这里用 getTextSize 的 Height：实测它与真实墨迹高逐点相等，且随平台/版本自动对齐。
        /// </summary>
        private static float OpenCvInkHeight(HersheyFonts face, double scale)
        {
            try
            {
                int baseLine;
                var sz = Cv2.GetTextSize("H", face, Math.Max(0.05, scale), 1, out baseLine);
                return sz.Height > 0 ? sz.Height : 0f;
            }
            catch
            {
                return 0f;   // 量不到就让调用方退回经验值，绝不能因此不画字
            }
        }

        /// <summary>
        /// 量"从 DrawString 的绘制原点（排版顶）到大写 H 墨迹顶"的像素距离。
        ///
        /// 必须用**真实绘制路径**去量：MeasureCharacterRanges 的 bounds.Top 恒为 0（它把原点当成墨迹顶），
        /// 拿它当偏移会让整片文字下移 5~7px —— 字号对了、位置整体偏低，这种错在图上最难看出来。
        /// 结果按字体缓存（字号固定时是同一次计算）。
        /// </summary>
        private static float InkTopOf(Font font)
        {
            const int W = 160, H = 160, pad = 2;
            using var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using var sf = new StringFormat(StringFormat.GenericTypographic);
                using var br = new SolidBrush(Color.Black);
                g.DrawString("H", font, br, pad, pad, sf);
            }
            var data = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = data.Stride;
                var buf = new byte[stride * H];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                        if (buf[y * stride + x * 4 + 3] > 20) return y - pad;   // 减掉绘制原点留的边
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return 0f;
        }

        /// <summary>
        /// 把 OpenCV 的 (HersheyFonts, fontScale) 换算成 GDI+ 的字号 + 墨迹顶偏移 + 基线到大写顶的高度。
        /// 目标是"墨迹高与 OpenCV 实测一致"，再用实际字体迭代校正字号，
        /// 这样换成任何中文字体，图上的字看起来都和原来一样大。
        /// 墨迹顶偏移（inkTop）来自同一字体，保证 org.Y（基线）落在正确位置。
        /// </summary>
        private static (float px, float inkTop, float capHeight) ResolveHersheyMetrics(HersheyFonts face, double scale)
        {
            double s = Math.Max(0.05, scale);
            string font = ResolveFontName();
            var key = (font, face, (int)Math.Round(s * 1000));
            lock (MetricLock)
            {
                if (HersheyMetrics.TryGetValue(key, out var hit)) return hit;

                // 目标墨迹高：优先用 OpenCV 自己的实测值（平台/版本自动对齐）；
                // 量不到时退回经验倍率（Simplex 系列约 22px@scale1、Plain 约 10px@scale1）
                float measured = OpenCvInkHeight(face, s);
                float target = measured >= 2f
                    ? measured
                    : (face == HersheyFonts.HersheyPlain ? 10f : 22f) * (float)s;
                // 常见中文无衬线的大写高约 0.72em，先用它起猜，再用实测迭代收敛
                float px = Math.Max(8f, target / 0.72f);
                for (int i = 0; i < 3; i++)
                {
                    using var f = CreateFont(px);
                    var box = InkBox("H", f);
                    if (box.h < 0.5f) break;
                    float k = target / box.h;
                    if (Math.Abs(k - 1f) < 0.02f) break;
                    px = Math.Max(8f, Math.Min(2000f, px * k));
                }
                float inkTop = 0f;
                using (var f = CreateFont(px)) inkTop = InkTopOf(f);
                // 键里带 scale×1000：调用方一律用常量 scale，但只要有算子按图像尺寸算字号，
                // 键就会随每张图连续变化 → 只增不删的字典会一直长。上限内清空重算是安全的：
                // 命中率下降最多多几次 Measure，绝不会出错。
                if (HersheyMetrics.Count >= 512) HersheyMetrics.Clear();
                var res = (px, inkTop, target);
                HersheyMetrics[key] = res;
                return res;
            }
        }

        /// <summary>
        /// 图上标注（框线 / 十字 / 角度线 / 文字）的尺寸缩放系数：以短边 480px 为 1.0，小图按比例缩。
        ///
        /// 为什么需要：视觉页会把结果图整体放大到预览区（64×64 的 chip 能放大十几倍），
        /// 标注若仍按原图像素的固定值画（2px 框线、±14px 十字、0.5 字号），放大后就会糊满画面、
        /// 把被测目标整个盖住。下限 0.15 是"再小就只剩 1px 线、没有意义"的止损位。
        /// </summary>
        public static double AnnotateScale(Mat img, double reference = 480.0, double min = 0.15)
        {
            if (img == null || img.Empty()) return 1.0;
            double shortSide = Math.Min(img.Width, img.Height);
            double k = shortSide / Math.Max(1.0, reference);
            return Math.Max(Math.Max(0.01, min), Math.Min(1.0, k));
        }

        /// <summary>
        /// 这张图上是否还值得刷文字标注。短边小于 minShortSide（默认 128px）的小图不刷：
        /// GDI+ 字号有 8px 下限，再缩也缩不下去，而小图放大显示后 8px 的字会占掉画面 1/8 高；
        /// 这类图（chip / 小 ROI）的坐标角度信息本来就在算子链卡片和结果面板里，图上只留框和十字更看得清。
        /// </summary>
        public static bool AnnotateLabelsAllowed(Mat img, int minShortSide = 128)
        {
            if (img == null || img.Empty()) return false;
            return Math.Min(img.Width, img.Height) >= minShortSide;
        }

        /// <summary>
        /// 标注线宽自适应：把算子原本写死的线宽（1/2/3px）按 <see cref="AnnotateScale"/> 折到该图上。
        ///
        /// 为什么需要：全项目 200+ 处 `Cv2.Rectangle(dst, ..., 2)` 这类写死线宽，在视觉页把 64×64 小图
        /// 放大十几倍显示时会变成 20 多像素粗的黑框，把被测目标整个盖住。算子内部并不知道"这张图将来会被放大显示"，
        /// 所以统一在绘制时按图像短边折算：大图（短边 ≥480）原样，小图按比例缩到最低 1px。
        /// px &lt;= 0 时原样返回 —— -1 / 0 在 OpenCV 里是"填充"语义，不是线宽，不能缩。
        /// </summary>
        public static int T(Mat img, int px)
        {
            if (px <= 0) return px;
            return Math.Max(1, (int)Math.Round(px * AnnotateScale(img)));
        }

        /// <summary>
        /// 标记点（命中中心红点、特征点等）自适应实心点：半径按 <see cref="T"/> 折算。
        ///
        /// 为什么不能只把半径折到 1：`Cv2.Circle(r=1, -1)` 画出来是 3×3 的十字块，
        /// 64×64 的 chip 在视觉页放大 11 倍后就是个 30 多像素的大红斑，还是会把目标糊住；
        /// 折到 1 时改成 DrawMarker 落一个单像素点（size=1, thickness=1），放大后只是一粒小圆点。
        /// </summary>
        public static void Dot(Mat dst, OpenCvSharp.Point p, Scalar color, int radiusPx = 3)
        {
            if (dst == null || dst.Empty()) return;
            int r = T(dst, Math.Max(1, radiusPx));
            if (r <= 1)
            {
                // size=1 + thickness=1：只点亮落点本身那一个像素
                Cv2.DrawMarker(dst, p, color, MarkerTypes.Cross, 1, 1, LineTypes.Link8);
                return;
            }
            Cv2.Circle(dst, p, r, color, -1, LineTypes.AntiAlias);
        }

        /// <summary>
        /// 标注线型：折算后只剩 1px 时用 Link8（不抗锯齿），否则 AntiAlias。
        ///
        /// 为什么：1px 的 AntiAlias 线两侧有半透明过渡像素，放大十几倍显示时视觉宽度翻倍、边缘发虚，
        /// 正好是"框线糊住目标"的观感来源；同样 1px 的 Link8 线放大后是锐利的一像素线。
        /// </summary>
        public static LineTypes Style(Mat img, int widthPx)
        {
            return T(img, widthPx) <= 1 ? LineTypes.Link8 : LineTypes.AntiAlias;
        }

        /// <summary>
        /// `Cv2.PutText` 的签名兼容版本，内部走 GDI+（支持中文）。
        ///
        /// 为什么做成同签名：全项目 60+ 处绘图调用可以只改一个方法名，**坐标一处都不用动**。
        /// org 仍按 OpenCV 语义 —— 文字**基线**左端；内部换算成左上角再画。
        /// 字号按实测换算（见 ResolveHersheyMetrics），观感与原来的 Hershey 一致。
        /// thickness >= 2 时加 1px 黑色描边（对应 OpenCV 的粗描边意图）。
        /// </summary>
        public static void PutText(Mat dst, string text, OpenCvSharp.Point org, HersheyFonts face, double scale, Scalar color,
            int thickness = 1, LineTypes lineType = LineTypes.Link4, bool bottomLeftOrigin = false)
        {
            if (dst == null || dst.Empty() || string.IsNullOrEmpty(text)) return;
            // 小图不刷字：GDI+ 字号有 8px 下限，64×64 的 chip 放大显示后这一行字会占掉画面 1/8 高并溢出被裁。
            // 这类图的坐标/角度/分数在算子链卡片与结果面板里都有，图上只留框线更看得清（见 AnnotateLabelsAllowed）。
            if (!AnnotateLabelsAllowed(dst)) return;
            if (!UseGdiForAscii && IsAscii(text))
            {
                // 逃生阀：观感可能与 GDI+ 版本略有差异，但能保证老机器上照样出字
                Cv2.PutText(dst, text, org, face, Math.Max(0.1, scale * AnnotateScale(dst)), color, Math.Max(1, thickness), lineType, bottomLeftOrigin);
                return;
            }
            try
            {
                // 字号随图缩：480px 及以上的图按原 scale 不变，越小的图字越小（到 8px 下限为止）
                var m = ResolveHersheyMetrics(face, Math.Max(0.1, scale * AnnotateScale(dst)));
                float capTop = bottomLeftOrigin
                    ? dst.Rows - org.Y - m.capHeight   // 原点在左下：y 自底向上
                    : org.Y - m.capHeight;             // 常规：org.Y 是基线
                int yTop = (int)Math.Round(capTop - m.inkTop);
                DrawText(dst, text, org.X, yTop, color, (int)Math.Round(m.px), shadow: thickness >= 2);
            }
            catch
            {
                // 换算/绘制失败时退回 OpenCV，至少出字（ASCII 情形）而不是整块消失
                if (IsAscii(text))
                    Cv2.PutText(dst, text, org, face, scale, color, Math.Max(1, thickness), lineType, bottomLeftOrigin);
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
            // 与 PutText 同一口径：小图（短边 <128）不刷字，避免放大显示后糊住目标
            if (!AnnotateLabelsAllowed(dst)) return;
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
                    // 排版必须与 InkBox 的测量用同一套：InkBox 用 GenericTypographic（无行距冗余），
                    // DrawString 默认格式会再压一段 leading —— 两套混用会让字整体下移 4~5px，
                    // 表现就是"字号对了、位置整片偏低"。
                    using var sf = new StringFormat(StringFormat.GenericTypographic);
                    // 位图原点对应图坐标 (x0,y0)：文字左上角在图上是 (x,y)，映射到位图就是 (x-x0, y-y0)
                    // （未裁剪时恰为 (2,2)，即上面留的边）
                    if (shadow)
                    {
                        // 先在右下 1px 处压一层黑字当描边，再在上面画本色字
                        using var shadowBrush = new SolidBrush(Color.FromArgb(235, 0, 0, 0));
                        g.DrawString(text, font, shadowBrush, x - x0 + 1, y - y0 + 1, sf);
                    }
                    g.DrawString(text, font, brush, x - x0, y - y0, sf);
                }

                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    BlendBgra(dst, data, x0, y0, w, h);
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

        /// <summary>
        /// 把一张 32bppArgb 位图（已 LockBits）按 alpha 混进 dst 的 (ox,oy) 处，尺寸 w×h。
        /// DrawText 与 PutTextBatch 共用这一份混合逻辑，保证两条路径的观感完全一致。
        /// </summary>
        private static void BlendBgra(Mat dst, BitmapData data, int ox, int oy, int w, int h)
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
                    byte* drow = (byte*)dst.Ptr(oy + row).ToPointer();
                    for (int col = 0; col < w; col++)
                    {
                        // GDI+ 的透明像素 RGB 有时残留旧值，用阈值挡掉，否则文字周围会出现一圈黑边框
                        int alpha = srow[col * 4 + 3];
                        if (alpha < 8) continue;
                        double a = alpha / 255.0, inv = 1 - a;
                        byte* d = drow + (long)(ox + col) * ch;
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

        /// <summary>
        /// 一次渲染多段文字（同字号）：所有文字画进**同一张**位图，只做一次 LockBits + 一次混合。
        ///
        /// 为什么需要：OCR 逐字符标注、角点/Blob 编号这类循环，原来每段文字都要建位图、建 Graphics、
        /// LockBits、混合一遍；几百个字符时这个开销会盖过识别本身。批量后位图分配与混合从 N 次降到 1 次，
        /// DrawString 本身仍然各画各的（GDI+ 内部很快）。
        ///
        /// org 语义与 PutText 一致（文字基线左端），换算同 ResolveHersheyMetrics。
        /// </summary>
        public static void PutTextBatch(Mat dst,
            IReadOnlyList<(string Text, OpenCvSharp.Point Org, Scalar Color)> items,
            double scale, int thickness = 1, HersheyFonts face = HersheyFonts.HersheySimplex)
        {
            if (dst == null || dst.Empty() || items == null || items.Count == 0) return;
            try
            {
                var m = ResolveHersheyMetrics(face, scale);
                float capTop0 = -m.capHeight;
                int px = (int)Math.Round(m.px);
                using var font = CreateFont(px);

                // 先把每段文字的落点算成"左上角"，并求并集框
                int bx = int.MaxValue, by = int.MaxValue, bx2 = int.MinValue, by2 = int.MinValue;
                var placed = new List<(string Text, int X, int Y, Scalar Color, float W, float H)>(items.Count);
                foreach (var (text, org, color) in items)
                {
                    if (string.IsNullOrEmpty(text)) continue;
                    int x = org.X;
                    int y = (int)Math.Round(org.Y + capTop0 - m.inkTop);
                    var sz = Measure(text, px);
                    placed.Add((text, x, y, color, sz.Width, sz.Height));
                    bx = Math.Min(bx, x - 2);
                    by = Math.Min(by, y - 2);
                    bx2 = Math.Max(bx2, x + (int)Math.Ceiling(sz.Width) + 2);
                    by2 = Math.Max(by2, y + (int)Math.Ceiling(sz.Height) + 2);
                }
                if (placed.Count == 0) return;

                // 与图求交（完全在图外的直接丢掉，避免建超大位图）
                bx = Math.Max(0, bx); by = Math.Max(0, by);
                bx2 = Math.Min(dst.Cols, bx2); by2 = Math.Min(dst.Rows, by2);
                int bw = bx2 - bx, bh = by2 - by;
                if (bw <= 0 || bh <= 0) return;

                using var bmp = new Bitmap(bw, bh, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    // 与 DrawText 用同一套排版（见 DrawText 里的说明）：否则批量与逐条会差几像素
                    using var sf = new StringFormat(StringFormat.GenericTypographic);
                    bool shadow = thickness >= 2;
                    using var shadowBrush = shadow ? new SolidBrush(Color.FromArgb(235, 0, 0, 0)) : null;
                    foreach (var it in placed)
                    {
                        int lx = it.X - bx, ly = it.Y - by;
                        if (lx >= bw || ly >= bh) continue;
                        using var brush = new SolidBrush(Color.FromArgb(
                            (int)Math.Clamp(it.Color.Val2, 0, 255),
                            (int)Math.Clamp(it.Color.Val1, 0, 255),
                            (int)Math.Clamp(it.Color.Val0, 0, 255)));
                        if (shadowBrush != null) g.DrawString(it.Text, font, shadowBrush, lx + 1, ly + 1, sf);
                        g.DrawString(it.Text, font, brush, lx, ly, sf);
                    }
                }

                var data = bmp.LockBits(new Rectangle(0, 0, bw, bh),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    BlendBgra(dst, data, bx, by, bw, bh);
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }
            catch
            {
                // 批量失败时逐条退回单次绘制，保证界面不会整块空白
                foreach (var (text, org, color) in items)
                {
                    try { PutText(dst, text, org, face, scale, color, thickness); } catch { }
                }
            }
        }
    }
}
