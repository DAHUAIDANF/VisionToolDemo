using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// xlsx 导出。手写 OOXML 的风险不是"报错"，而是"文件打不开"或"数值变成了文本"，
    /// 所以这里直接把字节解压回来看部件齐不齐、单元格类型对不对。
    /// （生成的文件还会被 python openpyxl 二次校验，见交付说明。）
    /// </summary>
    public class BatchXlsxTests
    {
        private static ChainStepResult Step(string op, params ResultItem[] items) => new ChainStepResult
        {
            OpName = op,
            Ms = 5,
            Ok = true,
            Results = items.ToList(),
        };

        private static List<BatchRow> SampleRows() => new()
        {
            new BatchRow
            {
                File = "a.png", Verdict = "OK", OkCount = 2, NgCount = 0, Ms = 12, OutPath = @"D:\out\a_结果.png",
                Steps = new List<ChainStepResult>
                {
                    Step("模板匹配",
                        R.Num("匹配分数", 100.0, "%", 1, ResultState.Ok),
                        R.Int("命中(去重)", 1, "个")),
                },
            },
            new BatchRow
            {
                File = "b.png", Verdict = "NG", OkCount = 0, NgCount = 1, Ms = 40,
                Error = "第 2 步执行失败：模板为空",
                Steps = new List<ChainStepResult>
                {
                    Step("轮廓筛选", R.Num("面积", 1234.5, "px", 1, ResultState.Ng)),
                },
            },
            // 一个结果项都没有的文件：明细里必须留一行占位，否则表里"少了张图"看不出来
            new BatchRow { File = "e.png", Verdict = "—", Ms = 3, Summary = "只吐了摘要" },
        };

        private static Dictionary<string, string> ReadParts(byte[] bytes)
        {
            var parts = new Dictionary<string, string>();
            using var ms = new MemoryStream(bytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            foreach (var e in zip.Entries)
            {
                using var s = e.Open();
                using var r = new StreamReader(s, Encoding.UTF8);
                parts[e.FullName] = r.ReadToEnd();
            }
            return parts;
        }

        [Fact]
        public void 工作簿部件齐全_两张表都在()
        {
            var parts = ReadParts(XlsxWriter.Build(BatchProcessor.BuildWorkbook(SampleRows())));

            Assert.Contains("[Content_Types].xml", parts.Keys);
            Assert.Contains("_rels/.rels", parts.Keys);
            Assert.Contains("xl/workbook.xml", parts.Keys);
            Assert.Contains("xl/_rels/workbook.xml.rels", parts.Keys);
            Assert.Contains("xl/worksheets/sheet1.xml", parts.Keys);
            Assert.Contains("xl/worksheets/sheet2.xml", parts.Keys);

            Assert.Contains("name=\"明细\"", parts["xl/workbook.xml"]);
            Assert.Contains("name=\"判定汇总\"", parts["xl/workbook.xml"]);
            Assert.Contains("/xl/worksheets/sheet2.xml", parts["[Content_Types].xml"]);
        }

        [Fact]
        public void 明细表是长表_一行一个结果项()
        {
            string sheet = ReadParts(XlsxWriter.Build(BatchProcessor.BuildWorkbook(SampleRows())))["xl/worksheets/sheet1.xml"];

            Assert.Contains("文件", sheet);
            Assert.Contains("项目", sheet);
            Assert.Contains("匹配分数", sheet);
            Assert.Contains("命中(去重)", sheet);
            Assert.Contains("（无结果项）", sheet);
            Assert.Contains("只吐了摘要", sheet);

            // 表头 + a.png(2) + b.png(1) + e.png(1 占位) = 5 行
            Assert.Equal(5, CountRows(sheet));
        }

        [Fact]
        public void 判定汇总带合计行()
        {
            string sheet = ReadParts(XlsxWriter.Build(BatchProcessor.BuildWorkbook(SampleRows())))["xl/worksheets/sheet2.xml"];

            Assert.Contains("合计", sheet);
            Assert.Contains("OK 1 / NG 1 / 无判定 1", sheet);
            Assert.Equal(5, CountRows(sheet));   // 表头 + 3 个文件 + 合计
        }

        [Fact]
        public void 数值写成数字_前导零与百分号留作文本()
        {
            var rows = new List<BatchRow>
            {
                new BatchRow
                {
                    File = "c.png", Verdict = "OK", OkCount = 1, NgCount = 0, Ms = 7,
                    Steps = new List<ChainStepResult>
                    {
                        Step("某算子",
                            R.Text("料号", "00123"),                 // 前导零：必须是文本
                            R.Text("及格率", "98%"),                 // 百分号：必须是文本
                            R.Int("个数", 42, "个")),                 // 纯数字：写成数值
                    },
                },
            };

            string sheet = ReadParts(XlsxWriter.Build(BatchProcessor.BuildWorkbook(rows)))["xl/worksheets/sheet1.xml"];

            Assert.Contains("<v>42</v>", sheet);                       // 数字单元格
            Assert.Contains("00123", sheet);
            Assert.Contains("t=\"inlineStr\"", sheet);                 // 文本单元格
            Assert.Contains("98%", sheet);
        }

        [Fact]
        public void 表名超长或含非法字符会被修掉()
        {
            Assert.Equal("Sheet1", XlsxWriter.SafeSheetName("", 0));
            Assert.Equal(31, XlsxWriter.SafeSheetName(new string('长', 40), 0).Length);
            Assert.DoesNotContain(":", XlsxWriter.SafeSheetName("a:b", 0));
        }

        [Fact]
        public void 控制字符不会把文件写坏()
        {
            var rows = new List<BatchRow>
            {
                new BatchRow
                {
                    File = "d.png", Verdict = "—", Ms = 1,
                    Error = "原因里带了控制字符\u0001\u0002",
                    Steps = new List<ChainStepResult> { Step("某算子", R.Text("项目", "值")) },
                },
            };

            string sheet = ReadParts(XlsxWriter.Build(BatchProcessor.BuildWorkbook(rows)))["xl/worksheets/sheet1.xml"];

            // XML 1.0 不允许的控制字符必须被替换，否则 Excel 会判"文件已损坏"
            // 注意别用 Assert.DoesNotContain("\u0001", …)：它走区域性比较，控制字符是可忽略字符，
            // 永远会在位置 0 命中，这条断言就变成了永远失败（踩过）。这里按序数逐字符查。
            Assert.Equal(-1, sheet.IndexOf('\u0001'));
            Assert.Equal(-1, sheet.IndexOf('\u0002'));
            Assert.Contains("原因里带了控制字符", sheet);
        }

        private static int CountRows(string sheetXml)
            => sheetXml.Split(new[] { "<row " }, StringSplitOptions.None).Length - 1;
    }
}
