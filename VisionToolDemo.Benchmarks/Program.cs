using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

namespace VisionToolDemo.Benchmarks
{
    /// <summary>
    /// 基准入口。默认配置刻意"短跑"（warmup 2 + 迭代 5）：
    /// 这些基准是用来在改动前后对照的（同机同图对比），不是发论文的绝对数字，
    /// 短跑能把一次全量基准压到几十秒，才不会有人因为"跑一次要十分钟"而不跑。
    ///
    /// 需要更稳的数字时用：--job long（BenchmarkDotNet 内置的 LongRun 预设）
    /// </summary>
    public static class Program
    {
        public static void Main(string[] args)
        {
            IConfig config = DefaultConfig.Instance
                .AddJob(Job.ShortRun)
                .AddDiagnoser(MemoryDiagnoser.Default)
                .AddExporter(MarkdownExporter.GitHub);

            BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        }
    }
}
