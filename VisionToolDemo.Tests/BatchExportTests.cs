using System;
using System.Collections.Generic;
using System.Linq;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 批量处理的结构化结果导出。
    ///
    /// 这张表是给人拿 Excel 看的、也可能是下游脚本读的，所以有三件事必须锁住：
    /// 1. 表头稳定（下游按列位置取数）；
    /// 2. 带逗号/引号的摘要不能把列冲散；
    /// 3. 没有结果项的文件也要留一行 —— 否则表里"少了个文件"，看不出是没跑还是没结果。
    /// </summary>
    public class BatchExportTests
    {
        private static ChainStepResult Step(string op, params ResultItem[] items) => new ChainStepResult
        {
            OpName = op,
            Ms = 5,
            Ok = true,
            Results = items.ToList(),
        };

        [Fact]
        public void 表头固定_一行一个结果项()
        {
            var rows = new List<BatchRow>
            {
                new BatchRow
                {
                    File = "a.png", Verdict = "OK", OkCount = 2, NgCount = 0, Ms = 12,
                    Steps = new List<ChainStepResult>
                    {
                        Step("模板匹配",
                            R.Num("匹配分数", 100.0, "%", 1, ResultState.Ok),
                            R.Int("命中(去重)", 1, "个")),
                    },
                },
            };

            string csv = BatchProcessor.BuildCsv(rows);
            var lines = csv.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);

            Assert.Equal("文件,判定,节拍ms,步骤,算子,项目,值,单位,公差,余量,状态,原因", lines[0]);
            Assert.Equal(3, lines.Length);                       // 表头 + 2 个结果项
            Assert.Contains("a.png,OK,12,1,模板匹配,匹配分数,100.0,%,,,OK,", lines[1]);
            Assert.Contains("a.png,OK,12,1,模板匹配,命中(去重),1,个,,,—,", lines[2]);
        }

        [Fact]
        public void 带逗号的摘要要加引号_不能把列冲散()
        {
            var rows = new List<BatchRow>
            {
                new BatchRow
                {
                    File = "b.png", Verdict = "—", Ms = 3,
                    Steps = new List<ChainStepResult>
                    {
                        Step("轮廓筛选", R.Text("摘要", "找到 3 个,其中 1 个\"特别大\"")),
                    },
                },
            };

            string line = BatchProcessor.BuildCsv(rows)
                .Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries)[1];

            // 引号成对、逗号被包住：Excel/脚本都能正确还原成一列
            Assert.Contains("\"找到 3 个,其中 1 个\"\"特别大\"\"\"", line);
            Assert.Equal(12, CountColumns(line));    // 加了"公差""余量"两列
        }

        [Fact]
        public void 没有结果项的文件也留一行()
        {
            var rows = new List<BatchRow>
            {
                new BatchRow { File = "c.png", Verdict = "NG", Ms = 40, Error = "第 2 步执行失败：模板为空" },
            };

            var lines = BatchProcessor.BuildCsv(rows)
                .Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);

            Assert.Equal(2, lines.Length);
            Assert.Contains("c.png,NG,40", lines[1]);
            Assert.Contains("（无结果项）", lines[1]);
            Assert.Contains("模板为空", lines[1]);
        }

        [Fact]
        public void 空输入只给表头()
        {
            var lines = BatchProcessor.BuildCsv(new List<BatchRow>())
                .Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            Assert.Single(lines);
        }

        [Fact]
        public void 新建的批量行默认无判定_而不是默认OK()
        {
            var row = new BatchRow { File = "d.png" };
            Assert.Equal("—", row.Verdict);
            Assert.Equal(0, row.OkCount + row.NgCount);
        }

        /// <summary>按 CSV 规则数一份行里有多少列（引号内的逗号不算分隔）</summary>
        private static int CountColumns(string line)
        {
            int cols = 1;
            bool inQuote = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuote && i + 1 < line.Length && line[i + 1] == '"') { i++; continue; }
                    inQuote = !inQuote;
                }
                else if (c == ',' && !inQuote) cols++;
            }
            return cols;
        }
    }
}
