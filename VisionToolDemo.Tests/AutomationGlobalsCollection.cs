using System;
using System.Linq;
using System.Reflection;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>集合名常量：各测试类的 <c>[Collection(...)]</c> 统一引用，避免字符串写错</summary>
    public static class AutomationGlobals
    {
        public const string CollectionName = "自动化全局状态";
    }

    /// <summary>
    /// 共用"自动化运行期全局状态"的测试集合。
    ///
    /// 背景：<c>AutomationContext</c> 的全局变量表、干跑开关、当前图像、跳步计数都是**进程级静态**状态，
    /// <c>BeginRound()</c> 会清空变量表。xUnit 默认按类并行跑，于是 A 类跑到一半时 B 类
    /// 清一次变量表 / 改一次干跑开关，A 类就会看到"变量没了"或"干跑模式"——
    /// 表现为偶发失败（实见过 <c>LoopLabel_RestoredAfterInnerLoop</c> 断言 <c>= "2"</c> 失败，
    /// 摘要里却是"（干跑，变量照记）"）。
    ///
    /// 凡是用到 <c>AutomationContext</c> / <c>AutomationRunner.Run</c> / <c>InputSimulator</c> 的测试类，
    /// 都挂到这个集合里，彼此串行；不碰全局状态的类不受影响，仍然是并行的。
    /// </summary>
    [CollectionDefinition(AutomationGlobals.CollectionName, DisableParallelization = true)]
    public class AutomationGlobalsCollection
    {
    }

    /// <summary>守卫：凡是用到自动化全局状态的测试类，都必须留在上面那个串行集合里</summary>
    public class AutomationGlobalsIsolationTests
    {
        private static readonly Type[] MustSerialize =
        [
            typeof(WorkflowReviewFixTests),
            typeof(NodeCoverageTests),
            typeof(ProductionHardeningTests),
            typeof(OperatorAuditTests),
            typeof(CoordinateSpaceImageToScreenTests),
            typeof(DeviceCommTests),
            typeof(CommOperatorTests),
            // 生产运维底座：AppLog/AccessControl/ShiftReport/CalibrationStore 全是进程级静态，
            // 各用例自己 Initialize 到临时目录，并行跑会互相抢目录与去重窗口
            typeof(AppLogTests),
            typeof(StorageCleanupTests),
            typeof(ProductionOpsTests),
            typeof(LocateTaskTests),
            typeof(SafeWriteWiringTests),
            typeof(StopAndReportDirTests),
            // 批量续跑会写 AppLog，必须与别的日志测试串行
            typeof(ResumeAndRecoveryTests),
            // 标定算子读 AutomationContext.DryRun：干跑时不写变换文件
            typeof(PointPairCalibTests),
            // 改 ImageSaveFormat.Current（png/jpg 切换），会影响批量写盘的文件名
            typeof(ImageSaveFormatTests),
        ];

        [Fact]
        public void RunnerTestClasses_ShareTheSerializedCollection()
        {
            foreach (var t in MustSerialize)
            {
                // 直接用 CustomAttributeData 读构造参数：不同 xUnit 版本的 CollectionAttribute 属性名不一样
                var data = t.GetCustomAttributesData()
                            .FirstOrDefault(d => d.AttributeType == typeof(CollectionAttribute));
                Assert.True(data != null, t.Name + " 少了 [Collection]：会与别的类并行改全局变量，出现偶发失败");
                Assert.Equal(AutomationGlobals.CollectionName, data!.ConstructorArguments[0].Value as string);
            }
        }
    }
}
