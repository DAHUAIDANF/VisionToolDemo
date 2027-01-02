using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// OPC UA **服务端**（本软件当数据源，上位机/MES 来读）与其写入算子的契约。
    ///
    /// 这组用例钉住三件现场最容易出事的事：
    ///   · 写进去的值和"上位机读到的"必须同一份（不能写了个副本到别处，看着成功其实没人读到）；
    ///   · 缺槽位不能留上一条旧结果（少给的值一律写 0，否则上位机会拿旧 OK 当真）；
    ///   · 服务端没启动时必须失败，不能"写完看着成功"。
    ///
    /// 真正的跨进程读写（客户端连上来读、订阅推送）在开发机上用 1.4.372 的官方 Client 实测过：
    /// 启动 → 连接 → 读到 12.5/-3.25/100 → 订阅收到 77.75 两次变化 → NG 后判定变 0。
    /// 云端 Linux 起不了 WPF，这部分只能在这里做值层面的验证。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    [Trait("Env", "NeedsNetwork")]        // 要真占端口起 OPC UA 服务端，runner 上端口/服务状态不可控
    public class OpcServerTests : IDisposable
    {
        [Fact]
        public void PublishResult_FillsJudgeSlotsAndNote()
        {
            using var srv = new OpcUaServer(4899);
            srv.PublishResult(true, new List<double> { 12.5, -3.25, 100 }, "第 3 件 外观 OK");

            Assert.Equal(1, srv.GetValue("判定"));
            Assert.Equal(12.5, srv.GetValue("结果1"));
            Assert.Equal(-3.25, srv.GetValue("结果2"));
            Assert.Equal(100.0, srv.GetValue("结果3"));
            // 只给了 3 个值：结果4 必须是 0，不能留上一轮的数
            Assert.Equal(0.0, srv.GetValue("结果4"));
            Assert.Equal("第 3 件 外观 OK", srv.GetValue("说明"));
            Assert.False(string.IsNullOrWhiteSpace((string)srv.GetValue("时间")));
            Assert.NotEqual(DateTime.MinValue, srv.LastWriteTime);
        }

        [Fact]
        public void PublishResult_NgWritesZeroJudge()
        {
            using var srv = new OpcUaServer(4899);
            srv.PublishResult(true, new List<double> { 1 }, "OK");
            srv.PublishResult(false, new List<double> { 1 }, "NG");
            Assert.Equal(0, srv.GetValue("判定"));
            Assert.Equal("NG", srv.GetValue("说明"));
        }

        [Fact]
        public void Names_CoverFixedNodeSet()
        {
            using var srv = new OpcUaServer(4899);
            var names = srv.Names.ToList();
            Assert.Equal(11, names.Count);          // 判定 + 结果1..8 + 说明 + 时间
            Assert.Contains("判定", names);
            Assert.Contains("结果8", names);
            Assert.Contains("说明", names);
            Assert.Contains("时间", names);
        }

        [Fact]
        public void DefaultStatus_IsNotRunning()
        {
            using var srv = new OpcUaServer(4899);
            Assert.False(srv.Running);
            Assert.Equal("未启动", srv.Status);
            Assert.Equal("opc.tcp://0.0.0.0:4899", srv.EndpointUrl);
        }

        [Fact]
        public void BadPort_FallsBackToDefault()
        {
            using var srv = new OpcUaServer(0);
            Assert.Equal(4841, srv.Port);
        }

        [Fact]
        public void DryRun_ReportsWhatWouldBeWritten_AndDoesNotThrow()
        {
            bool old = AutomationContext.DryRun;
            try
            {
                AutomationContext.DryRun = true;
                var task = new OpcServerWriteTask();
                using Mat src = new Mat();
                // 参数顺序：写入项=1（结果1）、值来源=**1 常量**（0 是"取变量"，那时必须填变量名）、常量值=1250
                using Mat outMat = task.Execute(src, new[] { 1, 1, 1250 });
                Assert.Contains("干跑", task.LastSummary);
                var items = task.LastResultItems;
                Assert.NotEmpty(items);
                Assert.Contains(items, i => i.Name == "节点" && i.Value == "结果1");
                Assert.Contains(items, i => i.Name == "写入值" && i.Value == "12.5");
                Assert.Contains(items, i => i.Name == "判定" && (i.Value ?? "").Contains("—"));
            }
            finally { AutomationContext.DryRun = old; }
        }

        [Fact]
        public void DryRun_VariableSourceWithoutName_FailsLoudly()
        {
            // 来源=变量却没填变量名：宁可报错，也不能猜一个 OK 上报给上位机
            bool old = AutomationContext.DryRun;
            try
            {
                AutomationContext.DryRun = true;
                var task = new OpcServerWriteTask();
                using Mat src = new Mat();
                var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(src, new[] { 1, 0, 0 }));
                Assert.Contains("变量名", ex.Message);
                Assert.DoesNotContain(task.LastResultItems, i => i.Name == "写入值");   // 没有值就不该有"写入值"这一行
            }
            finally { AutomationContext.DryRun = old; }
        }

        [Fact]
        public void NotRunningServer_FailsInsteadOfSilentlySucceeding()
        {
            bool old = AutomationContext.DryRun;
            var oldServer = CommHub.OpcServer;
            try
            {
                AutomationContext.DryRun = false;
                CommHub.OpcServer = null;
                var task = new OpcServerWriteTask();
                using Mat src = new Mat();
                var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(src, new[] { 0, 1, 1 }));
                Assert.Contains("未启动", ex.Message);
                Assert.Contains("失败", task.LastSummary);
            }
            finally
            {
                AutomationContext.DryRun = old;
                CommHub.OpcServer = oldServer;
            }
        }

        [Fact]
        public void MissingVariableName_FailsInsteadOfGuessing()
        {
            bool old = AutomationContext.DryRun;
            try
            {
                AutomationContext.DryRun = false;
                var task = new OpcServerWriteTask { NodeText = "" };
                using Mat src = new Mat();
                var ex = Assert.Throws<InvalidOperationException>(() => task.Execute(src, new[] { 1, 0, 0 }));
                Assert.Contains("变量名", ex.Message);
            }
            finally { AutomationContext.DryRun = old; }
        }
    
        /// <summary>用例结束复位干跑开关：它是进程级静态，只开不关会污染同集合里的后续类
        /// （典型表现：标定不写变换文件、批量续跑判为失败，单独跑这些用例却是好的）。</summary>
        public void Dispose()
        {
            AutomationContext.DryRun = false;
            AutomationContext.BeginRound();
        }
}
}
