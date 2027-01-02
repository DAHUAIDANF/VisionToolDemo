using System;
using System.Collections.Generic;
using System.Text;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 字符校验（OCV）：把识别结果与**标准字符串**逐字比对，输出差异位置与错字数。
    ///
    /// 与「字符识别OCR」的区别：OCR 回答"图上写的是什么"（用于读码、读批次号），
    /// OCV 回答"印的东西对不对"（用于防错：打标机漏印、错版、印糊）。
    /// 现场质检真正要判的是后者 —— 印错一个字符的合格率统计，OCR 给不出来。
    ///
    /// 比对方式三种：严格相等 / 忽略大小写 / 按编辑距离容错（允许打印缺陷造成的个别偏差）。
    /// 差异会落到图上：错字位置画红框、漏印画黄框，并在结果里写明"第几个字符、应为 X、实为 Y"。
    /// 节点字符串槽 0 = 标准字符串（要比对的正确答案）。
    /// </summary>
    public class OcvTask : VisionTaskBase, IResultReporter, IStructuredResult, Automation.IStringParamTask
    {
        public override string TaskName => "字符校验OCV";

        /// <summary>节点文本槽：标准字符串</summary>
        public string NodeText { get; set; } = "";

        /// <summary>未使用（接口要求）</summary>
        public string NodeKey { get; set; } = "";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "识别引擎（0内置 1外部）", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "引擎:{0}", Group = "识别",
                Tip = "0 = 内置字模（快、离线、适合固定字库与固定字体）；\n" +
                      "1 = 外部 Tesseract（通用字体更强，不可用时自动回退内置并写明原因）。" },
            new TaskParamDesc { ParamName = "识别语言（0英文 1中英）", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "语言:{0}", Group = "识别",
                Tip = "0 = 只认英文数字（速度更快）；1 = 中英混排。" },
            new TaskParamDesc { ParamName = "阈值", Min = 0, Max = 255, DefaultValue = 127,
                DisplayFormat = "阈值:{0}", Group = "识别",
                Tip = "二值化阈值。打光不均时改用「自适应阈值」：把 0 改成 1（0→自适应）。" },
            new TaskParamDesc { ParamName = "极性 0亮字1暗字", Min = 0, Max = 1, DefaultValue = 1,
                DisplayFormat = "极性:{0}", Group = "识别",
                Tip = "0 = 亮字暗底（发光字、反白）；1 = 暗字亮底（普通打标/印刷）。" },
            new TaskParamDesc { ParamName = "最小字高", Min = 2, Max = 2000, DefaultValue = 8,
                DisplayFormat = "字高≥{0}", Group = "识别",
                Tip = "小于此高度的连通域当作噪声丢弃。" },
            new TaskParamDesc { ParamName = "最小字宽", Min = 1, Max = 2000, DefaultValue = 2,
                DisplayFormat = "字宽≥{0}", Group = "识别",
                Tip = "小于此宽度的连通域丢弃。" },
            new TaskParamDesc { ParamName = "最大字宽", Min = 2, Max = 4000, DefaultValue = 2000,
                DisplayFormat = "字宽≤{0}", Group = "识别",
                Tip = "大于此宽度的连通域丢弃（防止把整块污渍当字符）。" },
            new TaskParamDesc { ParamName = "合并间距", Min = 0, Max = 100, DefaultValue = 2,
                DisplayFormat = "合并:{0}", Group = "识别",
                Tip = "左右间距小于此值的连通域合并成一个字符（如 i 的点、断笔）。" },
            new TaskParamDesc { ParamName = "字库 0数字1数字+字母2全部", Min = 0, Max = 2, DefaultValue = 1,
                DisplayFormat = "字库:{0}", Group = "识别",
                Tip = "限制候选字符集能显著提高准确率：只印数字就选 0。" },
            new TaskParamDesc { ParamName = "比对方式 0严格1忽略大小写2编辑距离", Min = 0, Max = 2, DefaultValue = 2,
                DisplayFormat = "比对:{0}", Group = "比对",
                Tip = "0 = 逐字严格相等；1 = 忽略大小写后相等；\n" +
                      "2 = 允许编辑距离内的差异（配合下面的允许错字数，用于容忍打印缺陷）。" },
            new TaskParamDesc { ParamName = "允许错字数", Min = 0, Max = 10, DefaultValue = 0,
                DisplayFormat = "允许错{0}字", Group = "比对",
                Tip = "比对方式=编辑距离时生效：差异字符数 ≤ 此值判 OK。\n" +
                      "0 表示必须完全一致（默认：防错场景不留余地）。" },
            new TaskParamDesc { ParamName = "最小置信度(%)", Min = 0, Max = 100, DefaultValue = 0,
                DisplayFormat = "置信≥{0}%", Group = "比对",
                Tip = "所有字符中最低置信度低于此值判 NG（识别本身不可信，比对结果也就不可信）。\n" +
                      "0 = 不看置信度。" },
        };

        public IReadOnlyList<ResultItem> LastResultItems { get; private set; } = Array.Empty<ResultItem>();

        /// <summary>识别出来的文本</summary>
        public string Text { get; private set; } = "";

        /// <summary>与标准的编辑距离（0 = 完全一致）</summary>
        public int EditDistance { get; private set; }

        /// <summary>差异明细（"第3字：应为A实为B"这种可读描述）</summary>
        public string[] Diffs { get; private set; } = Array.Empty<string>();

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            Text = ""; EditDistance = 0; Diffs = Array.Empty<string>();
            LastResultItems = Array.Empty<ResultItem>();

            string expected = (NodeText ?? "").Trim();
            if (expected.Length == 0)
            {
                SetSummary(TaskName + ": 失败 —— 没有填标准字符串");
                LastResultItems = new[] { R.Text("状态", "没有标准字符串（填在节点属性「文本」框）") };
                return srcMat.Clone();
            }

            int engine = p.Length > 0 ? p[0] : 0;
            int lang = p.Length > 1 ? p[1] : 0;
            int threshold = p.Length > 2 ? Math.Clamp(p[2], 0, 255) : 127;
            int polarity = p.Length > 3 ? p[3] : 1;
            int minH = p.Length > 4 ? Math.Clamp(p[4], 2, 2000) : 8;
            int minW = p.Length > 5 ? Math.Clamp(p[5], 1, 2000) : 2;
            int maxW = p.Length > 6 ? Math.Clamp(p[6], 2, 4000) : 2000;
            int mergeGap = p.Length > 7 ? Math.Clamp(p[7], 0, 100) : 2;
            int charset = p.Length > 8 ? Math.Clamp(p[8], 0, 2) : 1;
            int compareMode = p.Length > 9 ? Math.Clamp(p[9], 0, 2) : 2;
            int allowDiff = p.Length > 10 ? Math.Clamp(p[10], 0, 10) : 0;
            double minConfPct = p.Length > 11 ? Math.Clamp(p[11], 0, 100) : 0;

            // 识别直接复用「字符识别OCR」：现场调曝光/阈值时两边行为必须一致，
            // 否则会出现"OCR 里认对了、OCV 里认错了"这种最难解释的差异。
            var ocr = new OcrTask { NodeText = "", NodeKey = "" };
            using var gray = ToGray(srcMat);
            using Mat ocrOut = ocr.Execute(gray, new[]
            {
                engine, lang, threshold, polarity, 0 /*分割:连通域*/, minH, minW, maxW, mergeGap,
                charset, 0 /*形态学核*/, 0 /*显示:框*/, 1 /*多行:自动分行*/,
            });
            Text = (ocr.Text ?? "").Replace("\r", "").Replace("\n", "");
            double minConf = ocr.MinConfidence;
            var chars = ocr.LastChars ?? Array.Empty<OcrChar>();

            if (Text.Length == 0)
            {
                SetSummary(TaskName + ": NG —— 没识别出任何字符（应为「" + expected + "」）");
                LastResultItems = new[]
                {
                    R.Text("标准", expected),
                    R.Text("识别", "（空）"),
                    R.Text("提示", "—"),
                    R.Flag("判定", false),
                    R.Text("说明", ocr.LastSummary ?? ""),
                };
                return srcMat.Clone();
            }

            // 比对
            var diffs = new List<string>();
            int distance = Levenshtein(Text, expected, diffs, out int[] diffIdx);

            bool textOk = compareMode switch
            {
                0 => string.Equals(Text, expected, StringComparison.Ordinal),
                1 => string.Equals(Text, expected, StringComparison.OrdinalIgnoreCase),
                _ => distance <= allowDiff,
            };
            bool confOk = minConfPct <= 0 || !double.IsFinite(minConf) || minConf * 100 >= minConfPct;
            bool ok = textOk && confOk;
            EditDistance = distance;
            Diffs = diffs.ToArray();

            // 画差异位置：错字红框（差异下标对应的识别字符），漏印画黄框占位
            var dst = srcMat.Clone();
            if (dst.Channels() == 1) Cv2.CvtColor(dst, dst, ColorConversionCodes.GRAY2BGR);
            foreach (int idx in diffIdx)
            {
                if (idx < 0 || idx >= chars.Count) continue;
                Rect b = chars[idx].Box;
                if (b.Width <= 0 || b.Height <= 0) continue;
                var col = new Scalar(0, 0, 255);
                Cv2.Rectangle(dst, b, col, 1);
                MatDraw.DrawText(dst, "×", b.X, Math.Max(14, b.Y), col, 14);
            }
            // 整体框：蓝
            if (chars.Count > 0)
            {
                var union = chars[0].Box;
                foreach (var c in chars) union = union.Union(c.Box);
                if (union.Width > 0 && union.Height > 0)
                {
                    Cv2.Rectangle(dst, union, new Scalar(255, 160, 0), 1);
                    string tag = ok ? "OK" : "NG";
                    MatDraw.DrawText(dst, tag, union.X, Math.Max(16, union.Y - 4),
                        ok ? new Scalar(0, 160, 0) : new Scalar(0, 0, 255), 16);
                }
            }

            SetSummary(string.Format("{0}: {1} —— 识别「{2}」/ 标准「{3}」，差异 {4} 处{5}{6}",
                TaskName, ok ? "OK" : "NG", Text, expected, distance,
                diffs.Count > 0 ? "：" + diffs[0] : "",
                confOk ? "" : string.Format("；最低置信度 {0:F0}% < {1:F0}%", minConf * 100, minConfPct)));

            var items = new List<ResultItem>(10)
            {
                R.Text("标准", expected),
                R.Text("识别", Text),
                R.Int("识别字数", chars.Count, "字"),
                R.Int("差异字数", distance, "字"),
            };
            if (compareMode != 0) items.Add(R.Int("允许差异", allowDiff, "字"));
            items.Add(R.Num("最低置信度", double.IsFinite(minConf) ? minConf * 100 : 0, "%", 1));
            if (diffs.Count > 0)
            {
                items.Add(R.Text("首个差异", diffs[0]));
                if (diffs.Count > 1)
                    items.Add(R.Text("其余差异", string.Join("；", diffs.GetRange(1, Math.Min(4, diffs.Count - 1)))));
            }
            else items.Add(R.Text("差异", "无（逐字一致）"));
            if (!confOk) items.Add(R.Text("提示", "识别置信度不足，比对结果不可信"));
            items.Add(R.Flag("判定", ok));
            items.Add(R.Text("说明", LastSummary));
            LastResultItems = items;
            return dst;
        }

        private static Mat ToGray(Mat src)
        {
            if (src.Channels() == 1) return src.Clone();
            var g = new Mat();
            Cv2.CvtColor(src, g, ColorConversionCodes.BGR2GRAY);
            return g;
        }

        /// <summary>
        /// 编辑距离（Levenshtein）+ 差异明细。
        /// 差异索引统一指向**识别结果**里的位置，便于在图上把这些字框出来。
        /// </summary>
        private static int Levenshtein(string actual, string expected, List<string> diffs, out int[] diffIdx)
        {
            int n = actual.Length, m = expected.Length;
            var d = new int[n + 1, m + 1];
            for (int i = 0; i <= n; i++) d[i, 0] = i;
            for (int j = 0; j <= m; j++) d[0, j] = j;
            for (int i = 1; i <= n; i++)
                for (int j = 1; j <= m; j++)
                {
                    int cost = actual[i - 1] == expected[j - 1] ? 0 : 1;
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                }

            // 回溯取差异（从右下走到左上）
            var idx = new List<int>();
            int a = n, b = m;
            while (a > 0 || b > 0)
            {
                int cost = a > 0 && b > 0 && actual[a - 1] == expected[b - 1] ? 0 : 1;
                if (a > 0 && b > 0 && d[a, b] == d[a - 1, b - 1] + cost)
                {
                    if (cost == 1)
                    {
                        idx.Add(a - 1);
                        diffs.Add(string.Format("第{0}字：应为「{1}」实为「{2}」", a, expected[b - 1], actual[a - 1]));
                    }
                    a--; b--;
                }
                else if (a > 0 && d[a, b] == d[a - 1, b] + 1)
                {
                    idx.Add(a - 1);
                    diffs.Add(string.Format("第{0}字：「{1}」多印", a, actual[a - 1]));
                    a--;
                }
                else
                {
                    diffs.Add(string.Format("第{0}字后：漏印「{1}」", a, b > 0 ? expected[b - 1] : '?'));
                    b--;
                }
            }
            idx.Reverse();
            diffs.Reverse();
            diffIdx = idx.ToArray();
            return d[n, m];
        }
    }
}
