using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 参数提示文案质量守护。
    ///
    /// 现场是照 ToolTip 理解参数的，所以提示必须满足三条硬线：
    ///   1) 每条参数都有提示，不能是空白；
    ///   2) 提示不能是"取值范围 x~y，默认 z；先按默认值跑通，再按实测结果微调。"这类无信息量的模板句
    ///      （等于没写提示，还会让现场以为参数无关紧要）；
    ///   3) 同一个算子内两条参数的提示不能一模一样——那几乎都是复制粘贴错配，
    ///      例如"特征点数"写成"0=面积质心，1=拟合圆圆心"。
    ///
    /// GDT 系列的「极性 0亮1暗」有意共用基类常量 GdtTaskBase.PolarityTip，跨算子共用不算重复。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class ParamTipQualityTests
    {
        private static IEnumerable<IVisionTask> AllTasks()
            => typeof(IVisionTask).Assembly.GetTypes()
                .Where(t => t.IsClass && !t.IsAbstract && typeof(IVisionTask).IsAssignableFrom(t))
                .Where(t => t.GetConstructor(Type.EmptyTypes) != null)
                .Select(t => (IVisionTask)Activator.CreateInstance(t))
                .Where(t => t != null && !string.IsNullOrWhiteSpace(t.TaskName))
                .OrderBy(t => t.TaskName, StringComparer.Ordinal);

        [Fact]
        public void 全部算子参数都要有提示且不能是模板填充句()
        {
            var bad = new List<string>();
            foreach (var task in AllTasks())
            {
                var ps = task.ParamDescriptions;
                if (ps == null) continue;
                foreach (var p in ps)
                {
                    if (p == null) continue;
                    if (string.IsNullOrWhiteSpace(p.Tip))
                        bad.Add($"{task.TaskName} / {p.ParamName}：没有提示");
                    else if (p.Tip.Contains("先按默认值跑通"))
                        bad.Add($"{task.TaskName} / {p.ParamName}：仍是模板填充句");
                }
            }
            Assert.True(bad.Count == 0, "参数提示不合格：\n" + string.Join("\n", bad));
        }

        [Fact]
        public void 同一算子内不得出现完全相同的参数提示()
        {
            var dup = new List<string>();
            foreach (var task in AllTasks())
            {
                var ps = task.ParamDescriptions;
                if (ps == null || ps.Length < 2) continue;
                var seen = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var p in ps)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Tip)) continue;
                    if (seen.TryGetValue(p.Tip, out string first))
                        dup.Add($"{task.TaskName}：「{first}」与「{p.ParamName}」提示完全相同 → {p.Tip}");
                    else
                        seen[p.Tip] = p.ParamName;
                }
            }
            Assert.True(dup.Count == 0, "参数提示疑似复制粘贴错配：\n" + string.Join("\n", dup));
        }

        [Fact]
        public void 仿射配准的提示不再引用圆拟合语义()
        {
            var task = VisionTaskRegistry.GetTask("仿射配准");
            Assert.NotNull(task);
            var ps = task.ParamDescriptions;
            // 曾经"模式"和"特征点数"共用"0=面积质心，1=拟合圆圆心，2=最小外接圆圆心"，与配准无关
            foreach (var p in ps)
                Assert.False(p.Tip != null && p.Tip.Contains("面积质心"),
                    $"仿射配准 / {p.ParamName} 的提示仍在引用圆拟合语义：{p.Tip}");

            var featureCount = ps.FirstOrDefault(p => p.ParamName.StartsWith("特征点数"));
            Assert.NotNull(featureCount);
            Assert.Contains("特征点", featureCount.Tip);
        }
    }
}
