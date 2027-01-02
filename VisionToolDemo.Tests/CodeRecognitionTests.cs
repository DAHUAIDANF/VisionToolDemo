using System;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 字符识别（OCR）与条码/二维码识别的生产契约测试。
    ///
    /// 这两个算子在产线上是"判读"环节，验收点不是"能读出来"，而是：
    ///   1) 读不到/读不准时必须判 NG（之前两者都没有判定项，面板永远是"—"，读错也绿灯）；
    ///   2) 必须给结构化结果（文本、字符数、置信、数量、内容比对），供结果面板与批量导出追溯；
    ///   3) 作为"目标来源"时必须维护检测目标：命中发布、未命中作废
    ///      （否则下游"鼠标点击·目标来源=上次检测"会拿上一轮的坐标点下去）；
    ///   4) 期望内容不匹配要判 NG —— "读到码"和"读到对的码"是两件事。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class CodeRecognitionTests : IDisposable
    {
        public void Dispose() => DetectionStore.Clear();

        private static int[] Defaults(IVisionTask task)
            => task.ParamDescriptions.Select(p => p.DefaultValue).ToArray();

        /// <summary>白底黑字标签（极性 1=暗字），模拟打印标签</summary>
        private static Mat TextLabel(string text)
        {
            var img = new Mat(90, 40 + text.Length * 26, MatType.CV_8UC3, Scalar.All(245));
            Cv2.PutText(img, text, new Point(14, 62), HersheyFonts.HersheyDuplex, 1.6,
                Scalar.All(20), 3, LineTypes.AntiAlias);
            return img;
        }

        // ---------------- OCR ----------------

        [Fact]
        public void OCR_识别到文字必须给出文本与判定项()
        {
            using Mat img = TextLabel("LOT123");
            var task = new OcrTask();
            int[] p = Defaults(task);
            p[0] = 0;       // 内置引擎（Tesseract 在无语言包的机器上会回退，测试要确定性）
            p[9] = 1;       // 数字+大写字母字库
            using Mat _ = task.Execute(img, p);

            Assert.True(task.CharCount > 0, task.LastSummary);
            Assert.False(string.IsNullOrEmpty(task.Text), task.LastSummary);

            var items = task.LastResultItems;
            Assert.Contains(items, i => i.Name == "识别文本" && i.Value != "—");
            Assert.Contains(items, i => i.Name == "字符数");
            var flag = items.First(i => i.Name == "判定");
            Assert.Equal(task.Found ? "OK" : "NG", flag.Value);   // 判定项与算子字段必须一致
        }

        [Fact]
        public void OCR_最低置信设满_必须判NG而不是假OK()
        {
            using Mat img = TextLabel("LOT123");
            var task = new OcrTask();
            int[] p = Defaults(task);
            p[0] = 0;
            p[9] = 1;
            p[14] = 100;   // 最低置信 100%：任何真实识别都不可能达到
            using Mat _ = task.Execute(img, p);

            Assert.True(task.CharCount > 0, task.LastSummary);
            Assert.False(task.Found, task.LastSummary);
            Assert.Contains("判定 NG", task.LastSummary);
            var flag = task.LastResultItems.First(i => i.Name == "判定");
            Assert.Equal("NG", flag.Value);
            Assert.Equal(ResultState.Ng, flag.State);
        }

        [Fact]
        public void OCR_纯色图无字可读_判NG且结构化结果不制造0字假数据()
        {
            using var blank = new Mat(120, 240, MatType.CV_8UC3, Scalar.All(235));
            var task = new OcrTask();
            int[] p = Defaults(task);
            p[0] = 0;
            using Mat _ = task.Execute(blank, p);

            Assert.Equal(0, task.CharCount);
            Assert.False(task.Found);
            var items = task.LastResultItems;
            Assert.Equal("—", items.First(i => i.Name == "识别文本").Value);
            Assert.Equal("NG", items.First(i => i.Name == "判定").Value);
            Assert.Contains(items, i => i.Name == "说明");
        }

        [Fact]
        public void OCR_发布开关打开但未识别到字_必须作废旧目标()
        {
            DetectionStore.Publish(new Point2f(9, 9), 0.9, "上一轮节点");
            using var blank = new Mat(120, 240, MatType.CV_8UC3, Scalar.All(235));

            var task = new OcrTask();
            int[] p = Defaults(task);
            p[0] = 0;
            p[13] = 1;      // 发布检测目标=是
            using Mat _ = task.Execute(blank, p);

            Assert.False(DetectionStore.HasTarget, "OCR 未识别到文字时必须作废目标");
        }

        [Fact]
        public void OCR_自适应二值化参数生效且不崩()
        {
            using Mat img = TextLabel("A1B2");
            var task = new OcrTask();
            int[] p = Defaults(task);
            p[0] = 0;
            p[9] = 1;
            p[15] = 1;      // 二值化=自适应
            using Mat _ = task.Execute(img, p);

            Assert.Equal(1, task.BinModeUsed);
            Assert.True(task.AdaptiveBlockUsed >= 15 && task.AdaptiveBlockUsed % 2 == 1,
                $"自适应邻域必须是 ≥15 的奇数，实际 {task.AdaptiveBlockUsed}");
            Assert.Contains(task.LastResultItems, i => i.Name == "二值化");
        }

        // ---------------- 二维码 / 条码 ----------------

        private static Mat MakeQr(string text)
        {
            var gen = new QrCodeGenTask { NodeText = text };
            int[] gp = Defaults(gen);
            gp[1] = 300;   // 尺寸
            using Mat qr = gen.Execute(null, gp);
            return qr.Clone();
        }

        [Fact]
        public void 二维码_生成后识别必须还原内容并判OK()
        {
            using Mat qr = MakeQr("LOT-2027-0001");
            var task = new BarcodeTask();
            int[] p = Defaults(task);
            using Mat _ = task.Execute(qr, p);

            Assert.NotEmpty(task.LastResults);
            Assert.Contains(task.LastResults, r => r.Text.Contains("LOT-2027-0001"));
            Assert.True(task.Found, task.LastSummary);
            Assert.Contains("判定 OK", task.LastSummary);

            var items = task.LastResultItems;
            Assert.Contains(items, i => i.Name == "首个内容" && i.Value.Contains("LOT-2027-0001"));
            Assert.Equal("OK", items.First(i => i.Name == "判定").Value);
        }

        [Fact]
        public void 二维码_期望内容不匹配_必须判NG()
        {
            using Mat qr = MakeQr("LOT-2027-0001");
            var task = new BarcodeTask { NodeText = "LOT-9999" };
            int[] p = Defaults(task);
            using Mat _ = task.Execute(qr, p);

            Assert.NotEmpty(task.LastResults);      // 码读出来了
            Assert.False(task.Found, task.LastSummary);   // 但内容不对 → NG
            Assert.False(task.ExpectMatched);
            Assert.Equal("NG", task.LastResultItems.First(i => i.Name == "判定").Value);
        }

        [Fact]
        public void 二维码_期望内容命中_判OK且支持变量展开()
        {
            using Mat qr = MakeQr("SN-888");
            var task = new BarcodeTask { NodeText = "sn-888" };   // 忽略大小写
            int[] p = Defaults(task);
            using Mat _ = task.Execute(qr, p);

            Assert.True(task.ExpectMatched, task.LastSummary);
            Assert.True(task.Found, task.LastSummary);
        }

        [Fact]
        public void 二维码_命中后发布目标_中心落在码区域()
        {
            using Mat qr = MakeQr("POS-1");
            var task = new BarcodeTask();
            int[] p = Defaults(task);
            using Mat _ = task.Execute(qr, p);

            Assert.True(task.Found, task.LastSummary);
            Assert.True(DetectionStore.TryGet(out Point2f c, out double score, out string src), task.LastSummary);
            Assert.Equal("条码识别", src);
            Assert.Equal(1.0, score, 3);                       // 解码通过即确定，不用相关系数
            Assert.InRange(c.X, 0, qr.Cols);
            Assert.InRange(c.Y, 0, qr.Rows);
        }

        [Fact]
        public void 二维码_识别不到_必须作废旧目标()
        {
            DetectionStore.Publish(new Point2f(3, 4), 0.99, "上一轮节点");
            using var noise = new Mat(200, 300, MatType.CV_8UC3, Scalar.All(200));
            var rnd = new Random(11);
            for (int i = 0; i < 400; i++)
                Cv2.Circle(noise, new Point(rnd.Next(300), rnd.Next(200)), rnd.Next(1, 4),
                    new Scalar(rnd.Next(256), rnd.Next(256), rnd.Next(256)), -1);

            var task = new BarcodeTask();
            int[] p = Defaults(task);
            using Mat _ = task.Execute(noise, p);

            Assert.Empty(task.LastResults);
            Assert.False(task.Found);
            Assert.False(DetectionStore.HasTarget, "识别不到码必须作废旧目标");
            Assert.Contains("条码识别", DetectionStore.MissReason);
        }

        [Fact]
        public void 二维码_最小识别数量设2_单码画面必须判NG()
        {
            using Mat qr = MakeQr("ONE");
            var task = new BarcodeTask();
            int[] p = Defaults(task);
            p[7] = 2;    // 最少 2 个
            using Mat _ = task.Execute(qr, p);

            Assert.Single(task.LastResults);
            Assert.False(task.Found, task.LastSummary);
            Assert.Contains("判定 NG", task.LastSummary);
        }
    }
}
