using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 结果面板的「公差」「余量」两列。
    ///
    /// 原来公差只能靠"另一行 尺寸上限 = 40"自己比对，超没超差要人算；
    /// 现在公差文字和余量文字由算子挂在**实测那一行**上（R.NumMax/NumMin/NumBand/IntMax/WithTol），
    /// 面板只做显示，不再自己推一遍 —— 否则"判定一套口径、显示另一套"迟早对不上。
    /// 这里锁：文字格式、余量符号（余/超）、无实测值不填、以及各算子确实把公差挂上了。
    /// </summary>
    public class PanelLimitTests
    {
        // ============================== 文字与符号 ==============================

        [Fact]
        public void 上限公差_合格时写余量()
        {
            var it = R.NumMax("尺寸", 38.0, 40.0, "px", 2, ResultState.Ok);

            Assert.Equal("≤40.00px", it.LimitText);
            Assert.Equal("余 2.00px", it.MarginText);
            Assert.True(it.HasLimit);
        }

        [Fact]
        public void 上限公差_超差时写超多少()
        {
            var it = R.NumMax("尺寸", 42.5, 40.0, "px", 2, ResultState.Ng);

            Assert.Equal("≤40.00px", it.LimitText);
            Assert.Equal("超 2.50px", it.MarginText);
            Assert.Equal(ResultState.Ng, it.State);
        }

        [Fact]
        public void 下限公差_方向相反()
        {
            var ok = R.NumMin("匹配率", 62.0, 50.0, "%", 2, ResultState.Ok);
            Assert.Equal("≥50.00%", ok.LimitText);
            Assert.Equal("余 12.00%", ok.MarginText);

            var ng = R.NumMin("匹配率", 41.0, 50.0, "%", 2, ResultState.Ng);
            Assert.Equal("超 9.00%", ng.MarginText);
        }

        [Fact]
        public void 双边公差_余量取较紧的一侧()
        {
            // 38 落在 36~40 中间：低了剩 2、高了剩 2 -> 余 2
            var it = R.NumBand("尺寸", 38.0, 36.0, 40.0, "px", 2, ResultState.Ok);
            Assert.Equal("36.00~40.00px", it.LimitText);
            Assert.Equal("余 2.00px", it.MarginText);

            // 39.5 更靠近上限：余量报"余 0.50"而不是"余 3.50"
            var tight = R.NumBand("尺寸", 39.5, 36.0, 40.0, "px", 2, ResultState.Ok);
            Assert.Equal("余 0.50px", tight.MarginText);

            var ng = R.NumBand("尺寸", 40.6, 36.0, 40.0, "px", 2, ResultState.Ng);
            Assert.Equal("超 0.60px", ng.MarginText);
        }

        [Fact]
        public void 双边公差_只填一边就按单边显示()
        {
            var onlyMin = R.NumBand("尺寸", 38.0, 36.0, 0, "px", 2);
            Assert.Equal("≥36.00px", onlyMin.LimitText);

            var onlyMax = R.NumBand("尺寸", 38.0, 0, 40.0, "px", 2);
            Assert.Equal("≤40.00px", onlyMax.LimitText);
        }

        [Fact]
        public void 没实测值时不填公差文字()
        {
            // 值本身就是 "—"（NaN）：算不出余量就别写"余 NaN"
            var it = R.NumMax("尺寸", double.NaN, 40.0, "px", 2, ResultState.Info);

            Assert.Equal("—", it.Value);
            Assert.Equal("", it.MarginText);
        }

        [Fact]
        public void 没设分数线时两个都为空()
        {
            var it = R.NumMax("尺寸", 38.0, 0, "px", 2, ResultState.Info);

            Assert.Equal("", it.LimitText);
            Assert.False(it.HasLimit);
            Assert.Equal("", it.MarginText);
        }

        [Fact]
        public void 计数类只给整数()
        {
            var it = R.IntMax("缺陷数", 3, 5, "处", ResultState.Ok);

            Assert.Equal("≤5处", it.LimitText);
            Assert.Equal("余 2处", it.MarginText);

            var ng = R.IntMax("缺陷数", 7, 5, "处", ResultState.Ng);
            Assert.Equal("超 2处", ng.MarginText);
        }

        // ============================== 面板行透传 ==============================

        [Fact]
        public void 面板行带上公差与余量_超差的那行单独标出来()
        {
            var step = new ChainStepResult
            {
                OpName = "毛刺尖角检测",
                Ok = true,
                Ms = 3,
                Summary = "",
                Results = new List<ResultItem> { R.IntMax("毛刺数", 4, 2, "处", ResultState.Ng) },
            };

            var rep = ResultReport.Build(new[] { step });

            var row = rep.Rows.Single();
            Assert.Equal("≤2处", row.LimitText);
            Assert.Equal("超 2处", row.MarginText);
            Assert.True(row.OverLimit);            // 余量以"超"开头 -> 面板按超差处理
            Assert.Equal("NG", row.StateText);
        }

        [Fact]
        public void 面板行没有公差时两列为空且不算超差()
        {
            var step = new ChainStepResult
            {
                OpName = "模板匹配",
                Ok = true,
                Ms = 1,
                Summary = "",
                Results = new List<ResultItem> { R.Text("摘要", "命中 6") },
            };

            var row = ResultReport.Build(new[] { step }).Rows.Single();

            Assert.Equal("", row.LimitText);
            Assert.Equal("", row.MarginText);
            Assert.False(row.OverLimit);
        }

        // ============================== 批量导出同样带这两列 ==============================

        [Fact]
        public void 批量导出的CSV明细里公差与余量都在()
        {
            var rows = new List<BatchRow>
            {
                new BatchRow
                {
                    File = "d.png", Verdict = "NG", NgCount = 1, Ms = 5,
                    Steps = new List<ChainStepResult>
                    {
                        new ChainStepResult
                        {
                            OpName = "毛刺尖角检测", Ok = true, Ms = 5,
                            Results = new List<ResultItem> { R.IntMax("毛刺数", 4, 2, "处", ResultState.Ng) },
                        },
                    },
                },
            };

            string line = BatchProcessor.BuildCsv(rows)
                .Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries)[1];

            Assert.Contains("≤2处", line);
            Assert.Contains("超 2处", line);
        }

        // ============================== 各算子确实挂上了 ==============================

        [Fact]
        public void 缺陷算子的数量行带公差()
        {
            var lens = new LensDefectTask();
            var p = new[] { 0, 0, 10, 15, 20, 0, 8, 400, 5, 0 };
            using var img = new Mat(240, 240, MatType.CV_8UC3, Scalar.All(0));
            Cv2.Circle(img, new Point(120, 120), 90, Scalar.All(230), -1, LineTypes.AntiAlias);

            lens.Execute(img, p);

            var count = lens.LastResultItems.First(i => i.Name == "缺陷数");
            Assert.Equal("≤5处", count.LimitText);
            Assert.Equal("余 5处", count.MarginText);
            // 不再单开"缺陷数上限"一行
            Assert.DoesNotContain(lens.LastResultItems, i => i.Name == "缺陷数上限");
        }

        [Fact]
        public void 卡尺的实测行带双边公差_mm行同口径()
        {
            var img = new Mat(160, 240, MatType.CV_8UC3, Scalar.All(255));
            Cv2.Rectangle(img, new Rect(100, 0, 40, 160), Scalar.All(0), -1);
            var task = new CaliperTask();
            task.SetCaliper(new Point(20, 80), new Point(220, 80));

            task.Execute(img, new[] { 30, 100, 30, 50, 200 });
            double d = task.EdgeDistance;
            Assert.InRange(d, 38.0, 42.0);

            var px = task.LastResultItems.First(i => i.Name == "边缘距离");
            Assert.Equal("30.00~50.00px", px.LimitText);

            var mm = task.LastResultItems.First(i => i.Name == "实测尺寸");
            Assert.Equal("mm", mm.Unit);
            // 公差跟着换算：30px*200um = 6.000mm，50px*200um = 10.000mm
            Assert.Equal("6.0000~10.0000mm", mm.LimitText);
            Assert.DoesNotContain(task.LastResultItems, i => i.Name == "尺寸上限");
            img.Dispose();
        }
    }
}
