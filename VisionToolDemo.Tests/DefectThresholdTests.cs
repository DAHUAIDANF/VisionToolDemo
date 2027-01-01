using System;
using System.Linq;
using System.Text.RegularExpressions;
using OpenCvSharp;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Tasks;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 缺陷类（镜头缺陷 / 表面划伤 / 脏污坏点 / 毛刺）的数量与面积占比分数线。
    ///
    /// 这一批原来是"检出即红、没检出即绿"：镜头上 3 个脏点和一个可以接受的 1 个都判 NG，
    /// 划伤面积 0.4% 和 0.001% 也看不出差别。现在补两档分数线：
    /// 数量上限 + 面积占比上限（x1000，即 0.001% 为单位 —— 缺陷面积极小，整百分比填不出来）。
    /// 锁四件事：参数追加在末尾、默认 0=不判且旧链不越界、没设线时"0 缺陷才 OK"、
    /// 设了线才真正按实测值判 OK/NG。
    /// </summary>
    public class DefectThresholdTests
    {
        // ============================== 判定口径本体 ==============================

        [Fact]
        public void 数量判定_未设上限时只有零缺陷才给OK()
        {
            Assert.Equal(ResultState.Ok, DefectVerdict.CountState(0, 0));
            Assert.Equal(ResultState.Info, DefectVerdict.CountState(3, 0));   // 有缺陷但没标准 -> —，不替现场拍板
        }

        [Fact]
        public void 数量判定_设了上限按小等于判()
        {
            Assert.Equal(ResultState.Ok, DefectVerdict.CountState(3, 5));
            Assert.Equal(ResultState.Ok, DefectVerdict.CountState(5, 5));
            Assert.Equal(ResultState.Ng, DefectVerdict.CountState(6, 5));
            Assert.Equal(ResultState.Ok, DefectVerdict.CountState(0, 5));
        }

        [Fact]
        public void 面积判定_没面积值一律不判()
        {
            Assert.Equal(ResultState.Info, DefectVerdict.AreaState(double.NaN, 0));
            Assert.Equal(ResultState.Info, DefectVerdict.AreaState(double.NaN, 0.05));
            Assert.Equal(ResultState.Info, DefectVerdict.AreaState(double.PositiveInfinity, 0.05));
        }

        [Fact]
        public void 面积判定_未设上限时只有零面积才给OK()
        {
            Assert.Equal(ResultState.Ok, DefectVerdict.AreaState(0, 0));
            Assert.Equal(ResultState.Info, DefectVerdict.AreaState(0.004, 0));
        }

        [Fact]
        public void 面积判定_设了上限按小等于判()
        {
            Assert.Equal(ResultState.Ok, DefectVerdict.AreaState(0.05, 0.05));
            Assert.Equal(ResultState.Ng, DefectVerdict.AreaState(0.0501, 0.05));
        }

        [Fact]
        public void 千分比换算()
        {
            Assert.Equal(0.05, DefectVerdict.LimitFromPermille(50), 6);
            Assert.Equal(0.5, DefectVerdict.LimitFromPermille(500), 6);
            Assert.Equal(0.0, DefectVerdict.LimitFromPermille(0), 6);
        }

        [Fact]
        public void 总判定_任一NG即NG_两档都OK才OK()
        {
            Assert.Equal(ResultState.Ng, DefectVerdict.Overall(ResultState.Ng, ResultState.Ok));
            Assert.Equal(ResultState.Ng, DefectVerdict.Overall(ResultState.Ok, ResultState.Ng));
            Assert.Equal(ResultState.Ng, DefectVerdict.Overall(ResultState.Info, ResultState.Ng));
            Assert.Equal(ResultState.Ok, DefectVerdict.Overall(ResultState.Ok, ResultState.Ok));
            // 数量达标、面积没标准 -> 仍可判 OK（面积这项是"没测出面积"以外的没标准，不该拖累已达标项）
            Assert.Equal(ResultState.Ok, DefectVerdict.Overall(ResultState.Ok, ResultState.Info));
            Assert.Equal(ResultState.Info, DefectVerdict.Overall(ResultState.Info, ResultState.Info));
        }

        [Fact]
        public void 摘要尾巴_没设分数线时为空保证老摘要逐字不变()
        {
            Assert.Equal("", DefectVerdict.Suffix(3, 0.2, 0, 0, ResultState.Info, ResultState.Info, ResultState.Info));
        }

        [Fact]
        public void 摘要尾巴_设了分数线带实测值与判定()
        {
            string s = DefectVerdict.Suffix(3, 0.2, 5, 500, ResultState.Ok, ResultState.Ok, ResultState.Ok);
            Assert.Contains("数量 3/5", s);
            Assert.Contains("面积 0.2000%/0.5000%", s);
            Assert.Contains("OK", s);
        }

        // ============================== 镜头缺陷 ==============================

        /// <summary>黑底白圆盘（镜片），盘内可选若干个黑点缺陷</summary>
        private static Mat LensImage(int dots)
        {
            var img = new Mat(240, 240, MatType.CV_8UC3, Scalar.All(0));
            Cv2.Circle(img, new Point(120, 120), 90, Scalar.All(230), -1, LineTypes.AntiAlias);
            for (int i = 0; i < dots; i++)
            {
                int x = 60 + (i % 3) * 55;
                int y = 90 + (i / 3) * 60;
                Cv2.Circle(img, new Point(x, y), 4, Scalar.All(20), -1, LineTypes.AntiAlias);
            }
            return img;
        }

        private static int[] LensParams(int countLimit = 0, int areaLimitX1000 = 0) =>
            new[] { 0, 0, 10, 15, 20, 0, 8, 400, countLimit, areaLimitX1000 };

        [Fact]
        public void Lens缺陷_两个分数线追加在参数末尾且默认不判()
        {
            var ps = new LensDefectTask().ParamDescriptions;

            Assert.Equal(10, ps.Length);
            Assert.Equal("二值阈值", ps[0].ParamName);            // 老的八项位置不动
            Assert.Equal("最大面积", ps[7].ParamName);
            Assert.Equal("缺陷数上限", ps[8].ParamName);
            Assert.Equal("面积占比上限（×1000）", ps[9].ParamName);
            Assert.Equal(0, ps[8].DefaultValue);
            Assert.Equal(0, ps[9].DefaultValue);
        }

        [Fact]
        public void Lens缺陷_旧链八参数不越界且维持旧摘要()
        {
            using var img = LensImage(0);
            var task = new LensDefectTask();

            task.Execute(img, new[] { 0, 0, 10, 15, 20, 0, 8, 400 });   // 旧流水线只存了 8 个

            Assert.Equal(0, task.CountLimit);
            Assert.Equal(0, task.AreaLimitX1000);
            Assert.Contains("Lens缺陷: 检出", task.LastSummary);
            Assert.DoesNotContain("良品线", task.LastSummary);         // 没分数线 -> 摘要不许多出尾巴
            Assert.Equal(ResultState.Ok, task.VerdictState);           // 0 处缺陷，按"零缺陷才 OK"
        }

        [Fact]
        public void Lens缺陷_干净镜片零缺陷零面积给OK()
        {
            using var img = LensImage(0);
            var task = new LensDefectTask();

            task.Execute(img, LensParams());

            Assert.Equal(0, task.DefectCount);
            Assert.Equal(0, task.DefectAreaPercent, 4);
            Assert.Equal(ResultState.Ok, task.CountState);
            Assert.Equal(ResultState.Ok, task.AreaState);
            Assert.Equal(ResultState.Ok, task.VerdictState);
        }

        [Fact]
        public void Lens缺陷_有缺陷但没分数线只给不表态()
        {
            using var img = LensImage(3);
            var task = new LensDefectTask();

            task.Execute(img, LensParams());

            Assert.True(task.DefectCount > 0, "白盘上打了 3 个黑点，应至少检出 1 处");
            Assert.Equal(ResultState.Info, task.CountState);           // 没标准 -> —
            Assert.Equal(ResultState.Info, task.VerdictState);
            Assert.Contains("面积占比", string.Join(" ", task.LastResultItems.Select(i => i.Name)));
        }

        [Fact]
        public void Lens缺陷_数量上限按实测数判定()
        {
            using var img = LensImage(3);
            var probe = new LensDefectTask();
            probe.Execute(img, LensParams());
            int n = probe.DefectCount;
            Assert.True(n > 0);

            var ok = new LensDefectTask();
            ok.Execute(img, LensParams(countLimit: n));
            Assert.Equal(ResultState.Ok, ok.CountState);
            Assert.Equal(ResultState.Ok, ok.VerdictState);
            Assert.Contains("良品线", ok.LastSummary);

            var ng = new LensDefectTask();
            ng.Execute(img, LensParams(countLimit: Math.Max(1, n - 1)));
            Assert.Equal(ResultState.Ng, ng.CountState);
            Assert.Equal(ResultState.Ng, ng.VerdictState);
            Assert.Contains("NG", ng.LastSummary);
        }

        [Fact]
        public void Lens缺陷_面积占比上限按实测占比判定()
        {
            using var img = LensImage(3);
            var probe = new LensDefectTask();
            probe.Execute(img, LensParams());
            double pct = probe.DefectAreaPercent;
            Assert.True(pct > 0, "有缺陷时面积占比必须大于 0");

            // 上限 = 实测占比 + 余量（换算回 x1000 单位并向上取整）
            var ok = new LensDefectTask();
            ok.Execute(img, LensParams(areaLimitX1000: (int)Math.Ceiling(pct * 1000) + 1));
            Assert.Equal(ResultState.Ok, ok.AreaState);

            // 上限 = 实测占比的一半
            var ng = new LensDefectTask();
            ng.Execute(img, LensParams(areaLimitX1000: Math.Max(1, (int)(pct * 1000 / 2))));
            Assert.Equal(ResultState.Ng, ng.AreaState);
            Assert.Equal(ResultState.Ng, ng.VerdictState);
        }

        // ============================== 表面划伤 ==============================

        private static Mat ScratchImage(bool withScratch)
        {
            var img = new Mat(200, 300, MatType.CV_8UC3, Scalar.All(210));
            if (withScratch)
            {
                // 两条独立划伤：判定需要"检出数"可减，单条划伤测不出 NG 边界
                Cv2.Line(img, new Point(60, 40), new Point(62, 170), Scalar.All(40), 3, LineTypes.AntiAlias);
                Cv2.Line(img, new Point(210, 30), new Point(214, 160), Scalar.All(40), 3, LineTypes.AntiAlias);
            }
            return img;
        }

        private static int[] ScratchParams(int countLimit = 0, int areaLimitX1000 = 0) =>
            new[] { 0, 15, 15, 8, 20, 50, 25, 0, 0, countLimit, areaLimitX1000 };

        [Fact]
        public void 表面划伤_两个分数线追加在参数末尾()
        {
            var ps = new SurfaceScratchTask().ParamDescriptions;

            Assert.Equal(11, ps.Length);
            Assert.Equal("检测 0暗划伤1亮划伤", ps[0].ParamName);
            Assert.Equal("输出叠加图", ps[8].ParamName);
            Assert.Equal("划伤数上限", ps[9].ParamName);
            Assert.Equal("面积占比上限（×1000）", ps[10].ParamName);
            Assert.Equal(0, ps[9].DefaultValue);
            Assert.Equal(0, ps[10].DefaultValue);
        }

        [Fact]
        public void 表面划伤_旧链九参数不越界()
        {
            using var img = ScratchImage(true);
            var task = new SurfaceScratchTask();

            task.Execute(img, new[] { 0, 15, 15, 8, 20, 50, 25, 0, 0 });

            Assert.Equal(0, task.CountLimit);
            Assert.Equal(0, task.AreaLimitX1000);
            Assert.DoesNotContain("良品线", task.LastSummary);
        }

        [Fact]
        public void 表面划伤_没有划伤时零缺陷给OK()
        {
            using var img = ScratchImage(false);
            var task = new SurfaceScratchTask();

            task.Execute(img, ScratchParams());

            Assert.Equal(0, task.ScratchCount);
            Assert.Equal(ResultState.Ok, task.CountState);
            Assert.Equal(ResultState.Ok, task.VerdictState);
        }

        [Fact]
        public void 表面划伤_检出划伤且设了上限才判()
        {
            using var img = ScratchImage(true);
            var probe = new SurfaceScratchTask();
            probe.Execute(img, ScratchParams());
            int n = probe.ScratchCount;
            Assert.True(n >= 2, "画了两条 130px 的暗划伤，应至少检出 2 处，实测 " + n);
            Assert.Equal(ResultState.Info, probe.VerdictState);      // 没标准时不表态

            var ok = new SurfaceScratchTask();
            ok.Execute(img, ScratchParams(countLimit: n));
            Assert.Equal(ResultState.Ok, ok.CountState);
            Assert.Contains("良品线", ok.LastSummary);

            var ng = new SurfaceScratchTask();
            ng.Execute(img, ScratchParams(countLimit: Math.Max(1, n - 1)));
            Assert.Equal(ResultState.Ng, ng.CountState);
            Assert.Equal(ResultState.Ng, ng.VerdictState);
        }

        // ============================== 脏污坏点 ==============================

        private static Mat DirtImage(int dots)
        {
            var img = new Mat(200, 260, MatType.CV_8UC3, Scalar.All(240));
            // 缺陷必须小于形态学核，否则顶帽/底帽响应为 0（大块由划伤/斑块算子负责）
            for (int i = 0; i < dots; i++)
                Cv2.Rectangle(img, new Rect(40 + i * 60, 90, 3, 3), Scalar.All(40), -1);
            return img;
        }

        private static int[] DirtParams(int countLimit = 0, int areaLimitX1000 = 0) =>
            new[] { 1, 9, 20, 2, 200, 0, 0, 0, countLimit, areaLimitX1000 };

        [Fact]
        public void 脏污坏点_两个分数线追加在参数末尾()
        {
            var ps = new DirtDeadPixelTask().ParamDescriptions;

            Assert.Equal(10, ps.Length);
            Assert.Equal("检测 0亮点1暗点2两者", ps[0].ParamName);
            Assert.Equal("重置累积 0否1是", ps[7].ParamName);
            Assert.Equal("缺陷数上限", ps[8].ParamName);
            Assert.Equal("面积占比上限（×1000）", ps[9].ParamName);
        }

        [Fact]
        public void 脏污坏点_旧链八参数不越界()
        {
            using var img = DirtImage(0);
            var task = new DirtDeadPixelTask();

            task.Execute(img, new[] { 1, 3, 20, 2, 200, 0, 0, 0 });

            Assert.Equal(0, task.CountLimit);
            Assert.Equal(0, task.AreaLimitX1000);
            Assert.Equal(ResultState.Ok, task.VerdictState);   // 干净场 -> OK
        }

        [Fact]
        public void 脏污坏点_设了上限按实测数判()
        {
            using var img = DirtImage(3);
            var probe = new DirtDeadPixelTask();
            probe.Execute(img, DirtParams());
            int n = probe.DefectCount;
            Assert.True(n > 0, "白场上打了 3 个 5x5 暗块，应检出");
            Assert.Equal(ResultState.Info, probe.VerdictState);

            var ok = new DirtDeadPixelTask();
            ok.Execute(img, DirtParams(countLimit: n));
            Assert.Equal(ResultState.Ok, ok.VerdictState);

            var ng = new DirtDeadPixelTask();
            ng.Execute(img, DirtParams(countLimit: Math.Max(1, n - 1)));
            Assert.Equal(ResultState.Ng, ng.VerdictState);
        }

        // ============================== 毛刺 ==============================

        [Fact]
        public void 毛刺_数量上限追加在末尾并暴露检出数()
        {
            var ps = new BurrDetectTask().ParamDescriptions;

            Assert.Equal(4, ps.Length);
            Assert.Equal("毛刺数上限", ps[3].ParamName);
            Assert.Equal(0, ps[3].DefaultValue);

            using var img = new Mat(120, 160, MatType.CV_8UC3, Scalar.All(0));
            Cv2.Rectangle(img, new Rect(30, 40, 90, 40), Scalar.All(255), -1);
            var task = new BurrDetectTask();

            task.Execute(img, new[] { 30, 8, 5, 0 });       // 0 = 不判

            Assert.Equal(0, task.CountLimit);
            Assert.NotNull(task.LastResultItems);
            Assert.Contains("毛刺数", task.LastResultItems[0].Name);
            // 没检出毛刺 -> OK；检出但没标准 -> —（不替现场拍板）
            Assert.Equal(task.BurrCount == 0 ? ResultState.Ok : ResultState.Info, task.CountState);
        }

        [Fact]
        public void 毛刺_旧链三参数不越界()
        {
            using var img = new Mat(100, 100, MatType.CV_8UC3, Scalar.All(0));
            Cv2.Rectangle(img, new Rect(20, 20, 60, 60), Scalar.All(255), -1);
            var task = new BurrDetectTask();

            task.Execute(img, new[] { 30, 8, 5 });           // 旧流水线只有 3 个参数

            Assert.Equal(0, task.CountLimit);
            Assert.NotNull(task.LastSummary);
        }

        // ============================== Mura：已有判定，补可复核的数值 ==============================

        [Fact]
        public void Mura_没跑过时判定行是不表态而不是合格()
        {
            var task = new MuraDefectTask();

            Assert.False(task.Evaluated);
            var items = task.LastResultItems;

            Assert.Contains(items, i => i.Name == "判定");
            Assert.Equal(ResultState.Info, items.First(i => i.Name == "判定").State);
        }

        [Fact]
        public void Mura_均匀图判OK且带条纹能量与粗糙度()
        {
            using var img = new Mat(120, 160, MatType.CV_8UC3, Scalar.All(128));
            var task = new MuraDefectTask();

            task.Execute(img, new[] { 100, 15, 8, 60, 12, 0 });

            Assert.True(task.Evaluated);
            Assert.Equal(0, task.Verdict);
            var items = task.LastResultItems;
            Assert.Equal(ResultState.Ok, items.First(i => i.Name == "判定").State);
            Assert.Contains(items, i => i.Name == "条纹能量");
            Assert.Contains(items, i => i.Name == "粗糙度");
        }

        // ============================== 面板标签不许半中半英 ==============================

        [Fact]
        public void 缺陷类结果项名称没有英文()
        {
            using var lensImg = LensImage(3);
            var lens = new LensDefectTask();
            lens.Execute(lensImg, LensParams());

            using var scratchImg = ScratchImage(true);
            var scratch = new SurfaceScratchTask();
            scratch.Execute(scratchImg, ScratchParams());

            using var dirtImg = DirtImage(3);
            var dirt = new DirtDeadPixelTask();
            dirt.Execute(dirtImg, DirtParams());

            object[] tasks = { lens, scratch, dirt };
            foreach (var t in tasks)
            {
                var items = ((IStructuredResult)t).LastResultItems;
                Assert.NotEmpty(items);
                foreach (var it in items)
                {
                    Assert.False(Regex.IsMatch(it.Name, "[A-Za-z]"),
                        string.Format("{0} 的结果项名带了英文：{1}", t.GetType().Name, it.Name));
                    Assert.NotEqual("", it.Name);
                }
            }
        }
    }
}
