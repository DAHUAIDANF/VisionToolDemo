using System.IO;
using System.Runtime.CompilerServices;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 测试程序集加载时的统一初始化。
    ///
    /// 为什么必须要有这一层：<c>AppLog</c> 在**首次写入**时会懒初始化到真实的
    /// <c>%LOCALAPPDATA%\VisionToolDemo\logs</c>。生产里这是对的（程序就该写真实目录），
    /// 但在测试里意味着"随便哪个测试类顺手写一条日志"都会把全局日志目录抢到用户真实目录，
    /// 与其它测试类 Initialize 的临时目录互相切换 —— 表现为**全量跑偶发挂死**
    /// （testhost CPU 停在 20 多秒不再增长，进程一直 running）。
    ///
    /// 这里在程序集加载时就把 AppLog 钉到临时目录，任何测试类忘了 Initialize 也不会跑飞；
    /// 需要自己指定目录的测试类仍可以再 Initialize 覆盖（跑完记得指回来）。
    /// </summary>
    internal static class TestBootstrap
    {
        [ModuleInitializer]
        internal static void Init()
        {
            try
            {
                AppLog.Enabled = true;
                AppLog.Initialize(Path.Combine(Path.GetTempPath(), "visiontool-tests-logs"));
            }
            catch
            {
                // 初始化失败不能让测试程序集加载不起来：后续测试自己 Initialize 也能工作
            }
        }
    }
}
