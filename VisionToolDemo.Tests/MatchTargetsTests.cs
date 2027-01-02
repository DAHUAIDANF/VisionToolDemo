using System.Collections.Generic;
using OpenCvSharp;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 多目标逐个输出（A 类补强第二项）的契约。
    ///
    /// 阵列件现场要的是"第 2 行第 3 个件中心在哪、分数多少"，不是"命中了 6 个"。
    /// 这组用例钉住：去重后分数不丢、行按 Y 聚、列按 X 排、行列号在任何分辨率下指向同一个物理位置。
    /// </summary>
    public class MatchTargetsTests
    {
        private static List<(float Score, Rect R)> Grid(int rows, int cols, int w, int h, int gap, float score = 0.9f)
        {
            var list = new List<(float Score, Rect R)>();
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    list.Add((score, new Rect(c * (w + gap), r * (h + gap), w, h)));
            return list;
        }

        [Fact]
        public void BuildTargets_AssignsRowsAndColumnsInReadingOrder()
        {
            var kept = Grid(3, 4, 40, 30, 10);
            // 打乱顺序：结果必须一样（现场命中顺序本来就随机）
            var shuffled = new List<(float Score, Rect R)>
            {
                kept[10], kept[0], kept[7], kept[3], kept[11], kept[5], kept[1], kept[9], kept[2], kept[6], kept[8], kept[4],
            };
            var targets = MatchCore.BuildTargets(shuffled);

            Assert.Equal(12, targets.Count);
            Assert.Equal(1, targets[0].Row);
            Assert.Equal(1, targets[0].Col);
            Assert.Equal(1, targets[0].Index);
            Assert.Equal(3, targets[11].Row);
            Assert.Equal(4, targets[11].Col);
            // 第 2 行第 3 列 = 原点 + (2 列, 1 行)。3 行 4 列按行优先排下来，
            // 第 2 行第 3 列是第 6 个元素之后的 targets[6]（index 5 是第 2 行第 2 列）
            var t = targets[6];
            Assert.Equal(2, t.Row);
            Assert.Equal(3, t.Col);
            Assert.Equal(2 * 50 + 20, t.CenterX);
            Assert.Equal(1 * 40 + 15, t.CenterY);
        }

        [Fact]
        public void BuildTargets_KeepsScoreAndCenter()
        {
            var kept = new List<(float Score, Rect R)> { (0.81f, new Rect(100, 50, 40, 30)) };
            var targets = MatchCore.BuildTargets(kept);
            Assert.Single(targets);
            Assert.Equal(81.0, targets[0].ScorePct, 3);
            Assert.Equal(120.0, targets[0].CenterX, 3);
            Assert.Equal(65.0, targets[0].CenterY, 3);
        }

        [Fact]
        public void BuildTargets_TwoRowsWithSmallGap_DoNotMerge()
        {
            // 两行紧挨着（行距只有半行高）：不能被并成一行，否则"第几行"就错了
            var kept = new List<(float Score, Rect R)>
            {
                (0.9f, new Rect(0, 0, 60, 40)),
                (0.9f, new Rect(0, 60, 60, 40)),
            };
            var targets = MatchCore.BuildTargets(kept);
            Assert.Equal(2, targets.Count);
            Assert.Equal(1, targets[0].Row);
            Assert.Equal(2, targets[1].Row);
            Assert.Equal(1, targets[0].Col);
            Assert.Equal(1, targets[1].Col);
        }

        [Fact]
        public void SuppressOverlapsWithScore_KeepsHigherScoreOfOverlaps()
        {
            // 同一个目标被报了两次（阈值低时常见）：留高分那个，且分数不能丢
            var hits = new List<(float Score, Rect R)>
            {
                (0.70f, new Rect(0, 0, 40, 40)),
                (0.95f, new Rect(4, 3, 40, 40)),
            };
            var kept = MatchCore.SuppressOverlapsWithScore(hits, 20);
            Assert.Single(kept);
            Assert.Equal(0.95f, kept[0].Score, 3);
        }

        [Fact]
        public void SuppressOverlaps_OldApi_ReturnsSameRects()
        {
            // 老接口（只回框）必须与新接口同口径，否则两个算子报的目标个数会不一致
            var hits = Grid(2, 3, 30, 30, 20);
            var withScore = MatchCore.SuppressOverlapsWithScore(hits, 20);
            var rects = MatchCore.SuppressOverlaps(hits, 20);
            Assert.Equal(withScore.Count, rects.Count);
            for (int i = 0; i < rects.Count; i++) Assert.Equal(withScore[i].R, rects[i]);
        }

        [Fact]
        public void BuildTargets_Empty_ReturnsEmpty()
        {
            Assert.Empty(MatchCore.BuildTargets(null));
            Assert.Empty(MatchCore.BuildTargets(new List<(float Score, Rect R)>()));
        }
    }
}
