using System;
using System.Collections.Generic;

namespace VisionToolDemo.Vision.Monitor
{
    /// <summary>一轮流程跑完后，监视墙该做什么</summary>
    public enum MontageRefreshAction
    {
        /// <summary>没开「跟随流程刷新」，什么都不做</summary>
        Skip = 0,

        /// <summary>页面在前台且不忙：立刻刷</summary>
        RefreshNow = 1,

        /// <summary>正在刷新：记一笔，这一轮刷完自动再刷一次（节拍比刷盘快时合并，避免堆任务）</summary>
        Queue = 2,

        /// <summary>页面不在前台：先记着，切回监视页时再刷（别在后台偷读磁盘）</summary>
        Defer = 3,
    }

    /// <summary>
    /// 「一轮流程跑完了」的信号（工作流 / 视觉流水线共用）。
    ///
    /// 为什么用静态事件而不是让流程直接拿 MontageViewModel：
    ///   · 监视页是延迟创建的（<c>MainWindow</c> 里 <c>_montagePage ??= new MontagePage()</c>），
    ///     生产时用户可能根本没打开过监视页 —— 这时没有实例可调，也不能为了刷新去 new 一个页面；
    ///   · 流程层（Automation / Pipeline）不应该知道界面存在。
    /// 订阅方（监视墙 VM）自己决定刷不刷、什么时候刷，见 <see cref="Decide"/>。
    ///
    /// 订阅者的生命周期：监视墙 VM 由主窗口缓存、与窗口同寿，所以这里不做弱引用；
    /// <see cref="Reset"/> 只给测试用（清掉上个用例留下的订阅者）。
    /// </summary>
    public static class MontageRefreshSignal
    {
        /// <summary>一轮流程结束（参数=来源，如「工作流」「流水线」，写进状态栏便于现场分辨）</summary>
        public static event Action<string> RoundCompleted;

        /// <summary>当前订阅者数量（自查/测试用）</summary>
        public static int SubscriberCount
        {
            get
            {
                Delegate h = RoundCompleted;
                return h == null ? 0 : h.GetInvocationList().Length;
            }
        }

        /// <summary>
        /// 通知订阅者：这一轮跑完了。
        /// 任何一个订阅者抛异常都不能影响流程本身（刷监视墙失败不能把产线运行搞挂），
        /// 所以逐个 try/catch 并落日志。
        /// </summary>
        public static void Raise(string source)
        {
            Action<string> handler = RoundCompleted;
            if (handler == null) return;
            foreach (Action<string> one in handler.GetInvocationList())
            {
                try
                {
                    one(source ?? "");
                }
                catch (Exception ex)
                {
                    Vision.AppLog.Warn("监视墙跟随刷新失败（不影响本轮运行）：" + ex.Message);
                }
            }
        }

        /// <summary>清空订阅（仅测试用）</summary>
        public static void Reset() => RoundCompleted = null;

        /// <summary>
        /// 该不该刷、该怎么刷 —— 纯函数，便于单测。
        /// 判定顺序：没开跟随 → 不动；不在前台 → 记着；正在刷 → 排队；否则立刻刷。
        /// </summary>
        public static MontageRefreshAction Decide(bool followRun, bool visible, bool busy)
        {
            if (!followRun) return MontageRefreshAction.Skip;
            if (!visible) return MontageRefreshAction.Defer;
            if (busy) return MontageRefreshAction.Queue;
            return MontageRefreshAction.RefreshNow;
        }

        /// <summary>可选来源清单（界面提示用，避免拼错）</summary>
        public static IReadOnlyList<string> KnownSources { get; } = new[] { "工作流", "流水线" };
    }
}
