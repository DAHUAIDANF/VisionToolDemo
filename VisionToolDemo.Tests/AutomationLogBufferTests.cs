using System;
using VisionToolDemo.Wpf.ViewModels;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 自动化页日志缓冲的契约：
    /// 运行期每步一行的日志只进内存缓冲，界面按帧（120ms）FlushLog 批量刷进 LogText。
    /// 这组测试锁住三件事 —— 未 Flush 不动绑定属性（不触发重绘）、Flush 一次全部到位、缓冲不会无限涨。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class AutomationLogBufferTests
    {
        [Fact]
        public void AppendLog_DoesNotTouchBoundTextUntilFlush()
        {
            var vm = new AutomationViewModel();
            int changes = 0;
            vm.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(AutomationViewModel.LogText)) changes++; };

            vm.AppendLog("第一行");
            vm.AppendLog("第二行");

            Assert.True(vm.LogText.Length == 0, "未 Flush 前不应该改 LogText（每行都改就是每行一次整块重绘）");
            Assert.True(changes == 0, "未 Flush 前不应该触发绑定通知，实际 " + changes + " 次");

            Assert.True(vm.FlushLog(), "有缓冲内容时 FlushLog 应返回 true");
            Assert.True(vm.LogText.Contains("第一行") && vm.LogText.Contains("第二行"), "两行都应该刷进去");
            Assert.True(changes == 1, "两次追加 + 一次 Flush 应该只触发一次通知，实际 " + changes + " 次");

            Assert.False(vm.FlushLog(), "没有新内容时 FlushLog 应返回 false（界面不该空转重绘）");
        }

        [Fact]
        public void FlushLog_CapsTextLength()
        {
            var vm = new AutomationViewModel();
            // 造一条长日志反复追加，直到超过显示上限
            string line = new string('x', 900);
            for (int i = 0; i < 400; i++) vm.AppendLog(line);
            vm.FlushLog();

            // LogTextMax = 200_000，超出后截到 150_000
            Assert.True(vm.LogText.Length <= 200_000, "LogText 必须被截断，实际长度 " + vm.LogText.Length);
            Assert.True(vm.LogText.Length >= 100_000, "截断不能把内容砍得太狠，实际长度 " + vm.LogText.Length);
        }

        [Fact]
        public void ClearLog_ClearsBufferAndText()
        {
            var vm = new AutomationViewModel();
            vm.AppendLog("上一轮残留");
            vm.FlushLog();
            vm.AppendLog("还没刷的一行");

            vm.ClearLog();

            Assert.True(vm.LogText.Length == 0, "ClearLog 后 LogText 应为空");
            Assert.False(vm.FlushLog(), "未刷的缓冲也必须一起清掉，否则新一轮会带着上一轮的尾巴");
        }
    }
}
