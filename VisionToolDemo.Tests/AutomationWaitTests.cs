using System;
using System.Diagnostics;
using System.Threading.Tasks;
using VisionToolDemo.Vision.Automation;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 等待钩子的契约：自动化执行器跑到后台线程之后，等待既不能挂死，也必须能被「停止」打断。
    ///
    /// 回归点：Ui.SleepResponsive 原先无条件 PushFrame 泵消息。后台线程的 CurrentDispatcher
    /// 是该线程自己的新 Dispatcher、没有消息循环，PushFrame 进去就再也不返回 —— 执行器会整轮挂死。
    /// 所以这里专门用后台线程调一次，断言它会正常返回。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class AutomationWaitTests : IDisposable
    {
        public void Dispose() => UiWait.ShouldAbort = null;   // 静态钩子：别把停止状态漏给别的测试

        [Fact]
        public async Task SleepResponsive_OnBackgroundThread_ReturnsInsteadOfHanging()
        {
            UiWait.ShouldAbort = null;
            var sw = Stopwatch.StartNew();
            var t = Task.Run(() => VisionToolDemo.Wpf.Ui.SleepResponsive(200));

            var finished = await Task.WhenAny(t, Task.Delay(5000));
            Assert.True(ReferenceEquals(finished, t),
                "后台线程的等待必须在 5 秒内返回；挂住说明又在非 UI 线程里 PushFrame 了");

            await t;   // 让异常在这里显性化
            Assert.True(sw.ElapsedMilliseconds >= 150,
                "没有被中止时应该睡够毫秒数，实际 " + sw.ElapsedMilliseconds + "ms");
        }

        [Fact]
        public void SleepResponsive_Aborted_ReturnsImmediately()
        {
            UiWait.ShouldAbort = () => true;
            var sw = Stopwatch.StartNew();
            VisionToolDemo.Wpf.Ui.SleepResponsive(5000);
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 500,
                "ShouldAbort 命中时长等待必须立刻结束（原来要等睡完），实际 " + sw.ElapsedMilliseconds + "ms");
        }

        [Fact]
        public void SleepResponsive_WithoutAbortHook_SleepsFullDuration()
        {
            UiWait.ShouldAbort = null;
            var sw = Stopwatch.StartNew();
            VisionToolDemo.Wpf.Ui.SleepResponsive(120);
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds >= 100,
                "没有停止钩子时应按毫秒数等待，实际 " + sw.ElapsedMilliseconds + "ms");
        }
    }
}
