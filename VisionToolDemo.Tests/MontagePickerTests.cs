using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VisionToolDemo.Vision.Monitor;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 监视墙取图与托盘位号（纯逻辑，Linux 上也能跑）。
    ///
    /// 这组用例钉住的都是"屏幕上完全看不出来"的错：
    ///   · 位号 A1 命中了 A10 的图 → 第 1 格显示第 10 格的图，人看着都是"一张产品图"；
    ///   · 纯数字位号 1 命中了 0001；
    ///   · 定位图与 AOI 图排序口径不一致 → 第 7 件的定位配第 6 件的 AOI；
    ///   · 缺一张图时格子不错位（按位号取图，缺位就是空，不会整体前移一格）。
    /// </summary>
    public class MontagePickerTests : IDisposable
    {
        private readonly string _dir;

        public MontagePickerTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "vt_montage_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private string Touch(string name, DateTime writeTime)
        {
            string p = Path.Combine(_dir, name);
            File.WriteAllText(p, "x");
            File.SetLastWriteTimeUtc(p, writeTime);
            return p;
        }

        // ==================== 位号生成 ====================

        [Fact(DisplayName = "位号：字母行+数字列 = A1、A2、B1、B2（行优先）")]
        public void SlotLabel_LetterRow()
        {
            Assert.Equal("A1", MontagePicker.SlotLabel(0, 0, 2, MontagePicker.SlotStyleLetterRow));
            Assert.Equal("A2", MontagePicker.SlotLabel(0, 1, 2, MontagePicker.SlotStyleLetterRow));
            Assert.Equal("B1", MontagePicker.SlotLabel(1, 0, 2, MontagePicker.SlotStyleLetterRow));
            Assert.Equal("C4", MontagePicker.SlotLabel(2, 3, 4, MontagePicker.SlotStyleLetterRow));
        }

        [Fact(DisplayName = "位号：纯顺序号按「行优先」编号（不出蛇形）")]
        public void SlotLabel_Sequence()
        {
            Assert.Equal("1", MontagePicker.SlotLabel(0, 0, 4, MontagePicker.SlotStyleSequence));
            Assert.Equal("4", MontagePicker.SlotLabel(0, 3, 4, MontagePicker.SlotStyleSequence));
            Assert.Equal("5", MontagePicker.SlotLabel(1, 0, 4, MontagePicker.SlotStyleSequence));
            Assert.Equal("16", MontagePicker.SlotLabel(3, 3, 4, MontagePicker.SlotStyleSequence));
        }

        [Fact(DisplayName = "位号：数字行+字母列，且前缀拼在最前")]
        public void SlotLabel_NumberRow_WithPrefix()
        {
            Assert.Equal("1A", MontagePicker.SlotLabel(0, 0, 3, MontagePicker.SlotStyleNumberRow));
            Assert.Equal("2C", MontagePicker.SlotLabel(1, 2, 3, MontagePicker.SlotStyleNumberRow));
            Assert.Equal("位B2", MontagePicker.SlotLabel(1, 1, 3, MontagePicker.SlotStyleLetterRow, "位"));
        }

        [Fact(DisplayName = "位号：越界行列按 0 兜底，不会抛")]
        public void SlotLabel_NegativeInputClamped()
        {
            Assert.Equal("A1", MontagePicker.SlotLabel(-5, -3, 0, MontagePicker.SlotStyleLetterRow));
        }

        // ==================== 位号整词匹配 ====================

        [Fact(DisplayName = "位号匹配：A1 不能命中 A10 / BA1，能命中 定位_A1_0007.png")]
        public void HasSlotToken_Boundary()
        {
            Assert.True(MontagePicker.HasSlotToken("定位_A1_0007.png", "A1"));
            Assert.True(MontagePicker.HasSlotToken("A1.png", "A1"));
            Assert.True(MontagePicker.HasSlotToken("AOI-A1.jpg", "A1"));
            Assert.False(MontagePicker.HasSlotToken("定位_A10_0007.png", "A1"));
            Assert.False(MontagePicker.HasSlotToken("定位_BA1_0007.png", "A1"));
            Assert.False(MontagePicker.HasSlotToken("定位_A11.png", "A1"));
        }

        [Fact(DisplayName = "位号匹配：纯数字位号 1 不能命中 0001 / 1A（防整盘错位）")]
        public void HasSlotToken_NumericBoundary()
        {
            Assert.True(MontagePicker.HasSlotToken("位1.png", "1"));
            Assert.True(MontagePicker.HasSlotToken("位1_20270102.png", "1"));
            Assert.False(MontagePicker.HasSlotToken("位00001.png", "1"));
            Assert.False(MontagePicker.HasSlotToken("位11.png", "1"));
            Assert.False(MontagePicker.HasSlotToken("位1A.png", "1"));
        }

        [Fact(DisplayName = "位号匹配：前缀参与匹配（位A3 不会命中 A3）")]
        public void HasSlotToken_WithPrefix()
        {
            Assert.True(MontagePicker.HasSlotToken("定位_位A3_1.png", "位A3"));
            Assert.False(MontagePicker.HasSlotToken("定位_A3_1.png", "位A3"));
        }

        [Fact(DisplayName = "位号匹配：空位号/空文件名一律 false")]
        public void HasSlotToken_Empty()
        {
            Assert.False(MontagePicker.HasSlotToken("", "A1"));
            Assert.False(MontagePicker.HasSlotToken("A1.png", ""));
        }

        // ==================== 按位号取图 ====================

        [Fact(DisplayName = "按位号取图：同一穴位多件时取第 N 新，缺位返回 null 而不是顺延")]
        public void PickBySlot_NewestAndMissing()
        {
            DateTime t0 = new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc);
            string a1Old = Touch("定位_A1_0001.png", t0);
            string a1New = Touch("定位_A1_0002.png", t0.AddMinutes(1));
            string b2 = Touch("定位_B2_0001.png", t0.AddMinutes(2));

            string[] files = Directory.GetFiles(_dir);

            Assert.Equal(a1New, MontagePicker.PickBySlot(files, "*.png", "A1", 1));
            Assert.Equal(a1Old, MontagePicker.PickBySlot(files, "*.png", "A1", 2));
            Assert.Null(MontagePicker.PickBySlot(files, "*.png", "A1", 3));      // 只有两件
            Assert.Equal(b2, MontagePicker.PickBySlot(files, "*.png", "B2", 1));
            Assert.Null(MontagePicker.PickBySlot(files, "*.png", "A10", 1));    // 缺位就是空
        }

        [Fact(DisplayName = "按位号取图：筛选同样生效（定位图与 AOI 图分开看）")]
        public void PickBySlot_FilterApplies()
        {
            DateTime t0 = new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc);
            string locate = Touch("定位_A3_1.png", t0);
            string aoi = Touch("AOI_A3_1.png", t0.AddMinutes(1));

            string[] files = Directory.GetFiles(_dir);

            Assert.Equal(locate, MontagePicker.PickBySlot(files, "定位_*.png", "A3", 1));
            Assert.Equal(aoi, MontagePicker.PickBySlot(files, "AOI_*.png", "A3", 1));
        }

        [Fact(DisplayName = "位号清单：目录里只出现 A1/B1 时，A2 不算存在（界面据此提示缺图）")]
        public void SlotsPresent_OnlyExisting()
        {
            DateTime t0 = new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc);
            Touch("定位_A1_1.png", t0);
            Touch("定位_B1_1.png", t0);

            string[] hits = MontagePicker.SlotsPresent(Directory.GetFiles(_dir), "*.png",
                new List<string> { "A1", "A2", "B1", "B2" });

            Assert.Equal(new[] { "A1", "B1" }, hits);
        }

        // ==================== 第 N 新（原有口径不许变）====================

        [Fact(DisplayName = "第 N 新：主序按写入时间，时间相同按文件名降序（每次刷新顺序一致）")]
        public void Pick_NewestOrderIsStable()
        {
            DateTime same = new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc);
            Touch("图_0001.png", same);
            Touch("图_0002.png", same);
            Touch("图_0003.png", same.AddSeconds(1));

            string[] files = Directory.GetFiles(_dir);

            Assert.Equal("图_0003.png", Path.GetFileName(MontagePicker.Pick(files, "*.png", 1)));
            Assert.Equal("图_0002.png", Path.GetFileName(MontagePicker.Pick(files, "*.png", 2)));
            Assert.Equal("图_0001.png", Path.GetFileName(MontagePicker.Pick(files, "*.png", 3)));
            Assert.Null(MontagePicker.Pick(files, "*.png", 4));
        }

        [Fact(DisplayName = "通配符：不引入正则，`*` `?` 只按字面处理")]
        public void Wildcard_LiteralOnly()
        {
            Assert.True(MontagePicker.Matches("a.png", MontagePicker.SplitPatterns("*.png;*.jpg")));
            Assert.True(MontagePicker.Matches("b.JPG", MontagePicker.SplitPatterns("*.png;*.jpg")));
            Assert.False(MontagePicker.Matches("c.bmp", MontagePicker.SplitPatterns("*.png")));
            Assert.True(MontagePicker.Matches("定位_0007.png", MontagePicker.SplitPatterns("定位_000?.png")));
            Assert.True(MontagePicker.Matches("aB.png", MontagePicker.SplitPatterns("ab.png")));    // 不区分大小写
        }

        [Theory(DisplayName = "阵列排布：产品数 → 尽量方正、尽量少留空位（6→2×3，7→2×4，12→3×4）")]
        [InlineData(1, 1, 1)]
        [InlineData(2, 1, 2)]
        [InlineData(4, 2, 2)]
        [InlineData(6, 2, 3)]
        [InlineData(7, 2, 4)]
        [InlineData(8, 2, 4)]
        [InlineData(9, 3, 3)]
        [InlineData(10, 2, 5)]
        [InlineData(12, 3, 4)]
        [InlineData(16, 4, 4)]
        [InlineData(24, 4, 6)]
        [InlineData(48, 6, 8)]
        public void BestGridFor_FitsProducts(int count, int expectRows, int expectCols)
        {
            MontagePicker.BestGridFor(count, MontageConfigFile.MaxRows, MontageConfigFile.MaxColumns,
                out int rows, out int cols);
            Assert.Equal(expectRows, rows);
            Assert.Equal(expectCols, cols);
            Assert.True(rows * cols >= count || count > MontageConfigFile.MaxRows * MontageConfigFile.MaxColumns);
        }

        [Fact(DisplayName = "阵列排布：产品数超上限给满阵列 / 非正数按 1 个处理，都不抛")]
        public void BestGridFor_OutOfRange()
        {
            MontagePicker.BestGridFor(999, MontageConfigFile.MaxRows, MontageConfigFile.MaxColumns,
                out int rows, out int cols);
            Assert.Equal(MontageConfigFile.MaxRows, rows);
            Assert.Equal(MontageConfigFile.MaxColumns, cols);

            MontagePicker.BestGridFor(0, MontageConfigFile.MaxRows, MontageConfigFile.MaxColumns,
                out int r1, out int c1);
            Assert.Equal(1, r1 * c1);

            MontagePicker.BestGridFor(-5, 0, 0, out int r2, out int c2);   // 上限写坏也不能除零/死循环
            Assert.Equal(1, r2 * c2);
        }
    }
}
