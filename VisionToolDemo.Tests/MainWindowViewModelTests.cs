using System;
using System.Windows;
using VisionToolDemo.Wpf.ViewModels;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 主窗口 ViewModel 的纯计算契约（第 7 批）。
    ///
    /// 开窗尺寸/居中原先是 code-behind 里四行 Math.Max/Min 混在一起，小屏笔记本上
    /// "窗口比工作区还大"、"居中算出负偏移"这类问题只能靠眼睛发现。搬到 VM 的静态方法后
    /// 边界可以钉住：超小屏不能超出工作区、超大屏不能超过上限、常规屏按 92%×94% 居中。
    /// </summary>
    public class MainWindowViewModelTests
    {
        [Fact]
        public void PreferredWindowRect_NormalScreen_CentersAndScales()
        {
            // 1920x1040 工作区（1080p 扣掉任务栏）
            var r = MainWindowViewModel.PreferredWindowRect(0, 0, 1920, 1040, 900, 560);
            Assert.True(r.Width <= 1680, "宽度不该超过上限 1680");
            Assert.True(r.Height <= 1000, "高度不该超过上限 1000");
            Assert.Equal((1920 - r.Width) / 2, r.Left, 3);      // 水平居中（容差 3）
            Assert.Equal((1040 - r.Height) / 2, r.Top, 3);      // 垂直居中
        }

        [Fact]
        public void PreferredWindowRect_HugeScreen_ClampsToMax()
        {
            // 3840x2160 4K：92% 会算到 3533，必须被 1680 上限挡住
            var r = MainWindowViewModel.PreferredWindowRect(0, 0, 3840, 2160, 900, 560);
            Assert.Equal(1680, r.Width);
            Assert.Equal(1000, r.Height);
        }

        [Fact]
        public void PreferredWindowRect_TinyScreen_NeverExceedsWorkArea()
        {
            // 1024x600 老工控屏：92% 只有 942，宽度可以，高度 564 也够；关键是**不能超过工作区**
            var r = MainWindowViewModel.PreferredWindowRect(0, 0, 1024, 600, 900, 560);
            Assert.True(r.Width <= 1024, "宽度不能超过工作区");
            Assert.True(r.Height <= 600, "高度不能超过工作区");
            Assert.True(r.Left >= 0, "偏移不能为负");
            Assert.True(r.Top >= 0, "偏移不能为负");
        }

        [Fact]
        public void PreferredWindowRect_ZeroWorkArea_FallsBackToMinSize()
        {
            // 取不到工作区（多显示器热插拔瞬间/远程会话）：退回最小尺寸，不能出现 0x0 窗口
            var r = MainWindowViewModel.PreferredWindowRect(0, 0, 0, 0, 900, 560);
            Assert.Equal(900, r.Width);
            Assert.Equal(560, r.Height);
        }

        [Fact]
        public void PreferredWindowRect_SecondaryMonitorOffset_KeepsOffset()
        {
            // 副屏（左边界 1920）：窗口必须落在副屏上，别跑回主屏
            var r = MainWindowViewModel.PreferredWindowRect(1920, 0, 1920, 1040, 900, 560);
            Assert.True(r.Left >= 1920, "窗口左边界不能越过副屏原点");
            Assert.True(r.Left + r.Width <= 1920 + 1920, "窗口右边界不能超出副屏");
        }

        [Fact]
        public void SetScreenMetrics_ComposesReadableLine()
        {
            var vm = new MainWindowViewModel();
            vm.SetScreenMetrics(144, 1920, 1040, 1600, 900);
            Assert.Contains("DPI 144", vm.ScreenInfo);
            Assert.Contains("150", vm.ScreenInfo);           // 144/96 = 150%（不同文化的"%"前后空格不同，只钉数字）
            Assert.Contains("2880x1560", vm.ScreenInfo);     // 工作区 DIP × 1.5 = 物理像素
            Assert.Contains("1600x900", vm.ScreenInfo);
            vm.ClearScreenInfo();
            Assert.Equal("", vm.ScreenInfo);
        }

        [Fact]
        public void SetScreenMetrics_ZeroDpi_FallsBackTo96()
        {
            var vm = new MainWindowViewModel();
            vm.SetScreenMetrics(0, 1920, 1040, 1600, 900);   // 取不到 DPI 时不能显示 "DPI 0 (0%)"
            Assert.Contains("DPI 96", vm.ScreenInfo);
        }

        [Fact]
        public void NavigateCommand_SetsTitlesAndRaisesPageRequest()
        {
            var vm = new MainWindowViewModel();
            string asked = null;
            vm.PageRequested += k => asked = k;
            vm.NavigateCommand.Execute("capture");
            Assert.Equal("capture", asked);
            Assert.Equal("capture", vm.CurrentPageKey);
            Assert.Contains("采集", vm.Title);
            Assert.NotEqual("", vm.SubTitle);
        }
    }
}
