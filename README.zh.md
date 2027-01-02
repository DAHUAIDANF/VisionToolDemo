**Language**: [English](README.md) | [简体中文](README.zh.md)

---

# VisionToolDemo — 视觉检测工作台（WPF）

基于 C# / .NET 8 + WPF 的桌面视觉检测与自动化工作台，面向**产线连续生产**而不是演示：199 个算子、791 个参数全部中文命名并逐个带提示，输出结构化可判定结果；配有工业通信（PLC / OPC UA / MQTT）、批量断点续跑、运行记录留档、托盘阵列监视墙与按钮级权限审计。

视觉流水线编排、几何测量、3D 点云、OCR / 条码、深度学习训练与推理、托盘多穴位定位、SPC 过程能力、多源融合异常判定，都在同一套算子与工作流节点里。

## 功能特性

- **视觉流水线**：算子链（每步独立实例、结果可追溯），原图 / 结果图 / ROI 三个视图，框选位置与鼠标实际位置一致
- **算子库（199 个 · 791 条参数，中文参数名 + 逐项提示）**
  - 图像预处理 / 增强：灰度、二值化与阈值、滤波、形态学、边缘、缩放旋转、涂抹
  - 定位与匹配：模板匹配、多尺度模板、形状匹配、模板差分、特征点匹配定位、立体匹配 SGBM
  - 几何测量：距离、角度（三点 / 两线）、圆、线、椭圆、面积周长、拟合、偏心、同心、平行、垂直，以及卡尺、Blob、轮廓、几何量测等 19 项分组算子
  - 标定：棋盘格 / 圆点标定，像素→毫米全局生效（µm 级公差可按 px / µm 双口径判）
  - 3D：深度转点云、点云平面拟合、球柱拟合、ICP 配准（抽稀 ≤2 万点）
  - 识别：条码 / 二维码（ZXing 多码型）、条码质量（符号反差 / 调制度 / 多阈值稳健性，等级标注「参考等级」）、OCR（Tesseract，多行 / 多引擎）、字符校验 OCV（错字定位到第 N 字）
  - 判定与统计：判定逻辑、SPC 过程能力（Cp/Cpk/Pp/Ppk + 近 10 件趋势 + 逐件历史）、多模态异常判定（多源融合 D² + 贡献归因）
  - 深度学习：分类 / 目标检测 / 相似度比对推理（ONNX，可外部导入 YOLOv8 模型）
- **多模态异常判定**：把尺寸、PLC 数值、OCR 置信、3D 偏差等拼成一个综合距离，与良品基线（中位数 + MAD 稳健标准化 + 收缩协方差）比对；既判异常，也报是哪一路把结果拉出去的。缺模态一律判「—」不填 0（防假 OK）
- **监视墙（生产盯图）**：定位图与 AOI 图同屏，行 1~6 × 列 1~8 可编辑阵列；托盘阵列模式下标签即托盘位号（A1/A2…）、取图按位号整词匹配（A1 不会命中 A10），缺位显示「没匹配到」而不错位一格；每格可选目录第 N 新 / 固定文件 / 相机实时帧，双击看原图（滚轮缩放、拖动平移）
- **工业通信**：PLC（Modbus TCP / RTU）、OPC UA 客户端、OPC UA 服务端（上位机可读判定 / 结果 / 说明，写设定值）、MQTT、TCP / UDP / 串口自由报文，全部带超时 / 重试 / 断线指示
- **自动化工作流**：39 类节点（画布 → 实例属性 → 运行抽屉），条件分支、循环、变量与表达式、随机偏移模拟人工、批量断点续跑、每轮 trace / event / 结果图 / report.html 留档
- **生产化加固**：业务失败路径落日志、`SafeFile` 原子写（断电不坏配置）、相机断线自愈、按钮级操作权限（工程师 / 操作员）+ 审计日志、班次报表（按小时良率与节拍）、结果图存盘格式可切（默认 JPEG q90）
- **深度学习训练**：训练页数据标注（labelimg 式可视化编辑 + 标签池）、数据增强、YOLOv5 训练、混淆矩阵、导出 ONNX；滑窗多目标、人脸检测增强（YuNet 优先 + Haar 回退）
- **界面**：五套主题（深蓝灰 / 深墨绿 / 深紫罗兰 / 暖橙红 / 亮色浅色）统一跟随，界面双缓冲、WindowChrome 自绘标题栏、图上文字统一走 GDI+（中文不糊不掉字）；MVVM 边界有脚本校验

## 技术栈

| 类别 | 选型 |
|---|---|
| 语言 / 框架 | C#，.NET 8（net8.0-windows），WPF + MVVM |
| 图像处理 | OpenCvSharp（OpenCV 4.13） |
| OCR / 条码 | Tesseract 5（中英语言包）、ZXing.Net |
| 深度学习 | ONNX Runtime（YOLOv5 / YOLOv8 等），YuNet / Haar 人脸检测 |
| 工业通信 | MQTTnet、OPC Foundation OPC UA（Client + Server，1.4.372 LTS）、Modbus TCP/RTU（自实现） |
| 图像编解码 / 导出 | Magick.NET、自实现 XlsxWriter |
| 测试 | xUnit（算子审计、节点覆盖、OPC 服务端、监视墙取图与配置等回归） |
| 工程检查 | `tools/check_mvvm_bindings.py`（MVVM 绑定）、`check_cn_putext.py`（中文显示）、`check_memory_leaks.py`（内存泄漏风险） |

## 目录结构

```
VisionToolDemo/
├── VisionToolDemo/
│   ├── Vision/              # 视觉核心：算子（Tasks）、工作流（Automation）、外部设备（External）
│   │   ├── Fusion/          # 多模态融合判定（纯逻辑，可单测）
│   │   ├── Monitor/         # 监视墙取图与托盘位号（纯逻辑，可单测）
│   │   ├── Production/      # 留档、审计、班次报表、清理
│   │   └── Train/           # 深度学习训练
│   └── Wpf/                 # 界面：页面（Views）、视图模型（ViewModels）、主题样式
├── VisionToolDemo.Tests/    # 单元测试
├── docs/                    # 使用说明 / 接口文档 / MVVM 规范 / 运维说明
├── tools/                   # 三项工程检查脚本
├── test_models/             # 测试模型
└── test_workflows/          # 测试流程
```

## 快速开始

1. 环境要求：Windows 10/11（x64），.NET 8 SDK
2. 还原并构建：

```bash
dotnet build VisionToolDemo/VisionToolDemo.csproj -c Release
```

3. 运行：`dotnet run --project VisionToolDemo/VisionToolDemo.csproj`，或打开 `VisionToolDemo/VisionToolDemo.csproj` 按 F5
4. 单元测试（需要 WindowsDesktop 运行时）：

```bash
dotnet test VisionToolDemo.Tests/VisionToolDemo.Tests.csproj
```

5. 工程检查（在仓库根）：

```bash
python3 tools/check_mvvm_bindings.py && python3 tools/check_cn_putext.py && python3 tools/check_memory_leaks.py
```

6. 性能基准（必须在 Windows 上跑，结果写 `BenchmarkDotNet.Artifacts`）：

```bash
dotnet run --project VisionToolDemo.Benchmarks -c Release -- --filter *
```

7. 持续集成：`.github/workflows/ci.yml` 在 Windows runner 上编译三个工程、跑全量测试与三个静态检查

## 使用文档

- [软件使用说明](docs/软件使用说明.md) —— 现场操作手册（九个页面怎么用、监视墙托盘位号用法、常见问题自查表、上线前自检清单）
- [软件接口详细文档](docs/软件接口详细文档.md) —— 开发与集成契约（算子 / 参数 / 结构化结果 / 节点 / 通信接口 + 199 个算子 791 条参数全表）
- [生产运维说明](docs/生产运维说明.md) —— 日志、原子写、批量续跑、相机自愈、权限与审计
- [MVVM 规范](docs/MVVM规范.md) —— 视图 / 视图模型边界与绑定校验口径
- [重构路线图](docs/重构路线图-参数强类型化与UI解耦.md) —— 参数强类型化与 UI 解耦的分批计划、验收线与风险
- [权限人工核对清单](docs/权限人工核对清单.md) —— 按钮级权限人工验收
- [深度学习使用说明](docs/深度学习使用说明.md)
- [目标跟踪说明](docs/目标跟踪说明.md)
- [训练功能说明](docs/训练功能说明.md)

## 说明

- 依赖的深度学习模型（如 YuNet 人脸检测 ONNX）为开源模型，训练与推理接口遵循 ONNX 标准，可替换自有模型（外部导入 YOLOv8 已实测可用）。
- 项目使用开源免费可商用组件（OpenCV、Tesseract、ONNX Runtime、MQTTnet、OPC Foundation 等），不依赖付费组件。
- 条码质量算子给出的等级为「参考等级」：UEC / FPD 两项未实现，不能当正式分级报告使用。
- 监视墙靠文件名里的托盘位号对位；软件自带运行记录的存图命名（`captures/node{id}_{节点名}.jpg`、`final.png`）不含位号，需按产线规则给存图名加位号，或把该格改用固定文件 / 相机实时帧。
