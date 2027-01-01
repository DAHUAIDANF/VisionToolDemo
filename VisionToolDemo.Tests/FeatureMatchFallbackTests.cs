using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 特征点匹配定位：小模板/低纹理时的兜底。
    ///
    /// 实测现场：模板 16×14 时界面报"未能提取到特征点（源 0 / 模板 0）"，只给一句 NG。
    /// 根因不是阈值，而是 ORB 的几何下限 —— 描述子按 31×31 patch 采样、边缘还要再留 15px，
    /// 短边不足 32px 的图像里没有任何一个合法关键点位置。
    /// 这里锁住三件事：
    ///   1) 不再甩"未提取到特征点"，而是明确兜底到模板匹配，并在说明里写清原因；
    ///   2) 兜底路径照样有可判定的分数线（分数下限）与中心坐标；
    ///   3) 纯色模板不能因为相关系数恒为 1 就假判 OK。
    /// </summary>
    public class FeatureMatchFallbackTests
    {
        /// <summary>浅底 + 深色圆/方块：有边界，灰度相关匹配能定位</summary>
        private static Mat SceneImage()
        {
            var img = new Mat(180, 240, MatType.CV_8UC3, Scalar.All(232));
            Cv2.Circle(img, new Point(120, 90), 16, new Scalar(190, 110, 60), -1, LineTypes.AntiAlias);
            Cv2.Rectangle(img, new Rect(28, 34, 44, 28), new Scalar(55, 55, 60), -1);
            Cv2.Circle(img, new Point(196, 140), 10, new Scalar(90, 60, 160), -1, LineTypes.AntiAlias);
            return img;
        }

        [Fact]
        public void 小模板不再报未提取到特征点_而是兜底并给出分数()
        {
            using var scene = SceneImage();
            // 28x28：短边小于 32，ORB 一个点都提不出来（现场 16x14 同理）
            using var tpl = new Mat(scene, new Rect(104, 74, 28, 28)).Clone();

            var task = new FeatureMatchTask { TemplateMat = tpl };
            task.Execute(scene, new[] { 800, 6, 0, 70 });

            Assert.True(task.UsedFallback);
            Assert.DoesNotContain("未提取到特征点", task.LastSummary);
            Assert.Contains("兜底", task.LastSummary);
            Assert.Contains("小于 32x32", task.LastSummary);

            Assert.True(task.Found);
            Assert.InRange(task.MatchCenter.X, 112, 124);   // 104+14
            Assert.InRange(task.MatchCenter.Y, 82, 94);     // 74+14

            var items = task.LastResultItems;
            var way = items.First(i => i.Name == "兜底方式");
            Assert.Equal("模板匹配", way.Value);

            var score = items.First(i => i.Name == "匹配分数");
            Assert.EndsWith("%", score.Unit);
            Assert.StartsWith("≥", score.LimitText);        // 分数线挂在实测行上（面板"公差"列）
            Assert.StartsWith("余", score.MarginText);
            Assert.Equal(ResultState.Ok, score.State);
        }

        [Fact]
        public void 纯色模板不给假命中()
        {
            using var scene = SceneImage();
            using var flat = new Mat(24, 24, MatType.CV_8UC3, Scalar.All(232));   // 纯色：相关系数处处为 1

            var task = new FeatureMatchTask { TemplateMat = flat };
            task.Execute(scene, new[] { 800, 6, 0, 70 });

            Assert.True(task.UsedFallback);
            Assert.False(task.Found);
            Assert.Contains("无纹理", task.LastSummary);

            var items = task.LastResultItems;
            var score = items.First(i => i.Name == "匹配分数");
            Assert.Equal("—", score.Value);                  // 无处可算就不能编一个数
            Assert.Equal(ResultState.Ng, score.State);
        }

        [Fact]
        public void 兜底分数低于下限判NG并给出实际分数()
        {
            using var scene = SceneImage();
            var rnd = new Random(11);
            using var noise = new Mat(40, 40, MatType.CV_8UC3);
            for (int y = 0; y < noise.Rows; y++)
                for (int x = 0; x < noise.Cols; x++)
                    noise.Set(y, x, new Vec3b((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)));

            var task = new FeatureMatchTask { TemplateMat = noise };
            task.Execute(scene, new[] { 800, 6, 0, 99 });

            Assert.True(task.UsedFallback);
            Assert.False(task.Found);
            Assert.Contains("< 99%", task.LastSummary);

            var score = task.LastResultItems.First(i => i.Name == "匹配分数");
            Assert.NotEqual("—", score.Value);               // 未命中也要把分数还给现场
            Assert.Equal(ResultState.Ng, score.State);
            Assert.StartsWith("超", score.MarginText);
        }

        [Fact]
        public void 分数下限填零只出分数不下结论()
        {
            using var scene = SceneImage();
            using var tpl = new Mat(scene, new Rect(104, 74, 28, 28)).Clone();

            var task = new FeatureMatchTask { TemplateMat = tpl };
            task.Execute(scene, new[] { 800, 6, 0, 0 });

            Assert.False(task.Found);
            Assert.Contains("不判定", task.LastSummary);
            var score = task.LastResultItems.First(i => i.Name == "匹配分数");
            Assert.Equal("", score.LimitText);
            Assert.Equal(ResultState.Info, score.State);
        }

        [Fact]
        public void 旧链只有三个参数时按默认下限七十跑()
        {
            using var scene = SceneImage();
            using var tpl = new Mat(scene, new Rect(104, 74, 28, 28)).Clone();

            var task = new FeatureMatchTask { TemplateMat = tpl };
            task.Execute(scene, new[] { 800, 6, 1 });        // 没有第 4 个参数的老链

            Assert.Equal(70, task.ScoreLimit);
            Assert.True(task.Found);
        }

        [Fact]
        public void 模板比图大时说明写清而不抛异常()
        {
            using var scene = SceneImage();
            using var big = new Mat(300, 400, MatType.CV_8UC3, Scalar.All(200));  // 比 240x180 还大

            var task = new FeatureMatchTask { TemplateMat = big };
            var outImg = task.Execute(scene, new[] { 800, 6, 0, 70 });

            Assert.NotNull(outImg);
            Assert.False(task.Found);
            Assert.Contains("大于图像", task.LastSummary);
        }

        [Fact]
        public void 纹理足够时仍走特征点法且判定项带最小匹配数公差()
        {
            // 有真实结构的纹理：白底上大小/角度各异的深色椭圆（随机噪声对 ORB 是坏样本 ——
            // 高频纹理的描述子彼此相似，ratio test 会把它们判成互相歧义）
            var rnd = new Random(5);
            using var scene = new Mat(240, 320, MatType.CV_8UC1, Scalar.All(240));
            for (int i = 0; i < 18; i++)
            {
                int cx = rnd.Next(30, 290), cy = rnd.Next(30, 210);
                int ax = rnd.Next(6, 22), ay = rnd.Next(5, 16);
                double ang = rnd.Next(0, 180);
                Cv2.Ellipse(scene, new Point(cx, cy), new Size(ax, ay), ang, 0, 360,
                    new Scalar(rnd.Next(20, 90)), -1, LineTypes.AntiAlias);
            }

            using var tpl = new Mat(scene, new Rect(80, 60, 64, 64)).Clone();

            var task = new FeatureMatchTask { TemplateMat = tpl };
            task.Execute(scene, new[] { 800, 8, 0, 70 });

            Assert.False(task.UsedFallback,
                $"走了兜底：模板点 {task.TplKeyPoints} / 源点 {task.SrcKeyPoints} / 匹配 {task.GoodMatches} / 说明 {task.LastSummary}");
            Assert.True(task.FeatureAttempted);
            Assert.True(task.TplKeyPoints > 0);

            var items = task.LastResultItems;
            var pairs = items.First(i => i.Name == "匹配对数");
            Assert.StartsWith("≤", pairs.LimitText);          // 公差列直接显示最小匹配数
            Assert.Equal(task.GoodMatches.ToString(), pairs.Value);

            var verdict = items.FirstOrDefault(i => i.State != ResultState.Info);
            Assert.NotNull(verdict);
            Assert.Equal(task.Found ? ResultState.Ok : ResultState.Ng, verdict!.State);
        }
    }
}
