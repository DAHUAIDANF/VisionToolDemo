using System;
using System.Collections.Generic;
using System.Linq;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 「最紧余量」：跨单位可比的那一个数。
    ///
    /// 一条件里同时有 px（尺寸）、%（面积占比）、个（斑点数），"还差 2px"和"还差 0.5%"
    /// 没法比大小。化成"余量 / 公差"的比例，就能排序 —— 批量跑完一眼看出
    /// 哪件、哪一步最先撞线。超差项余量为负，比率也为负，自动排最前。
    /// </summary>
    public class TightestMarginTests
    {
        [Fact]
        public void 余量率等于余量除以公差()
        {
            var it = R.NumMax("尺寸", 38.0, 40.0, "px", 2, ResultState.Ok);

            Assert.Equal(40.0, it.LimitValue, 6);
            Assert.Equal(2.0, it.MarginValue, 6);
            Assert.Equal(0.05, it.MarginRatio, 6);
        }

        [Fact]
        public void 下限项的余量率为正_超差为负()
        {
            var ok = R.NumMin("匹配率", 62.0, 50.0, "%", 2, ResultState.Ok);
            Assert.Equal(12.0 / 50.0, ok.MarginRatio, 6);

            var ng = R.NumMin("匹配率", 41.0, 50.0, "%", 2, ResultState.Ng);
            Assert.True(ng.MarginRatio < 0);
        }

        [Fact]
        public void 双边公差的分母用决定余量的那一侧()
        {
            // 39.5 靠近上限 40 -> 余 0.5，比率 0.5/40 = 0.0125（不是 0.5/36）
            var nearHi = R.NumBand("尺寸", 39.5, 36.0, 40.0, "px", 2, ResultState.Ok);
            Assert.Equal(0.0125, nearHi.MarginRatio, 6);

            // 36.5 靠近下限 36 -> 余 0.5，比率 0.5/36
            var nearLo = R.NumBand("尺寸", 36.5, 36.0, 40.0, "px", 2, ResultState.Ok);
            Assert.Equal(0.5 / 36.0, nearLo.MarginRatio, 6);
        }

        [Fact]
        public void 计数项也换算成比例()
        {
            var it = R.IntMax("缺陷数", 3, 5, "处", ResultState.Ok);
            Assert.Equal(0.4, it.MarginRatio, 6);
        }

        [Fact]
        public void 没有公差就没有余量率()
        {
            var plain = R.Num("尺寸", 38.0, "px", 2);
            Assert.True(double.IsNaN(plain.MarginRatio));

            var noValue = R.NumMax("尺寸", double.NaN, 40.0, "px", 2);
            Assert.True(double.IsNaN(noValue.MarginRatio));
        }

        // ============================== 判定汇总表 ==============================

        private static BatchRow Row(string file, params ResultItem[] items) => new BatchRow
        {
            File = file, Verdict = "OK", OkCount = items.Count(i => i.State == ResultState.Ok), Ms = 5,
            Steps = new List<ChainStepResult>
            {
                new ChainStepResult { OpName = "某算子", Ok = true, Ms = 5, Results = items.ToList() },
            },
        };

        private static string Sheet2(IList<BatchRow> rows)
        {
            byte[] bytes = XlsxWriter.Build(BatchProcessor.BuildWorkbook(rows));
            using var ms = new System.IO.MemoryStream(bytes);
            using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
            var entry = zip.GetEntry("xl/worksheets/sheet2.xml");
            using var sr = new System.IO.StreamReader(entry.Open(), System.Text.Encoding.UTF8);
            return sr.ReadToEnd();
        }

        [Fact]
        public void 汇总表给出每件的最紧余量百分比与项目名()
        {
            // a.png：缺陷数 余 40%、尺寸 余 5% -> 最紧 5%（尺寸）
            var a = Row("a.png",
                R.IntMax("缺陷数", 3, 5, "处", ResultState.Ok),
                R.NumMax("尺寸", 38.0, 40.0, "px", 2, ResultState.Ok));

            // b.png：只有尺寸 余 1.25% -> 更紧
            var b = Row("b.png", R.NumMax("尺寸", 39.5, 40.0, "px", 2, ResultState.Ok));

            string sheet = Sheet2(new List<BatchRow> { a, b });

            Assert.Contains("最紧余量%", sheet);
            Assert.Contains("最紧项", sheet);
            Assert.Contains("5.0", sheet);        // a：5.0%
            Assert.Contains("1.3", sheet);        // b：1.25% 四舍五入 1.3
            Assert.Contains("尺寸", sheet);
        }

        [Fact]
        public void 没有分数线时最紧余量写破折号()
        {
            string sheet = Sheet2(new List<BatchRow> { Row("c.png", R.Num("尺寸", 38.0, "px", 2)) });

            Assert.Contains("—", sheet);
        }

        [Fact]
        public void 报告里每件都带最紧余量一行()
        {
            var rows = new List<BatchRow>
            {
                Row("a.png", R.NumMax("尺寸", 39.5, 40.0, "px", 2, ResultState.Ok)),
            };

            string rep = BatchProcessor.BuildReport("in", "out",
                Array.Empty<ChainStepData>(), rows, 5, "", "");

            Assert.Contains("最紧余量 1.3%（尺寸）", rep);
        }

        // ============================== 单件面板统计行 ==============================

        [Fact]
        public void 面板统计行追加最紧余量()
        {
            var rep = ResultReport.Build(new[]
            {
                new ChainStepResult
                {
                    OpName = "某算子", Ok = true, Ms = 5,
                    Results = new List<ResultItem>
                    {
                        R.IntMax("缺陷数", 3, 5, "处", ResultState.Ok),          // 余 40%
                        R.NumMax("尺寸", 38.0, 40.0, "px", 2, ResultState.Ok),   // 余 5%
                    },
                },
            });

            Assert.Equal(5.0, rep.TightestRatioPct, 6);
            Assert.Equal("尺寸", rep.TightestName);
            Assert.Contains("最紧余量 5.0%（尺寸）", rep.StatsText);
        }

        [Fact]
        public void 整条链都没设分数线时统计行不提最紧余量()
        {
            var rep = ResultReport.Build(new[]
            {
                new ChainStepResult
                {
                    OpName = "某算子", Ok = true, Ms = 5,
                    Results = new List<ResultItem> { R.Num("尺寸", 38.0, "px", 2, ResultState.Ok) },
                },
            });

            Assert.True(double.IsNaN(rep.TightestRatioPct));
            Assert.DoesNotContain("最紧", rep.StatsText);
        }
    }
}
