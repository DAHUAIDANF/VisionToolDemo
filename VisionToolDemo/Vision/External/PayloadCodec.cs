using System;
using System.Globalization;
using System.Text;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// 通信报文的编解码小工具（纯函数，不含任何 UI 依赖）。
    ///
    /// 原来这三个方法长在采集页的 code-behind 里（S7ValueBytes / FormatS7 / ParsePayload），
    /// 属于"协议细节"，与界面无关：搬到 Vision 层后 ViewModel 只负责取值和回填文本，
    /// 也便于单测直接验证"地址 + 文本 → 字节"的换算。
    /// </summary>
    public static class PayloadCodec
    {
        /// <summary>
        /// 把界面上的文本按 S7 地址类型转成写入字节。
        /// 位地址（DBX/M0.0/Q0.1…）取 1 字节，字地址（DBW/MW/IW/QW/VW…）取 2 字节，双字（DBD/MD/ID/QD/VD）取 4 字节。
        /// 字节序：低字节在前（S7 线上是大端，写入时由 S7Client 负责再翻转）。
        /// 解析失败返回 null（调用方要显式提示"值无法解析"）。
        /// </summary>
        public static byte[] S7Bytes(string address, string text)
        {
            if (!int.TryParse((text ?? "").Trim(), out int v)) return null;
            string t = (address ?? "").Trim().ToUpperInvariant();
            int need;
            if (t.Contains(".DBX") || t.StartsWith("MB") || t.StartsWith("IB") || t.StartsWith("QB") || t.StartsWith("VB")
                || (t.StartsWith("M") && t.Contains(".")) || (t.StartsWith("I") && t.Contains(".")) || (t.StartsWith("Q") && t.Contains(".")))
                need = 1;
            else if (t.Contains(".DBW") || t.StartsWith("MW") || t.StartsWith("IW") || t.StartsWith("QW") || t.StartsWith("VW")
                     || t.StartsWith("M") || t.StartsWith("I") || t.StartsWith("Q"))
                need = 2;
            else if (t.Contains(".DBD") || t.StartsWith("MD") || t.StartsWith("ID") || t.StartsWith("QD") || t.StartsWith("VD"))
                need = 4;
            else need = 2;   // 默认按字

            byte[] bytes = new byte[need];
            for (int i = 0; i < need; i++) bytes[i] = (byte)((uint)v >> (8 * i));
            return bytes;
        }

        /// <summary>
        /// 把 S7 读到的原始字节按地址类型显示为十进制（线上字节是大端：高字节在前）。
        /// 1 字节按无符号字节，2 字节按 16 位，多于 2 字节按 32 位。
        /// </summary>
        public static string FormatS7(byte[] b, string address)
        {
            if (b == null || b.Length == 0) return "空";
            if (b.Length == 1) return b[0].ToString(CultureInfo.InvariantCulture);
            if (b.Length == 2) return (((b[0] << 8) | b[1])).ToString(CultureInfo.InvariantCulture);
            uint v = 0;
            for (int i = 0; i < 4 && i < b.Length; i++) v = (v << 8) | b[i];
            return v.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 解析"要发送的内容"：HEX 模式按空格/逗号/分号/制表/换行分隔的十六进制，
        /// 否则按 UTF-8 文本。任一字节解析失败返回 null（不能把半截报文发出去）。
        /// </summary>
        public static byte[] ParsePayload(string text, bool hex)
        {
            if (hex)
            {
                var parts = (text ?? "").Split(new[] { ' ', ',', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                byte[] b = new byte[parts.Length];
                for (int i = 0; i < parts.Length; i++)
                    if (!byte.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b[i])) return null;
                return b;
            }
            return Encoding.UTF8.GetBytes(text ?? "");
        }

        /// <summary>接收区展示：HEX 一定显示，UTF-8 仅在全部是可打印字符时附一行文本</summary>
        public static string DescribeReceived(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            var sb = new StringBuilder();
            sb.Append("HEX: ");
            foreach (byte b in data) sb.Append(b.ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
            string ascii = Encoding.UTF8.GetString(data);
            bool printable = true;
            foreach (char c in ascii)
                if (c < 32 && c != '\r' && c != '\n' && c != '\t') { printable = false; break; }
            if (printable) sb.Append("\n文本: ").Append(ascii);
            return sb.ToString();
        }
    }
}
