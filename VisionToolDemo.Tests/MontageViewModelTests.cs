using System;
using System.Collections.Generic;
using System.IO;
using VisionToolDemo.Wpf.ViewModels;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 监视墙 ViewModel 的界面契约。
    ///
    /// 这里钉住的是"输入框与说明文字必须同源"这一类问题：实机截图里行数填 5、列数填 2，
    /// 旁边的说明却还写着「2 行 × 2 列 = 4 格」—— 说明文字是直接赋私有字段更新的，
    /// 不走属性就没有 PropertyChanged，界面停在启动时的初始值，操作员会照着错数字排托盘。
    /// </summary>
    public class MontageViewModelTests
    {
        /// <summary>每个用例用独立临时配置，绝不读写 %APPDATA% 里的现场配置</summary>
        private static string TempConfig() =>
            Path.Combine(Path.GetTempPath(), "vt_montage_" + Guid.NewGuid().ToString("N") + ".txt");

        [Fact(DisplayName = "改了行/列，阵列说明要跟着变并通知界面")]
        public void 行列出数变化时阵列说明同步()
        {
            string path = TempConfig();
            try
            {
                var vm = new MontageViewModel(path);
                var notified = new List<string>();
                vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName ?? "");

                vm.Rows = 5;
                vm.Columns = 2;

                Assert.Equal("5 行 × 2 列 = 10 格", vm.CellCountText);
                Assert.Contains(nameof(MontageViewModel.CellCountText), notified);
                Assert.Equal(10, vm.Cells.Count);          // 格子数要跟说明对得上
                // 底部状态是上一轮刷新的结论，重排后必须作废，不能还写"0/4 格 · 缺位号 A1…"
                Assert.Contains("10 格", vm.Status);
                Assert.DoesNotContain("已刷新 0/", vm.Status);

                vm.Columns = 3;
                Assert.Equal("5 行 × 3 列 = 15 格", vm.CellCountText);
                Assert.Equal(15, vm.Cells.Count);
            }
            finally
            {
                try { File.Delete(path); } catch { }
            }
        }

        [Fact(DisplayName = "行/列越界夹在上下限内，说明文字按夹过的值算")]
        public void 行列越界按上下限夹住()
        {
            string path = TempConfig();
            try
            {
                var vm = new MontageViewModel(path);
                vm.Rows = 99;
                vm.Columns = 0;

                Assert.Equal(VisionToolDemo.Vision.Monitor.MontageConfigFile.MaxRows, vm.Rows);
                Assert.Equal(1, vm.Columns);
                Assert.Equal(string.Format("{0} 行 × 1 列 = {0} 格", vm.Rows), vm.CellCountText);
            }
            finally
            {
                try { File.Delete(path); } catch { }
            }
        }
    }
}
