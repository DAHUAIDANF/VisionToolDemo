using System;
using OpenCvSharp;
using VisionToolDemo.Vision.Automation;
using VisionToolDemo.Vision.External;

namespace VisionToolDemo.Vision.Tasks
{
    /// <summary>
    /// Modbus 从站写：把本轮的测量/判定值写进本机 Modbus 从站的保持寄存器，
    /// 让注塑机、贴标机、上位机（只会当主站）主动来读走。
    ///
    /// 与「PLC写入」的区别（现场最容易搞混）：
    ///   · PLC写入 = 本软件当**主站**，往别人（PLC）里写；
    ///   · 从站写   = 本软件当**从站**，把值放到自己的寄存器里等别人来读。
    ///
    /// 字符串槽 0 = 要写的变量名（来源=变量时用）；多个值写连续寄存器。
    /// </summary>
    public class ModbusSlaveWriteTask : CommNodeTaskBase
    {
        public override string TaskName => "Modbus从站写";

        public override TaskParamDesc[] ParamDescriptions => new[]
        {
            new TaskParamDesc { ParamName = "起始地址", Min = 0, Max = 65535, DefaultValue = 100,
                DisplayFormat = "地址:{0}", Group = "从站",
                Tip = "写入保持寄存器的起始地址（4 区，0 起）。\n现场习惯：100=OK/NG，101=X，102=Y，103=数量。" },
            new TaskParamDesc { ParamName = "写入来源 0变量1常量", Min = 0, Max = 1, DefaultValue = 0,
                DisplayFormat = "来源:{0}", Group = "从站",
                Tip = "0 = 写**全局变量**里的值（变量名填在【节点属性 → 输入内容】的「发送内容」框）；\n" +
                      "1 = 写下面这个常量（用于固定标志位，如常写 1 表示「本机在线」）。" },
            new TaskParamDesc { ParamName = "常量值", Min = 0, Max = 65535, DefaultValue = 0,
                DisplayFormat = "常量:{0}", Group = "从站",
                Tip = "来源=常量时写入的值（无符号 16 位）。" },
            new TaskParamDesc { ParamName = "写入个数", Min = 1, Max = 120, DefaultValue = 1,
                DisplayFormat = "个数:{0}", Group = "从站",
                Tip = "要写的寄存器个数；来源=变量时按顺序把多个值写进连续地址。\n" +
                      "变量里少于这个数时：缺的寄存器写 0 并在摘要里提示（不会把上一条结果留在里面）。" },
            new TaskParamDesc { ParamName = "放大倍数 0一1十2百3千", Min = 0, Max = 3, DefaultValue = 0,
                DisplayFormat = "倍数:{0}", Group = "从站",
                Tip = "寄存器是整数，现场坐标是小数毫米：\n" +
                      "×100 后取整再传，上位机除以 100 还原（0.01mm 分辨率足够多数场合）。\n" +
                      "0 = 不放大（原值四舍五入），1 = ×10，2 = ×100，3 = ×1000。" },
        };

        protected override Mat ExecuteCore(Mat srcMat, int[] p)
        {
            ClearItems();
            int address = p.Length > 0 ? Math.Clamp(p[0], 0, 65535) : 100;
            bool fromVar = p.Length > 1 ? p[1] == 0 : true;
            int constant = p.Length > 2 ? Math.Clamp(p[2], 0, 65535) : 0;
            int count = p.Length > 3 ? Math.Clamp(p[3], 1, 120) : 1;
            int scaleIdx = p.Length > 4 ? Math.Clamp(p[4], 0, 3) : 0;
            double scale = scaleIdx switch { 1 => 10, 2 => 100, 3 => 1000, _ => 1 };

            string varName = Slot(0);
            Add(R.Text("通道", "Modbus 从站"));
            Add(R.Int("起始地址", address, "寄存器"));
            Add(R.Int("写入个数", count, "个"));

            var values = new ushort[count];
            string note = "";
            if (fromVar)
            {
                if (varName.Length == 0)
                {
                    SetSummary("Modbus从站写: 失败 —— 没有填变量名");
                    Add(R.Text("判定", "—（没填变量名）"));
                    throw new InvalidOperationException("Modbus从站写：来源=变量时必须填变量名（节点属性输入内容第一行）");
                }
                string raw = "";
                AutomationContext.TryResolveVariable(varName, out raw);
                var parts = (raw ?? "").Split(new[] { ',', '，', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                int used = Math.Min(count, parts.Length);
                for (int i = 0; i < count; i++)
                {
                    if (i < used)
                    {
                        if (!double.TryParse(parts[i], out double v))
                        {
                            SetSummary(string.Format("Modbus从站写: 失败 —— 变量 {0} 的第 {1} 个值不是数字（{2}）",
                                varName, i + 1, parts[i]));
                            Add(R.Text("判定", "—（值不是数字）"));
                            throw new InvalidOperationException("Modbus从站写：变量里的值不是数字（" + parts[i] + "）");
                        }
                        double scaled = Math.Round(v * scale, MidpointRounding.AwayFromZero);
                        values[i] = (ushort)Math.Clamp(scaled, 0, 65535);
                    }
                    else values[i] = 0;
                }
                if (used < count)
                    note = string.Format("变量只给了 {0} 个值，其余 {1} 个寄存器写 0", used, count - used);
                Add(R.Text("变量名", varName));
            }
            else
            {
                values[0] = (ushort)constant;
                Add(R.Int("常量值", constant, ""));
                note = count > 1 ? "来源=常量：除首地址外其余寄存器写 0" : "";
            }

            Add(R.Text("写入值", string.Join(",", values)));

            if (DryRun)
            {
                SetSummary(string.Format("Modbus从站写: 干跑不写 —— [{0}] {1}", address, string.Join(",", values)));
                Finish(true, false, "干跑模式：没有真实写入从站");
                return PassThrough(srcMat);
            }

            var srv = CommHub.ModbusServer;
            if (srv == null || !srv.Running)
            {
                SetSummary("Modbus从站写: 失败 —— 从站未启动");
                Add(R.Text("判定", "—（从站未启动）"));
                throw new InvalidOperationException("Modbus从站写：从站未启动（采集页点「启动从站」）");
            }

            srv.SetRegisters(address, values);
            // 判定类结果要同时给一个线圈：很多注塑机只读线圈就决定取件/报警，
            // 只给寄存器还得让电气工程师自己加一段换算逻辑。
            srv.SetCoil(address, values.Length > 0 && values[0] != 0);

            SetSummary(string.Format("Modbus从站写: [{0}] = {1}{2}", address, string.Join(",", values),
                note.Length > 0 ? "（" + note + "）" : ""));
            Add(R.Text("从站状态", srv.Status));
            Finish(true, true, note.Length > 0 ? note : "已写入从站；外部设备可立即读到");
            return PassThrough(srcMat);
        }
    }
}
