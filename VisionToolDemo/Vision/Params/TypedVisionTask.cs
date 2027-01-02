using System;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 强类型算子的推荐基类（P3 起新算子默认用这个）。
    ///
    /// 子类只实现 <see cref="ExecuteTyped"/>，外面那个 <c>int[]</c> 入口由基类统一转接，
    /// 于是「夹取到 Min/Max、ForceOdd 取奇、老配方短数组按槽位默认值补齐、形状不符早抛」
    /// 这四件事只在 <see cref="ParamCodec"/> 一处发生，算子内不可能再漏。
    ///
    /// 用法（20 行以内就能加一个新算子）：
    /// <code>
    /// public sealed record BlurParams(int Kernel, int SigmaX100) : ITaskParams;
    ///
    /// public sealed class BlurTask : TypedVisionTask&lt;BlurParams&gt;
    /// {
    ///     public override string TaskName => "自定义模糊";
    ///     public override TaskParamDesc[] ParamDescriptions => new[]
    ///     {
    ///         new TaskParamDesc { ParamName = "核大小", Min = 3, Max = 31, DefaultValue = 5,
    ///                             ForceOdd = true, DisplayFormat = "k:{0}", Tip = "必须为奇数" },
    ///         new TaskParamDesc { ParamName = "σ×100", Min = 0, Max = 1000, DefaultValue = 0,
    ///                             DisplayFormat = "σ:{0}/100", Tip = "0=按核大小自动" },
    ///     };
    ///
    ///     protected override Mat ExecuteTyped(Mat srcMat, BlurParams p)
    ///     {
    ///         if (srcMat == null || srcMat.Empty()) return new Mat();
    ///         var dst = new Mat();
    ///         Cv2.GaussianBlur(srcMat, dst, new Size(p.Kernel, p.Kernel), p.SigmaX100 / 100.0);
    ///         return dst;
    ///     }
    /// }
    /// </code>
    ///
    /// 说明：文本参数（ParamName 对应的 TextDefault 槽位）不走 <c>int[]</c>，由
    /// <c>IStringParamTask.NodeText</c> 在 Execute 之前注入，所以基类不处理文本；
    /// 需要文本参数的算子照旧实现那个接口。
    /// </summary>
    public abstract class TypedVisionTask<TParams> : IVisionTask
        where TParams : class, ITaskParams
    {
        /// <summary>工具显示名称（下拉框文字）</summary>
        public abstract string TaskName { get; }

        /// <summary>参数表；顺序即 record 字段顺序</summary>
        public abstract TaskParamDesc[] ParamDescriptions { get; }

        /// <summary>强类型入口：子类实现这个，拿到的参数已经夹取/取奇/补齐过。</summary>
        protected abstract Mat ExecuteTyped(Mat srcMat, TParams p);

        /// <summary>把持久化值还原成强类型参数（需要在执行前半段先取参数时用）。</summary>
        protected TParams ReadParams(int[] paramValues)
            => ParamCodec.FromValues<TParams>(this, paramValues);

        /// <summary>外部入口：老配方、批量、工作流运行器都走这里，转接给强类型实现。</summary>
        public virtual Mat Execute(Mat srcMat, int[] paramValues)
            => ExecuteTyped(srcMat, ParamCodec.FromValues<TParams>(this, paramValues));
    }
}
