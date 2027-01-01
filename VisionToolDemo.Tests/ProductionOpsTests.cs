using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Production;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 生产运维三件套的契约测试：操作权限（AccessControl）、审计日志（AuditLog）、班次报表（ShiftReport）。
    ///
    /// 为什么这三块要单独测：
    ///   · 权限错了 → 操作员能改参数（整线判错），或谁都进不去工程师（重装软件）；
    ///   · 审计错了 → 出问题查不到"谁改的"，等于没有；
    ///   · 班次错了 → 良率/节拍算错，管理层按错的数据考核。
    /// 这三块都是**进程级静态状态**，所以整类挂在串行集合里，并统一把落盘路径指到临时目录。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class ProductionOpsTests : IDisposable
    {
        private readonly string _dir;

        public ProductionOpsTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "prodops-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            // 三条路径全部从真实用户目录挪到临时目录：测试绝不能覆盖现场真机的口令/统计/日志
            AccessControl.ConfigPathOverride = Path.Combine(_dir, "access.json");
            ShiftReport.DirOverride = Path.Combine(_dir, "运行记录");
            AuditLog.Initialize(Path.Combine(_dir, "logs"));
            ResetAccess();
        }

        public void Dispose()
        {
            AccessControl.ConfigPathOverride = null;
            ShiftReport.DirOverride = null;
            try { Directory.Delete(_dir, true); } catch { }
        }

        /// <summary>把权限恢复成"文件不存在 → 出厂状态（工程师 + admin）"，用例之间互不影响</summary>
        private static void ResetAccess()
        {
            if (File.Exists(AccessControl.ConfigPathOverride))
                File.Delete(AccessControl.ConfigPathOverride);
            AccessControl.Initialize();
        }

        // ================================================================ 操作权限

        [Fact]
        public void AccessControl_FreshMachine_IsEngineerWithDefaultPassword()
        {
            Assert.Equal(AccessRole.Engineer, AccessControl.Role);
            Assert.True(AccessControl.IsEngineer);
            Assert.True(AccessControl.IsDefaultPassword);
            Assert.Equal("工程师", AccessControl.RoleText);
            Assert.True(File.Exists(AccessControl.ConfigPathOverride), "首次启动应写出配置文件");
        }

        [Fact]
        public void AccessControl_WrongPassword_IsRejectedAndRoleUnchanged()
        {
            string err = AccessControl.TrySetRole(AccessRole.Engineer, "不对的口令");
            Assert.Equal("口令不正确", err);
            Assert.True(AccessControl.IsEngineer);
        }

        [Fact]
        public void AccessControl_CorrectDefaultPassword_IsAccepted()
        {
            Assert.Null(AccessControl.TrySetRole(AccessRole.Engineer, "admin"));
        }

        [Fact]
        public void AccessControl_ToOperator_NeedsNoPassword_AndPersists()
        {
            Assert.Null(AccessControl.TrySetRole(AccessRole.Operator, null));
            Assert.False(AccessControl.IsEngineer);
            Assert.Equal("操作员", AccessControl.RoleText);

            // 重新 Initialize（模拟重启）：角色必须还是操作员，否则"重启就变工程师"等于没有权限
            AccessControl.Initialize();
            Assert.False(AccessControl.IsEngineer);
        }

        [Fact]
        public void AccessControl_ConfigFile_StoresHashNotPlaintext()
        {
            Assert.Null(AccessControl.ChangePassword("admin", "产线口令123"));
            string text = File.ReadAllText(AccessControl.ConfigPathOverride);
            Assert.DoesNotContain("admin", text);
            Assert.DoesNotContain("产线口令123", text);
            Assert.Contains("salt", text);
            Assert.Contains("hash", text);
        }

        [Fact]
        public void AccessControl_ChangePassword_RequiresOldAndMinimumLength()
        {
            Assert.Equal("旧口令不正确", AccessControl.ChangePassword("wrong", "1234"));
            Assert.Equal("新口令至少 4 位", AccessControl.ChangePassword("admin", "123"));
            Assert.Equal("新口令至少 4 位", AccessControl.ChangePassword("admin", "   "));
            Assert.Null(AccessControl.ChangePassword("admin", "1234"));
        }

        [Fact]
        public void AccessControl_AfterChange_OldPasswordStopsWorking()
        {
            Assert.Null(AccessControl.ChangePassword("admin", "newpwd"));
            Assert.False(AccessControl.IsDefaultPassword);
            Assert.Equal("口令不正确", AccessControl.TrySetRole(AccessRole.Engineer, "admin"));
            Assert.Null(AccessControl.TrySetRole(AccessRole.Engineer, "newpwd"));
        }

        [Fact]
        public void AccessControl_CorruptConfig_DegradesToEngineerInsteadOfLockingOut()
        {
            File.WriteAllText(AccessControl.ConfigPathOverride, "{ 这不是 JSON ");
            AccessControl.Initialize();
            // 配置坏了绝不能把现场锁死：按工程师继续，且标记为出厂口令（界面会提示改口令）
            Assert.True(AccessControl.IsEngineer);
            Assert.True(AccessControl.IsDefaultPassword);
        }

        // ================================================================ 审计日志

        [Fact]
        public void AuditLog_WritesDatedFileWithRoleAndContent()
        {
            AuditLog.Write("保存配方", "配方.json / 8 个节点");
            string file = Directory.GetFiles(Path.Combine(_dir, "logs"), "audit-*.log").Single();
            string text = File.ReadAllText(file);

            Assert.Contains("保存配方", text);
            Assert.Contains("配方.json / 8 个节点", text);
            Assert.Contains("工程师", text);       // 行内必须带角色，否则查不出"谁干的"
            Assert.Matches(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}", text);
        }

        [Fact]
        public void AuditLog_UnwritableDirectory_DoesNotThrow()
        {
            // 目录被删/只读时只允许静默降级，绝不能因为"记不上审计"把操作卡死
            Directory.Delete(Path.Combine(_dir, "logs"), true);
            AuditLog.Write("切换角色", "任意");
        }

        // ================================================================ 班次报表

        [Fact]
        public void ShiftReport_Record_PersistsEveryRunWithVerdict()
        {
            DateTime now = DateTime.Now;
            ShiftReport.Record(true, 12, 3, "模板匹配 → 判定");
            ShiftReport.Record(false, 30, 3, "模板匹配 → 判定");

            var list = ShiftReport.Load(now);
            Assert.Equal(2, list.Count);
            Assert.Equal(1, list.Count(e => e.Ok));
            Assert.Equal(12, list[0].Ms);
            Assert.Equal(30, list[1].Ms);
            Assert.Contains("模板匹配", list[0].Chain);
            // 表头只写一次（第二行起不再重复）
            string csv = File.ReadAllText(Directory.GetFiles(ShiftReport.Dir, "班次-*.csv").Single());
            Assert.Single(Regex.Matches(csv, "时间,判定,耗时ms"));
        }

        [Fact]
        public void ShiftReport_ChainTextWithCommaAndQuote_SurvivesCsvRoundTrip()
        {
            // 算子名/链文本里带逗号和引号是常事（例如 "判定(0=ok,1=ng)"），CSV 引号必须转义
            const string chain = "判定(\"含逗号,和引号\") → 汇总";
            ShiftReport.Record(true, 5, 1, chain);

            var list = ShiftReport.Load(DateTime.Now);
            Assert.Single(list);
            Assert.Equal(chain, list[0].Chain);
        }

        [Fact]
        public void ShiftReport_ExportHtml_ComputesYieldAndHourlyBreakdown()
        {
            // 3 次运行、2 次 OK → 良率 66.7%
            ShiftReport.Record(true, 10, 2, "A");
            ShiftReport.Record(true, 20, 2, "A");
            ShiftReport.Record(false, 30, 2, "A");

            string path = ShiftReport.ExportHtml(DateTime.Now, out string err);
            Assert.Null(err);
            Assert.True(File.Exists(path));

            string html = File.ReadAllText(path);
            Assert.Contains("总数<b>3</b>", html);
            Assert.Contains("OK<b>2</b>", html);
            Assert.Contains("NG<b>1</b>", html);
            Assert.Contains("66.7%", html);
            Assert.Contains("平均节拍<b>20 ms</b>", html);
            Assert.Contains("最大节拍<b>30 ms</b>", html);
            // 按小时明细表里也必须有这一行（报告的核心是"几点开始 NG 变多"）
            Assert.Contains(DateTime.Now.Hour.ToString("D2") + ":00", html);
        }

        [Fact]
        public void ShiftReport_ExportHtml_EmptyDay_StillProducesReportInsteadOfCrashing()
        {
            string path = ShiftReport.ExportHtml(DateTime.Now.AddDays(-3), out string err);
            Assert.Null(err);
            Assert.True(File.Exists(path));
            Assert.Contains("良率<b>—</b>", File.ReadAllText(path));
        }

        [Fact]
        public void ShiftReport_Load_BadLinesAreSkippedNotThrown()
        {
            // 现场常见：写到一半断电 → 末尾半行；或用 Excel 打开后另存成别的编码
            string csv = Path.Combine(ShiftReport.Dir, "班次-" + DateTime.Now.ToString("yyyyMMdd") + ".csv");
            File.WriteAllText(csv,
                "时间,判定,耗时ms,结果项数,算子链\r\n" +
                "2027-01-01 08:00:00,OK,11,2,\"A\"\r\n" +
                "这不是一行合法记录\r\n" +
                "2027-01-01 09:00:00,NG,12\r\n" +
                "2027-01-01 10:00:00,OK,13,2,\"A\"\r\n");

            var list = ShiftReport.Load(DateTime.Now);
            // 半截行（只有 3 列）按"坏行"跳过：宁可少一条，也不能把它当 OK/NG 统计进去
            Assert.Equal(2, list.Count);
            Assert.Equal(2, list.Count(e => e.Ok));
            Assert.Equal(11, list[0].Ms);
            Assert.Equal(13, list[1].Ms);
        }
    }
}
