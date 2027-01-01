using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// 极简 xlsx 写出器：只做"多张表 + 纯值"，不依赖任何第三方包。
    ///
    /// 为什么自己写而不是引 ClosedXML/EPPlus：这两个都要加几十 MB 依赖和授权约束
    /// （EPPlus 商用要付费），本项目明确只要免费可商用；而批量报表只需要"多 sheet + 单元格值"，
    /// 手写 OOXML 的代价比引依赖小得多，也不会因为升级 SDK 又炸一次。
    ///
    /// 只实现 Excel 必需的那几个部件（[Content_Types]、关系、workbook、worksheet），
    /// 样式一律默认（无 styles.xml）：不设样式不会破坏文件，设错样式才会。
    /// 单元格用 inlineStr 内联字符串，省掉 sharedStrings 这一层。
    /// </summary>
    public static class XlsxWriter
    {
        /// <summary>一张表：表名 + 行（每行是若干单元格文本）</summary>
        public sealed class Sheet
        {
            public string Name { get; }
            public List<string[]> Rows { get; } = new();

            public Sheet(string name) { Name = name ?? "Sheet"; }

            public Sheet Add(params string[] cells)
            {
                Rows.Add(cells ?? Array.Empty<string>());
                return this;
            }

            public Sheet AddObjects(params object[] cells)
            {
                Rows.Add(cells?.Select(c => c?.ToString() ?? "").ToArray() ?? Array.Empty<string>());
                return this;
            }
        }

        /// <summary>写到文件。失败抛异常，由调用方决定要不要把它算成一次失败</summary>
        public static void Write(string path, IEnumerable<Sheet> sheets)
        {
            byte[] bytes = Build(sheets);
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            fs.Write(bytes, 0, bytes.Length);
        }

        /// <summary>生成 xlsx 字节（供测试直接校验，不必落盘）</summary>
        public static byte[] Build(IEnumerable<Sheet> sheets)
        {
            var list = (sheets ?? Enumerable.Empty<Sheet>()).Where(s => s != null).ToList();
            if (list.Count == 0) list.Add(new Sheet("Sheet1"));

            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                Put(zip, "[Content_Types].xml", ContentTypes(list.Count));
                Put(zip, "_rels/.rels", RootRels());
                Put(zip, "xl/workbook.xml", Workbook(list));
                Put(zip, "xl/_rels/workbook.xml.rels", WorkbookRels(list.Count));
                for (int i = 1; i <= list.Count; i++)
                    Put(zip, "xl/worksheets/sheet" + i + ".xml", WorksheetXml(list[i - 1]));
            }
            return ms.ToArray();
        }

        private static void Put(ZipArchive zip, string name, string content)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var s = entry.Open();
            byte[] bytes = new UTF8Encoding(false).GetBytes(content);
            s.Write(bytes, 0, bytes.Length);
        }

        private static string ContentTypes(int sheetCount)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
            sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
            sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
            sb.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
            for (int i = 1; i <= sheetCount; i++)
                sb.Append("<Override PartName=\"/xl/worksheets/sheet").Append(i)
                  .Append(".xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            sb.Append("</Types>");
            return sb.ToString();
        }

        private static string RootRels()
            => "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>"
             + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
             + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>"
             + "</Relationships>";

        private static string Workbook(IList<Sheet> sheets)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" ")
              .Append("xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
            for (int i = 0; i < sheets.Count; i++)
            {
                sb.Append("<sheet name=\"").Append(Xml(SafeSheetName(sheets[i].Name, i)))
                  .Append("\" sheetId=\"").Append(i + 1)
                  .Append("\" r:id=\"rId").Append(i + 1).Append("\"/>");
            }
            sb.Append("</sheets></workbook>");
            return sb.ToString();
        }

        private static string WorkbookRels(int sheetCount)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            for (int i = 1; i <= sheetCount; i++)
                sb.Append("<Relationship Id=\"rId").Append(i)
                  .Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet")
                  .Append(i).Append(".xml\"/>");
            sb.Append("</Relationships>");
            return sb.ToString();
        }

        private static string WorksheetXml(Sheet sheet)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");

            for (int r = 0; r < sheet.Rows.Count; r++)
            {
                var cells = sheet.Rows[r] ?? Array.Empty<string>();
                sb.Append("<row r=\"").Append(r + 1).Append("\">");
                for (int c = 0; c < cells.Length; c++)
                {
                    string val = cells[c] ?? "";
                    if (val.Length == 0) continue;   // 空格不写，省体积也不影响取值

                    string reference = ColName(c) + (r + 1).ToString(CultureInfo.InvariantCulture);
                    if (LooksNumeric(val))
                    {
                        sb.Append("<c r=\"").Append(reference).Append("\"><v>")
                          .Append(val).Append("</v></c>");
                    }
                    else
                    {
                        sb.Append("<c r=\"").Append(reference).Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">")
                          .Append(Xml(val)).Append("</t></is></c>");
                    }
                }
                sb.Append("</row>");
            }

            sb.Append("</sheetData></worksheet>");
            return sb.ToString();
        }

        /// <summary>
        /// 看起来像数的写成数值（Excel 才能求和、排序才对）。
        /// 前导零与百分号必须留作文本：物料号 00123 变成 123、分数 98% 变成 0.98 都是现场事故。
        /// </summary>
        private static bool LooksNumeric(string s)
        {
            if (s.Length == 0 || s.Length > 15) return false;
            if (s.IndexOf('%') >= 0) return false;
            // 带首尾空白的字符串必须留作文本：否则 " 00123" 会绕过前导零检查被写成数值 123
            if (char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[s.Length - 1])) return false;
            int start = s[0] == '-' ? 1 : 0;
            if (start >= s.Length) return false;
            if (s[start] == '+') return false;
            if (s.Length - start > 1 && s[start] == '0' && s[start + 1] != '.') return false;
            // NaN/Infinity 在 .NET 里也能解析成功，但写进 <v> 会让 Excel 判定工作簿损坏
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                && double.IsFinite(d);
        }

        private static string ColName(int index)
        {
            var sb = new StringBuilder();
            int n = index;
            do
            {
                sb.Insert(0, (char)('A' + n % 26));
                n = n / 26 - 1;
            } while (n >= 0);
            return sb.ToString();
        }

        /// <summary>表名限制：≤31 字符，不能含 []:*?/\ ，不能为空</summary>
        public static string SafeSheetName(string name, int index)
        {
            string s = (name ?? "").Trim();
            foreach (char bad in "[]:*?/\\") s = s.Replace(bad, '_');
            if (s.Length == 0) s = "Sheet" + (index + 1);
            if (s.Length > 31) s = s.Substring(0, 31);
            return s;
        }

        private static string Xml(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&apos;"); break;
                    default:
                        // XML 1.0 不允许控制字符，写进去 Excel 会直接判定文件损坏
                        if (c < 0x20 && c != '\t' && c != '\n' && c != '\r') sb.Append(' ');
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
