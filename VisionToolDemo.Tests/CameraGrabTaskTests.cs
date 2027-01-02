using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 相机取图节点"存图上监视墙"这条链的口径。
    ///
    /// 为什么要钉住：这一环一旦口径错了，屏幕上完全看不出来 ——
    ///   · 文件名里没有位号 → 托盘模式每一格都"没匹配到"，人以为是相机没拍到；
    ///   · 文件名里位号不对（A1 写成 a1 / A1_1）→ 图存下来了，但墙上就是不出现；
    ///   · 同一毫秒连拍后一张覆盖前一张 → 追溯时"第 3 件"永远是最后一拍的那张。
    /// 所以命名规则、位号清理、不覆盖、空目录失败这几件事都必须有用例。
    /// </summary>
    public class CameraGrabTaskTests : IDisposable
    {
        private readonly string _dir;

        public CameraGrabTaskTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "vt_camgrab_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private static Mat Frame() => new(48, 64, MatType.CV_8UC3, new Scalar(10, 120, 200));

        [Fact(DisplayName = "存图：文件名 = 相机_位号_时间戳.png，监视墙按位号能命中")]
        public void TrySaveFrame_WithSlot_MatchesMontageSlotRule()
        {
            using var img = Frame();
            bool ok = CameraGrabTask.TrySaveFrame(img, _dir, 0, "A1", out string path, out string err);

            Assert.True(ok, err);
            Assert.True(File.Exists(path));
            string name = Path.GetFileName(path);
            Assert.Matches(new Regex(@"^相机_A1_\d{8}_\d{6}_\d{3}\.png$"), name);
            // 监视墙托盘模式就是这套整词匹配：这里直接拿它验，避免两边各写一套规则后走偏
            Assert.True(VisionToolDemo.Vision.Monitor.MontagePicker.HasSlotToken(name, "A1"));
            Assert.False(VisionToolDemo.Vision.Monitor.MontagePicker.HasSlotToken(name, "A10"));
        }

        [Fact(DisplayName = "存图：没有位号变量时只按时间戳命名（托盘模式看不到，属预期）")]
        public void TrySaveFrame_WithoutSlot_UsesTimestampOnly()
        {
            using var img = Frame();
            bool ok = CameraGrabTask.TrySaveFrame(img, _dir, 0, "", out string path, out string err);

            Assert.True(ok, err);
            Assert.Matches(new Regex(@"^相机_\d{8}_\d{6}_\d{3}\.png$"), Path.GetFileName(path));
        }

        [Fact(DisplayName = "存图：位号里的路径/非法字符被换成下划线，不会写到别的目录")]
        public void TrySaveFrame_SlotWithSeparators_IsSanitized()
        {
            using var img = Frame();
            bool ok = CameraGrabTask.TrySaveFrame(img, _dir, 0, @"A1/..\B", out string path, out string err);

            Assert.True(ok, err);
            Assert.Equal(_dir, Path.GetDirectoryName(path));            // 仍在指定目录内
            string name = Path.GetFileName(path);
            Assert.DoesNotContain("/", name);
            Assert.DoesNotContain("\\", name);
            Assert.StartsWith("相机_A1", name);                          // 位号前缀仍是 A1，监视墙仍能命中 A1
        }

        [Fact(DisplayName = "存图：连拍同名不覆盖，第二张另起文件")]
        public void TrySaveFrame_Repeated_DoesNotOverwrite()
        {
            using var img = Frame();
            Assert.True(CameraGrabTask.TrySaveFrame(img, _dir, 0, "A1", out string first, out _));
            Assert.True(CameraGrabTask.TrySaveFrame(img, _dir, 0, "A1", out string second, out _));

            Assert.NotEqual(first, second);
            Assert.Equal(2, Directory.GetFiles(_dir).Length);   // 第二张另起文件，没有盖掉第一张
            Assert.All(new[] { first, second }, p => Assert.True(File.Exists(p)));
        }

        [Fact(DisplayName = "存图：格式 1=JPG、2=BMP，默认 PNG")]
        public void TrySaveFrame_FormatSwitch()
        {
            using var img = Frame();
            Assert.True(CameraGrabTask.TrySaveFrame(img, _dir, 1, "A1", out string jpg, out _));
            Assert.True(CameraGrabTask.TrySaveFrame(img, _dir, 2, "A1", out string bmp, out _));
            Assert.EndsWith(".jpg", jpg);
            Assert.EndsWith(".bmp", bmp);
        }

        [Fact(DisplayName = "存图：空目录 / 空图像 明确返回失败原因")]
        public void TrySaveFrame_BadInputs_ReturnReason()
        {
            using var img = Frame();
            Assert.False(CameraGrabTask.TrySaveFrame(img, "", 0, "A1", out _, out string err1));
            Assert.False(string.IsNullOrWhiteSpace(err1));

            Assert.False(CameraGrabTask.TrySaveFrame(null, _dir, 0, "A1", out _, out string err2));
            Assert.False(string.IsNullOrWhiteSpace(err2));
        }

        [Fact(DisplayName = "干跑：勾了存图也不写文件，日志说明本该存到哪")]
        public void Execute_DryRun_SaveOn_DoesNotWrite()
        {
            bool saved = AutomationContext.DryRun;
            AutomationContext.DryRun = true;
            AutomationContext.BeginRound();
            try
            {
                var task = new CameraGrabTask { NodeText = _dir };
                using var src = Frame();
                using var output = task.Execute(src, new[] { 1, 0 });

                Assert.False(output.Empty());                       // 干跑把输入原样带下去
                Assert.Empty(Directory.GetFiles(_dir));              // 真的没落盘
                Assert.Contains("本应保存到", task.LastSummary);
                Assert.Null(task.LastSavedPath);
            }
            finally
            {
                AutomationContext.DryRun = saved;
            }
        }

        [Fact(DisplayName = "旧图兼容：节点没有参数（空 int[]）时不存图、不越界崩")]
        public void Execute_LegacyEmptyParams_NoSave()
        {
            bool saved = AutomationContext.DryRun;
            AutomationContext.DryRun = true;
            try
            {
                var task = new CameraGrabTask();
                // 空参数数组 = 老图里的相机取图节点（那时还没有"保存图片"这项）
                var ex = Record.Exception(() => task.Execute(null, Array.Empty<int>()));
                Assert.Null(ex);
                Assert.Null(task.LastSavedPath);
            }
            finally
            {
                AutomationContext.DryRun = saved;
            }
        }

        [Fact(DisplayName = "内置示例「USB相机拍照上监视墙」：节点链与位号变量齐全")]
        public void Sample_CameraToMontage_Structure()
        {
            var sample = AutomationSamples.Items.Single(s => s.Title == "USB相机拍照上监视墙");
            var g = new AutomationGraph();
            AutomationGraphIO.Import(g, sample.Json);

            var grab = Assert.Single(g.Nodes, n => n.Kind == AutoNodeKind.CameraGrab);
            Assert.True(grab.Params.Length >= 1 && grab.Params[0] == 1);   // 存图开着
            Assert.Equal("位号", g.GetNodeText(g.Nodes.First(n => n.Kind == AutoNodeKind.SetVar).Id));
            Assert.Equal("A1", g.GetNodeKey(g.Nodes.First(n => n.Kind == AutoNodeKind.SetVar).Id));
            // 相机取图节点自己的「保存目录」留空 = 监视墙默认目录，现场不用填绝对路径
            Assert.Equal("", g.GetNodeText(grab.Id));
        }
    }
}
