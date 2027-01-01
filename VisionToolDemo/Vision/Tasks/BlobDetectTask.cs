using System;
using OpenCvSharp;
using System.Collections.Generic;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 斑点检测算子（SimpleBlobDetector）：检测高斯拉普拉斯意义上的圆斑（亮点/暗点），
    /// 输出原图叠加斑点圆圈。用于圆点阵列、细胞、焊点定位。
    /// 参数：最小半径、最大半径、灰度极性、检测阈值。
    /// </summary>
    public class BlobDetectTask : IVisionTask, IResultReporter, IStructuredResult
    {

        /// <summary>
        /// 结构化结果：斑点个数 + 上下限判定。
        ///
        /// 原来的口径是"检出 ≥1 个就算 OK"，这在缺件场景里是假良品：
        /// 该有 12 个焊点只检出 8 个，仍然一片绿。上下限就是这里的良品分数线，
        /// 默认 0=不判（保持旧流水线的行为）。
        /// </summary>
        public IReadOnlyList<ResultItem> LastResultItems
        {
            get
            {
                var list = new List<ResultItem>(4);
                list.Add(R.Int("斑点数", BlobCount, "个", CountState));
                if (BlobMin > 0) list.Add(R.Int("个数下限", BlobMin, "个"));
                if (BlobMax > 0) list.Add(R.Int("个数上限", BlobMax, "个"));
                list.Add(R.Text("摘要", LastSummary));
                return list;
            }
        }

        /// <summary>个数判定：设了上下限按上下限判，都没设时沿用旧口径（≥1 个即 OK、0 个即 NG）</summary>
        private ResultState CountState
        {
            get
            {
                if (BlobMin <= 0 && BlobMax <= 0)
                    return BlobCount > 0 ? ResultState.Ok : ResultState.Ng;
                bool ok = (BlobMin <= 0 || BlobCount >= BlobMin)
                       && (BlobMax <= 0 || BlobCount <= BlobMax);
                return ok ? ResultState.Ok : ResultState.Ng;
            }
        }

        /// <summary>本次采用的点数下限（0=不判）</summary>
        public int BlobMin { get; private set; }

        /// <summary>本次采用的点数上限（0=不判）</summary>
        public int BlobMax { get; private set; }

        public string TaskName => "斑点检测";

        public string LastSummary { get; private set; } = "";

        public int BlobCount { get; private set; }

        public TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc
            {
                SupportRoi = true,
                ParamName = "最小半径",
                Min = 1, Max = 50, DefaultValue = 2,
                DisplayFormat = "Rmin:{0}",
                Tip = "斑点最小半径（像素）"
            },
            new TaskParamDesc
            {
                ParamName = "最大半径",
                Min = 5, Max = 200, DefaultValue = 30,
                DisplayFormat = "Rmax:{0}",
                Tip = "斑点最大半径（像素）"
            },
            new TaskParamDesc
            {
                ParamName = "灰度极性",
                Min = 0, Max = 2, DefaultValue = 0,
                DisplayFormat = "极性:{0}",
                Tip = "0=亮斑 1=暗斑 2=都检"
            },
            new TaskParamDesc
            {
                ParamName = "检测阈值",
                Min = 1, Max = 250, DefaultValue = 10,
                DisplayFormat = "阈值:{0}",
                Tip = "斑点对比度阈值（越小越灵敏）"
            },
            // —— 新增参数必须追加在**末尾**（参数按下标存进流水线 JSON，中间插入会错位）——
            new TaskParamDesc
            {
                ParamName = "个数下限",
                Min = 0, Max = 999, DefaultValue = 0,
                DisplayFormat = "≥{0}个",
                Tip = "良品分数线：检出个数少于该值判 NG（缺件/漏检）。\n0 = 不判（保持旧口径：≥1 个即 OK）。"
            },
            new TaskParamDesc
            {
                ParamName = "个数上限",
                Min = 0, Max = 999, DefaultValue = 0,
                DisplayFormat = "≤{0}个",
                Tip = "良品分数线：检出个数多于该值判 NG（多料/异物/重复检出）。\n0 = 不判。"
            }
        };

        public Mat Execute(Mat srcMat, int[] paramValues)
        {
            LastSummary = "";
            BlobCount = 0;
            BlobMin = 0;
            BlobMax = 0;
            if (srcMat == null || srcMat.Empty())
                return new Mat();

            int rMin = Math.Max(1, paramValues[0]);
            int rMax = Math.Max(paramValues[1], rMin + 1);
            int polarity = paramValues[2];
            int thresh = Math.Max(1, Math.Min(250, paramValues[3]));
            // 旧流水线只存了 4 个参数：越界读会抛，按"不判"兜底
            if (paramValues != null && paramValues.Length > 4) BlobMin = Math.Max(0, paramValues[4]);
            if (paramValues != null && paramValues.Length > 5) BlobMax = Math.Max(0, paramValues[5]);

            using (Mat gray = VisionHelper.ToGray(srcMat))
            {
                // 构建 SimpleBlobDetector 参数
                SimpleBlobDetector.Params p = new()
                {
                    MinThreshold = Math.Max(1, 128 - thresh),
                    MaxThreshold = Math.Min(255, 128 + thresh),
                    ThresholdStep = 5,
                    FilterByArea = true,
                    MinArea = (float)(Math.PI * rMin * rMin),
                    MaxArea = (float)(Math.PI * rMax * rMax),
                    FilterByCircularity = true,
                    MinCircularity = 0.6f,
                    FilterByConvexity = false,
                    FilterByInertia = false,
                };
                if (polarity == 0) { p.FilterByColor = true; p.BlobColor = 255; }
                else if (polarity == 1) { p.FilterByColor = true; p.BlobColor = 0; }

                using (var detector = SimpleBlobDetector.Create(p))
                {
                    KeyPoint[] keypoints = detector.Detect(gray);
                    BlobCount = keypoints.Length;

                    Mat dst = srcMat.Channels() == 1
                        ? srcMat.CvtColor(ColorConversionCodes.GRAY2BGR)
                        : srcMat.Clone();
                    foreach (var kp in keypoints)
                        Cv2.Circle(dst, (int)kp.Pt.X, (int)kp.Pt.Y, (int)kp.Size / 2,
                            new Scalar(0, 255, 0), 2, LineTypes.AntiAlias);

                    // 没设分数线时保持旧摘要一字不变（现场对比历史记录不会突然看不懂）
                    LastSummary = (BlobMin <= 0 && BlobMax <= 0)
                        ? $"斑点检测: 检出 {BlobCount} 个斑点（R{rMin}~{rMax}）"
                        : $"斑点检测: 检出 {BlobCount} 个斑点（R{rMin}~{rMax}）"
                          + (BlobMin > 0 ? $" ≥{BlobMin}" : "") + (BlobMax > 0 ? $" ≤{BlobMax}" : "")
                          + (CountState == ResultState.Ok ? " OK" : " NG");
                    return dst;
                }
            }
        }
    }
}
