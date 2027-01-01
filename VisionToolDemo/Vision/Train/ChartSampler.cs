using System;
using System.Collections.Generic;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 训练曲线（损失/准确率）的抽样：把 N 个点压到最多 maxPoints 个。
    ///
    /// 为什么需要：曲线是每轮全量重画的（Canvas.Children.Clear + 新 Polyline），
    /// 点数 = 轮数。跑 5000 轮时后面每轮都要串 5000 个点，总共是 O(轮数²) 的几何量，
    /// 越训越卡；而屏幕宽度只有几百像素，一个像素塞十几个点本来也看不出来。
    ///
    /// 抽样规则刻意简单：等间隔取点 + **一定保留最后一个点**
    /// （末值是"当前 loss/acc"的读数来源，丢了它刻度和曲线就对不上）。
    /// </summary>
    public static class ChartSampler
    {
        /// <summary>曲线的默认点数上限（窗口宽度一般 400~800 像素，再密也看不出来）</summary>
        public const int DefaultMaxPoints = 600;

        /// <summary>取样的下标序列：递增、首个是 0、末尾一定是 count-1。</summary>
        public static IEnumerable<int> Indices(int count, int maxPoints = DefaultMaxPoints)
        {
            if (count <= 0) yield break;
            if (maxPoints < 2) maxPoints = 2;

            if (count <= maxPoints)
            {
                for (int i = 0; i < count; i++) yield return i;
                yield break;
            }

            int stride = (int)Math.Ceiling((count - 1) / (double)(maxPoints - 1));
            int last = -1;
            for (int i = 0; i < count; i += stride)
            {
                yield return i;
                last = i;
            }
            if (last != count - 1) yield return count - 1;
        }
    }
}
