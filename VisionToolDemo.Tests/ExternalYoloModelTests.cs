using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 「外部导入 YOLO 模型能不能用」的端到端回归。
    ///
    /// 模型是 test_models\make_fake_yolo.py 生成的合成 ONNX（仓库内自带，几 KB）：
    /// 输入 → ReduceMean → MatMul(W=0) → Add(固定 bias) → Reshape，
    /// 所以输出值由 bias 精确决定，可以逐框断言；同时图里真的用了 input，
    /// 走的就是真实 InferenceSession + letterbox + 解析 + NMS 这一整条链。
    ///
    /// 覆盖：YOLOv5 [1,N,5+C] / YOLOv8 [1,4+C,N] / YOLOv8 单类 / YOLOv8-seg 双输出 /
    /// 非正方形输入 / 不认识形状 / 文件不存在。坐标一律按 letterbox（640x480 → 320 输入，padRatio=2）核对。
    ///
    /// 为什么要有它：YOLOv8 输出没有 objectness，旧实现把 row[4]（class0 分数）当 objectness 乘掉，
    /// 多类 v8 模型得分被压到几十分之一（近乎全漏），单类 v8 模型则一个框都不出——本文件就是这条的钉子。
    /// </summary>
    public class ExternalYoloModelTests
    {
        private const int ImgW = 640, ImgH = 480;

        /// <summary>参数顺序同 DeepLearnTask.ParamDescriptions：[0]任务类型 [1]输入边长 … [9]置信度 [10]IoU [11]TopN [12]人脸 [13]掩膜</summary>
        private static int[] Params(int taskType, int conf = 50, int iou = 45, int topN = 5, int maskAlpha = 60)
            => new[] { taskType, 0, 0, 0, 0, 0, 0, 0, 0, conf, iou, topN, 0, maskAlpha };

        private static Mat Scene()
            => new Mat(ImgH, ImgW, MatType.CV_8UC3, new Scalar(40, 40, 40));

        private static DeepLearnTask Load(string fileName, params string[] labels)
            => new DeepLearnTask
            {
                ModelPath = ModelPathOf(fileName),
                Labels = labels.ToList(),
            };

        // ============================================================ YOLOv5

        [Fact]
        public void YoloV5_TwoClasses_NmsSuppressesSameClassOnly()
        {
            // 模型给了 4 个锚框：b0(class1 .9×.85=.765) / b1(与 b0 同类重叠 → NMS) /
            // b2(同位置另一类 .7×.9=.63，跨类不抑制 → 保留) / b3(obj .05 低于阈值 → 丢弃)
            var task = Load("yolo_v5_2cls.onnx", "alpha", "beta");
            using var src = Scene();
            using var dst = task.Execute(src, Params(1));

            Assert.Equal(2, task.LastBoxes.Count);
            var kept = task.LastBoxes.OrderByDescending(b => b.Score).ToList();
            Assert.Equal(1, kept[0].Class);
            Assert.Equal("beta", kept[0].Name);
            Assert.InRange(kept[0].Score, 0.76f, 0.77f);
            Assert.Equal(0, kept[1].Class);
            Assert.Equal("alpha", kept[1].Name);

            // letterbox：640x480 → 320 输入，padRatio = 2；b0 (100,100,40,40) → 原图 (200,200,80,80)
            Assert.Equal(160f, kept[0].X, 0.5f);
            Assert.Equal(160f, kept[0].Y, 0.5f);
            Assert.Equal(80f, kept[0].W, 0.5f);
            Assert.Equal(80f, kept[0].H, 0.5f);
        }

        [Fact]
        public void YoloV5_ThresholdFiltersLowScores()
        {
            var task = Load("yolo_v5_2cls.onnx", "alpha", "beta");
            using var src = Scene();
            using var dst = task.Execute(src, Params(1, conf: 75));   // 75%：只剩 .765 的那个

            Assert.Single(task.LastBoxes);
            Assert.Equal(1, task.LastBoxes[0].Class);
        }

        // ============================================================ YOLOv8

        [Fact]
        public void YoloV8_ThreeClasses_ScoreIsClassProbabilityNotMultiplied()
        {
            // b0: class2 概率 .93（v8 没有 objectness）→ 得分就该是 .93，不是 .93×.02
            // b1: .40 低于阈值；b2: 与 b0 同类重叠 → NMS；b3: 全零
            var task = Load("yolo_v8_3cls.onnx", "alpha", "beta", "gamma");
            using var src = Scene();
            using var dst = task.Execute(src, Params(1));

            Assert.Single(task.LastBoxes);
            var b = task.LastBoxes[0];
            Assert.Equal(2, b.Class);
            Assert.Equal("gamma", b.Name);
            Assert.InRange(b.Score, 0.92f, 0.94f);
            // b0 (160,120,64,48) @320 → 原图 (320,240,128,96) → X=256,Y=192
            Assert.Equal(256f, b.X, 0.5f);
            Assert.Equal(192f, b.Y, 0.5f);
            Assert.Equal(128f, b.W, 0.5f);
            Assert.Equal(96f, b.H, 0.5f);
        }

        [Fact]
        public void YoloV8_SingleClass_StillDetects()
        {
            // [1,5,N] 单类 v8：旧实现把第 5 列当 objectness、类别列数为 0 → 一个框都出不来
            var task = Load("yolo_v8_1cls.onnx", "only");
            using var src = Scene();
            using var dst = task.Execute(src, Params(1));

            Assert.Single(task.LastBoxes);
            Assert.Equal(0, task.LastBoxes[0].Class);
            Assert.Equal("only", task.LastBoxes[0].Name);
            Assert.InRange(task.LastBoxes[0].Score, 0.89f, 0.91f);
        }

        [Fact]
        public void YoloV8_NmsIoURespected()
        {
            // IoU 门限放到 95%：b2 与 b0 的重叠（约 91%）不再被抑制 → 两个框都留
            var task = Load("yolo_v8_3cls.onnx", "alpha", "beta", "gamma");
            using var src = Scene();
            using var dst = task.Execute(src, Params(1, iou: 95));

            Assert.Equal(2, task.LastBoxes.Count);
            Assert.All(task.LastBoxes, b => Assert.Equal(2, b.Class));
        }

        // ============================================================ YOLOv8-seg

        [Fact]
        public void YoloV8Seg_TwoClasses_BoxAndMaskApplied()
        {
            var task = Load("yolo_v8_seg_2cls.onnx", "alpha", "beta");
            using var src = Scene();
            using var dst = task.Execute(src, Params(3));

            Assert.Single(task.LastBoxes);
            Assert.Equal(1, task.LastBoxes[0].Class);          // 单类场景之外的多类：得分不得被 class0 乘掉
            Assert.InRange(task.LastBoxes[0].Score, 0.89f, 0.91f);

            // 原型全 1、系数全 1 → 掩膜覆盖推理区，至少有一大片像素被紫色叠加（原图是纯色 40）
            using var diff = new Mat();
            Cv2.Absdiff(src, dst, diff);
            Cv2.CvtColor(diff, diff, ColorConversionCodes.BGR2GRAY);
            Assert.True(Cv2.CountNonZero(diff) > ImgW * ImgH / 4,
                "实例分割没有叠加掩膜：只有框没有像素级区域");
        }

        // ============================================================ 明确报错（不能静默当"没检测到"）

        [Fact]
        public void NonSquareInput_AsksForManualInputSide()
        {
            var task = Load("yolo_v8_nonsquare.onnx", "a", "b", "c");
            using var src = Scene();
            using var dst = task.Execute(src, Params(1));

            Assert.Empty(task.LastBoxes);
            Assert.Contains("非正方形", task.LastSummary);
        }

        [Fact]
        public void UnknownOutputShape_ReportsShapeAndExpectedLayouts()
        {
            var task = Load("not_a_yolo.onnx", "a", "b", "c");
            using var src = Scene();
            using var dst = task.Execute(src, Params(1));

            Assert.Empty(task.LastBoxes);
            Assert.Contains("未知输出形状", task.LastSummary);
            Assert.Contains("YOLOv5", task.LastSummary);
        }

        [Fact]
        public void MissingModelFile_ReportsPathInsteadOfThrowing()
        {
            var task = new DeepLearnTask { ModelPath = ModelPathOf("不存在的模型.onnx") };
            using var src = Scene();
            using var dst = task.Execute(src, Params(1));

            Assert.Empty(task.LastBoxes);
            Assert.Contains("模型文件不存在", task.LastSummary);
        }

        [Fact]
        public void EmptyModelPath_AsksToPickModel()
        {
            var task = new DeepLearnTask();
            using var src = Scene();
            using var dst = task.Execute(src, Params(1));

            Assert.Contains("未加载模型", task.LastSummary);
        }

        // ============================================================ 辅助

        /// <summary>仓库根下的 test_models\&lt;文件名&gt;（从测试输出目录向上找带 test_models 目录的仓库根）</summary>
        private static string ModelPathOf(string fileName)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                string models = Path.Combine(dir.FullName, "test_models");
                if (Directory.Exists(models)) return Path.Combine(models, fileName);
            }
            return Path.Combine(AppContext.BaseDirectory, "test_models", fileName);
        }
    }
}
