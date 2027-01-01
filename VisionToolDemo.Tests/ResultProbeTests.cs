using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 反射兜底的口径测试。
    ///
    /// 这一层是"给 175 个没手写的算子自动出数值"，所以最容易出的错不是崩溃，
    /// 而是**造出看起来像判定的假信息**：把一个调试布尔量显示成 OK、
    /// 把没算出来的 NaN 显示成 0、把模板矩阵塞成一行。下面每条对应一个这样的坑。
    /// </summary>
    public class ResultProbeTests
    {
        /// <summary>假的算子：只有公开字段，不实现 IStructuredResult（模拟绝大多数存量算子）</summary>
        private sealed class FakeTask : IVisionTask
        {
            public string TaskName => "假算子";
            public TaskParamDesc[] ParamDescriptions => Array.Empty<TaskParamDesc>();
            public Mat Execute(Mat srcMat, int[] paramValues) => srcMat;

            public double FitR = 123.456;
            public double Score = 0.98432;
            public int Count = 7;
            public bool Found = true;
            public bool ShowDebug = true;      // 调试开关：绝不能被当成判定
            public double Missing = double.NaN; // 没算出来：绝不能被显示成 0
            public Point2f Center = new Point2f(12.5f, 30.25f);
            public Mat TemplateMat = new Mat();  // 框架对象：绝不能被显示
            public string Loose = "";            // 空字符串：不显示
        }

        [Fact]
        public void 公开字段都能吐出来_但调试开关与矩阵不行()
        {
            var items = ResultProbe.Probe(new FakeTask());
            var names = items.Select(i => i.Name).ToList();

            Assert.Contains("拟合半径", names);      // FitR
            Assert.Contains("分数", names);          // Score
            Assert.Contains("个数", names);          // Count
            Assert.Contains("中心横坐标", names);          // Point2f Center
            Assert.Contains("中心纵坐标", names);

            Assert.DoesNotContain("ShowDebug", names);   // 布尔调试开关
            Assert.DoesNotContain("TemplateMat", names); // 矩阵
            Assert.DoesNotContain("Loose", names);       // 空字符串
            Assert.DoesNotContain("Missing", names);     // NaN
        }

        [Fact]
        public void 反射项默认不判定_只有Found这类标志才给OK()
        {
            var items = ResultProbe.Probe(new FakeTask());

            // 数值项一律 Info：没有阈值就没有判定权
            Assert.Equal(ResultState.Info, items.First(i => i.Name == "拟合半径").State);
            Assert.Equal("—", items.First(i => i.Name == "拟合半径").StateText);

            // Found=true 是算子自己的成功标志，如实转述
            Assert.Equal(ResultState.Ok, items.First(i => i.Name == "命中").State);
        }

        [Fact]
        public void 小数与整数分别格式化_带单位推断()
        {
            var items = ResultProbe.Probe(new FakeTask());

            Assert.Equal("123.456", items.First(i => i.Name == "拟合半径").Value);
            Assert.Equal("7", items.First(i => i.Name == "个数").Value);
            Assert.Equal("px", items.First(i => i.Name == "中心横坐标").Unit);
            Assert.Equal("12.5", items.First(i => i.Name == "中心横坐标").Value);
        }

        [Fact]
        public void 字段名能整词翻译才翻_有一个词不认识就原样()
        {
            Assert.Equal("拟合半径", ResultProbe.Label("FitR"));
            Assert.Equal("拟合中心横坐标", ResultProbe.Label("FitCx"));
            Assert.Equal("斑点个数", ResultProbe.Label("BlobCount"));
            Assert.Equal("相似度分数", ResultProbe.Label("NCCScore"));

            // 认不全 → 原样，不做半中半英的"拟合Radius"
            Assert.Equal("ZorkValue", ResultProbe.Label("ZorkValue"));
            Assert.Equal("FitZork", ResultProbe.Label("FitZork"));
        }

        [Fact]
        public void 带序号的字段名_词翻序号留()
        {
            // 几何算子的典型命名：Line1P1X = 第1条线第1个点的 X
            Assert.Equal("线1点1横坐标", ResultProbe.Label("Line1P1X"));
            Assert.Equal("线2点2纵坐标", ResultProbe.Label("Line2P2Y"));
            Assert.Equal("测量点横坐标", ResultProbe.Label("MeasurePointX"));

            // 词不认识时仍然整条原样（序号规则不绕过这条底线）
            Assert.Equal("Zork1Value", ResultProbe.Label("Zork1Value"));
        }

        [Fact]
        public void 成对的XY认成位置_图外的不认()
        {
            var inside = ResultProbe.Probe(new CoordsTask { FitCx = 32, FitCy = 16 }, 64, 64);
            var cx = inside.First(i => i.Name == "拟合中心横坐标");
            Assert.Equal(0.5, cx.X, 6);
            Assert.Equal(0.25, cx.Y, 6);
            // 成对的两行指向同一个位置：点哪一行都在同一个点上
            Assert.Equal(0.5, inside.First(i => i.Name == "拟合中心纵坐标").X, 6);

            // 跑出图像范围的"坐标"不是坐标（半径/角度被误认的情形也靠这条挡住）
            var outside = ResultProbe.Probe(new CoordsTask { FitCx = 500, FitCy = 16 }, 64, 64);
            Assert.True(double.IsNaN(outside.First(i => i.Name == "拟合中心横坐标").X));

            // 不知道输入尺寸就不给位置：绝不猜
            var unknown = ResultProbe.Probe(new CoordsTask { FitCx = 32, FitCy = 16 });
            Assert.True(double.IsNaN(unknown.First(i => i.Name == "拟合中心横坐标").X));
        }

        private sealed class CoordsTask : IVisionTask
        {
            public string TaskName => "有坐标的";
            public TaskParamDesc[] ParamDescriptions => Array.Empty<TaskParamDesc>();
            public Mat Execute(Mat srcMat, int[] paramValues) => srcMat;

            public double FitCx = 0;
            public double FitCy = 0;
        }

        [Fact]
        public void 行数有上限_不让面板被铺满()
        {
            var many = new ManyFieldsTask();
            var items = ResultProbe.Probe(many);
            Assert.True(items.Count <= ResultProbe.MaxRows, "行数超过上限：" + items.Count);
            Assert.True(items.Count > 0);
        }

        [Fact]
        public void 空算子不抛异常_返回空表()
        {
            Assert.Empty(ResultProbe.Probe(null));
            Assert.Empty(ResultProbe.Probe(new BareTask()));
        }

        [Fact]
        public void 全仓算子都能出至少一行结果()
        {
            var asm = typeof(IVisionTask).Assembly;
            var types = asm.GetTypes()
                .Where(t => typeof(IVisionTask).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface)
                .OrderBy(t => t.Name)
                .ToList();

            using var dummy = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(0));

            var miss = new List<string>();
            var byStructured = new List<string>();
            var byProbe = new List<string>();
            var byOutput = new List<string>();
            int inst = 0;

            foreach (var t in types)
            {
                IVisionTask task;
                try { task = (IVisionTask)Activator.CreateInstance(t); }
                catch { continue; }   // 需要构造参数的算子（现场不会用它跑链）跳过

                inst++;
                List<ResultItem> items;
                try { items = OperatorChain.CollectResults(task, dummy); }
                catch (Exception ex) { miss.Add(t.Name + " 抛异常：" + ex.Message); continue; }

                if (items == null || items.Count == 0) { miss.Add(t.Name); continue; }

                if (task is IStructuredResult sr && (sr.LastResultItems?.Count ?? 0) > 0) byStructured.Add(t.Name);
                else if (items.Any(i => i.Name != "输出" && i.Name != "摘要")) byProbe.Add(t.Name);
                else byOutput.Add(t.Name);
            }

            System.IO.File.WriteAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vt-result-coverage.txt"),
                string.Format("可实例化 {0} 个；手写结构化 {1} 个；反射字段 {2} 个；输出兜底 {3} 个；无结果 {4} 个",
                    inst, byStructured.Count, byProbe.Count, byOutput.Count, miss.Count));

            Assert.True(inst >= 150, "扫到的算子太少，可能程序集取错：" + inst);
            Assert.True(miss.Count == 0,
                $"共 {inst} 个算子，{miss.Count} 个没有任何结果项：{string.Join("、", miss.Take(30))}");
        }

        private sealed class ManyFieldsTask : IVisionTask
        {
            public string TaskName => "多字段";
            public TaskParamDesc[] ParamDescriptions => Array.Empty<TaskParamDesc>();
            public Mat Execute(Mat srcMat, int[] paramValues) => srcMat;

            public int A = 1, B = 2, C = 3, D = 4, E = 5, F = 6, G = 7, H = 8;
            public int I = 9, J = 10, K = 11, L = 12, M = 13, N = 14, O = 15, P = 16;
        }

        private sealed class BareTask : IVisionTask
        {
            public string TaskName => "空";
            public TaskParamDesc[] ParamDescriptions => Array.Empty<TaskParamDesc>();
            public Mat Execute(Mat srcMat, int[] paramValues) => srcMat;
        }
    }
}
