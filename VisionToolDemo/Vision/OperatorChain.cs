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
    /// <summary>
    /// 一条"参数绑定"：把上游某一步的结果项，按比例换算后写进本步的某个数值参数。
    ///
    /// 这就是商业视觉软件里"下游工具的输入端子接上游工具的输出"的最小实现：
    /// 例如"圆拟合"算出的直径，直接作为"位置度"判定的标称值；或者"模板匹配"的中心 X
    /// 直接作为"卡尺"的起始位置，不用人工抄数。
    ///
    /// 为什么用"步骤下标 + 结果项名称"而不是端口对象：链文件是给人看、给现场改的 JSON，
    /// 下标与名称都是可读的；真做端口图再引一层节点 ID，文件反而没法手改。
    /// </summary>
    public sealed class ChainBinding
    {
        /// <summary>本步第几个数值参数（Values 的下标）</summary>
        public int Param { get; set; }

        /// <summary>上游步骤下标（0 基，必须小于本步下标）</summary>
        public int SourceStep { get; set; }

        /// <summary>上游结果项名称，如"中心X""匹配分数"</summary>
        public string Key { get; set; } = "";

        /// <summary>换算系数（结果 × Scale + Offset），用于 px→mm 之类的单位换算</summary>
        public double Scale { get; set; } = 1.0;

        public double Offset { get; set; }
    }

    public sealed class ChainStepData
    {
        public string OpName { get; set; } = "";
        public int[] Values { get; set; } = Array.Empty<int>();

        /// <summary>文本参数值（与 Values 槽位一一对应；仅 TextDefault 参数槽位有值，其余为 null）。
        /// 旧链文件没有该字段时为 null，执行时按空文本处理。</summary>
        public string[] Texts { get; set; }

        /// <summary>模板/参考图（PNG 的 base64；空 = 这个算子不需要模板）</summary>
        public string TemplatePngBase64 { get; set; } = "";

        /// <summary>参数绑定（下游引用上游结果）；旧链文件没有该字段，为 null</summary>
        public List<ChainBinding> Bindings { get; set; }
    }

    /// <summary>一步的执行结果</summary>
    public sealed class ChainStepResult
    {
        public string OpName = "";
        public long Ms;
        public string Summary = "";
        public bool Ok = true;
        public Mat Output;

        /// <summary>本步的结构化结果（算子未实现 IStructuredResult 时为空列表）</summary>
        public List<ResultItem> Results = new List<ResultItem>();
    }

    /// <summary>
    /// 算子链：一串"算子 + 参数（+模板）"，以及把它们依次跑完的能力。
    ///
    /// 为什么把它从界面里抽出来：视觉页（人工调）和批量处理（跑文件夹）用的是**同一条链**，
    /// 而且链要能存成文件给别人用/给无人值守用。界面只管编辑，执行语义在这里。
    /// </summary>
    public static class OperatorChain
    {
        public static string ToJson(IEnumerable<ChainStepData> steps)
            => JsonConvert.SerializeObject(steps ?? Enumerable.Empty<ChainStepData>(), Formatting.Indented);

        public static List<ChainStepData> FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<ChainStepData>();
            try
            {
                var list = JsonConvert.DeserializeObject<List<ChainStepData>>(json);
                return list ?? new List<ChainStepData>();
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

        public static Mat DecodeTemplate(string base64)
        {
            if (string.IsNullOrWhiteSpace(base64)) return null;
            try
            {
                byte[] buf = Convert.FromBase64String(base64);
                return Cv2.ImDecode(buf, ImreadModes.Color);
            }
            catch { return null; }
        }

        /// <summary>
        /// 依次执行整条链。input 的像素不会被修改（每步算子都会返回新图）。
        /// 返回**最后成功那一步**的输出（调用方负责释放）；全部失败或链为空时返回 null。
        /// error 非空表示中途出错（此时 results 里会带上出错那一步的信息）。
        /// 注意：results 里**只有最后一步**保留输出图（Output），中间步骤的图在执行时已释放（Output = null），
        /// 这样批量长跑不会把非托管内存堆到爆；需要中间图请用视觉页逐步查看。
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
                        int[] values = step.Values ?? Array.Empty<int>();
                        if (step.Bindings != null && step.Bindings.Count > 0)
                        {
                            int[] bound = (int[])values.Clone();
                            string bindErr = ApplyBindings(step.Bindings, results, i, bound);
                            if (bindErr != null)
                            {
                                row.Ok = false;
                                row.Summary = bindErr;
                                error = string.Format("第 {0} 步（{1}）参数绑定失败：{2}", i + 1, step.OpName, bindErr);
                                return last;
                            }
                            values = bound;
                        }
                        Mat output = task.Execute(current, values);
                        sw.Stop();

                        row.Ms = sw.ElapsedMilliseconds;
                        row.Summary = (task as IResultReporter)?.LastSummary ?? "";
                        row.Results = CollectResults(task);
                        row.Output = output;

                        // 中间结果就地释放：批量跑几百上千张时，每一步都留一张全尺寸大图，
                        // OpenCvSharp 的像素内存是非托管的，托管 GC 收不到，只能等终结器兜底；
                        // 表现为“跑越多越慢、RAM 一路涨”，几千张 5MP 图能吃掉数十 GB。
                        // 这里只保留最后一步（作为返回值），并清空上一步的 Output 字段，避免悬垂引用。
                        // 注意：个别算子对"无操作"分支会把输入原样返回（视觉页里也有同样的防护）。
                        // 这种情况下 output 与 current 是同一个对象，释放 current 就等于释放了结果，
                        // 下一步会拿到已释放的 Mat——必须先判引用相等再决定释放谁。
                        if (!ReferenceEquals(current, input) && !ReferenceEquals(output, current))
                        {
                            current.Dispose();
                            if (results.Count >= 2) results[results.Count - 2].Output = null;
                        }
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

        /// <summary>
        /// 解析参数绑定（把上游结果写进本步参数）。返回 null=成功，否则为失败原因。
        ///
        /// 取值来源是本轮**已经执行过**的步骤的结构化结果（IStructuredResult），
        /// 所以下游必须接在上游之后（SourceStep 越界或指到自己都算错链，直接报错而不是猜个值）。
        /// 解析失败（结果项不存在、值不是数字、参数下标越界）时宁可让这一步失败，
        /// 也不能拿默认值继续跑——产线上"用了错数值还判 OK"比"报错停机"危险得多。
        /// </summary>
        public static string ApplyBindings(IList<ChainBinding> bindings, IList<ChainStepResult> done,
            int stepIndex, int[] values)
        {
            if (bindings == null) return null;
            for (int b = 0; b < bindings.Count; b++)
            {
                var bind = bindings[b];
                if (bind == null) continue;
                if (bind.SourceStep < 0 || bind.SourceStep >= stepIndex)
                    return string.Format("绑定 {0} 的来源步骤 {1} 无效（必须小于本步 {2}）", b + 1, bind.SourceStep, stepIndex);
                if (bind.SourceStep >= done.Count)
                    return string.Format("绑定 {0} 的来源步骤 {1} 尚未执行", b + 1, bind.SourceStep);
                if (bind.Param < 0 || values == null || bind.Param >= values.Length)
                    return string.Format("绑定 {0} 的参数下标 {1} 越界（本步共 {2} 个参数）",
                        b + 1, bind.Param, values?.Length ?? 0);

                var src = done[bind.SourceStep];
                ResultItem hit = null;
                if (src?.Results != null)
                {
                    for (int k = 0; k < src.Results.Count; k++)
                    {
                        if (string.Equals(src.Results[k]?.Name, bind.Key, StringComparison.Ordinal)) { hit = src.Results[k]; break; }
                    }
                }
                if (hit == null)
                    return string.Format("上游第 {0} 步没有名为「{1}」的结果项", bind.SourceStep + 1, bind.Key);

                if (!double.TryParse(hit.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                    return string.Format("上游结果「{0}」的值不是数字：{1}", bind.Key, hit.Value);

                double v = num * bind.Scale + bind.Offset;
                if (double.IsNaN(v) || double.IsInfinity(v))
                    return string.Format("上游结果「{0}」换算后不是有效数值", bind.Key);
                values[bind.Param] = (int)Math.Round(Math.Clamp(v, int.MinValue, int.MaxValue));
            }
            return null;
        }

        /// <summary>
        /// 取算子的结构化结果（未实现 IStructuredResult 的算子返回空列表）。
        ///
        /// 视觉页与批量处理都要用，所以放在这里而不是各自写一份：
        /// 两边对"结果长什么样"的理解必须一致，否则同一张图在两个页面看到的数值会不同。
        /// </summary>
        public static List<ResultItem> CollectResults(IVisionTask task)
        {
            if (task is IStructuredResult sr)
            {
                try
                {
                    var items = sr.LastResultItems;
                    if (items != null && items.Count > 0) return new List<ResultItem>(items);
                }
                catch (Exception ex)
                {
                    // 结果整理失败不能影响链的执行（图已经算完了，别因为展示失败把整批判成失败）
                    AppLog.Warn("整理结构化结果失败：" + task?.TaskName, ex);
                }
            }

            // 兜底：目前只有少数算子接了结构化输出，其余算子若返回空表，
            // 结果面板就是一张空网格，现场会误以为"这一步没执行"。
            // 有文字摘要的就把摘要顶上，至少能看出跑到哪、算了什么。
            if (task is IResultReporter rep)
            {
                try
                {
                    string summary = rep.LastSummary;
                    if (!string.IsNullOrWhiteSpace(summary))
                        return new List<ResultItem> { R.Text("摘要", summary) };
                }
                catch (Exception ex)
                {
                    AppLog.Warn("读取算子摘要失败：" + task?.TaskName, ex);
                }
            }
            return new List<ResultItem>();
        }

        /// <summary>
        /// 执行前校验整条链（批量开跑前先查一遍）。
        ///
        /// 为什么要有：现场一条链跑几千张，若第 7 步缺模板或算子名拼错，
        /// 原来的行为是"每张图都失败一次"，白跑几小时才知道；这里一次查完，
        /// 直接把问题挡在开跑之前，错误信息也指向具体哪一步。
        /// 返回 null 表示通过，否则为可读的错误文本。
        /// </summary>
        public static string Validate(IList<ChainStepData> steps)
        {
            if (steps == null || steps.Count == 0) return "算子链是空的";

            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (step == null || string.IsNullOrWhiteSpace(step.OpName))
                    return string.Format("第 {0} 步没有指定算子", i + 1);

                var task = VisionTaskRegistry.GetTask(step.OpName);
                if (task == null)
                    return string.Format("第 {0} 步的算子不存在：{1}", i + 1, step.OpName);

                // 参数绑定：只能指向上游步骤，参数下标必须落在本步参数个数内
                if (step.Bindings != null)
                {
                    for (int b = 0; b < step.Bindings.Count; b++)
                    {
                        var bind = step.Bindings[b];
                        if (bind == null) continue;
                        if (bind.SourceStep < 0 || bind.SourceStep >= i)
                            return string.Format("第 {0} 步（{1}）的参数绑定 {2} 指向了不存在的上游步骤 {3}（必须小于本步序号）",
                                i + 1, step.OpName, b + 1, bind.SourceStep);
                        if (bind.Param < 0)
                            return string.Format("第 {0} 步（{1}）的参数绑定 {2} 下标为负数", i + 1, step.OpName, b + 1);
                        if (string.IsNullOrWhiteSpace(bind.Key))
                            return string.Format("第 {0} 步（{1}）的参数绑定 {2} 没有指定结果项名称", i + 1, step.OpName, b + 1);
                    }
                }

                if (Automation.AutomationSupport.NeedsTemplate(task)
                    && Automation.AutomationSupport.TemplateRequired(task))
                {
                    if (string.IsNullOrWhiteSpace(step.TemplatePngBase64))
                        return string.Format("第 {0} 步（{1}）需要模板图，但算子链里没有", i + 1, step.OpName);

                    // 模板可能因为链文件被手工编辑/传输截断而损坏，解码一次即可确认
                    using Mat tpl = DecodeTemplate(step.TemplatePngBase64);
                    if (tpl == null || tpl.Empty())
                        return string.Format("第 {0} 步（{1}）的模板图已损坏或为空，请重新设模板", i + 1, step.OpName);
                }
            }
            return null;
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
