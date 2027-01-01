using System;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 模板匹配坐标链的数值验证。
    ///
    /// 起因：结果面板显示"中心 (28.0, 18.5)"，而界面上红框看起来在别的位置。
    /// 靠截图目测无法判定是"我算错"还是"我看错"，所以这里用合成图验证：
    /// 在已知位置放一个已知图案，模板就从那里裁，跑完断言 BestCenter 必须落回去。
    /// 坐标链一旦错位，这个断言会直接失败——比看界面可靠。
    /// </summary>
    public class TemplateMatchCoordinateTests
    {
        private static Mat MakeImage(out Rect target)
        {
            const int size = 64;
            const int tw = 12, th = 14;
            target = new Rect(40, 45, tw, th);

            var img = new Mat(size, size, MatType.CV_8UC1, Scalar.All(30));
            // 随机底噪：纯色底会让相关性在空白处也接近 1，匹配点不唯一
            var rnd = new Random(20270101);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    img.Set(y, x, (byte)rnd.Next(20, 200));

            // 目标：高对比棋盘，保证任何尺度下都不会与底噪混淆
            for (int y = 0; y < th; y++)
                for (int x = 0; x < tw; x++)
                    img.Set(target.Y + y, target.X + x, (byte)(((x + y) % 2 == 0) ? 250 : 8));

            return img;
        }

        private static int[] Defaults(IVisionTask task)
            => task.ParamDescriptions.Select(p => p.DefaultValue).ToArray();

        [Fact]
        public void 单一目标_中心坐标必须落回放置位置()
        {
            using Mat img = MakeImage(out Rect target);
            using Mat tpl = new Mat(img, target).Clone();

            var task = new TemplateMatchTask { TemplateMat = tpl };
            using Mat output = task.Execute(img, Defaults(task));

            Assert.True(task.Found, task.LastSummary);

            double expectX = target.X + target.Width / 2.0;
            double expectY = target.Y + target.Height / 2.0;

            Assert.True(Math.Abs(task.BestCenter.X - expectX) <= 1.5,
                $"中心横坐标 = {task.BestCenter.X:F2}，期望 {expectX:F2}（{task.LastSummary}）");
            Assert.True(Math.Abs(task.BestCenter.Y - expectY) <= 1.5,
                $"中心纵坐标 = {task.BestCenter.Y:F2}，期望 {expectY:F2}（{task.LastSummary}）");

            // 框必须在图内：越界的框在界面上会画到图像外面去
            Assert.True(task.BestBox.X >= 0 && task.BestBox.Y >= 0, "框左上角越界");
            Assert.True(task.BestBox.Right <= img.Cols && task.BestBox.Bottom <= img.Rows, "框右下角越界");
        }

        [Fact]
        public void 结构化结果的中心必须与算子字段一致()
        {
            using Mat img = MakeImage(out Rect target);
            using Mat tpl = new Mat(img, target).Clone();

            var task = new TemplateMatchTask { TemplateMat = tpl };
            using Mat output = task.Execute(img, Defaults(task));

            var items = task.LastResultItems;
            var cx = items.First(i => i.Name == "中心横坐标");
            var cy = items.First(i => i.Name == "中心纵坐标");

            Assert.Equal(task.BestCenter.X.ToString("F1"), cx.Value);
            Assert.Equal(task.BestCenter.Y.ToString("F1"), cy.Value);
            Assert.Equal("OK", items.First(i => i.Name == "匹配分数").StateText);
        }

        [Fact]
        public void 模板比图还大_不崩且判NG()
        {
            using Mat img = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(128));
            using Mat tpl = new Mat(80, 80, MatType.CV_8UC1, Scalar.All(128));

            var task = new TemplateMatchTask { TemplateMat = tpl };
            using Mat output = task.Execute(img, Defaults(task));

            Assert.False(task.Found);
            // 没有任何可用结果时要给可读原因，不能静默
            Assert.False(string.IsNullOrWhiteSpace(task.LastSummary));
            Assert.Contains("模板", task.LastSummary);
        }
    }
}
