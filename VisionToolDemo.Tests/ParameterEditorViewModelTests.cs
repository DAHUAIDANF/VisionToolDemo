using System;
using System.Collections.Generic;
using System.Linq;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using VisionToolDemo.Wpf.ViewModels;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>假写回通道：只记录调用，不起真链。</summary>
    internal sealed class FakeEditHost : IParamEditHost
    {
        public int SetValueCalls;
        public int SetTextCalls;
        public int SetValuesCalls;
        public int SyncCalls;
        public int LastIndex = -1;
        public int LastValue;
        public string LastText;
        public int[] LastArray;

        public void SetStepValue(PipelineViewModel.ChainStep step, int index, int value)
        {
            SetValueCalls++; LastIndex = index; LastValue = value;
            if (step?.Values != null && index >= 0 && index < step.Values.Length) step.Values[index] = value;
        }

        public void SetStepText(PipelineViewModel.ChainStep step, IVisionTask task, int index, string text)
        {
            SetTextCalls++; LastIndex = index; LastText = text;
            if (step != null)
            {
                int n = task?.ParamDescriptions?.Length ?? 0;
                if (step.Texts == null || step.Texts.Length != n) step.Texts = new string[n];
                if (index >= 0 && index < step.Texts.Length) step.Texts[index] = text;
            }
            else if (task is VisionToolDemo.Vision.Automation.IStringParamTask sp) sp.NodeText = text;
        }

        public void SetStepValues(PipelineViewModel.ChainStep step, int[] values)
        {
            SetValuesCalls++; LastArray = values;
            if (step != null) step.Values = values;
        }

        public void SyncBrowserValues(int[] values)
        {
            SyncCalls++; LastArray = values;
        }

        // ---------- 参数绑定：假宿主不模拟链路，只保证接口可用 + 记录写回 ----------

        public bool BindAllowed = true;                       // true = 这一步结构上能接上游
        public readonly List<ChainBinding> Bindings = new();  // 假链的绑定表（槽位 → 绑定）

        public bool CanBindStep(PipelineViewModel.ChainStep step) => BindAllowed && step != null;

        public List<(int Step, string Key)> BindingCandidatesOf(PipelineViewModel.ChainStep step)
            => step == null ? new List<(int, string)>() : new List<(int, string)> { (0, "中心X") };

        public string BindingTextOf(PipelineViewModel.ChainStep step, int index)
        {
            var b = BindingOf(step, index);
            return b == null ? "" : "⇦ 第" + (b.SourceStep + 1) + "步·" + b.Key;
        }

        public ChainBinding BindingOf(PipelineViewModel.ChainStep step, int index)
            => Bindings.FirstOrDefault(b => b.Param == index);

        public string SetBinding(PipelineViewModel.ChainStep step, int index, int sourceStep, string key)
        {
            if (step == null) return "没有链步";
            Bindings.RemoveAll(b => b.Param == index);
            Bindings.Add(new ChainBinding { Param = index, SourceStep = sourceStep, Key = key });
            return null;
        }

        public string SetBindingScale(PipelineViewModel.ChainStep step, int index, double scale, double offset)
        {
            var b = BindingOf(step, index);
            if (b == null) return "这个参数还没接上游";
            b.Scale = scale; b.Offset = offset;
            return null;
        }

        public bool ClearBinding(PipelineViewModel.ChainStep step, int index)
            => Bindings.RemoveAll(b => b.Param == index) > 0;
    }

    public class ParameterEditorViewModelTests
    {
        [Fact(DisplayName = "参数面板：载入真实算子的参数行，行数与参数表一致、槽位顺序不变")]
        public void Load_RealTask_RowsMatchDescriptions()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new DirtDeadPixelTask();
            var step = new PipelineViewModel.ChainStep { Task = task, OpName = "脏污坏点检测" };

            var rows = vm.Load(task, new[] { 0, 9, 25, 2, 5000, 0, 0, 0, 0, 0 }, step);

            Assert.Equal(task.ParamDescriptions.Length, rows.Count);
            Assert.Equal(task.ParamDescriptions.Length, vm.Values.Length);
            for (int i = 0; i < rows.Count; i++)
            {
                Assert.Equal(i, rows[i].Index);
                Assert.Equal(task.ParamDescriptions[i].ParamName, rows[i].Name);
                Assert.False(rows[i].IsVirtualRoi);
            }
            Assert.Equal("检测", rows[0].Group);   // 参数表里显式写了 Group="检测"，优先于 ParamGroups 的前缀规则（前缀规则给的是"检测范围"）
        }

        [Fact(DisplayName = "参数面板：越界输入与偶数核在面板侧就被夹取/取奇，与执行路径同源")]
        public void SetNumber_ClampsAndForcesOdd()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new DirtDeadPixelTask();
            var step = new PipelineViewModel.ChainStep { Task = task };
            var rows = vm.Load(task, new[] { 0, 9, 25, 2, 5000, 0, 0, 0, 0, 0 }, step);

            // 槽位按参数表定位：硬编码下标一换算子就假失败（这里踩过一次）
            int kernelIndex = Array.FindIndex(task.ParamDescriptions, x => x.ForceOdd);
            Assert.True(kernelIndex >= 0, "脏污坏点检测应有 ForceOdd 的形态学核参数");
            var kernelRow = rows.First(x => x.Index == kernelIndex);
            Assert.Equal(11, vm.SetNumber(kernelRow, 10));     // 偶数 → 取奇
            Assert.Equal(51, vm.SetNumber(kernelRow, 999));    // 超上限 → 夹到上限（上限 51 是奇数）
            Assert.Equal(3, vm.SetNumber(kernelRow, -8));      // 低于下限 → 夹到下限（3 是奇数）
            Assert.Equal(3, host.SetValueCalls);               // 10→11、999→51、-8→3 各写一次

            int areaIndex = Array.FindIndex(task.ParamDescriptions, x => x.ParamName.StartsWith("面积占比"));
            Assert.True(areaIndex >= 0, "脏污坏点检测应有面积占比上限参数");
            var areaRow = rows.First(x => x.Index == areaIndex);
            Assert.Equal(100000, vm.SetNumber(areaRow, 999999));   // 超上限夹住
            Assert.True(vm.Values.Length > areaIndex, "面板值数组必须覆盖全部参数槽位");   // 先保证不越界
            Assert.Equal(100000, vm.Values[areaIndex]);            // 面板自己的数组
            Assert.Equal(100000, host.LastValue);                  // 真正写回链步的也是夹取后的值
        }

        [Fact(DisplayName = "参数面板：短数组载入时补齐并写回，面板编到的位就是执行读的位")]
        public void Load_ShortValues_PaddedAndWrittenBack()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new DirtDeadPixelTask();
            var step = new PipelineViewModel.ChainStep { Task = task };

            var rows = vm.Load(task, new[] { 0, 9 }, step);      // 老配方只有 2 项

            Assert.Equal(task.ParamDescriptions.Length, vm.Values.Length);
            Assert.Equal(1, host.SetValuesCalls);
            Assert.Same(vm.Values, step.Values);
            Assert.Equal(25, vm.Values[2]);                       // 对比度门限默认值
            Assert.Equal(9, vm.Values[1]);
        }

        [Fact(DisplayName = "参数面板：包装型 ROI 算子虚拟追加 5 行，归入 ROI 区域组且槽位在末尾")]
        public void Load_WrappedRoi_AppendsFiveRows()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new BilateralFilterTask();                 // SupportRoi，参数表里没有 ROI
            var step = new PipelineViewModel.ChainStep { Task = task };

            var rows = vm.Load(task, null, step);
            int defsCount = task.ParamDescriptions.Length;

            Assert.Equal(defsCount + 5, rows.Count);
            Assert.Equal(defsCount + 5, vm.Values.Length);
            Assert.Equal(1, host.SetValuesCalls);                 // 空数组补齐后写回

            for (int k = 0; k < 5; k++)
            {
                Assert.True(rows[defsCount + k].IsVirtualRoi);
                Assert.Equal(defsCount + k, rows[defsCount + k].Index);
                Assert.Equal("ROI 区域", rows[defsCount + k].Group);
            }
            Assert.StartsWith("启用区域", rows[defsCount].Name);
        }

        [Fact(DisplayName = "参数面板：第 1 步没有上游、文本行接不了数字，都不显示「接上游」按钮")]
        public void Bind_HiddenWhenNoUpstream()
        {
            var host = new FakeEditHost { BindAllowed = false };
            var vm = new ParameterEditorViewModel(host);
            var task = new DirtDeadPixelTask();
            var step = new PipelineViewModel.ChainStep { Task = task, OpName = "脏污坏点检测" };

            var rows = vm.Load(task, new[] { 0, 9, 25, 2, 5000, 0, 0, 0, 0, 0 }, step);

            Assert.All(rows, r => Assert.False(r.CanBind));

            // 浏览器预览模式（没有链步）同样不显示
            host.BindAllowed = true;
            var browserRows = vm.Load(task, new[] { 0, 9, 25, 2, 5000, 0, 0, 0, 0, 0 }, null);
            Assert.All(browserRows, r => Assert.False(r.CanBind));
        }

        [Fact(DisplayName = "参数面板：绑定后显示来源、换算改动写回宿主、取消后恢复手填")]
        public void Bind_ShowsSourceAndWritesScale()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new DirtDeadPixelTask();
            var step = new PipelineViewModel.ChainStep { Task = task, OpName = "脏污坏点检测" };

            var rows = vm.Load(task, new[] { 0, 9, 25, 2, 5000, 0, 0, 0, 0, 0 }, step);
            var row = rows[1];
            Assert.True(row.CanBind);
            Assert.False(row.IsBound);

            Assert.Null(vm.Bind(row, 0, "中心X"));
            row.RefreshBinding();

            Assert.True(row.IsBound);
            Assert.Contains("中心X", row.BindingText);
            Assert.Equal("1", row.ScaleText);

            row.ScaleText = "0.5";
            Assert.Equal(0.5, host.Bindings[0].Scale, 6);

            Assert.True(vm.Unbind(row));
            row.RefreshBinding();
            Assert.False(row.IsBound);
            Assert.Equal("", row.BindingText);
        }

        [Fact(DisplayName = "参数面板：换算输入非法时保留原值，不把 NaN 写进链文件")]
        public void Bind_InvalidScaleKeepsOld()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new DirtDeadPixelTask();
            var step = new PipelineViewModel.ChainStep { Task = task, OpName = "脏污坏点检测" };
            var rows = vm.Load(task, new[] { 0, 9, 25, 2, 5000, 0, 0, 0, 0, 0 }, step);
            var row = rows[1];
            vm.Bind(row, 0, "中心X");

            Assert.Contains("不是有效数字", vm.SetScaleOf(row, "abc", null));
            Assert.Equal(1.0, host.Bindings[0].Scale, 6);        // 原值没动
            Assert.Contains("不是有效数字", vm.SetScaleOf(row, null, "x"));
            Assert.Equal(0.0, host.Bindings[0].Offset, 6);
        }

        [Fact(DisplayName = "参数面板：浏览器模式（无链步）时补位数组交回 VM，面板与预览共享同一份")]
        public void Load_BrowserMode_SyncsValues()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new BilateralFilterTask();

            vm.Load(task, Array.Empty<int>(), null);

            Assert.Equal(1, host.SyncCalls);
            Assert.Equal(0, host.SetValuesCalls);
            Assert.Same(vm.Values, host.LastArray);
        }

        [Fact(DisplayName = "参数面板：文本槽位从链步/算子/默认文本三处按优先级取初值，写入走 Texts")]
        public void TextSlot_ReadAndWrite()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new QrCodeGenTask();
            var step = new PipelineViewModel.ChainStep { Task = task };

            var rows = vm.Load(task, null, step);
            var textRow = rows.FindTextRow();
            Assert.NotNull(textRow);

            Assert.Equal("https://example.com", vm.TextOf(textRow));   // 参数表默认文本

            vm.SetText(textRow, "生产批号 20270102");
            Assert.Equal(1, host.SetTextCalls);
            Assert.Equal("生产批号 20270102", step.Texts[textRow.Index]);
            Assert.Equal("生产批号 20270102", vm.TextOf(textRow));
        }

        [Fact(DisplayName = "参数面板：值的人话行与参数名标签由 VM 统一生成，不再由 View 各写一份")]
        public void ValueLine_And_Label()
        {
            var host = new FakeEditHost();
            var vm = new ParameterEditorViewModel(host);
            var task = new DirtDeadPixelTask();
            var step = new PipelineViewModel.ChainStep { Task = task };
            var rows = vm.Load(task, new[] { 0, 11, 25, 2, 5000, 0, 0, 0, 0, 0 }, step);

            Assert.Equal("形态学核 = 11", vm.ValueLine(rows[1]));
            Assert.Contains("形态学核", vm.LabelOf(rows[1]));
            Assert.False(string.IsNullOrWhiteSpace(vm.HelpOf(rows[1])));
        }
    }

    internal static class ParamRowTestExtensions
    {
        /// <summary>找第一个文本槽位行（找不到返回 null，测试里断言非空）。</summary>
        public static ParamRowViewModel FindTextRow(this IReadOnlyList<ParamRowViewModel> rows)
        {
            foreach (var r in rows) if (r.IsText) return r;
            return null;
        }
    }
}
