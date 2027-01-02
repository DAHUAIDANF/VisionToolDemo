using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using OpenCvSharp;

namespace VisionToolDemo.Vision
{
    /// <summary>批量处理里的一行结果</summary>
    public sealed class BatchRow
    {
        public string File = "";
        public bool Ok;
        public long Ms;
        public string Summary = "";
        public string OutPath = "";
        public string Error = "";

        /// <summary>本次运行的逐步骤结果（含结构化结果项）。导出报表要用</summary>
        public List<ChainStepResult> Steps = new();

        /// <summary>
        /// 判定（OK/NG/—）。口径与结果面板**同一个** ResultReport：任何一步失败或任何一项 NG 即 NG；
        /// 一个判定项都没有时是"—"（不下结论），不是"OK"。
        /// 现场最忌讳两张表对同一张图给出不同结论，所以这里不另写一套判断。
        /// </summary>
        public string Verdict = "—";

        public int OkCount;
        public int NgCount;

        /// <summary>
        /// 续跑（断点续跑）时本轮**没有再跑**的文件：输出目录里已经有它的结果图。
        /// 这类行不参与判定与失败统计（判它是 OK 还是 NG 没有意义：本轮根本没算），
        /// 但必须留在结果表里——否则班长对着表找不到这张图，会以为漏跑了。
        /// </summary>
        public bool Skipped;
    }

    /// <summary>
    /// 批量处理：对一个文件夹里的每张图跑同一条算子链，结果图另存并生成报告。
    ///
    /// 与旧界面一致的行为：
    ///   · 结果图存到「输出目录」，默认 <输入目录>\处理结果；
    ///   · 生成「批量处理报告.txt」（逐文件：结果、耗时、摘要、失败原因）；
    ///   · .raw 裸数据用同一套参数（一批共用），相机 RAW 自动解码。
    /// 与旧界面的差别：这里跑的是**算子链文件**，不依赖任何界面状态，因此也能在无人值守下用。
    /// </summary>
    public static class BatchProcessor
    {
        /// <summary>默认输出子目录名（与旧界面一致）</summary>
        public const string DefaultOutputFolderName = "处理结果";

        public const string ReportFileName = "批量处理报告.txt";

        /// <summary>
        /// 报表目录：与结果图同目录（自选输出目录，或输入目录下的「处理结果」）。
        ///
        /// 报表**不能**写输入目录：现场输入目录常是相机落盘目录或只读共享盘（写不进去 = 报告丢失），
        /// 而且报告混进源图里，下一批会被一起打包/清盘带走，还容易被当成"又多出一堆图片"。
        /// </summary>
        public static string ResolveReportDir(string inputDir, string outputDir)
            => string.IsNullOrWhiteSpace(outputDir) ? Path.Combine(inputDir, DefaultOutputFolderName) : outputDir;

        /// <summary>
        /// 跑一批。progress(已完成数, 总数, 当前文件) 可为 null。
        /// report 返回报告全文；reportPath 返回报告文件路径（写失败时为空）。
        /// resume=true 表示断点续跑：输出目录里已有「同名_结果.png」的图片直接跳过（夜班几千张跑到一半断了，
        /// 重启后不必从头再来，也不必靠人工挪文件）。
        /// </summary>
        public static List<BatchRow> Run(string inputDir, string outputDir,
            IList<ChainStepData> chain, RawImageParams rawParams,
            Action<int, int, string> progress, out string report, out string reportPath,
            CancellationToken cancel = default, bool resume = false)
        {
            report = "";
            reportPath = "";
            var rows = new List<BatchRow>();

            if (!Directory.Exists(inputDir))
            {
                report = "输入文件夹不存在：" + inputDir;
                AppLog.Warn("批量处理未开始：" + report);
                return rows;
            }
            if (chain == null || chain.Count == 0)
            {
                report = "算子链是空的：先在视觉页搭好链并导出，或在这里选一个算子链文件";
                AppLog.Warn("批量处理未开始：" + report);
                return rows;
            }

            string outRoot = ResolveReportDir(inputDir, outputDir);
            try { Directory.CreateDirectory(outRoot); }
            catch (Exception ex)
            {
                report = "建不了输出目录：" + ex.Message;
                AppLog.Warn("批量处理未开始：" + report, ex);
                return rows;
            }

            var files = Directory.GetFiles(inputDir)
                .Where(OperatorChain.IsImageFile)
                // 排除本软件自己的结果图（xxx_结果.png）：输出目录被选成输入目录时，
                // 第二次跑会把上一轮的结果图也当源图 —— 结果套结果，判读全乱
                .Where(f => !Path.GetFileNameWithoutExtension(f)
                    .EndsWith("_结果", StringComparison.Ordinal))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (files.Count == 0)
            {
                report = "该文件夹里没有可处理的图片（支持 jpg/jpeg/png/bmp/tif/tiff/webp/raw 与相机 RAW）";
                AppLog.Warn("批量处理未开始：" + report);
                return rows;
            }

            var swAll = Stopwatch.StartNew();
            for (int i = 0; i < files.Count; i++)
            {
                if (cancel.IsCancellationRequested) break;   // 已处理部分仍走下面的导出与报告
                string file = files[i];
                progress?.Invoke(i, files.Count, Path.GetFileName(file));

                string baseName = Path.GetFileNameWithoutExtension(file);
                // 结果图扩展名跟全局设置（默认 .jpg）。传"不带扩展名"的基路径给存盘函数，
                // 它按当前设置补齐，这样设置改了也不会写出两个扩展名的同名结果。
                string resultBasePath = Path.Combine(outRoot, baseName + "_结果");
                string resultPath = resultBasePath + ImageSaveFormat.Extension;

                // 断点续跑：上一轮已经出过结果图的，不再重算。
                // 注意只在**结果图真的存在**时跳过——半路断电留下的空文件/0 字节文件不算，
                // 那种文件继续跑才有意义（判它"已完成"等于把坏结果当成品交给现场）。
                // 同时认 .jpg/.png 两种：用户中途切了存图格式，上一轮出的 PNG 结果不该被重跑一遍。
                string existingResult = resume
                    ? new[] { resultBasePath + ".jpg", resultBasePath + ".png" }.FirstOrDefault(IsFinishedResult)
                    : null;
                if (existingResult != null)
                {
                    rows.Add(new BatchRow
                    {
                        File = Path.GetFileName(file),
                        Skipped = true,
                        OutPath = existingResult,
                        Verdict = "—",
                        Summary = "续跑：结果图已存在，本轮跳过",
                    });
                    continue;
                }

                var row = new BatchRow { File = Path.GetFileName(file) };
                var sw = Stopwatch.StartNew();
                Mat src = null;
                Mat result = null;
                List<ChainStepResult> stepResults = null;
                try
                {
                    if (!TryLoadImage(file, rawParams, out src, out string loadErr))
                    {
                        row.Error = loadErr;
                    }
                    else
                    {
                        result = OperatorChain.Run(chain, src, out List<ChainStepResult> steps, out string runErr);
                        stepResults = steps;
                        row.Ms = sw.ElapsedMilliseconds;
                        row.Summary = steps.Count > 0 ? steps[steps.Count - 1].Summary : "";
                        if (!string.IsNullOrEmpty(runErr)) row.Error = runErr;
                        else row.Ok = result != null;

                        // 判定走界面同一套口径（任何一步失败/任何一项 NG 即 NG；无判定项为 —）
                        row.Steps = steps ?? new List<ChainStepResult>();
                        var rep = ResultReport.Build(row.Steps, double.NaN, row.Ms);
                        row.Verdict = rep.VerdictText;
                        row.OkCount = rep.OkCount;
                        row.NgCount = rep.NgCount;

                        if (result != null && !result.Empty())
                        {
                            // 存盘失败要显性化（原来只接 ImWrite 的 false 不接，写不出去也判 OK）
                            if (ImageSaveFormat.TrySave(result, resultBasePath, out string written))
                                row.OutPath = written;
                            else
                                row.Error = "结果图保存失败：" + resultBasePath + ImageSaveFormat.Extension;
                        }
                    }
                }
                catch (Exception ex)
                {
                    row.Error = ex.Message;
                }
                finally
                {
                    src?.Dispose();
                    // result 是算子返回的新图，存完即可释放（不是输入的一部分）
                    if (result != null && !ReferenceEquals(result, src)) result.Dispose();
                    // 中间步骤的输出图只服务于后续步骤与结果项坐标，导出不使用图像：
                    // 不在这里逐张释放，批量时原生内存会随图片数×步骤数持续增长
                    if (stepResults != null)
                    {
                        var disposed = new HashSet<Mat>();
                        foreach (var st in stepResults)
                        {
                            Mat img = st?.Output;
                            if (img == null || ReferenceEquals(img, src) || ReferenceEquals(img, result)) continue;
                            if (disposed.Add(img))
                            {
                                img.Dispose();
                                // 释放后把引用置空：行数据还要留在 rows 里导出，谁再摸这张图
                                // 只会得到 null，而不是 ObjectDisposedException 把导出带崩
                                st.Output = null;
                            }
                        }
                    }
                    sw.Stop();
                    if (row.Ms == 0) row.Ms = sw.ElapsedMilliseconds;
                }

                rows.Add(row);
            }
            swAll.Stop();
            progress?.Invoke(files.Count, files.Count, "");

            string csvPath = WriteCsv(rows, outRoot);
            string xlsxPath = WriteXlsx(rows, outRoot);
            report = BuildReport(inputDir, outRoot, chain, rows, swAll.ElapsedMilliseconds, csvPath, xlsxPath);
            try
            {
                reportPath = Path.Combine(outRoot, ReportFileName);
                // 原子写：夜班跑几千张，报告写一半就断电等于整批白跑（失败清单也跟着废）
                SafeFile.WriteAllText(reportPath, report, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                reportPath = "";
                AppLog.Warn("批量报告写盘失败（结果仍在界面上，可另行导出）", ex);
            }

            // 一次批量可能几千张：只落一条汇总，逐张明细在报告与失败清单里（逐张写会把日志刷爆）
            int failedCount = 0, ngCount = 0, skippedCount = 0;
            string firstFails = "";
            foreach (var r in rows)
            {
                if (r.Skipped) { skippedCount++; continue; }
                if (!string.IsNullOrEmpty(r.Error))
                {
                    failedCount++;
                    if (failedCount <= 3)
                        firstFails += (firstFails.Length > 0 ? "；" : "") + r.File + " → " + r.Error;
                }
                if (r.Verdict == "NG") ngCount++;
            }
            int processedCount = rows.Count - skippedCount;
            string summary = string.Format(
                "批量处理结束：{0} 张（续跑跳过 {1}），失败 {2}，NG {3}，共 {4} ms，输出 {5}{6}",
                processedCount, skippedCount, failedCount, ngCount, swAll.ElapsedMilliseconds, outRoot,
                cancel.IsCancellationRequested ? "（已中止，剩余未处理）" : "");
            if (failedCount == 0)
                AppLog.Info(summary);
            else if (processedCount > 0 && failedCount == processedCount)
                // 全军覆没基本是环境/配置错（图读不出来、模型没加载），按 ERROR 记，别再当"个别坏图"
                AppLog.Error(summary + "；失败示例：" + firstFails);
            else
                AppLog.Warn(summary + "；失败示例：" + firstFails);
            return rows;
        }

        /// <summary>
        /// 结果图是否算"这一张已经处理完成"。只认存在且非空：断电/崩溃会留下 0 字节的 png，
        /// 续跑时把它当成完成品，等于把一张坏图交给现场，比重跑贵得多。
        /// </summary>
        public static bool IsFinishedResult(string resultPath)
        {
            try
            {
                var fi = new FileInfo(resultPath);
                return fi.Exists && fi.Length > 0;
            }
            catch { return false; }
        }

        /// <summary>单文件加载：普通图片 / 裸 .raw / 相机 RAW</summary>
        public static bool TryLoadImage(string path, RawImageParams rawParams, out Mat mat, out string error)
        {
            mat = null;
            error = null;
            try
            {
                if (RawCameraLoader.IsCameraRaw(path))
                    return RawCameraLoader.TryLoad(path, out mat, out error);

                if (string.Equals(Path.GetExtension(path), ".raw", StringComparison.OrdinalIgnoreCase))
                {
                    if (rawParams == null)
                    {
                        error = "这是裸 .raw 数据，需要先给定宽高/位深等参数（视觉页打开时会弹参数框，批量会用最近一次的参数）";
                        return false;
                    }
                    return RawImageLoader.TryLoad(path, rawParams, out mat, out error);
                }

                // 用 Unchanged 读取，16 位深度图（灰度 16U）原样保留，供 3D 深度算子
                // （伪彩/点云/体素/高度）使用；否则默认 ImreadModes.Color 会把 16bit 图
                // 降成 8U，导致所有 3D 深度算子"输入不是 16U 深度图"直接跳过。
                mat = VisionHelper.ImReadUnicode(path, ImreadModes.Unchanged);
                if (mat == null || mat.Empty())
                {
                    error = "读不出图像（格式不支持或文件损坏）";
                    return false;
                }

                // 16U 灰度深度图：保留原类型
                if (mat.Type() == MatType.CV_16UC1)
                    return true;

                // 其余统一成 8U 3 通道（与原先 ImreadModes.Color 行为一致）
                if (mat.Channels() == 4)
                {
                    Mat bgr = mat.CvtColor(ColorConversionCodes.BGRA2BGR);
                    mat.Dispose();
                    mat = bgr;
                }
                else if (mat.Type() != MatType.CV_8UC3)
                {
                    Mat conv;
                    if (mat.Channels() == 1)
                        conv = mat.CvtColor(ColorConversionCodes.GRAY2BGR);
                    else
                    {
                        conv = new Mat();
                        mat.ConvertTo(conv, MatType.CV_8UC3);
                    }
                    mat.Dispose();
                    mat = conv;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static string BuildReport(string inputDir, string outputDir,
            IList<ChainStepData> chain, List<BatchRow> rows, long totalMs, string csvPath, string xlsxPath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("批量处理报告  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("输入目录：" + inputDir);
            sb.AppendLine("输出目录：" + outputDir);
            if (!string.IsNullOrEmpty(xlsxPath)) sb.AppendLine("结果表(XLSX)：" + xlsxPath);
            if (!string.IsNullOrEmpty(csvPath)) sb.AppendLine("结果表(CSV)：" + csvPath);
            sb.AppendLine("算子链：" + string.Join(" → ", chain.Select(s => s.OpName)));
            int skipped = rows.Count(r => r.Skipped);
            int processed = rows.Count - skipped;
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "共 {0} 个文件：本轮处理 {1}，续跑跳过 {2}（结果图已存在）；处理部分判定 OK {3}，NG {4}，无判定 {5}；运行成败 成功 {6} / 失败 {7}；总耗时 {8}ms",
                rows.Count, processed, skipped,
                rows.Count(r => !r.Skipped && r.Verdict == "OK"),
                rows.Count(r => !r.Skipped && r.Verdict == "NG"),
                rows.Count(r => !r.Skipped && r.Verdict == "—"),
                rows.Count(r => !r.Skipped && r.Ok),
                rows.Count(r => !r.Skipped && !r.Ok), totalMs));
            if (skipped > 0)
                sb.AppendLine("说明：续跑模式下「跳过」的文件本轮没有重新计算，判定栏记为 —（沿用上一轮产物），不参与上面的 OK/NG 统计。");
            sb.AppendLine(new string('=', 72));
            foreach (var r in rows)
            {
                if (r.Skipped)
                {
                    // 跳过行只报一件事：这张本轮没动、结果图在哪。不写摘要/判定，避免被误读成本轮结论
                    sb.AppendLine("[跳过] " + r.File + "  续跑：结果图已存在，本轮未重算");
                    if (!string.IsNullOrWhiteSpace(r.OutPath)) sb.AppendLine("      结果：" + r.OutPath);
                    continue;
                }

                // 一行给结论：判定在前（现场第一眼看这个），运行成败在后（区分"跑完但判定 NG"与"根本没跑成"）
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "[{0}] {1}  {2}ms  运行{3}  OK {4} / NG {5}",
                    r.Verdict, r.File, r.Ms, r.Ok ? "成功" : "失败", r.OkCount, r.NgCount));

                // 最紧余量：这一件里离超差最近的那一项（余量率最小）。班长问"哪件最危险"就看这个数
                if (TryTightest(r.Steps, out double tightPct, out string tightName))
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "      最紧余量 {0}%（{1}）", TightText(tightPct), tightName));

                foreach (var st in r.Steps)
                {
                    foreach (var it in st.Results ?? new List<ResultItem>())
                    {
                        if (it == null) continue;
                        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "      {0} = {1}{2}  [{3}]",
                            it.Name, it.Value, it.Unit, it.StateText));
                    }
                }

                if (!string.IsNullOrWhiteSpace(r.Summary)) sb.AppendLine("      摘要：" + r.Summary);
                if (!string.IsNullOrWhiteSpace(r.OutPath)) sb.AppendLine("      结果：" + r.OutPath);
                if (!string.IsNullOrWhiteSpace(r.Error)) sb.AppendLine("      原因：" + r.Error);
            }
            return sb.ToString();
        }

        public const string CsvFileName = "批量结果.csv";

        public const string XlsxFileName = "批量结果.xlsx";

        /// <summary>
        /// 生成工作簿（两张表：明细 + 判定汇总）。
        ///
        /// 为什么两张表：明细是"每个数值从哪来"的可追证，一图多行的长表透视即得任意宽表；
        /// 判定汇总才是班长/质检真正先看的那一眼（这张图合格没有、几项 NG、节拍多少）。
        /// 只有明细没有汇总，等于把 3 万行长表丢给现场自己数。
        /// </summary>
        public static XlsxWriter.Sheet[] BuildWorkbook(IList<BatchRow> rows)
        {
            var list = (rows ?? Array.Empty<BatchRow>()).Where(r => r != null).ToList();

            var detail = new XlsxWriter.Sheet("明细");
            detail.Add("文件", "判定", "节拍ms", "步骤", "算子", "项目", "值", "单位", "公差", "余量", "状态", "原因");
            foreach (var r in list)
            {
                bool any = false;
                var steps = r.Steps ?? new List<ChainStepResult>();
                for (int si = 0; si < steps.Count; si++)
                {
                    var st = steps[si];
                    if (st == null) continue;
                    foreach (var it in st.Results ?? new List<ResultItem>())
                    {
                        if (it == null) continue;
                        any = true;
                        detail.Add(r.File, r.Verdict, r.Ms.ToString(CultureInfo.InvariantCulture),
                            (si + 1).ToString(CultureInfo.InvariantCulture), st.OpName,
                            it.Name, it.Value, it.Unit, it.LimitText, it.MarginText, it.StateText, r.Error ?? "");
                    }
                }
                if (!any)
                    detail.Add(r.File, r.Verdict, r.Ms.ToString(CultureInfo.InvariantCulture),
                        "", "", r.Skipped ? "（续跑跳过）" : "（无结果项）", r.Summary ?? "", "", "", "", "", r.Error ?? "");
            }

            var summary = new XlsxWriter.Sheet("判定汇总");
            summary.Add("文件", "判定", "步骤数", "OK项", "NG项", "节拍ms", "最紧余量%", "最紧项", "结果图", "原因");
            foreach (var r in list)
            {
                bool hasTight = TryTightest(r.Steps, out double tightPct, out string tightName);
                summary.Add(r.File, r.Verdict,
                    ((r.Steps?.Count) ?? 0).ToString(CultureInfo.InvariantCulture),
                    r.OkCount.ToString(CultureInfo.InvariantCulture),
                    r.NgCount.ToString(CultureInfo.InvariantCulture),
                    r.Ms.ToString(CultureInfo.InvariantCulture),
                    hasTight ? TightText(tightPct) : "—",
                    hasTight ? tightName : "",
                    r.OutPath ?? "", r.Error ?? "");
            }

            // 合计行放在最后：现场要的是"这批良率/节拍"，不该让他自己拉公式（也不该另开一张表）。
            // 续跑跳过的张数单列：良率分母只能是"本轮真算过"的件数，把跳过的算进去等于虚报产量。
            int skipped = list.Count(r => r.Skipped);
            var counted = list.Where(r => !r.Skipped).ToList();
            int okFiles = counted.Count(r => r.Verdict == "OK");
            int ngFiles = counted.Count(r => r.Verdict == "NG");
            long totalMs = counted.Sum(r => r.Ms);
            summary.Add("合计（处理 " + counted.Count.ToString(CultureInfo.InvariantCulture)
                    + " 个，续跑跳过 " + skipped.ToString(CultureInfo.InvariantCulture) + " 个）",
                string.Format(CultureInfo.InvariantCulture, "OK {0} / NG {1} / 无判定 {2}",
                    okFiles, ngFiles, counted.Count - okFiles - ngFiles),
                "", counted.Sum(r => r.OkCount).ToString(CultureInfo.InvariantCulture),
                counted.Sum(r => r.NgCount).ToString(CultureInfo.InvariantCulture),
                totalMs.ToString(CultureInfo.InvariantCulture), "", "");

            return new[] { detail, summary };
        }

        /// <summary>写 xlsx，返回路径；失败返回空串（报表写不出去不能把整批判成失败）</summary>
        public static string WriteXlsx(IList<BatchRow> rows, string dir)
        {
            try
            {
                string path = Path.Combine(dir, XlsxFileName);
                // 先写临时文件再替换：第三方写入器直接写目标文件，断电会留一个打不开的 xlsx
                string tmp = path + ".tmp";
                XlsxWriter.Write(tmp, BuildWorkbook(rows));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                return path;
            }
            catch (Exception ex)
            {
                AppLog.Warn("批量 xlsx 报表写盘失败（txt/csv 报告不受影响）", ex);
                return "";
            }
        }

        /// <summary>
        /// 把结构化结果导出成 CSV（长表：一行一个结果项）。
        ///
        /// 为什么是长表而不是"一行一图、列是项目名"：算子链是可变的，不同链的项目名完全不同，
        /// 宽表每次都要改表头，下游的透视/脚本全得跟着改；长表结构永远不变，透视一下就成任意宽表。
        ///
        /// 编码必须是 UTF-8 **带 BOM**：不带 BOM 的 CSV 用 Excel 打开中文全是乱码，
        /// 而现场十有八九是双击用 Excel 看这张表。
        /// </summary>
        public static string BuildCsv(IList<BatchRow> rows)
        {
            var sb = new StringBuilder();
            sb.Append("文件,判定,节拍ms,步骤,算子,项目,值,单位,公差,余量,状态,原因\r\n");

            foreach (var r in rows ?? Array.Empty<BatchRow>())
            {
                if (r == null) continue;

                bool any = false;
                var steps = r.Steps ?? new List<ChainStepResult>();
                for (int si = 0; si < steps.Count; si++)
                {
                    var st = steps[si];
                    if (st == null) continue;
                    foreach (var it in st.Results ?? new List<ResultItem>())
                    {
                        if (it == null) continue;
                        any = true;
                        sb.Append(string.Join(",", new[]
                        {
                            Csv(r.File), Csv(r.Verdict), r.Ms.ToString(CultureInfo.InvariantCulture),
                            (si + 1).ToString(CultureInfo.InvariantCulture), Csv(st.OpName),
                            Csv(it.Name), Csv(it.Value), Csv(it.Unit),
                            Csv(it.LimitText), Csv(it.MarginText),
                            Csv(it.StateText), Csv(r.Error),
                        })).Append("\r\n");
                    }
                }

                // 没有结果项的也要留一行：否则这张表里"少了某个文件"，看不出是没跑还是没结果
                if (!any)
                {
                    sb.Append(string.Join(",", new[]
                    {
                        Csv(r.File), Csv(r.Verdict), r.Ms.ToString(CultureInfo.InvariantCulture),
                        "", "", r.Skipped ? "（续跑跳过）" : "（无结果项）", Csv(r.Summary), "", "", "", "", Csv(r.Error),
                    })).Append("\r\n");
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// 找一件工件里"最先撞线"的那一项：余量率（余量/公差）最小者。
        /// 为什么用比率而不是绝对余量：一条链里同时有 px、%、mm、计数项，
        /// "还差 2px"和"还差 0.5%"没法直接比大小，化成相对公差的比例才能排序。
        /// 超差项的余量是负数，比率自然也是负的，所以它一定排在最前 —— 正好是现场想先看的。
        /// </summary>
        private static bool TryTightest(IEnumerable<ChainStepResult> steps, out double ratioPct, out string which)
        {
            ratioPct = double.NaN;
            which = "";
            bool found = false;
            foreach (var st in steps ?? Enumerable.Empty<ChainStepResult>())
            {
                if (st == null) continue;
                foreach (var it in st.Results ?? new List<ResultItem>())
                {
                    if (it == null) continue;
                    double ratio = it.MarginRatio;
                    if (double.IsNaN(ratio)) continue;
                    if (!found || ratio < ratioPct)
                    {
                        ratioPct = ratio;
                        which = it.Name;
                        found = true;
                    }
                }
            }
            ratioPct *= 100.0;
            return found;
        }

        /// <summary>余量率文本：一位小数、四舍五入（不用 F1 的银行家舍入，1.25% 要报成 1.3% 而不是 1.2%）</summary>
        private static string TightText(double pct)
            => Math.Round(pct, 1, MidpointRounding.AwayFromZero)
                .ToString("F1", CultureInfo.InvariantCulture);

        /// <summary>写 CSV 文件，返回路径；失败返回空串（不能因为报表写不出去把整批判失败）</summary>
        public static string WriteCsv(IList<BatchRow> rows, string dir)
        {
            try
            {
                string path = Path.Combine(dir, CsvFileName);
                // BOM 必须保留（Excel 双击打开中文不乱码），原子写不影响编码
                SafeFile.WriteAllText(path, BuildCsv(rows), new UTF8Encoding(true));
                return path;
            }
            catch (Exception ex)
            {
                AppLog.Warn("批量 CSV 报表写盘失败（txt 报告不受影响）", ex);
                return "";
            }
        }

        /// <summary>CSV 字段转义：含逗号/引号/换行的必须整体加引号，引号自身要成对</summary>
        private static string Csv(string s)
        {
            s ??= "";
            if (s.IndexOf(',') < 0 && s.IndexOf('"') < 0 && s.IndexOf('\n') < 0 && s.IndexOf('\r') < 0)
                return s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
    }
}
