using System;
using System.IO;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 相机取图：从采集页已连接的相机抓一帧，作为当前图像继续处理（USB / 海康 / 大恒都走同一入口）。
    ///
    /// 生产语义（重要）：取帧失败必须让本步失败。
    /// 早期版本失败时返回"上一张输入图"继续跑，产线上会拿陈旧帧判 OK（错判放行），已改为抛异常，
    /// 由链执行器标记该步 NG 并停止后续步骤。干跑模式（DryRun）不碰硬件。
    ///
    /// 「保存图片」：抓到的这一帧可以直接落到监视墙的看图目录里（文件名带位号），
    /// 现场就变成"相机拍一张 → 监视墙对应格子出现这张图"，不需要另外开一个存图程序。
    /// 存图失败**必须让本步失败**：这一节点声明的是"采集并上墙"，
    /// 图没落盘就等于这次采集没完成，静默继续会让监视墙看着像"这一件没拍"，追溯直接断链。
    /// （屏幕截图节点的存图只是顺带留档，所以那边只记一条说明、不让整轮崩，语义不同。）
    /// </summary>
    public class CameraGrabTask : IVisionTask, IResultReporter, IStringParamTask
    {
        public string TaskName => "相机取图";

        /// <summary>节点属性里的「文本」框 = 保存目录（留空 = <see cref="DefaultSaveDir"/>）；支持 {变量}</summary>
        public string NodeText { get; set; } = "";

        /// <summary>未使用（接口要求）</summary>
        public string NodeKey { get; set; } = "";

        /// <summary>本次真正写出的文件路径（未保存/干跑则为空）</summary>
        public string LastSavedPath { get; private set; }

        /// <summary>
        /// 文件名里插入位号用的全局变量名。
        /// 与监视墙"托盘阵列"用的是同一个词（位号），现场只要让这个变量等于格子位号（A1/A2…），
        /// 图就会出现在对应那一格 —— 不用再教现场记文件名规则。
        /// </summary>
        public const string SlotVariableName = "位号";

        /// <summary>
        /// 存图默认目录 = 程序目录下的「运行记录」，与监视墙默认看图目录**同一个地方**。
        /// 现场不填目录时，拍完直接上墙（监视墙顶部目录还指着别处时，在节点「保存目录」里填那个目录即可）。
        /// </summary>
        public static string DefaultSaveDir => Path.Combine(AppContext.BaseDirectory, "运行记录");

        public string LastSummary { get; private set; } = "";

        public TaskParamDesc[] ParamDescriptions =>
        [
            // 参数一律追加在末尾：参数在节点图 JSON 里按索引保存，插到中间会让老图全部错位
            new TaskParamDesc { ParamName = "保存图片 0否1是", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "保存图片:{0}", Group = "保存",
                Tip = "1 = 把这一帧存成文件，直接进监视墙。\n" +
                "文件名为 相机_{位号}_年月日_时分秒_毫秒.png：位号取全局变量【位号】的值（如 A1），\n" +
                "监视墙托盘模式按位号整词匹配，所以变量值要和格子的位号一字不差；\n" +
                "没有【位号】变量时只按时间戳命名（这时监视墙请用「目录第N新」而不是托盘模式）。\n" +
                "目录：节点属性里「保存目录」填（支持 {变量}）；留空 = 程序目录\\运行记录（监视墙默认目录）。\n" +
                "**存图失败会让本步失败**（这一节点就是采集并上墙，图没落盘不能算采到）。\n" +
                "干跑时不写文件，只在日志里说明本该存到哪里。" },
            new TaskParamDesc { ParamName = "保存格式（0无损 1高压缩 2位图）", Min = 0, Max = 2, DefaultValue = 0,
                DisplayFormat = "格式:{0}", Group = "保存",
                Tip = "PNG 无损（推荐留档）；JPG 体积小（监视墙照常能看）；BMP 最大但无压缩。" },
        ];

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            LastSavedPath = null;

            // 旧图里这个节点没有参数（数组为空），越界读会抛，按"不保存"处理
            bool save = paramValues != null && paramValues.Length > 0 && paramValues[0] == 1;
            int fmt = paramValues != null && paramValues.Length > 1 ? Math.Clamp(paramValues[1], 0, 2) : 0;

            if (AutomationContext.DryRun)
            {
                LastSummary = save
                    ? string.Format("相机取图: 干跑不执行（不访问相机）；本应保存到 {0}", ResolveDir())
                    : "相机取图: 干跑不执行（不访问相机）";
                return srcMat != null && !srcMat.Empty() ? srcMat.Clone() : new Mat();
            }

            using var frame = CommHub.TryGrabCamera();
            if (frame == null || frame.Empty())
            {
                var cam = CommHub.CurrentCamera();
                string why = cam == null ? "相机未连接（先在“采集”页连接相机）" : cam.Status;
                LastSummary = "相机取图: 失败 —— " + why;
                throw new InvalidOperationException("相机取图失败：" + why);
            }

            string saved = "";
            if (save)
            {
                string dir = ResolveDir();
                string slot = AutomationContext.TryGetVariable(SlotVariableName, out string v) ? (v ?? "").Trim() : "";
                if (!TrySaveFrame(frame, dir, fmt, slot, out string path, out string err))
                {
                    LastSummary = "相机取图: 已抓到 "
                        + string.Format("{0}x{1}，但存图失败 —— {2}", frame.Cols, frame.Rows, err);
                    throw new InvalidOperationException("相机取图存图失败：" + err + "（目录：" + dir + "）");
                }
                LastSavedPath = path;
                saved = "  已存 " + Path.GetFileName(path);
            }

            LastSummary = string.Format("相机取图: {0}x{1}{2}", frame.Cols, frame.Rows, saved);
            return frame.Clone();   // 返回独立帧：调用方负责释放
        }

        /// <summary>
        /// 保存目录：节点填了就用节点（支持 {变量}），没填用与监视墙一致的默认目录。
        /// 单独抽出来是为了"干跑日志里说的目录"和"真跑写入的目录"永远是同一个值。
        /// </summary>
        private string ResolveDir()
        {
            string text = (NodeText ?? "").Trim();
            return text.Length == 0 ? DefaultSaveDir : AutomationContext.ExpandVariables(text);
        }

        /// <summary>
        /// 把相机帧写成文件。文件名带毫秒时间戳 + 位号，且绝不覆盖已有文件
        /// （同一毫秒连拍、或者位号相同连着拍两件，都要各自留一张，不能让后一张盖掉前一张）。
        /// 返回 false 只给原因，由调用方决定怎么报（本节点是抛异常让该步 NG）。
        /// </summary>
        public static bool TrySaveFrame(Mat img, string dir, int fmt, string slot, out string path, out string error)
        {
            path = null;
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(dir)) { error = "保存目录为空"; return false; }
                Directory.CreateDirectory(dir);
                if (img == null || img.Empty()) { error = "图像为空"; return false; }

                string ext = fmt switch { 1 => ".jpg", 2 => ".bmp", _ => ".png" };
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                // 位号来自变量，可能被现场误写成带路径分隔符的内容：清掉非法字符，避免 writes 到别的目录
                string safeSlot = SafeToken(slot);
                string prefix = safeSlot.Length > 0 ? "相机_" + safeSlot + "_" : "相机_";
                string file = Path.Combine(dir, prefix + stamp + ext);
                for (int n = 2; File.Exists(file); n++)
                    file = Path.Combine(dir, string.Format("{0}{1}_{2}{3}", prefix, stamp, n, ext));

                if (!VisionHelper.ImWriteUnicode(file, img)) { error = "写入失败（目录是否可写?）"; return false; }
                path = file;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>文件名里的位号片段：只留字母数字与下划线横线，其余一律换成下划线</summary>
        private static string SafeToken(string slot)
        {
            if (string.IsNullOrWhiteSpace(slot)) return "";
            var sb = new System.Text.StringBuilder(slot.Length);
            foreach (char c in slot.Trim())
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            return sb.ToString();
        }
    }
}
