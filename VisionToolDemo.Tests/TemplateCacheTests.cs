using System;
using OpenCvSharp;
using VisionToolDemo.Vision;
using Xunit;

namespace VisionToolDemo.Tests
{
    /// <summary>
    /// 模板解码缓存（OperatorChain.DecodeTemplate）的契约测试。
    ///
    /// 为什么要测：缓存把"每次解码一张 PNG"变成"解码一次、之后发拷贝"，
    /// 而调用方（OperatorChain.Run / 界面导入）拿到的模板都在 finally 里 Dispose。
    /// 一旦缓存把内部对象直接交出去，第一次运行结束后缓存就悬垂 —— 表现是第二次运行
    /// 模板变黑图/直接崩，而且只在"跑第二遍"才出现，现场极难复现。所以这里把三条承诺钉住：
    ///   1) 同一 base64 解两次，得到两个**不同实例**（缓存命中也一样）；
    ///   2) 改一份不影响另一份（独立像素缓冲，不是视图共享）；
    ///   3) 调用方 Dispose 掉自己那份之后，再解一次仍然得到正确内容（缓存没被释放带坏）。
    /// </summary>
    [Collection(AutomationGlobals.CollectionName)]
    public class TemplateCacheTests
    {
        private static string MakeBase64(int w = 40, int h = 30)
        {
            using var src = new Mat(h, w, MatType.CV_8UC3, new Scalar(10, 20, 30));
            return OperatorChain.EncodeTemplate(src);
        }

        [Fact]
        public void DecodeTemplate_Twice_ReturnsDifferentInstancesWithSamePixels()
        {
            string b64 = MakeBase64();
            using var first = OperatorChain.DecodeTemplate(b64);
            using var second = OperatorChain.DecodeTemplate(b64);

            Assert.True(first != null && !first.Empty(), "第一次解码应成功");
            Assert.True(second != null && !second.Empty(), "第二次解码应成功");
            Assert.True(!ReferenceEquals(first, second), "缓存命中也必须交出独立对象（调用方会 Dispose）");

            var a = first.At<Vec3b>(0, 0);
            var b = second.At<Vec3b>(0, 0);
            Assert.True(a.Item0 == b.Item0 && a.Item1 == b.Item1 && a.Item2 == b.Item2,
                "两份模板像素必须一致");
        }

        [Fact]
        public void DecodeTemplate_ModifyingOneCopy_DoesNotAffectTheOther()
        {
            string b64 = MakeBase64();
            using var a = OperatorChain.DecodeTemplate(b64);
            using var b = OperatorChain.DecodeTemplate(b64);

            var before = b.At<Vec3b>(5, 5);
            a.SetTo(new Scalar(0, 0, 255));          // 把第一份整张涂红

            var after = b.At<Vec3b>(5, 5);
            Assert.True(before.Item0 == after.Item0 && before.Item1 == after.Item1 && before.Item2 == after.Item2,
                "改一份不能影响另一份，说明不是共享同一块像素缓冲");
        }

        [Fact]
        public void DecodeTemplate_AfterCallerDisposesCopy_CacheStillUsable()
        {
            string b64 = MakeBase64();
            var victim = OperatorChain.DecodeTemplate(b64);
            Assert.NotNull(victim);
            victim.Dispose();                        // 模拟 OperatorChain.Run 的 finally

            using var again = OperatorChain.DecodeTemplate(b64);
            Assert.True(again != null && !again.Empty(), "调用方释放过拷贝之后，缓存仍必须能交出可用模板");
            var px = again.At<Vec3b>(1, 1);
            Assert.True(px.Item2 == 30, "内容应与原始模板一致（BGR 的 R 通道 = 30）");
        }

        [Fact]
        public void DecodeTemplate_EmptyOrWhitespace_ReturnsNull()
        {
            Assert.Null(OperatorChain.DecodeTemplate(""));
            Assert.Null(OperatorChain.DecodeTemplate("   "));
            Assert.Null(OperatorChain.DecodeTemplate(null));
            Assert.Null(OperatorChain.DecodeTemplate("这不是 base64"));
        }
    }
}
