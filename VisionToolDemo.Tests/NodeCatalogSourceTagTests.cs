using System.Linq;
using Xunit;
using VisionToolDemo.Wpf;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 节点库/算子总览里的"卡片副标题必须标明来源"。
    ///
    /// 背景：实机巡检时「模板匹配」在同一个分类下出现两次（自动化节点 + 视觉算子），
    /// 两张卡片的副标题都不说明自己是哪一种，用户点进详情才知道 —— 选错了加进链里才发现。
    /// 这里把"副标题带来源前缀"钉成契约，以后新增节点/算子也不会再混。
    /// </summary>
    public class NodeCatalogSourceTagTests
    {
        [Fact]
        public void 节点卡副标题以节点开头_算子卡以算子开头()
        {
            var all = NodeCatalog.All;
            Assert.NotEmpty(all);

            foreach (var item in all.Where(i => i.Kind.HasValue))
                Assert.StartsWith("节点 · ", item.Sub);

            foreach (var item in all.Where(i => !string.IsNullOrEmpty(i.OpName)))
                Assert.StartsWith("算子 · ", item.Sub);

            // 两类都不会是空标题（卡片渲染不出名字等于看不到条目）
            Assert.All(all, i => Assert.False(string.IsNullOrWhiteSpace(i.Title)));
        }

        [Fact]
        public void 同名条目靠副标题就能分清是节点还是算子()
        {
            var all = NodeCatalog.All;
            var groups = all.GroupBy(i => i.Title).Where(g => g.Count() > 1).ToList();
            Assert.NotEmpty(groups);   // 至少有「模板匹配」这类同名条目

            foreach (var g in groups)
            {
                // 同一个名字下：节点与算子各自的来源标记必须都在
                var tags = g.Select(i => i.Kind.HasValue ? "节点" : "算子").Distinct().ToList();
                if (tags.Count < 2) continue;   // 同名但同类型（少见）：不需要区分
                Assert.Contains(g, i => i.Sub.StartsWith("节点 · "));
                Assert.Contains(g, i => i.Sub.StartsWith("算子 · "));
            }
        }
    }
}
