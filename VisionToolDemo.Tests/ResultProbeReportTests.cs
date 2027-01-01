using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 诊断用：把"反射兜底"实际会显示成什么样导出来看。
    /// 目的不是断言某个具体文案，而是量出中文标签的真实覆盖率 ——
    /// 词典漏词就会退化成英文原名，这个数字比"我觉得翻了"可靠。
    /// </summary>
    public class ResultProbeReportTests
    {
        [Fact]
        public void 导出反射兜底的实际显示行()
        {
            var asm = typeof(IVisionTask).Assembly;
            var types = asm.GetTypes()
                .Where(t => typeof(IVisionTask).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface)
                .OrderBy(t => t.Name);

            using var dummy = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(0));

            var lines = new List<string>();
            int opCount = 0, rowTotal = 0, rowCn = 0;

            foreach (var t in types)
            {
                IVisionTask task;
                try { task = (IVisionTask)Activator.CreateInstance(t); } catch { continue; }

                List<ResultItem> items;
                try { items = OperatorChain.CollectResults(task, dummy, dummy); } catch { continue; }

                // 只看反射那一路（过滤掉输出/摘要兜底与手写结构化）
                var probed = items?.Where(i => i.Name != "输出" && i.Name != "摘要").ToList();
                if (probed == null || probed.Count == 0) continue;
                if (task is IStructuredResult sr && (sr.LastResultItems?.Count ?? 0) > 0) continue;

                opCount++;
                foreach (var it in probed)
                {
                    rowTotal++;
                    bool cn = it.Name.Any(ch => ch >= 0x4E00 && ch <= 0x9FFF);
                    if (cn) rowCn++;
                }
                lines.Add(t.Name + " → " + string.Join(" | ", probed.Select(i => i.Name + "=" + i.Value + i.Unit)));
            }

            lines.Insert(0, string.Format("反射路算子 {0} 个；行数 {1}；其中中文标签 {2}（{3:F0}%）",
                opCount, rowTotal, rowCn, rowTotal > 0 ? rowCn * 100.0 / rowTotal : 0));

            System.IO.File.WriteAllLines(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vt-probe-rows.txt"), lines);

            Assert.True(opCount > 20, "反射路径覆盖的算子太少：" + opCount);

            // 中文标签覆盖率必须守住：词典缺词不会报错，只会悄悄退化成英文原名，
            // 面板上就是一片看不懂的字段名。实测 90% 是补齐后可以达到的水平，
            // 门槛设 85% —— 再掉下去说明有人加了新算子但命名出了词典范围，该补词了。
            double cover = rowTotal > 0 ? rowCn / (double)rowTotal : 0;
            Assert.True(cover >= 0.85,
                $"中文标签覆盖率降到 {cover:P0}（{rowCn}/{rowTotal}），检查是否漏了字段名词典");
        }
    }
}
