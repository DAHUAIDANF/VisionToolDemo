using System.IO;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 训练集加载方式的判定与说明（页面显示"当前模式"、训练前校验、异常文案共用一处）。
    ///
    /// 以前"标注模式/子文件夹模式"是页面里的一个隐藏字段：改了训练集目录它还留着上次的标注模式，
    /// 点「开始训练」就在后台抛"没有 标注.json"，界面上只看到一句"数据加载失败"。
    /// 把判定集中到这里，至少能保证：同样的目录，界面提示与真正加载用同一把尺子。
    /// </summary>
    public static class TrainMode
    {
        /// <summary>标注文件名（训练目录内）</summary>
        public const string AnnotFile = "标注.json";

        /// <summary>这个目录里有没有 标注.json（有才能按标注框训练）</summary>
        public static bool HasAnnotations(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return false;
            try { return File.Exists(Path.Combine(dir, AnnotFile)); }
            catch { return false; }
        }

        /// <summary>模式的中文说明（直接显示在训练页"训练集目录"下方）</summary>
        public static string Describe(bool annotated)
            => annotated
                ? "当前模式：标注训练集（读 标注.json 里的框与标签）"
                : "当前模式：子文件夹 = 类别（每个子文件夹一类；要按标注框训练，请先保存标注或点「加载标注」）";
    }
}
