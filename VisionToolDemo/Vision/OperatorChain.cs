using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using OpenCvSharp;

namespace VisionToolDemo.Vision
{
    /// <summary>算子链里的一步（可序列化：算子名 + 参数 + 模板图）</summary>
    public sealed class ChainStepData
    {
        public string OpName { get; set; } = "";
        public int[] Values { get; set; } = Array.Empty<int>();

        /// <summary>文本参数值（与 Values 槽位一一对应；仅 TextDefault 参数槽位有值，其余为 null）。
        /// 旧链文件没有该字段时为 null，执行时按空文本处理。</summary>
        public string[] Texts { get; set; }

        /// <summary>模板/参考图（PNG 的 base64；空 = 这个算子不需要模板）</summary>
        public string TemplatePngBase64 { get; set; } = "";

        /// <summary>参数绑定（下游参数引用上游结果项）。旧链文件没有该字段时为 null，
        /// 执行时按"全部手填"处理，与加绑定之前的行为完全一致。</summary>
        public List<ChainBinding> Bindings { get; set; }
    }

    /// <summary>
    /// 一条参数绑定：把上游某一步的结果项，按比例换算后写进本步的某个数值参数槽位。
    ///
    /// 这就是"下游工具的输入端子接上游工具的输出"的最小实现：例如模板匹配算出的中心 X
    /// 直接作为卡尺的起始位置、圆拟合的直径作为位置度判定的标称值，不用人工抄数。
    ///
    /// 为什么用"步骤下标 + 结果项名称"而不是端口对象：链文件是给人看、给现场手改的 JSON，
    /// 下标与名称都可读；真做端口图再引一层节点 ID，文件反而没法手改。
    /// </summary>
    public sealed class ChainBinding
    {
        /// <summary>本步第几个数值参数（Values 的下标）</summary>
        public int Param { get; set; }

        /// <summary>上游步骤下标（0 基，必须小于本步下标）</summary>
        public int SourceStep { get; set; }

        /// <summary>上游结果项名称，如「中心X」「匹配分数」</summary>
        public string Key { get; set; } = "";

        /// <summary>换算系数（结果 × Scale + Offset），用于 px→mm 之类的单位换算</summary>
        public double Scale { get; set; } = 1.0;

        /// <summary>换算偏移（在 Scale 之后相加）</summary>
        public double Offset { get; set; }
    }

    /// <summary>一步的执行结果</summary>
    public sealed class ChainStepResult
    {
        public string OpName = "";
        public long Ms;
        public string Summary = "";
        public bool Ok = true;
        public Mat Output;

        /// <summary>本步结构化结果（算子未实现 IStructuredResult 时为空表）</summary>
        public List<ResultItem> Results = new();
    }

    /// <summary>
    /// 算子链：一串"算子 + 参数（+模板）"，以及把它们依次跑完的能力。
    ///
    /// 为什么把它从界面里抽出来：视觉页（人工调）和批量处理（跑文件夹）用的是**同一条链**，
    /// 而且链要能存成文件给别人用/给无人值守用。界面只管编辑，执行语义在这里。
    /// </summary>
    public static class OperatorChain
    {
        /// <summary>
        /// 取一个算子的结果项，三级兜底（顺序不能颠倒）：
        /// 一级：算子自己写的 IStructuredResult —— 标签、单位、判定都是对的；
        /// 二级：反射它的公开字段 —— 有实测值但没手写的算子（全仓 179 个里约 64 个能命中）；
        /// 三级：输出图 + 摘要 —— 剩下那些"结果就是一张图"的算子（滤波/阈值/变换），
        ///        如实报出输出尺寸与通道，再带上算子自己的摘要。
        ///
        /// 实测依据：不做三级兜底时，115 个算子在面板上是**整行空白**，
        /// 现场看到空白只会得出一个结论——"这步没跑"。本方法绝不抛异常：
        /// 图已经算完了，不能因为整理展示把整批判成失败。
        /// </summary>
        public static List<ResultItem> CollectResults(IVisionTask task, Mat output = null, Mat input = null)
        {
            if (task == null) return new List<ResultItem>();

            if (task is IStructuredResult sr)
            {
                try
                {
                    var items = sr.LastResultItems;
                    if (items != null && items.Count > 0) return new List<ResultItem>(items);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("整理结构化结果失败：" + task.TaskName + " " + ex.Message);
                }
            }

            try
            {
                // 输入图尺寸是坐标的参照系：没有它，反射出来的中心点只能是两个数，
                // 点结果行就没法在图上定位（见 ResultProbe.AttachPositions）。
                int inW = input != null && !input.IsDisposed ? input.Cols : 0;
                int inH = input != null && !input.IsDisposed ? input.Rows : 0;
                var probed = ResultProbe.Probe(task, inW, inH);
                if (probed != null && probed.Count > 0) return probed;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("反射结果失败：" + task.TaskName + " " + ex.Message);
            }

            // 三级：输出图说明"产出了什么"，摘要说明"算子认为发生了什么"。两者都要：
            // 少了尺寸，看不出 ROI 裁错/缩放错；少了摘要，看不出"命中 6 处"这种语义结论。
            var fallback = new List<ResultItem>();
            try
            {
                if (output != null) fallback.Add(ResultProbe.DescribeOutput(output));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("描述输出失败：" + task.TaskName + " " + ex.Message);
            }

            if (task is IResultReporter rep)
            {
                try
                {
                    string summary = rep.LastSummary;
                    if (!string.IsNullOrWhiteSpace(summary)) fallback.Add(ResultItemText(summary));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("读取算子摘要失败：" + task.TaskName + " " + ex.Message);
                }
            }
            return fallback;
        }

        private static ResultItem ResultItemText(string summary) => R.Text("摘要", summary);

        public static string ToJson(IEnumerable<ChainStepData> steps)
            => JsonConvert.SerializeObject(steps ?? Enumerable.Empty<ChainStepData>(), Formatting.Indented);

        public static List<ChainStepData> FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<ChainStepData>();
            try
            {
                var list = JsonConvert.DeserializeObject<List<ChainStepData>>(json);
                if (list == null) return new List<ChainStepData>();
                // 手工编辑或损坏的链文件可能夹带 null 元素/缺少算子名：
                // 必须在加载阶段就报出具体步骤，不能静默跳过（跳过检测步骤会产出假 OK）
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] == null || string.IsNullOrWhiteSpace(list[i].OpName))
                        throw new InvalidOperationException($"算子链文件第 {i + 1} 步格式不合法：缺少算子名");
                }
                return list;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("算子链文件解析失败：" + ex.Message, ex);
            }
        }

        /// <summary>Mat → base64 PNG（模板随链一起存）</summary>
        public static string EncodeTemplate(Mat mat)
        {
            if (mat == null || mat.Empty()) return "";
            try
            {
                Cv2.ImEncode(".png", mat, out byte[] buf);
                return Convert.ToBase64String(buf);
            }
            catch { return ""; }
        }

        // ================================================================ 模板解码缓存

        /// <summary>
        /// base64 → 已解码模板。key 直接用 base64 字符串本身：
        /// step.TemplatePngBase64 本来就持有这个字符串，缓存只是多存一个引用（不额外占内存），
        /// 也就不存在"哈希碰撞命中别的模板"这种会在产线上判错图的风险。
        ///
        /// 为什么值得缓存：Linux OpenCV 4.11 实测，解码一张 1600x1200 的 PNG 模板 9.4ms
        /// 加 base64 解码 7.9ms，合计约 17ms（600x400 约 2.1ms，200x160 约 0.3ms）。
        /// 批量跑几千张时，template 是同一份、每张图却都要重新解一次：
        /// 3 个模板算子 × 500 张 × 17ms ≈ 25 秒纯解码开销，全部是重复劳动。
        /// </summary>
        private static readonly object TemplateCacheLock = new object();
        private static readonly Dictionary<string, Mat> TemplateCache = new(StringComparer.Ordinal);
        private static readonly Queue<string> TemplateCacheOrder = new();

        private static long TemplateCacheBytes;

        /// <summary>缓存条数上限（一条对应一个模板算子）</summary>
        private const int TemplateCacheMaxItems = 8;

        /// <summary>缓存总像素上限：单张模板再大也不进缓存，避免"缓存反而把内存顶上去"</summary>
        private const long TemplateCacheMaxBytes = 32L * 1024 * 1024;

        public static Mat DecodeTemplate(string base64)
        {
            if (string.IsNullOrWhiteSpace(base64)) return null;

            // 命中：给调用方一份独立拷贝（调用方在 finally 里 Dispose 模板，不能把缓存里的对象交出去）
            lock (TemplateCacheLock)
            {
                if (TemplateCache.TryGetValue(base64, out Mat hit) && hit != null && !hit.IsDisposed && !hit.Empty())
                    return hit.Clone();
            }

            Mat decoded;
            try
            {
                byte[] buf = Convert.FromBase64String(base64);
                decoded = Cv2.ImDecode(buf, ImreadModes.Color);
            }
            catch { return null; }
            if (decoded == null || decoded.Empty()) { decoded?.Dispose(); return null; }

            long bytes = (long)decoded.Rows * decoded.Cols * decoded.ElemSize();
            if (bytes <= TemplateCacheMaxBytes)
            {
                lock (TemplateCacheLock)
                {
                    if (!TemplateCache.ContainsKey(base64))
                    {
                        TrimTemplateCacheLocked(bytes);
                        TemplateCache[base64] = decoded.Clone();   // 缓存自持一份，返回值交给调用方
                        TemplateCacheOrder.Enqueue(base64);
                        TemplateCacheBytes += bytes;
                    }
                }
            }
            return decoded;
        }

        /// <summary>按"条数 + 总字节"双上限淘汰最旧的缓存（调用方已持 TemplateCacheLock）</summary>
        private static void TrimTemplateCacheLocked(long incomingBytes)
        {
            while (TemplateCache.Count > 0
                   && (TemplateCache.Count >= TemplateCacheMaxItems
                       || TemplateCacheBytes + incomingBytes > TemplateCacheMaxBytes))
            {
                if (TemplateCacheOrder.Count == 0) break;
                string old = TemplateCacheOrder.Dequeue();
                if (old == null || !TemplateCache.TryGetValue(old, out Mat m)) continue;
                TemplateCache.Remove(old);
                try
                {
                    TemplateCacheBytes -= (long)m.Rows * m.Cols * m.ElemSize();   // 先算字节再释放
                    m.Dispose();
                }
                catch { /* 已释放/空图：只影响计数，别在这里抛 */ }
            }
            if (TemplateCache.Count == 0) TemplateCacheBytes = 0;
        }

        /// <summary>
        /// 把绑定写进本步的数值参数数组。
        /// 返回 null = 全部成功；否则返回失败原因 —— 该步会被判失败，**不会**拿手填值继续跑：
        /// 参数没接上就算出结果，等于拿错数出良率，比直接报错更坏。
        /// applied 记实际写入的槽位数，note 是给结果面板看的"哪几个参数由上游传入"。
        /// </summary>
        public static string ApplyBindings(IList<ChainBinding> bindings, IList<ChainStepResult> done,
            int stepIndex, int[] values, out int applied, out string note)
        {
            applied = 0;
            note = "";
            if (bindings == null || bindings.Count == 0 || values == null) return null;

            var notes = new List<string>();
            for (int k = 0; k < bindings.Count; k++)
            {
                ChainBinding b = bindings[k];
                if (b == null) continue;
                if (b.SourceStep < 0 || b.SourceStep >= stepIndex)
                    return string.Format("绑定 {0}：来源步骤 {1} 不合法（只能引用本步之前的步骤）", k + 1, b.SourceStep + 1);
                if (done == null || b.SourceStep >= done.Count)
                    return string.Format("绑定 {0}：来源步骤 {1} 没有运行结果", k + 1, b.SourceStep + 1);
                ChainStepResult src = done[b.SourceStep];
                if (src == null || !src.Ok)
                    return string.Format("绑定 {0}：来源步骤 {1} 失败，没有可用结果项", k + 1, b.SourceStep + 1);
                if (b.Param < 0 || b.Param >= values.Length)
                    return string.Format("绑定 {0}：参数下标 {1} 越界（本步 {2} 个数值槽位）", k + 1, b.Param, values.Length);
                string key = (b.Key ?? "").Trim();
                if (key.Length == 0)
                    return string.Format("绑定 {0}：没有指定结果项", k + 1);
                if (!TryGetResultNumber(src.Results, key, out double raw, out string keyError))
                    return string.Format("绑定 {0}：{1}", k + 1, keyError);

                double scaled = raw * b.Scale + b.Offset;
                if (double.IsNaN(scaled) || double.IsInfinity(scaled))
                    return string.Format("绑定 {0}：换算结果不是有效数字", k + 1);
                int iv = scaled >= int.MaxValue ? int.MaxValue
                    : scaled <= int.MinValue ? int.MinValue
                    : (int)Math.Round(scaled, MidpointRounding.AwayFromZero);
                values[b.Param] = iv;
                applied++;
                notes.Add(string.Format("{0}←第{1}步·{2}={3}", b.Param, b.SourceStep + 1, key, iv));
            }
            note = string.Join("  ", notes);
            return null;
        }

        /// <summary>
        /// 从结构化结果里按名称取一个数值。取不到时必须分清两种原因：
        /// "没有这一项"（改名/选错步骤）和"这一项不是数字"（拿文字项接了数值槽位）。
        /// 只说一句"绑定失败"，现场无从下手。
        /// </summary>
        public static bool TryGetResultNumber(IList<ResultItem> items, string key, out double value, out string error)
        {
            value = 0;
            error = null;
            if (items == null || items.Count == 0)
            {
                error = "来源步骤没有结构化结果项（该算子不吐结果，或这一步没真正跑起来）";
                return false;
            }

            ResultItem hit = null;
            foreach (ResultItem it in items)
            {
                if (it != null && string.Equals((it.Name ?? "").Trim(), key, StringComparison.Ordinal)) { hit = it; break; }
            }
            if (hit == null)
            {
                var names = new List<string>();
                foreach (ResultItem it in items)
                    if (it != null && !string.IsNullOrWhiteSpace(it.Name)) names.Add(it.Name.Trim());
                error = names.Count == 0
                    ? string.Format("来源结果里没有可用的结果项（找不到「{0}」）", key)
                    : string.Format("来源结果里没有「{0}」，可选：{1}", key, string.Join("、", names));
                return false;
            }

            string text = (hit.Value ?? "").Trim();
            if (text.Length == 0)
            {
                error = string.Format("结果项「{0}」没有数值", key);
                return false;
            }
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                error = string.Format("结果项「{0}」不是数字（值：{1}），不能接到数值参数上", key, text);
                return false;
            }
            return true;
        }

        /// <summary>
        /// 依次执行整条链。input 的像素不会被修改（每步算子都会返回新图）。
        /// 返回**最后成功那一步**的输出（调用方负责释放）；全部失败或链为空时返回 null。
        /// error 非空表示中途出错（此时 results 里会带上出错那一步的信息）。
        /// </summary>
        public static Mat Run(IList<ChainStepData> steps, Mat input,
            out List<ChainStepResult> results, out string error)
        {
            results = new List<ChainStepResult>();
            error = null;
            if (steps == null || steps.Count == 0) { error = "算子链是空的"; return null; }
            if (input == null || input.Empty()) { error = "没有输入图像"; return null; }

            Mat current = input;
            Mat last = null;
            var temps = new List<Mat>();

            try
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    var step = steps[i];
                    if (step == null)
                    {
                        results.Add(new ChainStepResult { OpName = "", Ok = false, Summary = "空步骤" });
                        error = string.Format("第 {0} 步为空步骤", i + 1);
                        return last;
                    }
                    var row = new ChainStepResult { OpName = step.OpName };
                    results.Add(row);

                    var task = VisionTaskRegistry.GetTask(step.OpName);
                    if (task == null)
                    {
                        row.Ok = false;
                        row.Summary = "找不到算子";
                        error = string.Format("第 {0} 步的算子不存在：{1}", i + 1, step.OpName);
                        return last;
                    }

                    try
                    {
                        if (Automation.AutomationSupport.NeedsTemplate(task))
                        {
                            var tpl = DecodeTemplate(step.TemplatePngBase64);
                            if (tpl == null || tpl.Empty())
                            {
                                // 可选参考图的算子（枯叶噪声/镜头阴影校正）缺模板不阻断，按自参考方式继续；
                                // 必需模板的算子（模板匹配/图像拼接等）缺模板直接报错
                                if (Automation.AutomationSupport.TemplateRequired(task))
                                {
                                    row.Ok = false;
                                    row.Summary = "缺少模板图";
                                    error = string.Format("第 {0} 步（{1}）需要模板图，但算子链里没有", i + 1, step.OpName);
                                    tpl?.Dispose();
                                    return last;
                                }
                            }
                            else
                            {
                                temps.Add(tpl);
                                Automation.AutomationSupport.ApplyTemplate(task, tpl);
                            }
                        }

                        var sw = Stopwatch.StartNew();
                        // 文本参数注入：把链文件里的文本值写入算子的 NodeText（二维码内容等）
                        if (task is Automation.IStringParamTask sp)
                        {
                            var defs = task.ParamDescriptions;
                            int ti = -1;
                            for (int j = 0; j < (defs?.Length ?? 0); j++)
                                if (defs[j].TextDefault != null) { ti = j; break; }
                            sp.NodeText = (ti >= 0 && step.Texts != null && ti < step.Texts.Length && step.Texts[ti] != null)
                                ? step.Texts[ti] : "";
                        }
                        Mat inputForReport = current;   // 本步输入 = 结果项坐标的参照系（Execute 里会被覆盖）
                        // 参数绑定：先拿到本步的数值数组，把上游结果项写进去，最后才执行。
                        // 绑定失败必须阻断本步 —— 拿手填的旧值继续跑，出来的良率是假的。
                        int[] execValues = VisionHelper.FillParams(task, step.Values);
                        if (execValues == null) execValues = step.Values ?? Array.Empty<int>();
                        string bindError = ApplyBindings(step.Bindings, results, i, execValues, out int boundCount, out string bindNote);
                        if (bindError != null)
                        {
                            row.Ok = false;
                            row.Summary = "参数绑定失败：" + bindError;
                            error = string.Format("第 {0} 步（{1}）参数绑定失败：{2}", i + 1, step.OpName, bindError);
                            return last;
                        }
                        Mat output = task.Execute(current, execValues);
                        sw.Stop();

                        row.Ms = sw.ElapsedMilliseconds;
                        row.Summary = (task as IResultReporter)?.LastSummary ?? "";
                        if (boundCount > 0)
                        {
                            row.Summary = string.IsNullOrEmpty(row.Summary)
                                ? string.Format("{0} 个参数由上游传入（{1}）", boundCount, bindNote)
                                : string.Format("{0}；{1} 个参数由上游传入（{2}）", row.Summary, boundCount, bindNote);
                        }
                        row.Results = CollectResults(task, output, inputForReport);
                        row.Output = output;
                        current = output;
                        last = output;
                    }
                    catch (Exception ex)
                    {
                        row.Ok = false;
                        row.Summary = "失败：" + ex.Message;
                        error = string.Format("第 {0} 步（{1}）执行失败：{2}", i + 1, step.OpName, ex.Message);
                        return last;
                    }
                }
                return last;
            }
            finally
            {
                // 模板只是"注入用"的临时对象，执行完就该释放（各算子不会接管它的所有权）
                foreach (var t in temps) t?.Dispose();
            }
        }

        /// <summary>按"图像文件的扩展名"判断能不能处理（批量与拖放共用一份清单）</summary>
        public static readonly string[] ImageExtensions =
        [
            ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".raw",
        ];

        public static bool IsImageFile(string path)
        {
            string ext = (System.IO.Path.GetExtension(path) ?? "").ToLowerInvariant();
            if (ImageExtensions.Contains(ext)) return true;
            return Vision.RawCameraLoader.IsCameraRaw(path);
        }
    }
}
