using System;
using OpenCvSharp;

namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 可选接口：算子愿意提供强类型入口时实现它。
    ///
    /// 不实现的算子照样能用（<see cref="TypedTask.Execute{T}"/> 会自动降级到 int[] 入口），
    /// 所以 P2 可以按"高参数、高错位风险"的算子逐个加，不必等 199 个全改完。
    /// </summary>
    public interface ITypedTask<in TParams> where TParams : ITaskParams
    {
        Mat Execute(Mat srcMat, TParams p);
    }

    /// <summary>
    /// 新代码的统一调用入口：能用强类型就走强类型，不能用就桥接回 int[]。
    ///
    /// 为什么不让调用方自己判断：判断散落在视觉页、批量、工作流运行器里，三处迟早不一致；
    /// "有没有实现 ITypedTask"只该在一个地方决定。
    /// </summary>
    public static class TypedTask
    {
        /// <summary>按参数类型执行（result 的图由调用方 Dispose）</summary>
        public static Mat Execute<T>(IVisionTask task, Mat src, T p) where T : ITaskParams
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (p == null) throw new ArgumentNullException(nameof(p));

            // 同一个参数类型实现 ITypedTask 时优先走它：算子自己可以省掉一次 int[] 拆包
            if (task is ITypedTask<T> typed) return typed.Execute(src, p);

            return task.Execute(src, ParamCodec.ToValues(task, p));
        }

        /// <summary>从持久化值恢复强类型参数（旧配方继续能读）</summary>
        public static T Read<T>(IVisionTask task, int[] values, string[] texts = null)
            where T : ITaskParams
            => ParamCodec.FromValues<T>(task, values, texts);

        /// <summary>把强类型参数写回持久化值（保存配方/工作流用）</summary>
        public static int[] Write(IVisionTask task, ITaskParams p) => ParamCodec.ToValues(task, p);

        /// <summary>默认参数（界面新建一步、外部集成方不填参数时用）</summary>
        public static int[] Defaults(IVisionTask task) => ParamCodec.DefaultValues(task);
    }
}
