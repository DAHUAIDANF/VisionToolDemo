namespace VisionToolDemo.Wpf
{
    /// <summary>
    /// 页面接入主窗口的钩子：切到该页时安装自己的工具条、刷新状态。
    ///
    /// 为什么需要：主窗口顶部工具条是共享的，切换页面时必须跟着换
    /// （否则切到"视觉"页看到的还是"工作流"页的运行/校验按钮，用户找不到"打开图片"）。
    /// </summary>
    public interface IShellPage
    {
        void OnShown(MainWindow shell);
    }

    /// <summary>
    /// 页面被切走的钩子（可选实现）：用来停掉页面自己起的定时器/轮询。
    ///
    /// 为什么需要单独一个接口而不在 IShellPage 上加方法：
    /// 只有"后台会自己跑"的页面（监视墙定时刷新）需要收尾，绝大多数页面不需要，
    /// 加到 IShellPage 就会逼所有页面写一个空方法。切页顺序：**先**通知旧页面离开，**再**装新页面。
    /// </summary>
    public interface IPageLeaving
    {
        void OnHidden();
    }
}
