using System;
using System.Collections.Generic;
using System.Linq;
using VisionToolDemo.Vision;
using VisionToolDemo.Vision.Automation;

namespace VisionToolDemo.Wpf
{
    /// <summary>
    /// 节点库里的一个条目（节点种类 或 视觉算子）。
    ///
    /// ⚠ 必须是**属性**而不是字段：WPF 的 {Binding Title} 只认属性，
    /// 绑到字段会静默失败（卡片渲染成空白，日志里只有一条 binding error）——
    /// 之前节点库/算子库"看不清里面的内容"就是这个原因。
    /// </summary>
    public sealed class CatalogItem
    {
        public string Title { get; set; } = "";
        public string Sub { get; set; } = "";
        public string Category { get; set; } = "";
        public AutoNodeKind? Kind { get; set; }
        public string OpName { get; set; } = "";

        /// <summary>搜索用（标题 + 说明 + 分类 + 算子名）</summary>
        public string SearchKey { get; set; } = "";

        /// <summary>列表中兜底显示用（万一某处没给模板，至少能看到名字）</summary>
        public override string ToString() => Title.Length > 0 ? Title : OpName;
    }

    /// <summary>
    /// 节点库数据源：把"自动化节点种类"和"全部视觉算子"编成一份可搜索、可分类的清单。
    ///
    /// 参考 OpenVisionForge 的节点库：分类 + 搜索 + 卡片，而不是把所有东西平铺成一个下拉框
    /// （算子已经有 100 个，平铺完全没法用）。
    /// </summary>
    public static class NodeCatalog
    {
        private static List<CatalogItem> _items;

        public static IReadOnlyList<CatalogItem> All => _items ??= Build();

        private static List<CatalogItem> Build()
        {
            var list = new List<CatalogItem>();

            void AddKind(AutoNodeKind kind, string category, string sub)
            {
                var item = new CatalogItem
                {
                    Kind = kind,
                    Category = category,
                    Title = AutoNodeInfo.Title(kind),
                    // 同一分类里会和视觉算子重名（典型：节点「模板匹配」vs 算子「模板匹配」）。
                    // 卡片副标题先亮明来源，用户不用点进详情才能分清是节点还是算子。
                    Sub = "节点 · " + sub,
                };
                item.SearchKey = (item.Title + " " + category + " " + sub + " " + kind).ToLowerInvariant();
                list.Add(item);
            }

            AddKind(AutoNodeKind.Start, "流程", "工作流的入口，只有一个");
            AddKind(AutoNodeKind.End, "流程", "工作流的出口");
            AddKind(AutoNodeKind.Condition, "流程", "按上次匹配是否命中，或按全局变量分支");
            AddKind(AutoNodeKind.Loop, "流程", "循环（次数可取自全局变量）");
            AddKind(AutoNodeKind.BreakLoop, "流程", "结束循环：循环体内提前跳出（条件节点分支连进来即可）");
            AddKind(AutoNodeKind.Wait, "流程", "等待固定毫秒数");
            AddKind(AutoNodeKind.WaitCondition, "流程", "轮询到条件满足（模板/变量/窗口），可超时中止");
            AddKind(AutoNodeKind.Popup, "流程", "弹窗提示（可确认/取消）");

            AddKind(AutoNodeKind.Capture, "采集", "屏幕截图（可存图、可隐藏本窗口）");
            AddKind(AutoNodeKind.Roi, "采集", "区域裁剪ROI：把当前图裁到指定区域并替换，后续节点只在该区域检测");
            AddKind(AutoNodeKind.CameraGrab, "采集", "相机取图：从「采集」页已连接的相机抓一帧作为当前图（可存图上监视墙，文件名带位号）");
            AddKind(AutoNodeKind.PlcRead, "采集", "PLC读取：读寄存器/线圈 → 全局变量（Modbus TCP/RTU）");
            AddKind(AutoNodeKind.PlcWrite, "采集", "PLC写入：写寄存器/线圈 ← 常量或变量（Modbus TCP/RTU）");
            // 工作流页的"数据源"也要有 OPC UA / MQTT：产线上位机现在走这两条线，比 PLC 更常用
            AddKind(AutoNodeKind.OpcRead, "采集", "OPC读取：OPC UA 节点 → 全局变量（采集页已连的服务端）");
            AddKind(AutoNodeKind.OpcWrite, "采集", "OPC写入：OPC UA 节点 ← 常量或变量");
            AddKind(AutoNodeKind.MqttRead, "采集", "MQTT读取：订阅主题的最近一条 → 全局变量（支持通配）");
            AddKind(AutoNodeKind.MqttPublish, "采集", "MQTT发布：上报结果/联动上位机（主题 + 内容）");
            // 自由报文设备（条码枪/拧紧枪/老测试仪/称重表）：只给报文手册，没有标准协议
            AddKind(AutoNodeKind.TcpSend, "采集", "TCP发送：把报文发给采集页已连接的 TCP 设备，可选等应答 → 全局变量");
            AddKind(AutoNodeKind.TcpReceive, "采集", "TCP接收：只读 TCP 通道（设备主动上报，或先发后收拆两个节点）");
            AddKind(AutoNodeKind.SerialSend, "采集", "串口发送：发报文到已连接串口，可选等应答 → 全局变量");
            AddKind(AutoNodeKind.SerialReceive, "采集", "串口接收：只读串口（称重表连续输出、扫码枪触发输出）");
            AddKind(AutoNodeKind.ModbusSlaveWrite, "采集", "Modbus从站写：把结果放进本机从站寄存器，等注塑机/上位机来读（采集页先启动从站）");
            AddKind(AutoNodeKind.OpcServerWrite, "采集", "OPC服务端写：把结果放进本机 OPC UA 服务端节点（判定/结果1-8/说明/时间），等上位机或 MES 用标准 OPC UA 客户端来读（采集页先启动OPC服务）");
            AddKind(AutoNodeKind.Match, "定位匹配", "用模板匹配找目标，输出中心坐标");
            AddKind(AutoNodeKind.Ocr, "识别", "字符识别（OCR），文字进变量");
            AddKind(AutoNodeKind.Rule, "判定", "一条规则：数值范围/等于/包含/非空/下限");
            AddKind(AutoNodeKind.Aggregate, "判定", "汇总所有规则 → 总判定 OK/NG + 明细");
            AddKind(AutoNodeKind.Calibrate, "判定", "标定比例尺：1 像素 = 多少毫米");

            AddKind(AutoNodeKind.Click, "动作", "鼠标点击/双击/移动（坐标可来自变量）");
            AddKind(AutoNodeKind.Key, "动作", "键盘输入（内容可来自变量）");
            AddKind(AutoNodeKind.Window, "动作", "窗口激活/关闭/是否存在/最小化/最大化");
            AddKind(AutoNodeKind.Browser, "动作", "浏览器：按进程识别/激活，刷新/后退/前进/滚动，打开网址");
            AddKind(AutoNodeKind.BrowserElement, "动作", "浏览器元素：识别网页按钮/输入框/文字，点击/输入/读文本");

            AddKind(AutoNodeKind.SetVar, "变量与脚本", "记录信息到全局变量（可引用其它节点的输出）");
            AddKind(AutoNodeKind.Expression, "变量与脚本", "表达式计算（零依赖小语言）写进变量");
            AddKind(AutoNodeKind.Command, "变量与脚本", "命令行：跑外部程序，拿退出码与输出");
            AddKind(AutoNodeKind.Http, "变量与脚本", "HTTP 请求：上报结果或取参数");
            AddKind(AutoNodeKind.TimerTrigger, "流程", "定时触发：按间隔节流，配合循环做周期采集/检测");

            // 全部视觉算子（自动化专用的不列）
            foreach (string name in VisionTaskRegistry.GetVisionToolNames())
            {
                var task = VisionTaskRegistry.GetTask(name);
                int pc = task?.ParamDescriptions?.Length ?? 0;
                string cat = Classify(name);
                var item = new CatalogItem
                {
                    OpName = name,
                    Category = cat,
                    Title = name,
                    Sub = string.Format("算子 · {0} · {1} 个参数", cat, pc),
                };
                item.SearchKey = (name + " " + cat + " " + pc).ToLowerInvariant();
                list.Add(item);
            }

            return list;
        }

        /// <summary>算子按名字归类（用于节点库分组与筛选）</summary>
        public static string Classify(string opName)
        {
            string n = (opName ?? "").ToLowerInvariant();
            bool Has(params string[] keys) => keys.Any(k => n.Contains(k));

            // 工业通信协议（OPC UA / MQTT）必须先判，归「采集」：
            // 否则「MQTT读取」会被下面的「读取」抢到输入源、「OPC写入」会被「写」抢到记录输出。
            if (Has("mqtt", "opc")) return "采集";

            if (Has("读取", "打开", "导入", "拍摄", "采集", "视频", "raw")) return "输入源";
            if (Has("标定", "比例", "棋盘", "畸变")) return "标定计量";
            if (Has("缩放", "裁剪", "旋转", "翻转", "仿射", "透视", "对齐", "拼", "环形", "配准", "极坐标", "光流", "边框")) return "几何变换";
            if (Has("滤波", "高斯", "金字塔", "中值", "均值", "锐化", "平滑", "去噪", "双边", "浓淡", "灰度校正", "gamma",
                    "自动色阶", "反相", "白平衡", "高反差", "饱和度", "去雾", "retinex", "usm",
                    "颜色替换", "直方图", "渐变", "杂色", "摩尔", "水印", "平衡")) return "滤波增强";
            if (Has("二值", "阈值", "分割", "ostu", "otsu", "自适应", "抠图")) return "阈值分割";
            if (Has("腐蚀", "膨胀", "开运算", "闭运算", "形态", "顶帽", "黑帽", "骨架")) return "形态学";
            if (Has("边缘", "canny", "梯度", "sobel", "laplacian", "描边")) return "边缘";
            if (Has("轮廓", "连通", "blob", "区域", "凸包", "外接", "最小包围", "毛刺", "尖角", "纹理", "傅里叶")) return "轮廓与Blob";
            if (Has("距离", "角度", "圆", "线", "面积", "周长", "拟合", "偏心", "同心", "平行", "垂直", "尺寸", "测量", "椭圆")) return "几何测量";
            if (Has("匹配", "定位", "特征", "形状", "模板")) return "定位匹配";
            if (Has("字符", "ocr", "条码", "二维码", "识别", "dm", "dpm", "文字", "深度学习", "onnx")) return "识别";
            if (Has("深度", "点云", "视差", "立体", "3d", "高度")) return "3D视觉";
            if (Has("plc", "modbus", "通信", "相机取图", "grab")) return "采集";
            if (Has("判定", "合格", "ok", "ng", "计数", "统计", "差分", "运动")) return "判定逻辑";
            if (Has("保存", "写", "导出", "记录")) return "记录输出";
            return "其它";
        }

        /// <summary>分类顺序（界面上 chips 与分组的显示顺序）</summary>
        public static readonly string[] CategoryOrder =
        [
            "流程", "采集", "定位匹配", "识别", "3D视觉", "判定", "动作", "变量与脚本",
            "输入源", "标定计量", "几何变换", "滤波增强", "阈值分割", "形态学", "边缘",
            "轮廓与Blob", "几何测量", "判定逻辑", "记录输出", "其它",
        ];
    }
}
