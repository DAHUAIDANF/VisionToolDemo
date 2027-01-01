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
        /// <summary>断点续跑时该文件已有结果图、本次未重复处理</summary>
        public bool Skipped;
        public long Ms;
        public string Summary = "";
        public string OutPath = "";
        public string Error = "";
    }

    /// <summary>
    /// 批量的生产选项（都有安全默认值，不传就是原来的行为）：
    ///   · 可取消：产线上跑错目录/参数时能当场停，不用杀进程；
    ///   · 断点续跑：已有结果图跳过，几万张跑到一半中断后重跑不必从头再来；
    ///   · 报告增量落盘：每 N 个文件刷新一次，中途断电/崩溃也留有前一半的检测记录；
    ///   · 失败清单 CSV：现场只需要失败项时，直接给质检/工艺一份可筛选的表。
    /// </summary>
    public sealed class BatchOptions
    {
        /// <summary>取消标记（点「停止」或关闭窗口时置位）</summary>
        public CancellationToken Cancel;

        /// <summary>跳过已有结果图（断点续跑）</summary>
        public bool SkipExisting;

        /// <summary>每处理多少个文件刷新一次报告；&lt;=0 表示只在结束时写</summary>
        public int ReportFlushEvery = 20;

        /// <summary>额外输出「失败清单.csv」（有失败才有文件）</summary>
        public bool WriteFailureList = true;
    }

    /// <summary>
    /// 批量处理：对一个文件夹里的每张图跑同一条算子链，结果图另存并生成报告。
    ///
    /// 行为：
    ///   · 结果图存到「输出目录」，默认 &lt;输入目录&gt;\处理结果；
    ///   · 报告写到**输出目录**（输入目录常是只读的生产图库/网络盘，原来写输入目录会失败）；
    ///   · .raw 裸数据用同一套参数（一批共用），相机 RAW 自动解码；
    ///   · 单张失败不中断整批，失败原因逐条记入报告与日志。
    ///
    /// 与旧界面的差别：这里跑的是**算子链文件**，不依赖任何界面状态，因此也能在无人值守下用。
    /// </summary>
    public static class BatchProcessor
    {
        /// <summary>默认输出子目录名（与旧界面一致）</summary>
        public const string DefaultOutputFolderName = "处理结果";

        public const string ReportFileName = "批量处理报告.txt";

        public const string FailureListFileName = "失败清单.csv";

        /// <summary>
        /// 跑一批。progress(已完成数, 总数, 当前文件) 可为 null。
        /// report 返回报告全文；reportPath 返回报告文件路径（写失败时为空）。
        /// </summary>
        public static List<BatchRow> Run(string inputDir, string outputDir,
            IList<ChainStepData> chain, RawImageParams rawParams,
            Action<int, int, string> progress, out string report, out string reportPath)
            => Run(inputDir, outputDir, chain, rawParams, progress, out report, out reportPath, null);

        /// <summary>带生产选项的批量处理（取消/续跑/增量报告）</summary>
        public static List<BatchRow> Run(string inputDir, string outputDir,
            IList<ChainStepData> chain, RawImageParams rawParams,
            Action<int, int, string> progress, out string report, out string reportPath,
            BatchOptions options)
        {
            options ??= new BatchOptions();
            report = "";
            reportPath = "";
            var rows = new List<BatchRow>();

            if (!Directory.Exists(inputDir))
            {
                report = "输入文件夹不存在：" + inputDir;
                return rows;
            }
            if (chain == null || chain.Count == 0)
            {
                report = "算子链是空的：先在视觉页搭好链并导出，或在这里选一个算子链文件";
                return rows;
            }

            // 开跑前先整体校验一次：缺模板/算子名错要在"几张图"时就暴露，而不是几千张之后
            string chainError = OperatorChain.Validate(chain);
            if (chainError != null)
            {
                report = "算子链检查不通过：" + chainError;
                AppLog.Error("批量处理：算子链检查不通过 —— " + chainError);
                return rows;
            }

            string outRoot = string.IsNullOrWhiteSpace(outputDir)
                ? Path.Combine(inputDir, DefaultOutputFolderName)
                : outputDir;
            try { Directory.CreateDirectory(outRoot); }
            catch (Exception ex)
            {
                report = "建不了输出目录：" + ex.Message;
                AppLog.Error("批量处理：建输出目录失败 " + outRoot, ex);
                return rows;
            }

            List<string> files;
            try
            {
                files = Directory.GetFiles(inputDir)
                    .Where(OperatorChain.IsImageFile)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                report = "读取输入目录失败：" + ex.Message;
                AppLog.Error("批量处理：读取输入目录失败 " + inputDir, ex);
                return rows;
            }

            if (files.Count == 0)
            {
                report = "该文件夹里没有可处理的图片（支持 jpg/jpeg/png/bmp/tif/tiff/webp/raw 与相机 RAW）";
                return rows;
            }

            reportPath = Path.Combine(outRoot, ReportFileName);
            AppLog.Info(string.Format(CultureInfo.InvariantCulture,
                "批量处理开始：{0} 张，输入 {1}，输出 {2}，算子链 {3} 步，跳过已有 {4}",
                files.Count, inputDir, outRoot, chain.Count, options.SkipExisting ? "是" : "否"));

            var swAll = Stopwatch.StartNew();
            bool cancelled = false;
            int lastFlushAt = 0;

            for (int i = 0; i < files.Count; i++)
            {
                if (options.Cancel.IsCancellationRequested) { cancelled = true; break; }

                string file = files[i];
                progress?.Invoke(i, files.Count, Path.GetFileName(file));

                var row = new BatchRow { File = Path.GetFileName(file) };
                string outPath = Path.Combine(outRoot, Path.GetFileNameWithoutExtension(file) + "_结果.png");

                // 断点续跑：结果图已存在且非空 → 直接算作完成（不算失败，也不重复耗时）
                if (options.SkipExisting && File.Exists(outPath))
                {
                    try
                    {
                        if (new FileInfo(outPath).Length > 0)
                        {
                            row.Ok = true;
                            row.Skipped = true;
                            row.Summary = "已有结果图，跳过";
                            row.OutPath = outPath;
                            rows.Add(row);
                            continue;
                        }
                    }
                    catch { /* 文件属性读不到就当没跳过，正常处理 */ }
                }

                var sw = Stopwatch.StartNew();
                Mat src = null;
                Mat result = null;
                try
                {
                    if (!TryLoadImage(file, rawParams, out src, out string loadErr))
                    {
                        row.Error = loadErr;
                    }
                    else
                    {
                        result = OperatorChain.Run(chain, src, out List<ChainStepResult> steps, out string runErr);
                        row.Ms = sw.ElapsedMilliseconds;
                        row.Summary = steps.Count > 0 ? steps[steps.Count - 1].Summary : "";
                        if (!string.IsNullOrEmpty(runErr)) row.Error = runErr;
                        else row.Ok = result != null;

                        if (result != null && !result.Empty())
                        {
                            row.OutPath = outPath;
                            try { Cv2.ImWrite(row.OutPath, result); }
                            catch (Exception ex) { row.Error = "结果图保存失败：" + ex.Message; }
                        }
                    }
                }
                catch (Exception ex)
                {
                    row.Error = ex.Message;
                    AppLog.Error("批量处理：文件 " + file + " 异常", ex);
                }
                finally
                {
                    src?.Dispose();
                    // result 是算子返回的新图，存完即可释放（不是输入的一部分）
                    if (result != null && !ReferenceEquals(result, src)) result.Dispose();
                    sw.Stop();
                    if (row.Ms == 0) row.Ms = sw.ElapsedMilliseconds;
                }

                if (!row.Ok && !string.IsNullOrWhiteSpace(row.Error))
                    AppLog.Warn("批量处理：失败 " + row.File + " —— " + row.Error);

                rows.Add(row);

                // 增量落盘：长批次跑到一半停电/崩溃，前一半的检测记录也还在（原来只在全部跑完才写）
                if (options.ReportFlushEvery > 0 && rows.Count - lastFlushAt >= options.ReportFlushEvery)
                {
                    lastFlushAt = rows.Count;
                    TryWriteReport(reportPath, BuildReport(inputDir, outRoot, chain, rows, swAll.ElapsedMilliseconds,
                        files.Count, false, false));
                }
            }

            swAll.Stop();
            progress?.Invoke(rows.Count, files.Count, "");

            report = BuildReport(inputDir, outRoot, chain, rows, swAll.ElapsedMilliseconds,
                files.Count, cancelled, true);
            if (cancelled) AppLog.Warn(string.Format(CultureInfo.InvariantCulture,
                "批量处理被取消：已处理 {0}/{1}", rows.Count, files.Count));

            if (!TryWriteReport(reportPath, report)) reportPath = "";

            if (options.WriteFailureList) TryWriteFailureList(outRoot, rows);

            AppLog.Info(string.Format(CultureInfo.InvariantCulture,
                "批量处理结束：共 {0}，成功 {1}，跳过 {2}，失败 {3}，总耗时 {4}ms{5}",
                rows.Count, rows.Count(r => r.Ok && !r.Skipped), rows.Count(r => r.Skipped),
                rows.Count(r => !r.Ok), swAll.ElapsedMilliseconds, cancelled ? "（已取消）" : ""));

            return rows;
        }

        /// <summary>写报告（失败只记日志，不让报告写不出去拖垮整批结果）</summary>
        private static bool TryWriteReport(string path, string content)
        {
            try
            {
                SafeFile.WriteAllText(path, content, Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Warn("批量处理：报告写入失败 " + path + " —— " + ex.Message);
                return false;
            }
        }

        /// <summary>失败清单 CSV（供质检/工艺用 Excel 筛选）</summary>
        private static void TryWriteFailureList(string outRoot, List<BatchRow> rows)
        {
            var bad = rows.Where(r => !r.Ok).ToList();
            if (bad.Count == 0) return;

            var sb = new StringBuilder();
            sb.AppendLine("文件,原因,耗时ms");
            foreach (var r in bad)
            {
                sb.Append(Csv(r.File)).Append(',').Append(Csv(r.Error)).Append(',')
                  .Append(r.Ms.ToString(CultureInfo.InvariantCulture)).AppendLine();
            }

            try
            {
                SafeFile.WriteAllText(Path.Combine(outRoot, FailureListFileName), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                AppLog.Warn("批量处理：失败清单写入失败 —— " + ex.Message);
            }
        }

        private static string Csv(string s)
        {
            s ??= "";
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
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
                mat = Cv2.ImRead(path, ImreadModes.Unchanged);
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

        private static string BuildReport(string inputDir, string outputDir,
            IList<ChainStepData> chain, List<BatchRow> rows, long totalMs,
            int totalFiles, bool cancelled, bool finished)
        {
            int ok = rows.Count(r => r.Ok && !r.Skipped);
            int skipped = rows.Count(r => r.Skipped);
            int bad = rows.Count(r => !r.Ok);
            long sumMs = rows.Where(r => !r.Skipped).Sum(r => r.Ms);

            var sb = new StringBuilder();
            sb.AppendLine("批量处理报告  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                          + (finished ? (cancelled ? "（已取消，部分结果）" : "") : "（处理中，中间快照）"));
            sb.AppendLine("输入目录：" + inputDir);
            sb.AppendLine("输出目录：" + outputDir);
            sb.AppendLine("算子链：" + string.Join(" → ", chain.Select(s => s.OpName)));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "共 {0} 个文件：已处理 {1}，成功 {2}，跳过 {3}，失败 {4}，总耗时 {5}ms，平均 {6}ms/张",
                totalFiles, rows.Count, ok, skipped, bad, totalMs,
                rows.Count(r => !r.Skipped) > 0 ? sumMs / rows.Count(r => !r.Skipped) : 0));
            sb.AppendLine(new string('=', 72));
            foreach (var r in rows)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "[{0}] {1}  {2}ms",
                    r.Ok ? (r.Skipped ? "跳过" : "OK") : "NG", r.File, r.Ms));
                if (!string.IsNullOrWhiteSpace(r.Summary)) sb.AppendLine("      摘要：" + r.Summary);
                if (!string.IsNullOrWhiteSpace(r.OutPath)) sb.AppendLine("      结果：" + r.OutPath);
                if (!string.IsNullOrWhiteSpace(r.Error)) sb.AppendLine("      原因：" + r.Error);
            }
            if (cancelled) sb.AppendLine("（操作员中途停止，未处理的文件未计入）");
            return sb.ToString();
        }
    }
}
