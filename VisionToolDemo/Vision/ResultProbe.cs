using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using OpenCvSharp;

namespace VisionToolDemo.Vision
{
    /// <summary>
    /// 给**没有实现 IStructuredResult** 的算子做兜底：把它公开的数值字段反射成结果项。
    ///
    /// 为什么需要这一层：全仓 184 个算子，逐个手写 IStructuredResult 的成本远超收益，
    /// 而结果面板对它们只有一行文字摘要 —— 现场既不能比对数值也不能做统计。
    /// 绝大多数算子在 Execute 里已经把实测值存成了公开字段（中心、半径、分数、点数……），
    /// 这些本来就能直接用，没必要让人再抄一遍。
    ///
    /// 三条硬规则（这几条是为了不制造"看起来像判定"的假信息）：
    /// 1. 反射出来的值一律是 **Info（状态显示 —）**，不判 OK/NG —— 没有阈值就没有判定权。
    ///    唯一例外：名字是 Found/Ok/Success/Passed/IsOk 的布尔量，那是算子自己给的成功标志，
    ///    转成 OK/NG 是如实转述，不是我们替他判。
    /// 2. 不做"猜单位"的激进推断，只对少数确定的命名后缀给单位（Ms→ms、Angle→°、X/Y/R→px），
    ///    认不出来就留空 —— 单位写错比不写更害人。
    /// 3. 取不到值的成员（getter 抛异常、NaN/Infinity、空白字符串）直接跳过，绝不抛出去。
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

        /// <summary>
        /// 输出图的一行描述。
        ///
        /// 为什么需要它：滤波、阈值、形态学、仿射这类算子，它们的"结果"就是那张图本身，
        /// 没有中心/半径/分数这些量可以吐（实测：179 个算子里 115 个连一个公开数值字段都没有）。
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

        /// <summary>单步最多吐多少项：面板就那么大，铺 30 行没人看</summary>
        public const int MaxRows = 14;

        /// <param name="task">算子实例（通常是刚 Execute 过的那个）</param>
        public static List<ResultItem> Probe(IVisionTask task)
        {
            var items = new List<ResultItem>();
            if (task == null) return items;

            Type type;
            try { type = task.GetType(); } catch { return items; }

            // 先字段后属性：这两个仓库的算子是"计算结果放字段、参数放属性"，顺序也就更贴近人的阅读习惯
            foreach (var f in SafeFields(type))
            {
                if (items.Count >= MaxRows) break;
                if (f.IsStatic) continue;
                if (SkipNames.Contains(f.Name)) continue;

                object raw;
                try { raw = f.GetValue(task); }
                catch { continue; }   // 字段取值不会抛，但保持一致的防御

                Emit(items, f.Name, f.FieldType, raw);
            }

            foreach (var p in SafeProperties(type))
            {
                if (items.Count >= MaxRows) break;
                if (SkipNames.Contains(p.Name)) continue;
                if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;

                object raw;
                try { raw = p.GetValue(task); }
                catch { continue; }

                Emit(items, p.Name, p.PropertyType, raw);
            }

            return items;
        }

        private static FieldInfo[] SafeFields(Type type)
        {
            try
            {
                return type.GetFields(BindingFlags.Public | BindingFlags.Instance);
            }
            catch { return Array.Empty<FieldInfo>(); }
        }

        private static PropertyInfo[] SafeProperties(Type type)
        {
            try
            {
                return type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            }
            catch { return Array.Empty<PropertyInfo>(); }
        }

        private static void Emit(List<ResultItem> items, string name, Type declared, object raw)
        {
            if (raw == null || items.Count >= MaxRows) return;

            // 已经出过同名项就不再重复（字段+属性同名的情况真实存在）
            for (int i = 0; i < items.Count; i++)
                if (string.Equals(items[i].Name, name, StringComparison.Ordinal)) return;

            string unit = GuessUnit(name);

            if (declared == typeof(bool))
            {
                bool v = (bool)raw;
                if (FlagNames.Contains(name) || name.EndsWith("Found", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Ok", StringComparison.OrdinalIgnoreCase))
                {
                    var f = R.Flag(name, v);
                    items.Add(f);
                }
                // 其余布尔量（调试开关之类）不显示：它们不是量测结果
                return;
            }

            if (declared == typeof(string))
            {
                string s = (raw as string) ?? "";
                if (string.IsNullOrWhiteSpace(s)) return;
                items.Add(R.Text(name, s.Length > 40 ? s.Substring(0, 40) + "…" : s));
                return;
            }

            if (declared == typeof(double) || declared == typeof(float))
            {
                double v = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                if (double.IsNaN(v) || double.IsInfinity(v)) return;   // NaN = 没算出来，不显示假的 0
                items.Add(Number(name, v, unit));
                return;
            }

            if (declared == typeof(int) || declared == typeof(long)
                || declared == typeof(short) || declared == typeof(byte))
            {
                long v = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                items.Add(R.Int(name, v, unit));
                return;
            }

            // 坐标点：拆成两项，才能各自带单位并让人对得上界面的 x/y
            if (declared == typeof(Point2f))
            {
                var pt = (Point2f)raw;
                if (!IsBad(pt.X) && !IsBad(pt.Y))
                {
                    items.Add(Number(name + "X", pt.X, "px"));
                    items.Add(Number(name + "Y", pt.Y, "px"));
                }
                return;
            }
            if (declared == typeof(OpenCvSharp.Point))
            {
                var pt = (OpenCvSharp.Point)raw;
                items.Add(R.Int(name + "X", pt.X, "px"));
                items.Add(R.Int(name + "Y", pt.Y, "px"));
                return;
            }
            if (declared == typeof(Rect))
            {
                var r = (Rect)raw;
                items.Add(R.Text(name, string.Format("{0},{1} {2}x{3}", r.X, r.Y, r.Width, r.Height)));
                return;
            }
            if (declared == typeof(Point3f))
            {
                var pt = (Point3f)raw;
                if (!IsBad(pt.X) && !IsBad(pt.Y) && !IsBad(pt.Z))
                {
                    items.Add(Number(name + "X", pt.X, ""));
                    items.Add(Number(name + "Y", pt.Y, ""));
                    items.Add(Number(name + "Z", pt.Z, ""));
                }
                return;
            }

            // 其余类型（Mat / 数组 / 集合 / 自定义类）一律不显示：反射不出来有意义的一行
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
            if (name.EndsWith("Ms", StringComparison.OrdinalIgnoreCase)) return "ms";
            if (name.IndexOf("Angle", StringComparison.OrdinalIgnoreCase) >= 0) return "°";
            if (name.EndsWith("Score", StringComparison.OrdinalIgnoreCase)) return "";
            if (name.EndsWith("X", StringComparison.Ordinal) || name.EndsWith("Y", StringComparison.Ordinal)
                || name.EndsWith("Width", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Height", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Radius", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "R", StringComparison.OrdinalIgnoreCase)) return "px";
            return "";
        }
    }
}
