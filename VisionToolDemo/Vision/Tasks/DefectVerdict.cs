using System;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 缺陷类算子共用的"良品分数线"：**数量上限 + 面积占比上限**。
    ///
    /// 为什么单独抽出来：Lens缺陷 / 表面划伤 / 脏污坏点 三个算子原来都只报
    /// "检出 N 处"，面板上既不是 OK 也不是 NG，判不判全靠人看 —— 一片镜片上
    /// 检出 1 个麻点和 50 个麻点显示的东西一模一样。三个算子各判一套的话，
    /// 同一个 N 在不同算子里结论会不一致，所以口径只写这一份。
    ///
    /// 口径：
    ///   · 填了上限 → 按上限判 OK/NG（数量取 ≤、面积取 ≤）
    ///   · 没填上限 → **完全没缺陷才给 OK**，有缺陷但没标准给 Info（"—"），
    ///     不替现场拍板；这是为了不出现"检出 12 处也显示 OK"的假良品
    /// </summary>
    public static class DefectVerdict
    {
        /// <summary>数量判定。limit ≤ 0 表示不设分数线</summary>
        public static ResultState CountState(int count, int limit)
        {
            if (limit > 0) return count <= limit ? ResultState.Ok : ResultState.Ng;
            return count == 0 ? ResultState.Ok : ResultState.Info;
        }

        /// <summary>面积占比判定。limitPercent ≤ 0 表示不设分数线；NaN 视为"没测出来"</summary>
        public static ResultState AreaState(double areaPercent, double limitPercent)
        {
            if (double.IsNaN(areaPercent) || double.IsInfinity(areaPercent)) return ResultState.Info;
            if (limitPercent > 0) return areaPercent <= limitPercent + 1e-12 ? ResultState.Ok : ResultState.Ng;
            return areaPercent <= 0 ? ResultState.Ok : ResultState.Info;
        }

        /// <summary>整体判定：任一超限即 NG；两项都合格才是 OK；其余 Info</summary>
        public static ResultState Overall(ResultState countState, ResultState areaState)
        {
            if (countState == ResultState.Ng || areaState == ResultState.Ng) return ResultState.Ng;
            if (countState == ResultState.Ok && areaState == ResultState.Ok) return ResultState.Ok;
            if (countState == ResultState.Ok && areaState == ResultState.Info) return ResultState.Ok;
            return ResultState.Info;
        }

        /// <summary>
        /// 参数「面积占比上限x1000」→ 百分数。用千分之一做单位是因为
        /// 镜头脏污这类缺陷面积占比常在 0.01% 量级，用整百分比填只能是 0 或 1，等于没法用。
        /// </summary>
        public static double LimitFromPermille(int limitX1000) => limitX1000 > 0 ? limitX1000 / 1000.0 : 0.0;

        /// <summary>摘要尾巴：没设分数线时返回空串，保证老摘要逐字不变</summary>
        public static string Suffix(int count, double areaPercent, int countLimit, int areaLimitX1000,
            ResultState overall, ResultState countState, ResultState areaState)
        {
            if (countLimit <= 0 && areaLimitX1000 <= 0) return "";
            string verdict = overall == ResultState.Ng ? "NG" : overall == ResultState.Ok ? "OK" : "—";
            var parts = new System.Collections.Generic.List<string>(2);
            if (countLimit > 0) parts.Add(string.Format("数量 {0}/{1}", count, countLimit));
            if (areaLimitX1000 > 0)
                parts.Add(string.Format("面积 {0:F4}%/{1:F4}%", double.IsNaN(areaPercent) ? 0 : areaPercent,
                    LimitFromPermille(areaLimitX1000)));
            return "  良品线 " + string.Join(" ", parts) + " " + verdict;
        }
    }
}
