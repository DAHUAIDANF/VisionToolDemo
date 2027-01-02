using System;
using VisionToolDemo.Vision.Monitor;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 「一轮流程跑完」信号：决定监视墙这一轮刷不刷、怎么刷。
    /// 现场关心的是两件事：①生产里每跑完一轮墙要跟着动；②画面上没有监视页时
    /// 不能为了刷新去后台偷读盘，也不能因为刷墙失败把产线跑挂。
    /// </summary>
    public class MontageRefreshSignalTests : IDisposable
    {
        // 静态事件跨用例共享，每个用例前后都清一次，避免别的用例的订阅者混进来
        public MontageRefreshSignalTests() => MontageRefreshSignal.Reset();

        public void Dispose() => MontageRefreshSignal.Reset();

        [Theory(DisplayName = "信号：跟随开/页面在前台/不忙 → 立刻刷；其余三种情况各走各的分支")]
        [InlineData(true, true, false, MontageRefreshAction.RefreshNow)]
        [InlineData(true, true, true, MontageRefreshAction.Queue)]      // 正在刷 → 排一次
        [InlineData(true, false, false, MontageRefreshAction.Defer)]    // 不在前台 → 切回来再刷
        [InlineData(true, false, true, MontageRefreshAction.Defer)]     // 不在前台优先于忙
        [InlineData(false, true, false, MontageRefreshAction.Skip)]     // 没开跟随 → 不动
        [InlineData(false, false, true, MontageRefreshAction.Skip)]
        public void Decide_Cases(bool follow, bool visible, bool busy, MontageRefreshAction expect)
        {
            Assert.Equal(expect, MontageRefreshSignal.Decide(follow, visible, busy));
        }

        [Fact(DisplayName = "信号：Raise 把来源传给订阅者，Reset 后不再通知")]
        public void Raise_NotifiesSubscribers()
        {
            string got = null;
            int calls = 0;
            MontageRefreshSignal.RoundCompleted += s => { calls++; got = s; };
            Assert.Equal(1, MontageRefreshSignal.SubscriberCount);

            MontageRefreshSignal.Raise("工作流");
            Assert.Equal(1, calls);
            Assert.Equal("工作流", got);

            MontageRefreshSignal.Reset();
            Assert.Equal(0, MontageRefreshSignal.SubscriberCount);
            MontageRefreshSignal.Raise("流水线");
            Assert.Equal(1, calls);   // 已清空，不再通知
        }

        [Fact(DisplayName = "信号：一个订阅者抛异常不影响别的订阅者，也不把异常抛回流程")]
        public void Raise_OneFailingSubscriberDoesNotBreakTheRun()
        {
            int afterThrowing = 0;
            MontageRefreshSignal.RoundCompleted += _ => throw new InvalidOperationException("读图失败");
            MontageRefreshSignal.RoundCompleted += _ => afterThrowing++;

            // 不抛出去：产线运行不能因为"刷墙失败"被中断
            MontageRefreshSignal.Raise("流水线");
            Assert.Equal(1, afterThrowing);
        }

        [Fact(DisplayName = "信号：没有订阅者时 Raise 是空操作（没打开过监视页的生产环境）")]
        public void Raise_NoSubscriberIsNoop()
        {
            Assert.Equal(0, MontageRefreshSignal.SubscriberCount);
            MontageRefreshSignal.Raise("工作流");   // 不应抛异常
            MontageRefreshSignal.Raise(null);       // 来源为空也要能容忍
        }
    }
}
