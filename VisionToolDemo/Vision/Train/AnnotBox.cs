using System.Collections.Generic;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 一条标注框（像素坐标 + 标签 + 所属图片文件名）。
    ///
    /// 原来是 TrainPage 里的私有 record，View 与 ViewModel 都要用（ViewModel 存数据、
    /// View 做命中测试与绘制），所以单独成一个公开数据模型；坐标始终是**原图像素**，
    /// 显示坐标的换算属于 View。
    /// </summary>
    public sealed class AnnotBox
    {
        public AnnotBox(string image, int x, int y, int w, int h, string label)
        {
            Image = image ?? "";
            X = x;
            Y = y;
            W = w;
            H = h;
            Label = label ?? "";
        }

        /// <summary>图片文件名（相对训练集目录，不含路径）</summary>
        public string Image { get; }

        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }

        /// <summary>标签名（姓名 / NG 类型）</summary>
        public string Label { get; }

        public void SetRect(int x, int y, int w, int h)
        {
            X = x;
            Y = y;
            W = w;
            H = h;
        }

        /// <summary>列表显示文本（与原实现完全一致：标签 (x,y wxh)）</summary>
        public override string ToString() => $"{Label}  ({X},{Y} {W}x{H})";
    }
}
