using System;
using System.Threading;

namespace VisionToolDemo.Vision.Automation
{
    /// <summary>
    /// 自动化执行中的"等待"钩子：默认就是 Thread.Sleep（无 UI 环境/命令行模式照常工作）。
    /// WPF 界面启动时由 Program.cs 注入"泵消息版"（Ui.SleepResponsive）：
    /// 节点图真实执行（鼠标模拟/打字间隔/失败重试等待）期间界面保持响应，
    /// 窗口能拖动、日志能滚动、也方便把鼠标甩到角落中止——不再整窗假死。
    /// </summary>
    public static class UiWait
    {
        /// <summary>毫秒数 → 等待。默认 Thread.Sleep；可被 UI 层替换成带消息泵的实现。</summary>
        public static Action<int> Sleep { get; set; } = ms => Thread.Sleep(ms);

        /// <summary>
        /// 等待期间是否该提前结束（界面在每轮运行开始时挂上"用户按了停止"）。
        ///
        /// 为什么需要：节点里的等待动辄几百毫秒到几十秒（等待条件超时、失败重试间隔、
        /// 鼠标移动稳定时间）。执行器只在"每个节点开始前"看一次停止标志，若一个节点正在
        /// 睡觉，用户点停止要等这段睡完才生效 —— 最坏等上几十秒，按钮像是没反应。
        /// 有了这个钩子，泵消息版等待每片都问一次，命中就立刻返回，停止响应降到几十毫秒。
        /// </summary>
        public static Func<bool> ShouldAbort { get; set; }
    }
}
