using System;
using System.IO;
using System.Text;
using VisionToolDemo.Vision.Monitor;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 监视墙配置读写：这文件现场会用记事本直接改（改目录、改阵列、改位号样式），
    /// 所以解析必须"改坏了也不崩"——退回默认值继续能看图，而不是软件打不开。
    /// </summary>
    public class MontageConfigTests : IDisposable
    {
        private readonly string _path;

        public MontageConfigTests()
        {
            _path = Path.Combine(Path.GetTempPath(), "vt_montage_cfg_" + Guid.NewGuid().ToString("N") + ".txt");
        }

        public void Dispose()
        {
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        }

        [Fact(DisplayName = "配置：存了再读，阵列/目录/托盘三件套与每格设置都在")]
        public void SaveThenLoad_RoundTrip()
        {
            var cfg = new MontageConfig
            {
                Rows = 3,
                Columns = 4,
                RootDir = @"D:\产线\运行记录",
                Filter = "定位_*.png|AOI_*.png",
                IncludeSubDirs = false,
                AutoRefresh = true,
                IntervalSeconds = 7,
                FollowRun = false,
                TrayMode = true,
                SlotStyle = MontagePicker.SlotStyleNumberRow,
                SlotPrefix = "位",
            };
            cfg.Normalize(3, 4);
            cfg.Cells[5].Label = "工位3";
            cfg.Cells[5].Filter = "AOI_*.png";
            cfg.Cells[5].Newest = 2;
            cfg.Cells[6].Source = 2;

            Assert.True(MontageConfigFile.Save(_path, cfg, out string err), err);

            MontageConfig back = MontageConfigFile.Load(_path);
            Assert.Equal(3, back.Rows);
            Assert.Equal(4, back.Columns);
            Assert.Equal(@"D:\产线\运行记录", back.RootDir);
            Assert.Equal("定位_*.png|AOI_*.png", back.Filter);
            Assert.False(back.IncludeSubDirs);
            Assert.True(back.AutoRefresh);
            Assert.Equal(7, back.IntervalSeconds);
            Assert.False(back.FollowRun);          // 关掉也要原样读回（调机模式）
            Assert.True(back.TrayMode);
            Assert.Equal(MontagePicker.SlotStyleNumberRow, back.SlotStyle);
            Assert.Equal("位", back.SlotPrefix);
            Assert.Equal(12, back.Cells.Count);
            Assert.Equal("工位3", back.Cells[5].Label);
            Assert.Equal("AOI_*.png", back.Cells[5].Filter);
            Assert.Equal(2, back.Cells[5].Newest);
            Assert.Equal(2, back.Cells[6].Source);
        }

        [Fact(DisplayName = "配置：标签里的竖线与反斜杠能被转义（位号常写 A|B 这种并位）")]
        public void Escape_VerticalBarAndBackslash()
        {
            var cfg = new MontageConfig { Rows = 1, Columns = 1 };
            cfg.Normalize(1, 1);
            cfg.Cells[0].Label = @"A|B\C";
            Assert.True(MontageConfigFile.Save(_path, cfg, out string err), err);

            MontageConfig back = MontageConfigFile.Load(_path);
            Assert.Equal(@"A|B\C", back.Cells[0].Label);
        }

        [Fact(DisplayName = "配置：文件被改坏（乱码行/越界数字/缺字段）→ 退回默认值，不抛异常")]
        public void Load_BrokenFileFallsBack()
        {
            File.WriteAllLines(_path, new[]
            {
                "这是一行乱写的备注",
                "行数=999",
                "列数=abc",
                "间隔秒=-3",
                "格1=9|x|y|0|",
                "格2=1",
                "位号样式=7",
            }, new UTF8Encoding(false));

            MontageConfig cfg = MontageConfigFile.Load(_path);
            Assert.Equal(MontageConfigFile.MaxRows, cfg.Rows);      // 夹到上限而不是 999
            Assert.Equal(2, cfg.Columns);                          // 非法 → 默认 2
            Assert.Equal(5, cfg.IntervalSeconds);                  // 非法 → 默认 5
            Assert.Equal(0, cfg.SlotStyle);                        // 夹到 0~2
            Assert.True(cfg.Cells.Count >= 2);
            Assert.Equal(0, cfg.Cells[0].Source);                  // 越界来源回默认（不静默变成"相机"）
            Assert.Equal(1, cfg.Cells[1].Source);                  // 只有一段也能读
            Assert.NotNull(cfg.Cells[1].Label);
        }

        [Fact(DisplayName = "配置：文件不存在 → 默认（托盘阵列开、4 格、按运行记录目录）")]
        public void Load_MissingFileReturnsDefault()
        {
            MontageConfig cfg = MontageConfigFile.Load(Path.Combine(Path.GetTempPath(), "vt_no_such_" + Guid.NewGuid().ToString("N") + ".txt"));
            Assert.True(cfg.TrayMode);
            Assert.True(cfg.FollowRun);            // 没配过也要开：升级后直接就是生产模式
            Assert.Equal(2, cfg.Rows);
            Assert.Equal(2, cfg.Columns);
            Assert.Equal(4, cfg.Cells.Count);
        }

        [Fact(DisplayName = "配置：Normalize 按行列补齐/裁剪，保留已配好的前缀")]
        public void Normalize_KeepsExistingPrefix()
        {
            var cfg = new MontageConfig();
            cfg.Normalize(2, 2);
            cfg.Cells[0].Label = "保留";
            cfg.Normalize(1, 2);      // 缩到 2 格
            Assert.Equal(2, cfg.Cells.Count);
            Assert.Equal("保留", cfg.Cells[0].Label);
            cfg.Normalize(3, 3);      // 扩到 9 格
            Assert.Equal(9, cfg.Cells.Count);
            Assert.Equal("保留", cfg.Cells[0].Label);
        }
    }
}
