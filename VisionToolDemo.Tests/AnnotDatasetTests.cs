using System;
using System.IO;
using VisionToolDemo.Vision.Train;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 标注数据集（AnnotDataset / AnnotBox）的契约：
    /// 标注.json 的读写兼容历史格式（vision-annotations-v1）、按图过滤、标签池去重、
    /// 覆盖前留 .bak、损坏文件按空态处理（不抛异常、不阻断标注页）。
    ///
    /// 这些是训练页从 code-behind 抽数据层之后唯一能在无 UI 环境里验证的部分；
    /// 画布交互（拖框/命中/坐标换算）只能编译期校验，必须如实说明。
    /// </summary>
    public class AnnotDatasetTests : IDisposable
    {
        private readonly string _dir;

        public AnnotDatasetTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "vtd-annot-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private string AnnotPath => Path.Combine(_dir, AnnotDataset.FileName);

        [Fact]
        public void 空目录加载不报错且条目为零()
        {
            var ds = new AnnotDataset();
            Assert.Null(ds.Load(_dir));
            Assert.Equal(0, ds.Count);
            Assert.Empty(ds.Items);
        }

        [Fact]
        public void 保存后能原样读回_字段与标签池一致()
        {
            var ds = new AnnotDataset();
            ds.Add(new AnnotBox("a.jpg", 10, 20, 30, 40, "张三"));
            ds.Add(new AnnotBox("a.jpg", 1, 2, 5, 6, "李四"));
            ds.Add(new AnnotBox("b.jpg", 7, 8, 9, 10, "张三"));
            Assert.Null(ds.Save(_dir));
            Assert.True(File.Exists(AnnotPath));

            var back = new AnnotDataset();
            Assert.Null(back.Load(_dir));
            Assert.Equal(3, back.Count);
            Assert.Equal(new[] { "张三", "李四" }, back.LabelPool);   // 去重且保序

            var a = back.ForImage("a.jpg");
            Assert.Equal(2, a.Count);
            Assert.Equal(10, a[0].X);
            Assert.Equal(20, a[0].Y);
            Assert.Equal(30, a[0].W);
            Assert.Equal(40, a[0].H);
            Assert.Equal("张三", a[0].Label);
            Assert.Single(back.ForImage("b.jpg"));
        }

        [Fact]
        public void 按图过滤与存在性判断()
        {
            var ds = new AnnotDataset();
            ds.Add(new AnnotBox("a.jpg", 0, 0, 10, 10, "x"));
            Assert.True(ds.HasAnyForImage("a.jpg"));
            Assert.False(ds.HasAnyForImage("b.jpg"));
            Assert.Empty(ds.ForImage("b.jpg"));
        }

        [Fact]
        public void 删除与清空()
        {
            var ds = new AnnotDataset();
            var box = new AnnotBox("a.jpg", 0, 0, 10, 10, "x");
            ds.Add(box);
            ds.Add(new AnnotBox("a.jpg", 1, 1, 4, 4, "y"));
            Assert.True(ds.Remove(box));
            Assert.Equal(1, ds.Count);
            ds.Clear();
            Assert.Equal(0, ds.Count);
            Assert.NotEmpty(ds.LabelPool);   // 标签池不随条目清空（历史标签还有用）
        }

        [Fact]
        public void 空标签不入池()
        {
            var ds = new AnnotDataset();
            ds.Add(new AnnotBox("a.jpg", 0, 0, 10, 10, ""));
            ds.Add(new AnnotBox("a.jpg", 0, 0, 10, 10, "  "));
            Assert.Empty(ds.LabelPool);
            ds.AddLabel(null);
            ds.AddLabel("  ");
            ds.AddLabel("良品");
            ds.AddLabel("良品");
            Assert.Equal(new[] { "良品" }, ds.LabelPool);
        }

        [Fact]
        public void 覆盖保存留_bak()
        {
            var ds = new AnnotDataset();
            ds.Add(new AnnotBox("a.jpg", 0, 0, 10, 10, "x"));
            Assert.Null(ds.Save(_dir));
            ds.Add(new AnnotBox("a.jpg", 5, 5, 10, 10, "y"));
            Assert.Null(ds.Save(_dir));
            Assert.True(File.Exists(AnnotPath + ".bak"), "覆盖前必须留 .bak，标注不能一份不留");
        }

        [Fact]
        public void 损坏的标注文件按空态处理并返回原因()
        {
            File.WriteAllText(AnnotPath, "{ this is not json ");
            var ds = new AnnotDataset();
            string err = ds.Load(_dir);
            Assert.NotNull(err);
            Assert.Contains("解析失败", err);
            Assert.Equal(0, ds.Count);   // 空态：用户还能重新标，不会因为坏文件打不开页面
        }

        [Fact]
        public void 无items字段的文件按空态处理不报错()
        {
            File.WriteAllText(AnnotPath, "{\"format\":\"vision-annotations-v1\"}");
            var ds = new AnnotDataset();
            Assert.Null(ds.Load(_dir));
            Assert.Equal(0, ds.Count);
        }

        [Fact]
        public void 尺寸为零的条目被忽略()
        {
            File.WriteAllText(AnnotPath,
                "{\"format\":\"vision-annotations-v1\",\"items\":[" +
                "{\"image\":\"a.jpg\",\"x\":1,\"y\":2,\"w\":0,\"h\":5,\"label\":\"x\"}," +
                "{\"image\":\"a.jpg\",\"x\":1,\"y\":2,\"w\":5,\"h\":5,\"label\":\"y\"}]}");
            var ds = new AnnotDataset();
            Assert.Null(ds.Load(_dir));
            Assert.Equal(1, ds.Count);
            Assert.Equal("y", ds.Items[0].Label);
        }

        [Fact]
        public void 保存到空目录返回错误描述()
        {
            var ds = new AnnotDataset();
            ds.Add(new AnnotBox("a.jpg", 0, 0, 10, 10, "x"));
            string err = ds.Save("");
            Assert.NotNull(err);
            Assert.Contains("目录", err);
        }

        [Fact]
        public void 框的文本与原界面列表一致()
        {
            var box = new AnnotBox("a.jpg", 12, 34, 56, 78, "划痕");
            Assert.Equal("划痕  (12,34 56x78)", box.ToString());
        }

        [Fact]
        public void SetRect改坐标不动图片与标签()
        {
            var box = new AnnotBox("a.jpg", 1, 2, 3, 4, "良品");
            box.SetRect(10, 20, 30, 40);
            Assert.Equal("a.jpg", box.Image);
            Assert.Equal("良品", box.Label);
            Assert.Equal(10, box.X);
            Assert.Equal(20, box.Y);
            Assert.Equal(30, box.W);
            Assert.Equal(40, box.H);
        }
    }
}
