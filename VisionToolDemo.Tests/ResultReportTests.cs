using System.Collections.Generic;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 结果面板的统计口径测试。这些用例锁的是"现场判定"的语义：
    /// 只要任何一步失败、任何一项 NG，整次必须判 NG —— 中间步骤漏判是最贵的错误。
    /// </summary>
    public class ResultReportTests
    {
        private static ResultItem Ok(string n, string v) => new ResultItem(n, v, "px", ResultState.Ok);
        private static ResultItem Ng(string n, string v) => new ResultItem(n, v, "px", ResultState.Ng);
        private static ResultItem Info(string n, string v) => new ResultItem(n, v, "", ResultState.Info);

        [Fact]
        public void 结果行能不能接参数_只看值是不是数字()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult
                {
                    OpName = "定位", Ms = 5, Ok = true,
                    Results =
                    {
                        Info("中心X", "321.6"),      // 数字：可以接
                        Info("判定", "OK"),          // 文字：接不了
                        Info("尺寸", "12x5"),        // 不是单个数字：接不了
                        Info("说明", "—"),           // 占位符：接不了
                    },
                },
            };
            var rows = ResultReport.Build(steps).Rows;

            Assert.True(rows[0].IsNumeric);
            Assert.False(rows[1].IsNumeric);
            Assert.False(rows[2].IsNumeric);
            Assert.False(rows[3].IsNumeric);
            Assert.Equal(0, rows[0].StepIndex);      // Step 是 1 基给人看的，StepIndex 是 0 基给绑定用的
            Assert.Equal(1, rows[0].Step);
        }

        [Fact]
        public void 全部合格_判OK且计数正确()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "定位", Ms = 12, Ok = true, Results = { Ok("中心横坐标", "100"), Info("耗时", "12") } },
                new ChainStepResult { OpName = "测量", Ms = 8, Ok = true, Results = { Ok("半径", "50") } },
            };

            var rep = ResultReport.Build(steps);

            Assert.False(rep.HasNg);
            Assert.Equal("OK", rep.VerdictText);
            Assert.Equal(2, rep.OkCount);
            Assert.Equal(0, rep.NgCount);
            Assert.Equal(3, rep.Rows.Count);   // 2 步 3 个结果项：拍平后每项一行
            Assert.Equal(8, rep.LastMs);
            Assert.Equal(10.0, rep.AvgMs, 3);
        }

        [Fact]
        public void 末步成功但中间步失败_整次仍判NG()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "定位", Ms = 30, Ok = false, Results = { Ng("匹配分数", "41.0") } },
                new ChainStepResult { OpName = "阈值", Ms = 2, Ok = true, Results = { Ok("阈值", "128") } },
            };

            var rep = ResultReport.Build(steps);

            Assert.True(rep.HasNg);
            Assert.Equal("NG", rep.VerdictText);
            Assert.Equal(1, rep.FailedSteps);
            Assert.Equal(1, rep.NgCount);
        }

        [Fact]
        public void 步骤失败时其OK项降级为NG_不能让失败步吐出绿色()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "圆拟合", Ms = 5, Ok = false, Results = { Ok("拟合成功", "OK") } },
            };

            var rep = ResultReport.Build(steps);

            Assert.Single(rep.Rows);
            Assert.Equal(ResultState.Ng, rep.Rows[0].State);
            Assert.Equal(0, rep.OkCount);
            Assert.Equal(1, rep.NgCount);
            Assert.True(rep.HasNg);
        }

        [Fact]
        public void 某步没有结果项_也留一行并显示摘要()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "高斯滤波", Ms = 3, Ok = true, Summary = "高斯 3x3" },
            };

            var rep = ResultReport.Build(steps);

            Assert.Single(rep.Rows);
            Assert.Equal("（无结果项）", rep.Rows[0].Name);
            Assert.Equal("高斯 3x3", rep.Rows[0].Value);
            Assert.Equal("—", rep.Rows[0].StateText);
        }

        [Fact]
        public void 空链_不炸且判空()
        {
            var rep = ResultReport.Build(new List<ChainStepResult>());
            Assert.Equal("—", rep.VerdictText);
            Assert.Empty(rep.Rows);
            Assert.Equal(0, rep.AvgMs, 3);
        }

        [Fact]
        public void 传入平均节拍时采用外部值()
        {
            var steps = new List<ChainStepResult> { new ChainStepResult { OpName = "a", Ms = 100, Ok = true } };
            var rep = ResultReport.Build(steps, 55.5);
            Assert.Equal(55.5, rep.AvgMs, 3);
            Assert.Equal(100, rep.LastMs);
        }

        [Fact]
        public void 没有判定项时不报OK_只吐摘要的步骤不能算合格()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "模板匹配", Ms = 4, Ok = true, Summary = "缩放 100% 后模板都放不进原图 64x64" },
            };

            var rep = ResultReport.Build(steps, 4, 4);

            Assert.False(rep.HasNg);
            Assert.Equal(0, rep.OkCount);
            Assert.Equal(0, rep.NgCount);
            Assert.Equal("—", rep.VerdictText);
            Assert.Contains("4 ms", rep.StatsText);
        }

        [Fact]
        public void 本次节拍取整链耗时而非最后一步()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "a", Ms = 3, Ok = true, Results = { new ResultItem("x", "1", "", ResultState.Ok) } },
                new ChainStepResult { OpName = "b", Ms = 5, Ok = true, Results = { new ResultItem("y", "2", "", ResultState.Ok) } },
            };

            var rep = ResultReport.Build(steps, 9.5, 41);

            Assert.Equal(41, rep.LastMs);
            Assert.Equal(9.5, rep.AvgMs, 3);
        }

        [Fact]
        public void 长摘要截断但不超过列宽()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "x", Ms = 1, Ok = true, Summary = "这是一句非常长的摘要，用来确认面板不会把它整句塞进窄列里，而是截断之后靠悬停看全文内容" },
            };

            var rep = ResultReport.Build(steps);

            Assert.Single(rep.Rows);
            Assert.EndsWith("…", rep.Rows[0].Value);
            Assert.True(rep.Rows[0].Value.Length <= 27, "实际长度 " + rep.Rows[0].Value.Length);
        }
    }
}
