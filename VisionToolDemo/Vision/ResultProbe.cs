using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using OpenCvSharp;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// 给**没有实现 IStructuredResult** 的算子做兜底：把它公开的数值字段反射成结果项。
    ///
    /// 为什么需要这一层：全仓 179 个算子里只有 7 个手写了结构化结果，逐个补的成本远超收益，
    /// 而结果面板对它们只有一行文字摘要 —— 现场既不能比对数值也不能做统计。
    /// 实测其中 57 个算子在 Execute 里已经把实测值存成了公开字段（中心、半径、分数、点数……），
    /// 这些本来就能直接用。
    ///
    /// 四条硬规则（都是为了不制造"看起来像判定"的假信息）：
    /// 1. 反射出来的值一律 **Info（状态显示 —）**，不判 OK/NG —— 没有阈值就没有判定权。
    ///    唯一例外：Found/Ok/Success/Passed 这类布尔量，那是算子自己给的成功标志，如实转述。
    /// 2. 字段名能完整翻译成中文才翻译，有一个词不认识就**原样显示** —— "拟合Radius"这种
    ///    半中半英比纯英文更难读，也比留着原名更容易让人以为翻译错了。
    /// 3. 单位只认少数确定的命名后缀（Ms→ms、Angle→°、X/Y/R→px），认不出来留空。
    ///    单位写错比不写更害人。
    /// 4. 坐标只在"这一对 X/Y 真的落在本步输入图范围内"时才认（见 AttachPositions），
    ///    否则界面上会画出一条指向错误位置的十字线。
    /// </summary>
    public static class ResultProbe
    {
        /// <summary>这些成员是框架/展示用的，不是"这次算出了什么"，一律不显示</summary>
        private static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "TaskName", "Category", "Group", "Description", "DisplayName", "Id", "Icon",
            "LastSummary", "LastResultItems", "ParamDescriptions", "TemplateMat",
            "ShowDebug", "Debug", "Enabled", "Visible", "Name",
        };

        /// <summary>算子自己的成功标志：如实转成 OK/NG</summary>
        private static readonly HashSet<string> FlagNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Found", "Ok", "IsOk", "Success", "Succeeded", "Passed",
        };

        /// <summary>字段名词典：切词后逐词翻译，缺一个就整条不翻</summary>
        private static readonly Dictionary<string, string> TokenMap = new(StringComparer.Ordinal)
        {
            { "Fit", "拟合" }, { "Blob", "斑点" }, { "Circle", "圆" }, { "Line", "线" },
            { "Edge", "边缘" }, { "Contour", "轮廓" }, { "Rect", "矩形" }, { "Roi", "ROI" },
            { "Tpl", "模板" }, { "Template", "模板" }, { "Match", "匹配" }, { "Score", "分数" },
            { "Ncc", "相似度" }, { "NCC", "相似度" }, { "Ssim", "相似度" }, { "SSIM", "相似度" }, { "Angle", "角度" }, { "Radius", "半径" },
            { "Center", "中心" }, { "Cx", "中心横坐标" }, { "Cy", "中心纵坐标" }, { "X", "横坐标" }, { "Y", "纵坐标" },
            { "R", "半径" }, { "D", "直径" }, { "W", "宽" }, { "H", "高" }, { "Width", "宽" },
            { "Height", "高" }, { "Area", "面积" }, { "Perimeter", "周长" }, { "Len", "长度" },
            { "Length", "长度" }, { "Count", "个数" }, { "Num", "数量" }, { "Index", "序号" },
            { "Idx", "序号" }, { "Gray", "灰度" }, { "Mean", "均值" }, { "Avg", "均值" },
            { "Std", "标准差" }, { "Var", "方差" }, { "Min", "最小" }, { "Max", "最大" },
            { "Sum", "总和" }, { "Ms", "耗时" }, { "Time", "时间" }, { "Frame", "帧" },
            { "Fps", "帧率" }, { "Found", "命中" }, { "Ok", "成功" }, { "Pt", "点" },
            { "Pts", "点数" }, { "Code", "码" }, { "Bits", "位数" }, { "Scale", "倍率" },
            { "Th", "阈值" }, { "Thresh", "阈值" }, { "Ch", "通道" }, { "Row", "行" },
            { "Col", "列" }, { "Dist", "距离" }, { "Distance", "距离" }, { "Offset", "偏移" },
            { "Shift", "位移" }, { "Skew", "倾斜" }, { "Valid", "有效" }, { "Total", "总数" },
            // 下面这批是按"实际导出全仓 57 个算子的 139 行"的真实字段名补齐的，
            // 不是按想象的命名规则补的（第一版词典只覆盖 21%，等于没翻）
            { "Last", "上次" }, { "Rule", "规则" }, { "Failed", "失败" }, { "Motion", "运动" },
            { "Similarity", "相似度" }, { "Defect", "缺陷" }, { "Accumulated", "累计" },
            { "Chip", "崩边" }, { "Burr", "毛刺" }, { "Caliper", "卡尺" }, { "Start", "起点" },
            { "End", "终点" }, { "Ellipse", "椭圆" }, { "Best", "最佳" }, { "Worst", "最差" },
            { "Samples", "采样点" }, { "Iterations", "迭代次数" }, { "Points", "点数" },
            { "Sharpness", "清晰度" }, { "Sharp", "锐利" }, { "Fraction", "占比" },
            { "Filled", "填充" }, { "Percent", "占比" }, { "Foreground", "前景" },
            { "Fg", "前景" }, { "Ratio", "比" }, { "Contrast", "对比度" }, { "Energy", "能量" },
            { "Entropy", "熵" }, { "Homogeneity", "均匀性" }, { "Correlation", "相关性" },
            { "Init", "初始" }, { "Exclude", "排除" }, { "Corner", "角点" }, { "Good", "有效" },
            { "Matches", "匹配数" }, { "Status", "状态" }, { "Circularity", "圆度" },
            { "Eccentricity", "离心率" }, { "Deviation", "偏差" }, { "Mask", "掩膜" },
            { "Brush", "笔刷" }, { "Click", "点击" }, { "Verdict", "判定" }, { "Char", "字符" },
            { "Foreign", "异物" }, { "Mode", "模式" }, { "Measure", "测量" },
            { "Tolerance", "公差" }, { "Inlier", "内点" }, { "Origin", "原点" },
            { "Captured", "采集" }, { "Track", "跟踪" }, { "Polls", "轮询次数" },
            { "Segment", "分割块" }, { "Scratch", "划痕" }, { "Symmetry", "对称度" },
            { "Ghost", "鬼影" }, { "Flare", "眩光" }, { "Field", "场" }, { "Curvature", "曲率" },
            { "Glcm", "GLCM" }, { "Texture", "纹理" }, { "Elapsed", "耗时" }, { "Node", "节点" },
            { "Mm", "毫米" }, { "Per", "每" }, { "Pixel", "像素" }, { "Px", "像素" },
            { "Outer", "外" }, { "Inner", "内" }, { "Gap", "间隙" },
            { "Point", "点" }, { "Exit", "退出" }, { "Frames", "帧" },
            { "Success", "成功" }, { "Succeeded", "成功" }, { "Passed", "通过" }, { "P", "点" },
            { "Bright", "亮度" }, { "Dark", "暗" }, { "Darkest", "最暗" }, { "Brightest", "最亮" },
        };

        /// <summary>
        /// 整名覆盖：逐词翻译读起来别扭、或词义需要结合语义才准的字段。
        /// 优先于词典（词典是给"没登记的字段"兜底的）。
        /// </summary>
        private static readonly Dictionary<string, string> ExactLabels = new(StringComparer.Ordinal)
        {
            { "MmPerPixel", "标定比例" },
            { "WorstAt", "最差位置" }, { "BestAt", "最佳位置" },
            { "ElapsedMs", "耗时" }, { "LastPointCount", "上次点数" },
            { "WorstAtX", "最差点X" }, { "WorstAtY", "最差点Y" },
            { "BestAtX", "最佳点X" }, { "BestAtY", "最佳点Y" },
            { "NodeText", "内容" }, { "NodeId", "节点ID" },
            { "DeviationPx", "偏差" }, { "FgRatio", "前景占比" },
            { "LastRect", "上次矩形" }, { "MaskRect", "掩膜矩形" },
            { "InitRect", "初始矩形" }, { "ExcludeRect", "排除矩形" },
        };

        /// <summary>单步最多吐多少项：面板就那么大，铺 30 行没人看</summary>
        public const int MaxRows = 14;

        /// <summary>
        /// 输出图的一行描述。
        ///
        /// 为什么需要它：滤波、阈值、形态学、仿射这类算子，它们的"结果"就是那张图本身，
        /// 没有中心/半径/分数这些量可以吐（实测 179 个算子里 115 个连一个公开数值字段都没有）。
        /// 对这种算子，面板至少要如实告诉你"这一步产出了什么" —— 尺寸变了没有、通道掉了没有，
        /// 是最常出问题的地方（ROI 裁多了、灰度化丢通道、缩放算子把 4K 变成 640）。
        /// 只报尺寸和通道：这两个值零成本、不掺假；均值/占比要扫全图，会实打实拖慢节拍，不在这里做。
        /// </summary>
        public static ResultItem DescribeOutput(Mat output)
        {
            if (output == null || output.IsDisposed || output.Empty())
                return R.Text("输出", "（空）");

            int ch = output.Channels();
            string kind = ch switch
            {
                1 => "单通道",
                3 => "BGR",
                4 => "BGRA",
                _ => ch + " 通道",
            };
            return R.Text("输出", string.Format(CultureInfo.InvariantCulture, "{0}x{1} {2}", output.Cols, output.Rows, kind));
        }

        /// <param name="task">算子实例（通常是刚 Execute 过的那个）</param>
        /// <param name="inW">本步输入图宽（像素）。给了才能把像素坐标换算成归一化值；0 = 不知道</param>
        /// <param name="inH">本步输入图高（像素）</param>
        public static List<ResultItem> Probe(IVisionTask task, int inW = 0, int inH = 0)
        {
            var rows = new List<(string Raw, ResultItem Item)>();
            if (task == null) return new List<ResultItem>();

            Type type;
            try { type = task.GetType(); } catch { return new List<ResultItem>(); }

            // 先字段后属性：这些算子是"计算结果放字段、参数放属性"，顺序也就更贴近人的阅读习惯
            foreach (var f in SafeFields(type))
            {
                if (rows.Count >= MaxRows) break;
                if (f.IsStatic) continue;
                if (SkipNames.Contains(f.Name)) continue;

                object raw;
                try { raw = f.GetValue(task); }
                catch { continue; }

                Emit(rows, f.Name, f.FieldType, raw);
            }

            foreach (var p in SafeProperties(type))
            {
                if (rows.Count >= MaxRows) break;
                if (SkipNames.Contains(p.Name)) continue;
                if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;

                object raw;
                try { raw = p.GetValue(task); }
                catch { continue; }

                Emit(rows, p.Name, p.PropertyType, raw);
            }

            AttachPositions(rows, inW, inH);

            var items = new List<ResultItem>(rows.Count);
            foreach (var r in rows) items.Add(r.Item);
            return items;
        }

        /// <summary>
        /// 把成对的 X/Y（FitCx+FitCy、CenterX+CenterY……）认成一个位置，供界面打十字线。
        ///
        /// 判定条件必须同时满足，否则宁可不认：
        /// 1. 两个值都能解析成数；
        /// 2. 都落在 [0, 输入宽/高] 内 —— 真正的像素坐标不会跑出图；
        /// 3. 成对存在（少了 Y 就只是个数，不是位置）。
        /// 第 2 条是关键：半径、角度、分数恰好叫 R/Angle 的不会被误认，而一个在图外的
        /// "坐标"画出来只会指向错误位置，比不画更容易误导。
        /// </summary>
        private static void AttachPositions(List<(string Raw, ResultItem Item)> rows, int w, int h)
        {
            if (w <= 0 || h <= 0) return;

            for (int i = 0; i < rows.Count; i++)
            {
                string raw = rows[i].Raw;
                if (raw.Length < 2) continue;

                string yName;
                if (raw.EndsWith("横坐标", StringComparison.Ordinal))
                    yName = raw.Substring(0, raw.Length - 3) + "纵坐标";
                else
                {
                    char last = raw[raw.Length - 1];
                    if (last != 'X' && last != 'x') continue;   // 兼容旧命名（FitCx/Line1P1X）
                    yName = raw.Substring(0, raw.Length - 1) + (last == 'X' ? 'Y' : 'y');
                }

                int j = -1;
                for (int k = 0; k < rows.Count; k++)
                    if (string.Equals(rows[k].Raw, yName, StringComparison.Ordinal)) { j = k; break; }
                if (j < 0) continue;

                if (!TryNum(rows[i].Item, out double vx) || !TryNum(rows[j].Item, out double vy)) continue;
                if (vx < 0 || vy < 0 || vx > w || vy > h) continue;

                double nx = vx / w, ny = vy / h;
                rows[i].Item.X = nx; rows[i].Item.Y = ny;
                rows[j].Item.X = nx; rows[j].Item.Y = ny;
            }
        }

        private static bool TryNum(ResultItem it, out double v)
            => double.TryParse(it.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        private static FieldInfo[] SafeFields(Type type)
        {
            try { return type.GetFields(BindingFlags.Public | BindingFlags.Instance); }
            catch { return Array.Empty<FieldInfo>(); }
        }

        private static PropertyInfo[] SafeProperties(Type type)
        {
            try { return type.GetProperties(BindingFlags.Public | BindingFlags.Instance); }
            catch { return Array.Empty<PropertyInfo>(); }
        }

        private static void Emit(List<(string Raw, ResultItem Item)> rows, string name, Type declared, object raw)
        {
            if (raw == null || rows.Count >= MaxRows) return;

            // 同名只出一次（字段+属性同名的情况真实存在）
            for (int i = 0; i < rows.Count; i++)
                if (string.Equals(rows[i].Raw, name, StringComparison.Ordinal)) return;

            string label = Label(name);
            string unit = GuessUnit(name);

            if (declared == typeof(bool))
            {
                bool v = (bool)raw;
                if (FlagNames.Contains(name) || name.EndsWith("Found", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Ok", StringComparison.OrdinalIgnoreCase))
                {
                    rows.Add((name, R.Flag(label, v)));
                }
                // 其余布尔量（调试开关之类）不显示：它们不是量测结果
                return;
            }

            if (declared == typeof(string))
            {
                string s = (raw as string) ?? "";
                if (string.IsNullOrWhiteSpace(s)) return;
                rows.Add((name, R.Text(label, s.Length > 40 ? s.Substring(0, 40) + "…" : s)));
                return;
            }

            if (declared == typeof(double) || declared == typeof(float))
            {
                double v = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                if (double.IsNaN(v) || double.IsInfinity(v)) return;   // NaN = 没算出来，不显示假的 0
                rows.Add((name, Number(label, v, unit)));
                return;
            }

            if (declared == typeof(int) || declared == typeof(long)
                || declared == typeof(short) || declared == typeof(byte))
            {
                long v = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                rows.Add((name, R.Int(label, v, unit)));
                return;
            }

            // 坐标点：拆成两项，才能各自带单位并让人对得上界面的横/纵坐标
            if (declared == typeof(Point2f))
            {
                var pt = (Point2f)raw;
                if (!IsBad(pt.X) && !IsBad(pt.Y))
                {
                    rows.Add((name + "横坐标", Number(label + "横坐标", pt.X, "px")));
                    rows.Add((name + "纵坐标", Number(label + "纵坐标", pt.Y, "px")));
                }
                return;
            }
            if (declared == typeof(OpenCvSharp.Point))
            {
                var pt = (OpenCvSharp.Point)raw;
                rows.Add((name + "横坐标", R.Int(label + "横坐标", pt.X, "px")));
                rows.Add((name + "纵坐标", R.Int(label + "纵坐标", pt.Y, "px")));
                return;
            }
            if (declared == typeof(Rect))
            {
                var r = (Rect)raw;
                rows.Add((name, R.Text(label, string.Format("{0},{1} {2}x{3}", r.X, r.Y, r.Width, r.Height))));
                return;
            }
            if (declared == typeof(Point3f))
            {
                var pt = (Point3f)raw;
                if (!IsBad(pt.X) && !IsBad(pt.Y) && !IsBad(pt.Z))
                {
                    rows.Add((name + "横坐标", Number(label + "横坐标", pt.X, "")));
                    rows.Add((name + "纵坐标", Number(label + "纵坐标", pt.Y, "")));
                    rows.Add((name + "Z", Number(label + "Z", pt.Z, "")));
                }
                return;
            }

            // 其余类型（Mat / 数组 / 集合 / 自定义类）不显示：反射不出有意义的一行
        }

        private static bool IsBad(double v) => double.IsNaN(v) || double.IsInfinity(v);

        /// <summary>
        /// 整数就按整数显示；小数保留**最多** 3 位并去掉尾零（12.500 → 12.5）。
        /// 固定 3 位会让像素坐标变成 "12.500"，一眼看过去比 "12.5" 难读得多，
        /// 而 0.98432 这类分数又需要 3 位才有分辨力。
        /// </summary>
        private static ResultItem Number(string name, double v, string unit)
        {
            if (Math.Abs(v - Math.Round(v)) < 1e-9 && Math.Abs(v) < 1e15)
                return R.Int(name, (long)Math.Round(v), unit);
            double r = Math.Round(v, 3, MidpointRounding.AwayFromZero);
            return new ResultItem(name, r.ToString("0.###", CultureInfo.InvariantCulture), unit, ResultState.Info);
        }

        /// <summary>只认少数确定的命名后缀，认不出来就留空</summary>
        private static string GuessUnit(string name)
        {
            if (string.Equals(name, "MmPerPixel", StringComparison.OrdinalIgnoreCase)) return "mm/px";
            if (name.EndsWith("Ms", StringComparison.OrdinalIgnoreCase)) return "ms";
            if (name.IndexOf("Angle", StringComparison.OrdinalIgnoreCase) >= 0) return "°";
            if (name.EndsWith("Percent", StringComparison.OrdinalIgnoreCase)) return "%";
            if (name.EndsWith("Score", StringComparison.OrdinalIgnoreCase)) return "";
            if (name.EndsWith("Px", StringComparison.OrdinalIgnoreCase)) return "px";
            if (name.EndsWith("X", StringComparison.Ordinal) || name.EndsWith("Y", StringComparison.Ordinal)
                || name.EndsWith("Width", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Height", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Radius", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "R", StringComparison.OrdinalIgnoreCase)) return "px";
            return "";
        }

        /// <summary>
        /// 字段名 → 中文标签。先查整名覆盖，再**全部词都认识才翻**，否则原样返回：
        /// 半个中文半个英文（"拟合Radius"）读起来比纯英文更费劲，
        /// 而且会让人怀疑是不是翻译错了。
        /// </summary>
        public static string Label(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            if (ExactLabels.TryGetValue(name, out string exact)) return exact;

            var tokens = Tokenize(name);
            if (tokens.Count == 0) return name;

            var sb = new StringBuilder();
            foreach (var t in tokens)
            {
                if (TokenMap.TryGetValue(t, out string cn)) { sb.Append(cn); continue; }

                // 带序号的词（Line1 / P2 / Blob03）：词本身认识就翻，序号原样保留。
                // 几何类算子几乎都这么命名（Line1P1X、Line2P2Y），不处理会整条退化成英文。
                if (TrySplitIndexed(t, out string word, out string digits)
                    && TokenMap.TryGetValue(word, out string cnWord))
                {
                    sb.Append(cnWord).Append(digits);
                    continue;
                }

                return name;   // 有一个词不认识就整条不翻
            }
            return sb.Length > 0 ? sb.ToString() : name;
        }

        /// <summary>把 "Line1" 拆成 ("Line", "1")；不是"词+数字"就返回 false</summary>
        private static bool TrySplitIndexed(string token, out string word, out string digits)
        {
            word = token; digits = "";
            int i = token.Length;
            while (i > 0 && char.IsDigit(token[i - 1])) i--;
            if (i == 0 || i == token.Length) return false;   // 全数字或全字母都不算

            word = token.Substring(0, i);
            digits = token.Substring(i);
            return true;
        }

        /// <summary>驼峰/下划线切词：FitCx → [Fit, Cx]，NCCScore → [NCC, Score]，a_b → [a, b]</summary>
        private static List<string> Tokenize(string name)
        {
            var list = new List<string>();
            var cur = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '_' || c == ' ')
                {
                    if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
                    continue;
                }

                if (cur.Length > 0 && char.IsUpper(c))
                {
                    bool prevUpper = char.IsUpper(name[i - 1]);
                    bool nextLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
                    // 普通驼峰边界（aB）或连续大写后接小写（NCCScore 里的 C|S）
                    if (!prevUpper || nextLower)
                    {
                        list.Add(cur.ToString());
                        cur.Clear();
                    }
                }
                cur.Append(c);
            }
            if (cur.Length > 0) list.Add(cur.ToString());
            return list;
        }
    }
}
