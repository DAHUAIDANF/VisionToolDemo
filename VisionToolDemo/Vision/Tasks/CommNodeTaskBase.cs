using System;
using System.Collections.Generic;
using System.Text;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// 通信类节点的公共骨架（TCP / 串口的收发）。
    ///
    /// 为什么要有这四个节点：原来的自动化只认"某品牌 PLC 协议"（Modbus/S7/三菱）
    /// 和 OPC UA / MQTT。现场大量设备只给一份"报文手册"—— 条码枪、拧紧枪、
    /// 老测试仪、光学测头、贴标机，都是"发一串十六进制、回一串十六进制"。
    /// 没有自由收发节点，这类设备就接不进来，只能靠外挂小程序转发。
    ///
    /// 三条现场约定（四个节点一致）：
    /// 1. 通道用采集页已连接的那一条（TCP / 串口），节点里不再填 IP/波特率，
    ///    避免"两个地方各填一次、现场改了一个忘了另一个"；
    /// 2. 通信失败 = 本步失败（抛异常中止），不写"失败:xxx"到变量里让下游继续算；
    ///    这是本报次里反复强调的一条：假 OK 比失败更贵；
    /// 3. 干跑（DryRun）一律不碰真实设备，只报"会发什么"，保证节点图能空跑验证。
    /// </summary>
    public abstract class CommNodeTaskBase : VisionTaskBase, INodeStringSource, IStructuredResult
    {
        /// <summary>节点文本槽 0（与 <see cref="NodeStringProvider"/> 同源）</summary>
        public string NodeText { get; set; } = "";

        /// <summary>节点字符串提供者（视觉链与工作流都会注入）</summary>
        public Func<int, string> NodeStringProvider { get; set; }

        private readonly List<ResultItem> _items = new();

        public IReadOnlyList<ResultItem> LastResultItems => _items;

        /// <summary>通信节点不消费输入图（只发报文/取数据），空图也要能跑</summary>
        protected override bool RequiresImage => false;

        /// <summary>取字符串槽：优先运行期注入，其次节点属性里的文本</summary>
        protected string Slot(int index)
        {
            string v = null;
            try { v = NodeStringProvider?.Invoke(index); } catch { }
            if (string.IsNullOrWhiteSpace(v) && index == 0) v = NodeText;
            return (v ?? "").Trim();
        }

        /// <summary>原图透传（动作类算子的统一返回：不改图，但也不能把共享图直接交出去）</summary>
        protected Mat PassThrough(Mat srcMat)
            => srcMat != null && !srcMat.IsDisposed && !srcMat.Empty() ? srcMat.Clone() : new Mat();

        protected bool DryRun => AutomationContext.DryRun;

        protected void ClearItems() => _items.Clear();

        protected void Add(ResultItem item)
        {
            if (item != null) _items.Add(item);
        }

        /// <summary>字节 → 十六进制串（空格分隔，现场手册就是这么写的）</summary>
        protected static string ToHex(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            var sb = new StringBuilder(data.Length * 3);
            foreach (byte b in data) sb.Append(b.ToString("X2")).Append(' ');
            return sb.ToString().TrimEnd();
        }

        /// <summary>字节 → 文本；含不可打印字符时明确标注（避免日志里出现"看起来像正常字符串"的乱码）</summary>
        protected static string ToText(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            string s = Encoding.UTF8.GetString(data).TrimEnd('\r', '\n');
            foreach (char c in s)
                if (c < 32 && c != '\t') return "（含不可打印字符，建议用十六进制格式）" + ToHex(data);
            return s;
        }

        /// <summary>把收到的数据按选择的格式整理成要写变量的字符串</summary>
        protected static string FormatBytes(byte[] data, bool hex)
            => hex ? ToHex(data) : ToText(data);

        /// <summary>结果面板的公共尾部：判定 + 说明</summary>
        protected void Finish(bool ok, bool judged, string note)
        {
            Add(judged ? R.Flag("判定", ok) : R.Text("判定", "—（只收发不判定）"));
            Add(R.Text("说明", note ?? ""));
        }
    }
}
