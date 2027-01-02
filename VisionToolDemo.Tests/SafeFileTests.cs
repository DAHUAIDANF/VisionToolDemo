using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 原子写盘（SafeFile）的契约测试。
    ///
    /// 契约来源：SafeFile 的类注释与全部调用方（配置/管线/主题/节点图/运行记录）。
    /// 对现场可观察的承诺是：
    ///   1) 写成功后，目标文件内容就是新内容（且是完整的一份，绝不半截）；
    ///   2) 整个过程不在目标目录留下临时文件；
    ///   3) 失败时 Try 版本返回 false + 原因，不抛；
    ///   4) 同一路径并发调用不会互相踩掉临时文件。
    /// 第 4 条曾经的实测故障：临时文件名只带进程号，同进程多线程同时保存同一份配置时，
    /// 第二个线程打开同名临时文件抛 IOException（"文件正被另一进程使用"），界面弹出保存失败。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class SafeFileTests : IDisposable
    {
        private readonly string _dir;

        public SafeFileTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "safefile-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void WriteAllText_NewFile_WritesUtf8WithoutBom()
        {
            string path = Path.Combine(_dir, "capture.json");
            string content = "{\"相机\":\"海康\",\"曝光\":1200}";

            SafeFile.WriteAllText(path, content);

            byte[] bytes = File.ReadAllBytes(path);
            // BOM 会让部分老脚本/第三方解析器把首字符读成垃圾，这里明确断言无 BOM
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal(content, new UTF8Encoding(false).GetString(bytes));
        }

        [Fact]
        public void WriteAllText_OverwriteExisting_DropsStaleTailCompletely()
        {
            string path = Path.Combine(_dir, "capture.json");
            File.WriteAllText(path, new string('x', 5000));   // 旧内容比新内容长得多

            SafeFile.WriteAllText(path, "短内容");

            // 覆盖写若在长度上没处理干净，会残留旧内容尾巴，读出来是"短内容xxxx..."
            Assert.Equal("短内容", File.ReadAllText(path));
        }

        [Fact]
        public void WriteAllText_LeavesNoTemporaryFileBehind()
        {
            string path = Path.Combine(_dir, "theme.json");
            SafeFile.WriteAllText(path, "{}");
            SafeFile.WriteAllText(path, "{\"主题\":\"深色\"}");

            string[] leftovers = Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories);
            Assert.Empty(leftovers);
            Assert.Equal(new[] { "theme.json" }, Array.ConvertAll(Directory.GetFiles(_dir), Path.GetFileName));
        }

        [Fact]
        public void WriteAllText_EncodingWithBom_KeepsPreamble()
        {
            // 曾经的回归：GetBytes() 不带前导 BOM，批量 CSV 因此丢了 BOM，
            // Excel 双击打开中文全乱码（现场最常见的"报表打不开"投诉）。
            string path = Path.Combine(_dir, "report.csv");
            SafeFile.WriteAllText(path, "文件名,判定\n", new UTF8Encoding(true));

            byte[] bytes = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
            // 去 BOM 后正文必须完全一致（不能把 BOM 也编码进正文变成两个）
            Assert.Equal("文件名,判定\n", new UTF8Encoding(true).GetString(bytes, 3, bytes.Length - 3));
        }

        [Fact]
        public void WriteAllText_NullContent_WritesEmptyFile()
        {
            string path = Path.Combine(_dir, "empty.txt");
            SafeFile.WriteAllText(path, null);
            Assert.Equal(0, new FileInfo(path).Length);
        }

        [Fact]
        public void WriteAllText_NestedDirectory_CreatesIt()
        {
            string path = Path.Combine(_dir, "a", "b", "chain.json");
            SafeFile.WriteAllText(path, "[]");
            Assert.Equal("[]", File.ReadAllText(path));
        }

        [Fact]
        public void WriteAllText_EmptyPath_ThrowsArgumentException()
        {
            Assert.Throws<ArgumentException>(() => SafeFile.WriteAllText("", "x"));
            Assert.Throws<ArgumentException>(() => SafeFile.WriteAllText(null, "x"));
        }

        [Fact]
        public void TryWriteAllText_UnwritablePath_ReturnsFalseWithReasonAndDoesNotThrow()
        {
            // 用一个"文件"当目录：任何平台都必然创建失败，用来模拟只读盘/权限不足
            string blocker = Path.Combine(_dir, "blocker");
            File.WriteAllText(blocker, "x");
            string path = Path.Combine(blocker, "sub", "cfg.json");

            bool ok = SafeFile.TryWriteAllText(path, "{}", out string error);

            Assert.False(ok);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void WriteAllText_SamePathFromManyThreads_NoExceptionAndResultIsOneCompleteVersion()
        {
            string path = Path.Combine(_dir, "concurrent.json");
            // 每个线程写不同长度的可识别内容：最终文件必须与"某一次写入"完全一致，
            // 不能是两次写入拼起来的混合体，也不能因为临时文件撞名而抛异常
            var contents = new List<string>();
            for (int i = 0; i < 24; i++)
                contents.Add(new string((char)('a' + i), 1000 + i));

            var errors = new ConcurrentBag<Exception>();
            Parallel.For(0, contents.Count, i =>
            {
                try { SafeFile.WriteAllText(path, contents[i]); }
                catch (Exception ex) { errors.Add(ex); }
            });

            Assert.Empty(errors.Select(e => e.GetType().Name + "：" + e.Message));
            Assert.Contains(File.ReadAllText(path), contents);
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        }

        /// <summary>
        /// 闸门表是"用完即摘除"的（引用计数归零就 Remove），所以一条路径被写过一次之后，
        /// 它的锁对象已经不在表里了；下次再来多个线程同时写它，会新建一把空锁。
        /// 这条测试就是把这条路走一遍：先写几百条不同路径（模拟结果图/报告文件名带时间戳，
        /// 闸表不断新增又摘除），再回头并发写第一条路径 —— 仍然必须串行，不能两个线程各拿一把锁。
        /// </summary>
        [Fact]
        public void WriteAllText_ManyDistinctPathsThenConcurrentReuseOfOne_StillSerializes()
        {
            for (int i = 0; i < 200; i++)
                SafeFile.WriteAllText(Path.Combine(_dir, "row-" + i + ".txt"), "第 " + i + " 行");

            string path = Path.Combine(_dir, "row-0.txt");
            var contents = new List<string>();
            for (int i = 0; i < 16; i++)
                contents.Add(new string((char)('A' + i), 3000 + i));

            var errors = new ConcurrentBag<Exception>();
            Parallel.For(0, contents.Count, i =>
            {
                try { SafeFile.WriteAllText(path, contents[i]); }
                catch (Exception ex) { errors.Add(ex); }
            });

            Assert.Empty(errors.Select(e => e.GetType().Name + "：" + e.Message));
            Assert.Contains(File.ReadAllText(path), contents);
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        }
    }
}
