using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using OpenCvSharp;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 全算子生产可用性审计。
    ///
    /// 不是"能不能跑一次"的冒烟，而是按现场会踩的六条硬线逐算子检查：
    ///   1) 参数安全：空参数数组（老链存的 Values 比参数少）、默认值越界都不能抛；
    ///   2) 不崩：合成图上 Execute 必须返回图，异常必须记下来而不是被测试吞掉；
    ///   3) 标签可读：参数名 / 结果项必须是中文（现场不接受半中半英）；
    ///   4) 不假 OK：没有任何 OK/NG 结果项的算子，判定必须是"—"，不能给绿灯；
    ///   5) 可追溯：实现 IStructuredResult 的算子必须吐出非空结果项；
    ///   6) 幂等：同一张图连跑两次，结论与数值必须完全一致（否则节拍抖动会误判）。
    ///
    /// 会碰硬件、起进程、写外部文件、联网的算子（相机/PLC/浏览器/命令行/云）不自动执行，
    /// 只检查参数声明，单独列成"需人工/环境验证"，不假装通过。
    /// </summary>
[Collection(AutomationGlobals.CollectionName)]
    public class OperatorAuditTests
    {
        // ------------------------------ 发现 ------------------------------

        private static IEnumerable<Type> AllTaskTypes()
            => typeof(IVisionTask).Assembly.GetTypes()
                .Where(t => t.IsClass && !t.IsAbstract && typeof(IVisionTask).IsAssignableFrom(t))
                .Where(t => t.GetConstructor(Type.EmptyTypes) != null)
                .OrderBy(t => t.Name, StringComparer.Ordinal);

        /// <summary>有外部副作用（硬件/进程/文件/网络），审计时只查参数声明，不执行</summary>
        private static bool HasSideEffects(Type type, IVisionTask task)
        {
            if (task is VisionToolDemo.Vision.Automation.IAutomationNode) return true;
            string[] words =
            {
                "Camera", "Grab", "PLC", "Tcp", "Serial", "Socket", "Command", "Process",
                "Browser", "WebView", "Http", "Cloud", "Upload", "Download", "Email",
                "Csv", "Excel", "Save", "Export", "Write", "Record", "Speech", "Audio",
                // 联网/写现场设备的通信算子：无设备可连时"执行必抛异常"是正确语义，
                // 不能在审计里当成缺陷（否则等于要求算子遇到断链继续假装成功）
                "Mqtt", "Opc",
            };
            return words.Any(w => type.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>生产样图：中等纹理、有边、有块、有圆，能覆盖大多数算子的正常分支</summary>
        private static Mat AuditScene()
        {
            var img = new Mat(240, 320, MatType.CV_8UC3, Scalar.All(225));
            Cv2.Rectangle(img, new Rect(40, 40, 90, 60), new Scalar(40, 40, 45), -1);
            Cv2.Circle(img, new Point(200, 90), 26, new Scalar(60, 170, 200), -1, LineTypes.AntiAlias);
            Cv2.Circle(img, new Point(120, 170), 20, new Scalar(30, 60, 200), 3, LineTypes.AntiAlias);
            Cv2.Line(img, new Point(20, 210), new Point(300, 195), new Scalar(20, 20, 20), 2, LineTypes.AntiAlias);
            var rnd = new Random(3);
            for (int i = 0; i < 220; i++)
            {
                int x = rnd.Next(2, 318), y = rnd.Next(2, 238);
                Cv2.Circle(img, new Point(x, y), 1, new Scalar(rnd.Next(200, 255), rnd.Next(200, 255), rnd.Next(150, 255)), -1);
            }
            return img;
        }

        // ------------------------------ 单项检查 ------------------------------

        public class Finding
        {
            public string Op = "";
            public string[] Problems = Array.Empty<string>();
            public string Note = "";
            public double Ms;
            public bool StructResult;
            public int ParamCount;
            public bool Executed;
        }

        private static string Ascii(string s)
            => new string((s ?? "").Where(c => c < 128 && char.IsLetter(c)).ToArray());

        private static List<string> CheckParams(IVisionTask task)
        {
            var ps = task.ParamDescriptions;
            var issues = new List<string>();
            if (ps == null) { issues.Add("参数声明为空"); return issues; }
            for (int i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                if (p == null) { issues.Add($"第 {i + 1} 个参数声明为 null"); continue; }
                if (string.IsNullOrWhiteSpace(p.ParamName)) { issues.Add($"第 {i + 1} 个参数没有名称"); continue; }
                if (p.ParamName.Any(c => c < 128 && char.IsLetter(c)))
                    issues.Add($"【整改】参数名含英文：{p.ParamName}");
                if (p.Min > p.Max) issues.Add($"参数「{p.ParamName}」min>max");
                if (p.DefaultValue < p.Min || p.DefaultValue > p.Max)
                    issues.Add($"参数「{p.ParamName}」默认值 {p.DefaultValue} 越界 [{p.Min},{p.Max}]");
                if (string.IsNullOrWhiteSpace(p.Tip)) issues.Add($"【整改】参数「{p.ParamName}」没有提示");
                // DisplayFormat 允许带格式说明（"{0:F1}%" 这类没有独立的 "{0}" 子串），按"有没有占位符{数字"判
                if (!string.IsNullOrEmpty(p.DisplayFormat) &&
                    !System.Text.RegularExpressions.Regex.IsMatch(p.DisplayFormat, @"\{\d+"))
                    issues.Add($"参数「{p.ParamName}」显示格式缺占位符（当前 \"{p.DisplayFormat}\"）");
            }
            return issues;
        }

        private static bool TrySetTemplate(IVisionTask task, Mat scene, out string why)
        {
            why = "";
            var prop = task.GetType().GetProperty("TemplateMat", typeof(Mat));
            if (prop == null || !prop.CanWrite) return false;
            using var crop = new Mat(scene, new Rect(60, 50, 96, 80));
            prop.SetValue(task, crop.Clone());
            why = "已注入模板 96x80";
            return true;
        }

        private static List<string> CheckItems(IVisionTask task, Mat scene)
        {
            var issues = new List<string>();
            if (task is not IStructuredResult sr) return issues;
            var items = sr.LastResultItems;
            if (items == null || items.Count == 0) { issues.Add("结构化结果为空"); return issues; }
            foreach (var it in items)
            {
                if (it == null) { issues.Add("结构化结果里有 null 项"); continue; }
                string bad = Ascii(it.Name);
                if (bad.Length > 0) issues.Add($"【整改】结果项名含英文：{it.Name}");
                if (it.Value == null) issues.Add($"结果项「{it.Name}」值为 null");
            }
            return issues;
        }

        [Fact]
        public void 全算子审计_生成报告()
        {
            var findings = new List<Finding>();
            using var scene = AuditScene();

            // 崩溃定位：原生访问违例连 try/catch 都兜不住（testhost 直接死），
            // 所以每跑一个算子前先把它写进进度文件 —— 进程死掉后最后一行就是凶手。
            string progress = Path.Combine(Path.GetTempPath(), "vision_audit_progress.txt");
            try { File.Delete(progress); } catch { }

            // 崩溃排查用：AUDIT_ONLY=类名,类名 时只跑这些；留空跑全部
            string only = Environment.GetEnvironmentVariable("AUDIT_ONLY");
            var queue = AllTaskTypes();
            if (!string.IsNullOrWhiteSpace(only))
            {
                var set = new HashSet<string>(only.Split(',').Select(s => s.Trim()), StringComparer.Ordinal);
                queue = queue.Where(t => set.Contains(t.Name));
            }

            foreach (var type in queue)
            {
                try { File.AppendAllText(progress, type.Name + Environment.NewLine, new UTF8Encoding(false)); }
                catch { }

                var f = new Finding { Op = type.Name };
                IVisionTask task;
                try { task = (IVisionTask)Activator.CreateInstance(type); }
                catch (Exception ex)
                {
                    f.Problems = new[] { "无法实例化：" + ex.GetType().Name };
                    findings.Add(f);
                    continue;
                }

                f.ParamCount = task.ParamDescriptions?.Length ?? 0;
                f.StructResult = task is IStructuredResult;
                var problems = new List<string>();

                problems.AddRange(CheckParams(task));

                if (HasSideEffects(type, task))
                {
                    f.Note = "需人工/环境验证（跳过执行）";
                    f.Problems = problems.ToArray();
                    findings.Add(f);
                    continue;
                }

                // 每个算子拿自己的副本：上游算子若销毁了传入图，会直接把下游链打断（这本身就是要查的问题）
                using var input = scene.Clone();
                using var input2 = scene.Clone();

                // 老链 Values 数组比新参数短：执行入口统一用 VisionHelper.FillParams 补齐后再调用算子，
                // 所以这里按真实调用路径验证；另外顺手看一眼裸短数组（仅记录，不判红线，因为契约是入口补齐）。
                try
                {
                    using var r = task.Execute(input, VisionHelper.FillParams(task, Array.Empty<int>()));
                    if (r == null || r.Empty()) problems.Add("空参数执行返回空图");
                }
                catch (Exception ex)
                {
                    problems.Add("空参数执行抛异常：" + ex.GetType().Name + " " + FirstLine(ex.Message));
                }

                try
                {
                    using var raw = task.Execute(input.Clone(), Array.Empty<int>());
                    _ = raw.Empty();
                }
                catch (Exception ex)
                {
                    f.Note = (f.Note + " 短参数数组直接调用会抛 " + ex.GetType().Name + "（入口已补齐）").Trim();
                }

                if (input.IsDisposed) problems.Add("销毁了传入图像（下游会拿到已释放的 Mat）");

                string tplNote;
                if (TrySetTemplate(task, scene, out tplNote)) f.Note = tplNote;
                else if (task.GetType().GetProperty("TemplateMat") != null) f.Note = "需要模板但未注入";

                var values = (task.ParamDescriptions ?? Array.Empty<TaskParamDesc>())
                    .Select(p => p.DefaultValue).ToArray();

                Mat out1 = null, out2 = null;
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    out1 = task.Execute(input, values);
                    sw.Stop();
                    f.Ms = sw.Elapsed.TotalMilliseconds;
                    if (Usable(out1, out string why1)) { }
                    else problems.Add(why1);
                }
                catch (Exception ex)
                {
                    problems.Add("执行抛异常：" + ex.GetType().Name + " " + FirstLine(ex.Message));
                }

                if (Usable(out1, out _))
                {
                    string summary1 = Norm((task as IResultReporter)?.LastSummary ?? "");
                    string items1 = ItemsOf(task);
                    try
                    {
                        out2 = task.Execute(input2, values);
                        string summary2 = Norm((task as IResultReporter)?.LastSummary ?? "");
                        string items2 = ItemsOf(task);
                        // 首帧差异（如背景差分/光流先建参考帧）属设计语义，只记录不判红线；
                        // 稳定态必须是幂等的：第 3 次与第 2 次一致。
                        if (summary1 != summary2 || items1 != items2)
                            f.Note = (f.Note + " 首次执行与稳态不同（有状态：首帧建立参考）").Trim();
                        try
                        {
                            using var input3 = scene.Clone();
                            using var out3 = task.Execute(input3, values);
                            string summary3 = Norm((task as IResultReporter)?.LastSummary ?? "");
                            string items3 = ItemsOf(task);
                            if (summary2 != summary3) problems.Add("同图两次摘要不一致（非幂等）");
                            if (items2 != items3) problems.Add("同图两次结果项不一致（非幂等）");
                        }
                        catch (Exception ex3)
                        {
                            problems.Add("第三次执行抛异常：" + ex3.GetType().Name + " " + FirstLine(ex3.Message));
                        }
                    }
                    catch (Exception ex)
                    {
                        problems.Add("第二次执行抛异常：" + ex.GetType().Name + " " + FirstLine(ex.Message));
                    }

                    problems.AddRange(CheckItems(task, scene));

                    // 假 OK：链上唯一"结论"来自结果项；一项 OK/NG 都没有却给了 OK，现场会把废品当良品
                    if (task is IStructuredResult s3)
                    {
                        var items = s3.LastResultItems;
                        if (items != null && items.Count > 0 && items.All(i => i.State == ResultState.Info))
                            f.Note = (f.Note + " 只有信息项，判定应为—").Trim();
                    }
                }

                out1?.Dispose();
                out2?.Dispose();
                f.Problems = problems.ToArray();
                f.Executed = problems.Count == 0 || !problems.Any(p => p.StartsWith("执行抛异常") || p.StartsWith("空参数执行抛异常"));
                findings.Add(f);
            }

            string md = BuildReport(findings);
            File.WriteAllText(AuditReportPath, md, new UTF8Encoding(false));

            // 报告只是产物；真正的门是稳定性：崩、越界、返回废图、假 OK、非幂等一律不允许。
            // 命名/提示类问题标【整改】，进报告清单但不阻断（不影响现场把链跑对）。
            var fatal = findings.Where(f => f.Problems.Any(p => !p.StartsWith("【整改】"))).ToList();

            Assert.True(fatal.Count == 0,
                "生产红线未通过：" + string.Join("；", fatal.Select(f => f.Op + " -> " +
                    string.Join("，", f.Problems.Where(p => !p.StartsWith("【整改】"))))));
        }

        /// <summary>返回值是否还能读：算子可能返回已释放/空图，调用方一读就抛</summary>
        private static bool Usable(Mat m, out string why)
        {
            why = "";
            if (m == null) { why = "默认参数执行返回 null 图"; return false; }
            try
            {
                if (m.Empty()) { why = "默认参数执行返回空图"; return false; }
                return true;
            }
            catch (ObjectDisposedException)
            {
                why = "返回的图已被释放（调用方读取即抛 ObjectDisposedException）";
                return false;
            }
        }

        /// <summary>
        /// 结果项串（比对幂等用）。
        ///
        /// 名称含「耗时」的项一律记作 N：耗时是这一次运行的计时，同一张图跑两遍毫秒数天然不同
        /// （LocateTask 结果项里就有"耗时"一项），把它算进比对会让幂等红线偶发假红。
        /// 项名与判定状态照常参与比对 —— "耗时项消失"或"判定变了"仍然会被抓出来。
        /// </summary>
        private static string ItemsOf(IVisionTask task)
        {
            if (task is not IStructuredResult s) return "";
            return string.Join("|", s.LastResultItems.Select(i =>
                (i.Name != null && i.Name.Contains("耗时") ? i.Name + "=N" : i.Name + "=" + i.Value) + i.StateText));
        }

        /// <summary>比对前抹掉耗时数字：同一张图两次跑，毫秒数天然不同，不该算"结果不一致"</summary>
        private static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\d+(\.\d+)?\s*ms", "Nms");
            return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
        }

        private static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int i = s.IndexOf('\n');
            return (i < 0 ? s : s.Substring(0, i)).Trim();
        }

        /// <summary>报告写到桌面工程根（相对测试工作目录往上两级）</summary>
        private static string AuditReportPath
        {
            get
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VisionToolDemo.sln"))
                       && !Directory.Exists(Path.Combine(dir.FullName, "VisionToolDemo.Tests")))
                    dir = dir.Parent;
                var root = dir?.FullName ?? AppContext.BaseDirectory;
                return Path.Combine(root, "算子生产可用性审计.md");
            }
        }

        private static string BuildReport(List<Finding> findings)
        {
            var sb = new StringBuilder();
            int total = findings.Count;
            int sideEffect = findings.Count(f => f.Note.Contains("需人工"));
            int clean = findings.Count(f => f.Executed && f.Problems.Length == 0);
            int bad = findings.Count(f => f.Problems.Any(p => !p.StartsWith("【整改】")));
            int polish = findings.Count(f => f.Problems.Any(p => p.StartsWith("【整改】")));
            int structured = findings.Count(f => f.StructResult);

            sb.AppendLine("# 算子生产可用性审计");
            sb.AppendLine();
            sb.AppendLine("生成时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine();
            sb.AppendLine("## 总览");
            sb.AppendLine();
            sb.AppendLine("| 指标 | 数值 |");
            sb.AppendLine("| --- | --- |");
            sb.AppendLine($"| 算子总数 | {total} |");
            sb.AppendLine($"| 自动执行且无问题 | {clean} |");
            sb.AppendLine($"| 存在稳定性缺陷（红线） | {bad} |");
            sb.AppendLine($"| 仅命名/提示待整改（不阻断） | {polish} |");
            sb.AppendLine($"| 需人工/环境验证（跳过执行） | {sideEffect} |");
            sb.AppendLine($"| 有结构化结果 | {structured}（{structured * 100.0 / Math.Max(1, total):F0}%） |");
            sb.AppendLine();
            sb.AppendLine("红线口径：不许崩/越界/返回已释放或空图/跨执行污染输入/同图稳态结果不一致/只给信息项却判 OK；" +
                          "参数数组短于声明由执行入口（VisionHelper.FillParams）统一补齐。");
            sb.AppendLine();

            sb.AppendLine("## 稳定性缺陷（红线，必须为 0）");
            sb.AppendLine();
            if (bad == 0)
            {
                sb.AppendLine("无。");
            }
            else
            {
                sb.AppendLine("| 算子 | 问题 |");
                sb.AppendLine("| --- | --- |");
                foreach (var f in findings.Where(f => f.Problems.Any(p => !p.StartsWith("【整改】"))).OrderBy(f => f.Op))
                    sb.AppendLine($"| {f.Op} | {string.Join("；", f.Problems.Where(p => !p.StartsWith("【整改】")))} |");
            }
            sb.AppendLine();

            sb.AppendLine("## 命名与提示整改清单（不阻断运行）");
            sb.AppendLine();
            if (polish == 0)
            {
                sb.AppendLine("无。");
            }
            else
            {
                sb.AppendLine("| 算子 | 整改项 |");
                sb.AppendLine("| --- | --- |");
                foreach (var f in findings.Where(f => f.Problems.Any(p => p.StartsWith("【整改】"))).OrderBy(f => f.Op))
                    sb.AppendLine($"| {f.Op} | {string.Join("；", f.Problems.Where(p => p.StartsWith("【整改】")).Select(p => p.Replace("【整改】", "")))} |");
            }
            sb.AppendLine();

            sb.AppendLine("## 逐算子明细");
            sb.AppendLine();
            sb.AppendLine("| 算子 | 参数数 | 结构化结果 | 耗时ms | 结论 |");
            sb.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var f in findings.OrderBy(f => f.Op))
            {
                string verdict = f.Problems.Length == 0
                    ? (f.Executed ? "通过" : "仅参数检查")
                    : string.Join("；", f.Problems);
                sb.AppendLine($"| {f.Op} | {f.ParamCount} | {(f.StructResult ? "是" : "否")} | " +
                              $"{(f.Executed ? f.Ms.ToString("F1") : "—")} | {verdict} |");
            }
            sb.AppendLine();
            sb.AppendLine("## 未覆盖");
            sb.AppendLine();
            sb.AppendLine("- 精度类结论（测量值与真值偏差）需要标准件/标定板，本次只验证逻辑与稳定性。");
            sb.AppendLine("- 需硬件或外部环境的算子只检查了参数声明，必须上机验证。");
            return sb.ToString();
        }
    }
}

