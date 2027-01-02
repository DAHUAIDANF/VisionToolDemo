using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 模板/参考图三件套的一致性契约：NeedsTemplate（界面显示模板槽）、
    /// TemplateRequired（缺模板要拦运行）、ApplyTemplate（模板能真正注入算子）。
    ///
    /// 为什么单独测：定位算子（LocateTask）曾经只在执行时自己报"还没有模板图"，
    /// 而三张表里都没有它 —— 界面既不显示「导入模板图…」，注入也不生效，
    /// 现场看到的就是"要我设模板，但界面上根本没这个入口"。这类漏登记必须由测试兜住。
    /// </summary>
    public class AutomationSupportTemplateTests
    {
        private static Mat MakeTemplate() => new Mat(8, 8, MatType.CV_8UC1, Scalar.All(64));

        [Fact(DisplayName = "定位算子：界面要显示模板槽、缺模板要拦、模板要能注入、结果要能取到目标")]
        public void LocateTask_IsCoveredByAllThreeTables()
        {
            var task = new LocateTask();
            Assert.True(AutomationSupport.NeedsTemplate(task), "定位算子必须显示模板槽（否则界面上没有导入入口）");
            Assert.True(AutomationSupport.TemplateRequired(task), "定位算子缺模板不能正确运行，必须拦");

            using Mat tpl = MakeTemplate();
            Assert.True(AutomationSupport.ApplyTemplate(task, tpl), "定位算子要模板却注入不进去");
            Assert.NotNull(task.TemplateMat);
            Assert.False(task.TemplateMat.Empty());

            // 下游「目标来源=上次检测」也要能取到它（没跑过时 Found=false，但接口要认得这个算子）
            Assert.True(AutomationSupport.TryGetTarget(task, out bool found, out _, out _, out _, out _));
            Assert.False(found);
        }

        [Fact(DisplayName = "全量算子：凡界面显示模板槽的，模板都必须能注入（防再次漏登记）")]
        public void EveryTemplateConsumer_CanReceiveTemplate()
        {
            var broken = new List<string>();
            foreach (string name in VisionTaskRegistry.GetVisionToolNames())
            {
                IVisionTask task = VisionTaskRegistry.GetTask(name);
                if (task == null || !AutomationSupport.NeedsTemplate(task)) continue;
                using Mat tpl = MakeTemplate();
                try
                {
                    if (!AutomationSupport.ApplyTemplate(task, tpl)) broken.Add(task.TaskName);
                }
                catch (Exception ex)
                {
                    broken.Add(task.TaskName + "（注入抛异常：" + ex.Message + "）");
                }
            }
            Assert.True(broken.Count == 0, "这些算子界面会显示模板槽，但 ApplyTemplate 不认：" + string.Join("、", broken));
        }

        [Fact(DisplayName = "全量算子：要求模板的算子必须也在显示模板槽的集合里（不能只报错不给入口）")]
        public void EveryRequiredTemplate_ShowsTemplateSlot()
        {
            var missing = new List<string>();
            foreach (string name in VisionTaskRegistry.GetVisionToolNames())
            {
                IVisionTask task = VisionTaskRegistry.GetTask(name);
                if (task == null || !AutomationSupport.TemplateRequired(task)) continue;
                if (!AutomationSupport.NeedsTemplate(task)) missing.Add(task.TaskName);
            }
            Assert.True(missing.Count == 0, "这些算子缺模板会报错，但界面不给模板入口：" + string.Join("、", missing));
        }

        [Fact(DisplayName = "定位算子缺模板时：结果项给出「定位分数 —」，提示里点名真实按钮")]
        public void LocateTask_WithoutTemplate_ExplainsWhereToSetIt()
        {
            var task = new LocateTask();
            using var img = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(128));
            using Mat _ = task.Execute(img, task.ParamDescriptions.Select(p => p.DefaultValue).ToArray());

            Assert.Contains("导入模板图", task.LastSummary);
            Assert.Contains("用图上选区当模板", task.LastSummary);
            Assert.Equal("—", task.LastResultItems.First().Value);
        }
    }
}
