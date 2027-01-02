using System;
using System.Drawing;
using OpenCvSharp;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 图上中文标注（MatDraw / GDI+ 路径）的契约测试。
    ///
    /// 为什么单独测：OpenCv 的 Cv2.PutText 只有 Hershey 字体，画不出中文，
    /// 全项目含中文的图上标注都必须走 MatDraw。这条路径此前踩过两个坑——
    ///   1) 字体名硬编码 "Microsoft YaHei UI"，精简系统上不存在 → Font 构造抛异常被吞 → 整块标注凭空消失；
    ///   2) 按整图尺寸建 Bitmap，4K 图一次 33MB，一屏多行就是 200MB 临时分配。
    /// 所以这里固定四件事：
    ///   A) 能画：3 通道 / 4 通道 / 单通道图都必须在文字区域内产生像素变化；
    ///   B) 不越界：文字区域以外一个像素都不能动（否则会污染结果显示/影响下游取色）；
    ///   C) 不出图：空文本、空 Mat、完全在图外的坐标都不得抛异常；
    ///   D) 字体链可用：ResolveFontName 必须返回非空名字，且 Measure 对中文给出正的宽高。
    /// 注意：本测试文件本身可在 Linux 交叉编译，但真跑需要 WindowsDesktop 运行时（GDI+）。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    [Trait("Env", "NeedsGdi")]            // 走 GDI+ 落字：无交互会话的 runner 上字体/度量与桌面不同，单独跑
    public class MatDrawTests
    {
        private const string Chinese = "圆度 92.5% 偏低";

        /// <summary>统计 [x,y,w,h] 区域内与 base 值不同的像素数</summary>
        private static int ChangedCount(Mat m, Rectangle r, byte baseVal)
        {
            int n = 0;
            for (int y = r.Top; y < r.Bottom; y++)
                for (int x = r.Left; x < r.Right; x++)
                    if (m.At<Vec3b>(y, x).Item0 != baseVal || m.At<Vec3b>(y, x).Item1 != baseVal
                        || m.At<Vec3b>(y, x).Item2 != baseVal) n++;
            return n;
        }

        [Fact]
        public void 三通道图上中文必须落在文字区域内()
        {
            // 画布短边必须 ≥128：小图（短边 <128）按 AnnotateLabelsAllowed 是不刷字的，这里测的是"字落在哪"
            using var img = new Mat(240, 600, MatType.CV_8UC3, new Scalar(255, 255, 255));
            MatDraw.DrawText(img, Chinese, 20, 30, new Scalar(0, 0, 255), 18);

            // 文字框：按 Measure 实测尺寸给足余量
            var sz = MatDraw.Measure(Chinese, 18);
            int w = (int)Math.Ceiling(sz.Width) + 8, h = (int)Math.Ceiling(sz.Height) + 8;
            int changed = ChangedCount(img, new Rectangle(18, 28, w, h), 255);
            Assert.True(changed > 20, "文字区域内应有明显像素变化，实际变化像素 " + changed);

            // 框外不能被动过：图右侧一大块必须仍是纯白
            Assert.Equal(0, ChangedCount(img, new Rectangle(500, 0, 70, 240), 255));
        }

        [Fact]
        public void 颜色按BGR解释_红色标注应写进红通道()
        {
            using var img = new Mat(240, 600, MatType.CV_8UC3, new Scalar(255, 255, 255));
            MatDraw.DrawText(img, "NG 尺寸", 10, 20, new Scalar(0, 0, 255), 20);

            int redPixels = 0;
            for (int y = 0; y < 240; y++)
                for (int x = 0; x < 600; x++)
                {
                    var p = img.At<Vec3b>(y, x);
                    if (p.Item2 > 200 && p.Item0 < 120) redPixels++;   // R 高、B 低
                }
            Assert.True(redPixels > 15, "红色标注的像素数太少：" + redPixels);
        }

        [Fact]
        public void 四通道与单通道图都要能画()
        {
            using var bgra = new Mat(240, 600, MatType.CV_8UC4, new Scalar(255, 255, 255, 255));
            MatDraw.DrawText(bgra, "中文标注", 10, 20, new Scalar(0, 0, 0), 16);
            int dark = 0;
            for (int y = 0; y < 240; y++)
                for (int x = 0; x < 600; x++)
                    if (bgra.At<Vec4b>(y, x).Item0 < 128) dark++;
            Assert.True(dark > 15, "4 通道图上没画出字：" + dark);

            using var gray = new Mat(240, 600, MatType.CV_8UC1, new Scalar(255));
            MatDraw.DrawText(gray, "中文标注", 10, 20, new Scalar(0, 0, 0), 16);
            int gdark = 0;
            for (int y = 0; y < 240; y++)
                for (int x = 0; x < 600; x++)
                    if (gray.At<byte>(y, x) < 128) gdark++;
            Assert.True(gdark > 15, "灰度图上没画出字：" + gdark);
        }

        [Fact]
        public void 越界与空输入不得抛异常也不得改图()
        {
            using var img = new Mat(240, 600, MatType.CV_8UC3, new Scalar(200, 200, 200));
            var before = img.Clone();

            MatDraw.DrawText(img, "文字", 500, 500, Scalar.Red, 14);   // 完全在图外（右侧/下方）
            MatDraw.DrawText(img, "", 10, 10, Scalar.Red, 14);          // 空文本
            MatDraw.DrawText(null, "文字", 10, 10, Scalar.Red, 14);     // 空 Mat
            using var empty = new Mat();
            MatDraw.DrawText(empty, "文字", 10, 10, Scalar.Red, 14);    // 空图形
            // 左上**部分**越界（-6/-8）：字还有一部分站在图内，必须裁剪后照常画出来。
            // 注意不能传"整段都在图外"的坐标（如 -40/-30）——那种情况正确的行为就是一个像素都不改。
            MatDraw.DrawText(img, "左上越界也要能裁剪绘制", -6, -8, Scalar.Red, 14);

            // 前三次调用不能动图：只有最后一次（左上越界）允许绘制，但必须限定在可写范围内
            using var diff = new Mat();
            Cv2.Absdiff(before, img, diff);
            // 越界绘制必须落在图内：整张图仍有变化（说明没被整体拒绝），但变化量远小于"整图被涂满"
            double mean = Cv2.Mean(diff).Val0;
            Assert.True(mean > 0.5, "左上越界时应当裁剪后照常绘制，实际整图无变化");
            Assert.True(mean < 60, "左上越界时绘制范围失控，整图均值变化 " + mean.ToString("F1"));
        }

        [Fact]
        public void 极小图与极端字号不得抛异常()
        {
            using var one = new Mat(1, 1, MatType.CV_8UC3, new Scalar(0, 0, 0));
            MatDraw.DrawText(one, "字", 0, 0, Scalar.White, 14);

            using var img = new Mat(40, 120, MatType.CV_8UC3, new Scalar(255, 255, 255));
            MatDraw.DrawText(img, "极大字号", 2, 2, Scalar.Black, 400);   // 字号远大于图高
            MatDraw.DrawText(img, "极小字号", 2, 2, Scalar.Black, 1);     // 会被钳到最小 8px
        }

        [Fact]
        public void 字体链必须解析出名字且中文可测量()
        {
            string name = MatDraw.ResolveFontName();
            Assert.False(string.IsNullOrWhiteSpace(name), "字体回退链没解析出任何字体名");

            var sz = MatDraw.Measure(Chinese, 16);
            Assert.True(sz.Width > 16, "中文测宽过小（可能落到不含中文字形的字体）：" + sz.Width);
            Assert.True(sz.Height > 8, "中文测高过小：" + sz.Height);

            // 同一段文字反复测量必须稳定（缓存了字体，不能每次抖动）
            var sz2 = MatDraw.Measure(Chinese, 16);
            Assert.Equal((double)sz.Width, (double)sz2.Width, 1);
        }


        // ---------------- Cv2.PutText 兼容层 ----------------

        /// <summary>取"非白像素"的包围盒，用来比较两版绘制的位置/大小是否对得上（找不到返回空）</summary>
        private static Rectangle InkBoxOf(Mat m)
        {
            int x1 = int.MaxValue, y1 = int.MaxValue, x2 = -1, y2 = -1;
            for (int y = 0; y < m.Rows; y++)
                for (int x = 0; x < m.Cols; x++)
                {
                    var p = m.At<Vec3b>(y, x);
                    if (p.Item0 < 200 || p.Item1 < 200 || p.Item2 < 200)
                    {
                        x1 = Math.Min(x1, x); y1 = Math.Min(y1, y);
                        x2 = Math.Max(x2, x); y2 = Math.Max(y2, y);
                    }
                }
            return x2 < 0 ? Rectangle.Empty : Rectangle.FromLTRB(x1, y1, x2 + 1, y2 + 1);
        }

        [Fact]
        public void 兼容层按基线语义换算_位置与字号对齐OpenCV()
        {
            // 画布取短边 480（k=1.0）：这条比的是"兼容层与 OpenCV 在同一 scale 下的换算"，
            // 小图上兼容层会按 AnnotateScale 主动缩字号，两者本就该不同，不能拿小图对照
            using var a = new Mat(480, 800, MatType.CV_8UC3, new Scalar(255, 255, 255));
            using var b = new Mat(480, 800, MatType.CV_8UC3, new Scalar(255, 255, 255));
            Cv2.PutText(a, "H", new OpenCvSharp.Point(30, 80), HersheyFonts.HersheySimplex, 0.6, new Scalar(0, 0, 0), 1);
            MatDraw.PutText(b, "H", new OpenCvSharp.Point(30, 80), HersheyFonts.HersheySimplex, 0.6, new Scalar(0, 0, 0), 1);

            var ra = InkBoxOf(a);
            var rb = InkBoxOf(b);
            Assert.True(ra.Height > 2, "OpenCV 参照字没画出来");
            Assert.True(rb.Height > 2, "兼容层没画出字");
            // 字高与顶边位置都要贴合（Hershey 笔画与 GDI+ 字形本就不是同一套轮廓，容差给 4px）
            Assert.True(Math.Abs(ra.Height - rb.Height) <= 4,
                "字号换算偏差过大：OpenCV " + ra.Height + "px vs GDI+ " + rb.Height + "px");
            Assert.True(Math.Abs(ra.Top - rb.Top) <= 4,
                "基线换算偏差过大：OpenCV top " + ra.Top + " vs GDI+ top " + rb.Top);
        }

        [Fact]
        public void 兼容层中的中文也能画_且不走OpenCV()
        {
            using var img = new Mat(240, 600, MatType.CV_8UC3, new Scalar(255, 255, 255));
            MatDraw.PutText(img, "NG 尺寸 1.23px", new OpenCvSharp.Point(20, 60),
                HersheyFonts.HersheySimplex, 0.6, new Scalar(0, 0, 255), 2);
            int red = 0;
            for (int y = 0; y < 240; y++)
                for (int x = 0; x < 600; x++)
                {
                    var p = img.At<Vec3b>(y, x);
                    if (p.Item2 > 200 && p.Item0 < 120) red++;
                }
            Assert.True(red > 20, "中英混排没画出来：" + red);
        }

        [Fact]
        public void 批量渲染与逐条渲染的落点一致()
        {
            using var a = new Mat(160, 500, MatType.CV_8UC3, new Scalar(255, 255, 255));
            using var b = new Mat(160, 500, MatType.CV_8UC3, new Scalar(255, 255, 255));
            var items = new System.Collections.Generic.List<(string, OpenCvSharp.Point, Scalar)>
            {
                ("A1", new OpenCvSharp.Point(20, 50), Scalar.Black),
                ("B2", new OpenCvSharp.Point(120, 90), Scalar.Black),
                ("C3", new OpenCvSharp.Point(300, 130), Scalar.Black),
            };
            foreach (var (t, o, c) in items) MatDraw.PutText(a, t, o, HersheyFonts.HersheySimplex, 0.6, c, 1);
            MatDraw.PutTextBatch(b, items, 0.6, 1);

            using var diff = new Mat();
            Cv2.Absdiff(a, b, diff);
            double mean = Cv2.Mean(diff).Val0;
            Assert.True(mean < 3.0, "批量渲染与逐条渲染差异过大，均值 " + mean.ToString("F2"));

            // 三段都要有墨迹
            Assert.True(InkBoxOf(b).Width > 300, "批量渲染只画出了一部分文字");
        }

        [Fact]
        public void 重绘不叠加_同位置画两次结果一致()
        {
            using var a = new Mat(240, 640, MatType.CV_8UC3, new Scalar(255, 255, 255));
            using var b = new Mat(240, 640, MatType.CV_8UC3, new Scalar(255, 255, 255));
            // 关掉描边测幂等：同色同位置再画一遍必须几乎逐像素一致
            // （描边开着时第二遍的黑边会压在第一遍的彩字上，天然会略有差异，那是设计如此，不参与本断言）
            MatDraw.DrawText(a, "重复绘制", 10, 20, new Scalar(0, 0, 0), 16, false);
            MatDraw.DrawText(b, "重复绘制", 10, 20, new Scalar(0, 0, 0), 16, false);
            MatDraw.DrawText(b, "重复绘制", 10, 20, new Scalar(0, 0, 0), 16, false);
            using var diff = new Mat();
            Cv2.Absdiff(a, b, diff);
            double mean = Cv2.Mean(diff).Val0;
            Assert.True(mean < 2.0, "同一位置重复绘制出现明显偏差，均值 " + mean.ToString("F2"));
        }

        [Fact]
        public void 标注尺度_小图按比例缩到底_大图不放大()
        {
            // 视觉页会把结果图放大显示：64×64 的 chip 能放大十几倍，
            // 标注（框线/十字/字号）若仍用原图像素固定值就会糊满画面，所以尺度必须跟短边走
            using var tiny = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black);
            using var chip = new Mat(240, 240, MatType.CV_8UC3, Scalar.Black);
            using var normal = new Mat(480, 480, MatType.CV_8UC3, Scalar.Black);
            using var big = new Mat(1200, 1600, MatType.CV_8UC3, Scalar.Black);

            Assert.Equal(0.15, MatDraw.AnnotateScale(tiny), 3);     // 64/480=0.133 → 触底 0.15
            Assert.Equal(0.5, MatDraw.AnnotateScale(chip), 3);       // 240/480
            Assert.Equal(1.0, MatDraw.AnnotateScale(normal), 3);
            Assert.Equal(1.0, MatDraw.AnnotateScale(big), 3);        // 只缩不放，大图不额外加粗
            Assert.Equal(1.0, MatDraw.AnnotateScale(null), 3);       // 没图可量时退回 1.0，绝不抛
        }

        [Fact]
        public void 标注文字_短边不足128不刷_128起才刷()
        {
            // GDI+ 字号有 8px 下限：64px 的图上 8px 字会占掉 1/8 高并溢出边界被裁，
            // 这类图（chip / 小 ROI）的关键数字在链卡片与结果面板里，图上只留框和十字
            using var thin = new Mat(64, 480, MatType.CV_8UC3, Scalar.Black);
            using var enough = new Mat(128, 480, MatType.CV_8UC3, Scalar.Black);

            Assert.False(MatDraw.AnnotateLabelsAllowed(thin));
            Assert.True(MatDraw.AnnotateLabelsAllowed(enough));
            Assert.False(MatDraw.AnnotateLabelsAllowed(null));
        }

        [Fact]
        public void 线宽折算_小图降到1px_大图原样_填充值不动()
        {
            // 全项目 130+ 处 Cv2.*(dst, ..., N) 的写死线宽都改成 MatDraw.T(dst, N)，
            // 这条锁住折算口径：大图（短边 ≥480）必须原样，小图不能低于 1px，-1/0（填充语义）绝不参与折算
            using var tiny = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black);
            using var chip = new Mat(240, 240, MatType.CV_8UC3, Scalar.Black);
            using var normal = new Mat(480, 480, MatType.CV_8UC3, Scalar.Black);
            using var big = new Mat(1200, 1600, MatType.CV_8UC3, Scalar.Black);

            Assert.Equal(1, MatDraw.T(tiny, 2));      // 2*0.15=0.3 → 止损到 1
            Assert.Equal(1, MatDraw.T(tiny, 1));      // 1*0.15=0.15 → 1
            Assert.Equal(1, MatDraw.T(chip, 2));      // 2*0.5=1
            Assert.Equal(2, MatDraw.T(normal, 2));    // 大图原样
            Assert.Equal(3, MatDraw.T(big, 3));       // 大图原样，不加粗
            Assert.Equal(-1, MatDraw.T(tiny, -1));    // 填充：原样
            Assert.Equal(0, MatDraw.T(tiny, 0));      // 0 也是"不画/填充"语义
            Assert.Equal(2, MatDraw.T(null, 2));      // 没图可量时按 1.0 折算，绝不抛
        }

        [Fact]
        public void 小图上PutText与DrawText一个像素都不改_大图照常出字()
        {
            // PutText/DrawText 内部统一挡掉小图文字：64×64 的 chip 上刷字会占掉 1/8 高并溢出。
            // 这条是行为契约（不只是开关函数），保证真实调用路径也遵守。
            using var small = new Mat(64, 64, MatType.CV_8UC3, new Scalar(255, 255, 255));
            using var smallBefore = small.Clone();
            MatDraw.PutText(small, "48.45", new OpenCvSharp.Point(2, 20), HersheyFonts.HersheySimplex, 0.5, Scalar.Red, 1);
            MatDraw.DrawText(small, "角度 17°", 2, 2, Scalar.Red, 12);
            using var diffSmall = new Mat();
            Cv2.Absdiff(smallBefore, small, diffSmall);
            Assert.Equal(0.0, Cv2.Mean(diffSmall).Val0, 3);

            using var big = new Mat(480, 640, MatType.CV_8UC3, new Scalar(255, 255, 255));
            using var bigBefore = big.Clone();
            MatDraw.PutText(big, "48.45", new OpenCvSharp.Point(20, 60), HersheyFonts.HersheySimplex, 0.5, Scalar.Red, 1);
            using var diffBig = new Mat();
            Cv2.Absdiff(bigBefore, big, diffBig);
            Assert.True(Cv2.Mean(diffBig).Val0 > 0.05, "大图上必须照常刷字");
        }

        [Fact]
        public void 标记点_小图落单像素_大图保留实心圆_线型按线宽切换()
        {
            // 全项目 18 处"命中中心点"原来写 Cv2.Circle(..., MatDraw.T(dst,3), color, -1)：
            // 半径折到 1 时 OpenCV 画的是 3×3 的十字块，64×64 图上放大 11 倍就成了 30 多像素的大红斑。
            // 现在走 MatDraw.Dot：折到 1 时只点亮落点那一个像素（面积必须远小于 3×3）。
            using var tiny = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black);
            using var tinyBefore = tiny.Clone();
            MatDraw.Dot(tiny, new OpenCvSharp.Point(32, 32), Scalar.Red, 3);
            using var diffTiny = new Mat();
            Cv2.Absdiff(tinyBefore, tiny, diffTiny);
            using var diffTinyFlat = diffTiny.Reshape(1, 1);
            // 连通像素数：单像素点（DrawMarker size=1）
            Assert.True(Cv2.CountNonZero(diffTinyFlat) <= 3,
                "小图上的标记点必须是一粒点，不能再是 3×3 的块");

            // 大图：半径不缩，仍是半径 3 的实心圆（面积 40~60 像素）
            using var big = new Mat(480, 640, MatType.CV_8UC3, Scalar.Black);
            using var bigBefore = big.Clone();
            MatDraw.Dot(big, new OpenCvSharp.Point(100, 100), Scalar.Red, 3);
            using var diffBig = new Mat();
            Cv2.Absdiff(bigBefore, big, diffBig);
            using var diffBigFlat = diffBig.Reshape(1, 1);
            int area = Cv2.CountNonZero(diffBigFlat);
            Assert.InRange(area, 25, 70);

            // 线型：折算后 1px 用 Link8（放大后是锐利细线），大图仍走抗锯齿
            Assert.Equal(LineTypes.Link8, MatDraw.Style(tiny, 2));
            Assert.Equal(LineTypes.AntiAlias, MatDraw.Style(big, 2));
            Assert.Equal(LineTypes.AntiAlias, MatDraw.Style(big, 4));
        }
    }
}
