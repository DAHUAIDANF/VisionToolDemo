using System.Collections.Generic;
using System.Linq;
using Xunit;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Infra.Tests
{
    /// <summary>
    /// 结构化结果（ResultItem / R 构造器）的契约测试。
    ///
    /// 契约来源：结果面板要显示的就是这些字符串，界面上"多一位小数""NaN 显示成 NaN"
    /// 都会被操作员当成软件问题，所以格式化规则必须固定在这里。
    /// </summary>
    public class StructuredResultTests
    {
        [Fact]
        public void Num_UsesInvariantCultureAndRequestedDigits()
        {
            // 小数点必须是 "."：现场机器若设成逗号小数（德语/法语区），报表和界面就会对不上
            Assert.Equal("3.14", R.Num("直径", 3.14159, "mm", 2).Value);
            Assert.Equal("3.1", R.Num("直径", 3.14159, "mm", 1).Value);
            Assert.Equal("3", R.Num("直径", 3.14159, "mm", 0).Value);
            Assert.Equal("mm", R.Num("直径", 3.1, "mm").Unit);
        }

        [Theory]
        [InlineData(640.25, 1, "640.3")]   // 银行家舍入会给出 640.2，工程上不接受
        [InlineData(640.24, 1, "640.2")]
        [InlineData(2.5, 0, "3")]
        [InlineData(-2.5, 0, "-3")]
        public void Num_RoundsHalfAwayFromZero(double value, int digits, string expected)
            => Assert.Equal(expected, R.Num("值", value, "", digits).Value);

        [Fact]
        public void Num_NaNShowsPlaceholderNotNaN()
        {
            // 未运行时 BestScore 是 NaN，界面不能出现 "NaN" 这种字样
            Assert.Equal("—", R.Num("匹配分数", double.NaN, "%", 1).Value);
            Assert.Equal("∞", R.Num("比值", double.PositiveInfinity).Value);
        }

        [Fact]
        public void Flag_MapsStateAndText()
        {
            var ok = R.Flag("判定", true);
            Assert.Equal(ResultState.Ok, ok.State);
            Assert.Equal("OK", ok.Value);

            var ng = R.Flag("判定", false);
            Assert.Equal(ResultState.Ng, ng.State);
            Assert.Equal("NG", ng.Value);
        }

        [Fact]
        public void At_CarriesCoordinatesWithoutChangingValue()
        {
            var item = R.At("中心X", 640.25, 640.25, 480.5, "px", 1);
            Assert.Equal("640.3", item.Value);
            Assert.Equal(640.25, item.X);
            Assert.Equal(480.5, item.Y);
        }

        [Fact]
        public void ToString_JoinsNameValueAndUnit()
        {
            Assert.Equal("面积=12.00 mm²", new ResultItem("面积", "12.00", "mm²").ToString());
            Assert.Equal("条码内容=ABC123", new ResultItem("条码内容", "ABC123").ToString());
        }

        [Fact]
        public void Int_FormatsWithoutGroupSeparator()
        {
            // 带千分位的 "1,234" 会让下游 CSV/脚本解析出错
            Assert.Equal("1234", R.Int("命中个数", 1234, "个").Value);
        }

        [Fact]
        public void Defaults_AreEmptyNotNull()
        {
            var item = new ResultItem();
            Assert.Equal("", item.Name);
            Assert.Equal("", item.Value);
            Assert.Equal("", item.Unit);
            Assert.Equal(ResultState.Ok, item.State);
            Assert.Null(item.X);
        }
    }
}
