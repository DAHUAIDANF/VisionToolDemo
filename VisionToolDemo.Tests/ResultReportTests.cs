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
        public void 全部合格_判OK且计数正确()
        {
            var steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "定位", Ms = 12, Ok = true, Results = { Ok("中心X", "100"), Info("耗时", "12") } },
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
    }
}
