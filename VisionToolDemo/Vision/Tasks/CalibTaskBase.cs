using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Calib;
using VisionToolDemo.Vision.Production;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// "像素 → 机械坐标"标定类算子的公共部分（九点标定 / 手眼标定）。
    ///
    /// 为什么不复刻现有「标定」算子的活法：那个算子只算一个 mm/px 比例尺，
    /// 产线上机械手要的是"这个像素点对应的机械位置是多少毫米、转了几度"——
    /// 比例尺给不出平移与旋转，交不出去。
    ///
    /// 本类只做三件公共事：
    ///   ① 不消费输入图（标定是离线示教，不依赖当前画面），但又不能破坏
    ///      "输入图 → 输出图"的链契约，所以原图透传；
    ///   ② 把 <see cref="CalibSolution"/> 统一变成结果面板能看的行（含公差/余量）；
    ///   ③ 把 6 参数变换写成 JSON（换产品时换一份文件，不用重新示教）。
    /// 数学全在 <see cref="PointPairCalib"/>（纯函数，可单测）。
    /// </summary>
    public abstract class CalibTaskBase : VisionTaskBase, IStructuredResult, IStringParamTask
    {
        /// <summary>本次标定是否已写入全局坐标变换（下游可据此换算机械坐标）</summary>
        public bool RobotStored { get; private set; }

        /// <summary>节点文本槽（视觉链里注入）：点对文件路径</summary>
        public string NodeText { get; set; } = "";

        /// <summary>未使用（接口要求）</summary>
        public string NodeKey { get; set; } = "";

        /// <summary>本次读到的点对（供界面/下游取用）</summary>
        public IReadOnlyList<CalibPair> LastPairs { get; private set; } = Array.Empty<CalibPair>();

        /// <summary>本次求得的变换（失败时为 null）</summary>
        public Affine2D Affine { get; protected set; }

        /// <summary>残差均方根（mm）；NaN=没算</summary>
        public double RmsError { get; private set; } = double.NaN;

        /// <summary>最大单点残差（mm）</summary>
        public double MaxError { get; private set; } = double.NaN;

        /// <summary>本次是否通过残差判定（没设上限时 = 求解是否成功）</summary>
        public bool Passed { get; protected set; }

        /// <summary>本次写出的变换文件（空=没写）</summary>
        public string WrittenFile { get; private set; } = "";

        /// <summary>本次使用的残差上限（μm，0=不判）</summary>
        public int LimitUmUsed { get; private set; }

        /// <summary>本次输出单位：0=毫米、1=像素</summary>
        public int UnitModeUsed { get; private set; }

        /// <summary>标定是离线示教，不需要当前画面</summary>
        protected override bool RequiresImage => false;

        /// <summary>文件名后缀与 JSON 里的 kind（"nine-point" / "hand-eye"）</summary>
        protected abstract string Kind { get; }

        /// <summary>
        /// 把点对文件解析成明文路径：文本槽优先，其次 <see cref="NodeText"/>。
        /// 支持相对路径（相对程序目录），现场常把示教表放在 exe 旁边。
        /// </summary>
        protected string ResolvePairPath(string slot)
        {
            string p = (slot ?? "").Trim();
            if (p.Length == 0) p = (NodeText ?? "").Trim();
            if (p.Length == 0) return "";
            if (Path.IsPathRooted(p)) return p;
            return Path.Combine(AppContext.BaseDirectory, p);
        }

        /// <summary>
        /// 统一收尾：写摘要、存结果、按需写变换文件。返回透传的原图（链上继续往下走）。
        /// </summary>
        protected Mat Report(Mat srcMat, CalibSolution sol, string pairPath,
                            int unitMode, int limitUm, bool writeFile)
        {
            LastPairs = Array.Empty<CalibPair>();
            Affine = sol != null && sol.Ok ? sol.Transform : null;
            RmsError = sol?.RmsError ?? double.NaN;
            MaxError = sol?.MaxError ?? double.NaN;
            UnitModeUsed = unitMode == 1 ? 1 : 0;
            LimitUmUsed = Math.Max(0, limitUm);
            WrittenFile = "";
            Passed = false;

            Mat passthrough = srcMat != null && !srcMat.IsDisposed && !srcMat.Empty() ? srcMat.Clone() : new Mat();

            string unit = UnitModeUsed == 1 ? "px" : "mm";
            double k = UnitModeUsed == 1 && sol?.Transform != null && sol.Transform.ScaleX > 1e-9
                ? 1.0 / sol.Transform.ScaleX : 1.0;

            if (sol == null || !sol.Ok)
            {
                LastSummary = TaskName + ": 未标定 —— " + (sol?.Error ?? "点对为空");
                return passthrough;
            }

            double rms = RmsError * k;
            double max = MaxError * k;
            bool hasLimit = LimitUmUsed > 0;
            double limit = hasLimit ? LimitUmUsed / 1000.0 * k : double.NaN;
            Passed = !hasLimit || RmsError <= LimitUmUsed / 1000.0;

            // 标定成功即"整条线生效"：写进全局坐标变换，后续算子/节点用 CalibrationStore
            // 就能把像素换成机械坐标（标定算子实例与下游实例不是同一个对象，只能走全局）。
            // 残差超上限时依然写入，但判定是 NG —— 界面上"NG 却已生效"正好提醒现场去复核，
            // 而"悄悄不生效"会让下游拿不到坐标又不报错，更难查。
            RobotStored = CalibrationStore.SetRobot(sol.Transform, TaskName);

            // 换产品时换一份变换文件：文件跟着点对表放在同目录，名字固定可预判
            if (writeFile && !string.IsNullOrWhiteSpace(pairPath))
            {
                try
                {
                    string dir = Path.GetDirectoryName(pairPath);
                    string name = Path.GetFileNameWithoutExtension(pairPath);
                    string outPath = Path.Combine(string.IsNullOrEmpty(dir) ? AppContext.BaseDirectory : dir,
                        name + "-" + Kind + ".json");
                    var o = sol.Transform.ToJson(Kind);
                    o["pointCount"] = sol.PointCount;
                    o["rmsMm"] = RmsError;
                    o["maxMm"] = MaxError;
                    o["sourceFile"] = pairPath;
                    o["savedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    SafeFile.WriteAllText(outPath, o.ToString());
                    WrittenFile = outPath;
                    AuditLog.Write(TaskName + "写变换文件", outPath + " / " + sol.PointCount + " 组点对");
                }
                catch (Exception ex)
                {
                    AppLog.Warn(TaskName + " 写变换文件失败：" + pairPath, ex);
                    WrittenFile = "";
                }
            }

            LastSummary = string.Format(
                "{0}: {1} —— {2} 组点对，缩放 {3:F5}/{4:F5} {5}/像素，旋转 {6:F3}°，残差 {7:F4}{5}（最大 {8:F4}{5}）{9}{10}",
                TaskName, Passed ? "OK" : (hasLimit ? "NG（残差超上限）" : "完成"),
                sol.PointCount,
                sol.Transform.ScaleX * k, sol.Transform.ScaleY * k,
                unit,
                sol.Transform.RotationDeg,
                rms, max,
                hasLimit ? string.Format("，上限 {0:F4}{1}", limit, unit) : "，未设上限不判",
                WrittenFile.Length > 0 ? "\n变换文件：" + WrittenFile : "");

            return passthrough;
        }

        /// <summary>
        /// 结构化结果：点对数 / 缩放 / 旋转 / 镜像 / 残差（带公差与余量）/ 判定 / 变换文件。
        /// 没数据时给"—"而不是 0：0 组点对和"还没标定"在现场是两件事。
        /// </summary>
        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(10);
                list.Add(R.Text("标定类型", TaskName));
                if (Affine == null)
                {
                    list.Add(R.Int("点对数", 0, "组"));
                    list.Add(R.Text("判定", "—（还没有可用的标定点对）"));
                    list.Add(R.Text("说明", LastSummary));
                    return list;
                }

                string unit = UnitModeUsed == 1 ? "px" : "mm";
                double k = UnitModeUsed == 1 && Affine.ScaleX > 1e-9 ? 1.0 / Affine.ScaleX : 1.0;
                bool hasLimit = LimitUmUsed > 0;
                var st = Passed ? ResultState.Ok : ResultState.Ng;

                list.Add(R.Int("点对数", LastPairs.Count > 0 ? LastPairs.Count : 0, "组"));
                list.Add(R.Num("缩放（横）", Affine.ScaleX * k, unit + "/像素", 5));
                list.Add(R.Num("缩放（纵）", Affine.ScaleY * k, unit + "/像素", 5));
                list.Add(R.Num("旋转角", Affine.RotationDeg, "°", 3));
                list.Add(R.Text("镜像", Affine.Determinant < 0 ? "是（图像与机械手性相反）" : "否"));

                if (hasLimit)
                    list.Add(R.NumMax("残差均方根", RmsError * k, LimitUmUsed / 1000.0 * k, unit, 4, st));
                else
                    list.Add(R.Num("残差均方根", RmsError * k, unit, 4));
                list.Add(R.Num("最大残差", MaxError * k, unit, 4));

                list.Add(hasLimit
                    ? R.Flag("判定", Passed)
                    : R.Text("判定", "—（未设残差上限，不判）"));
                list.Add(R.Text("全局换算", RobotStored
                    ? "已生效（下游换算机械坐标可用）"
                    : "未生效（变换退化，行列式接近 0）"));
                list.Add(R.Text("变换文件", WrittenFile.Length > 0 ? WrittenFile : "未写（参数里关掉了）"));
                list.Add(R.Text("说明", LastSummary));
                return list;
            }
        }

        /// <summary>公共的参数说明（两个标定算子共用前 3 个参数的含义）</summary>
        protected static TaskParamDesc LimitParam() => new TaskParamDesc
        {
            ParamName = "判定残差上限（千分之一毫米）",
            Min = 0, Max = 100000, DefaultValue = 0,
            DisplayFormat = "残差上限:{0}", Group = "判定",
            Tip = "标定残差均方根的上限，单位 0.001mm（0=不判，只算不判）。\n" +
                  "现场经验：视野 200mm 内、9 点标定，残差 ≤0.05mm（填 50）算合格；\n" +
                  "超过 0.2mm 一般是有个点示教错了，或相机/机械手坐标系方向反了。",
        };

        protected static TaskParamDesc UnitParam() => new TaskParamDesc
        {
            ParamName = "输出单位 0毫米 1像素",
            Min = 0, Max = 1, DefaultValue = 0,
            DisplayFormat = "输出单位:{0}", Group = "输出",
            Tip = "0（默认）= 缩放与残差按毫米显示（机械坐标系单位）；\n" +
                  "1 = 换算回像素显示（排查「是算法抖还是标定不准」时用）。",
        };

        protected static TaskParamDesc WriteFileParam() => new TaskParamDesc
        {
            ParamName = "写变换文件 0不写 1写",
            Min = 0, Max = 1, DefaultValue = 1,
            DisplayFormat = "写变换文件:{0}", Group = "输出",
            Tip = "1（默认）= 标定成功后把 6 参数变换写成 JSON，放在点对表同目录、同名加后缀。\n" +
                  "换产品时换一份文件即可，不必重新示教；0 = 只算不落盘（调试用）。",
        };

        protected static TaskParamDesc MinPairsParam() => new TaskParamDesc
        {
            ParamName = "最少点对数",
            Min = 3, Max = 50, DefaultValue = 3,
            DisplayFormat = "最少点对数:{0}", Group = "标定",
            Tip = "少于这个组数就判「点对不够」，不参与求解。\n" +
                  "九点标定建议 3（点多自然更稳，参数只是下限）；手眼标定建议 3 组以上且不要共线。",
        };

        protected static TaskParamDesc PairFileParam() => new TaskParamDesc
        {
            ParamName = "点对文件",
            Min = 0, Max = 0, DefaultValue = 0,
            TextDefault = "",
            DisplayFormat = "点对文件:{0}", Group = "标定",
            Tip = "示教表 CSV 路径（相对路径按程序目录解析）。每行一组：像素X,像素Y,机械X,机械Y\n" +
                  "分隔符可用逗号/制表符/空格，# 开头为注释。九点标定建议 9 行，覆盖视野四角+中心。",
        };

        /// <summary>读点对（带"文件没填"的提示），失败返回 null 并写摘要</summary>
        protected List<CalibPair> LoadPairs(string slot, int minPairs)
        {
            string path = ResolvePairPath(slot);
            if (path.Length == 0)
            {
                LastSummary = TaskName + ": 未标定 —— 请在上方「点对文件」里填示教表路径";
                return null;
            }
            if (!PointPairCalib.TryReadFile(path, out var pairs, out string err))
            {
                LastSummary = TaskName + ": 未标定 —— " + err;
                return null;
            }
            if (pairs.Count < Math.Max(3, minPairs))
            {
                LastSummary = string.Format("{0}: 未标定 —— 只有 {1} 组点对，参数要求至少 {2} 组",
                    TaskName, pairs.Count, Math.Max(3, minPairs));
                return null;
            }
            LastPairs = pairs;
            return pairs;
        }
    }
}
