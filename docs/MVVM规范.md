# MVVM 规范（VisionToolDemo）

> 适用范围：`VisionToolDemo/Wpf/` 下所有 View（页面、窗口、对话框）。
> 建立时间：2027-01-02。起因：设置页把"存图格式"的业务逻辑写进了 code-behind，用户用一个词纠正——「mvvm」；
> 随后要求扩大到**整个项目**。

## 1. 一条判定线

> **界面看到什么（长得怎么样、鼠标怎么动）属于 View；界面背后的数据、状态、规则、持久化、命令属于 ViewModel。**

| 内容 | 去处 |
| --- | --- |
| 业务状态、连接状态、开关标志 | ViewModel（属性 + `Set()` 通知） |
| 设备/网络/文件/数据库访问 | ViewModel（内部 `Task.Run`，结果用 `OnUi` 回投） |
| 配置读写与持久化（`CaptureConfig`、`access.json`、`imagesave.json`…） | ViewModel |
| 权限闸门（工程师/操作员）、审计日志 | ViewModel |
| 按钮动作 | ViewModel 的 `RelayCommand`，View 只写 `Command="{Binding XxxCommand}"` |
| 状态提示文本（"正在连接…"、"读取失败：…"） | ViewModel 的属性，View 绑定 |
| 每秒/定时刷新 | ViewModel 的 `DispatcherTimer`，View 只在 Loaded/Unloaded 里 Start/Stop |
| 画布拖拽、连线、缩放、命中测试 | View（code-behind） |
| 图像控件上的鼠标框选/标注绘制 | View |
| 参数面板等"看数据决定长什么样"的动态控件构建 | View（数据从 VM 取） |
| 主题色点点击、`ThemeUi`/`ThemeManager` 调用 | View |
| `PasswordBox` 密码中转（WPF 不能绑定 `Password`） | View（`PasswordChanged` → VM 属性） |
| 窗口级行为（`WindowChrome`、最大化、关闭确认） | View |

## 2. 当前状态（实测）

| 页面 | XAML 绑定名 | code-behind | ViewModel | 状态 |
| --- | --- | --- | --- | --- |
| **MainWindow（主窗口）** | **6** | **270**（原 275） | **MainWindowViewModel 162** | **第 7 批完成** |
| SettingsPage | 11 | 194 | SettingsViewModel 211 | 达标 |
| HistoryPage | 9 | 147 | HistoryViewModel 258 | 达标 |
| CatalogPage | 6 | 74 | CatalogViewModel 214 | 达标 |
| HelpPage | 7 | 23 | HelpViewModel 208 | 达标 |
| **CapturePage（采集与通信）** | **104** | **78**（原 1042） | **CaptureViewModel 1553** | **第 1 批完成** |
| **TrainPage（训练）** | **54** | **703**（原 1960） | **TrainViewModel 1536** | **第 2 批完成** |
| **AutomationPage（自动化）** | **13** | **1394**（原 1974） | **AutomationViewModel 1037** | **第 3 批完成** |
| **PipelinePage（视觉流水线）** | **30** | **2610**（原 3318） | **PipelineViewModel 1409** | **第 4/5/6 批完成** |

采集页这一批把 1042 行 code-behind 压到 78 行：业务全在 `CaptureViewModel`，
View 只剩「装配 DataContext + 主题色点 + PasswordBox 中转 + Loaded/Unloaded 启停刷新」。
协议编解码（S7 地址→字节、接收区 HEX/UTF-8 展示）顺带从 code-behind 下沉到
`Vision/External/PayloadCodec.cs`，可以单测。

训练页这一批把 1960 行 code-behind 压到 703 行：训练/标注/配置/日志/断点全在 `TrainViewModel`，
View 只剩「画布坐标换算 + 命中测试 + 鼠标三态 + Canvas 画框画曲线 + 混淆矩阵格子 + 缩略图滚动」。
标注数据层（原来在 code-behind 里手写 JSON）下沉到 `Vision/Train/AnnotBox.cs`（数据模型）与
`Vision/Train/AnnotDataset.cs`（标注.json 读写/增删/标签池），可以单测
（`VisionToolDemo.Tests/AnnotDatasetTests.cs`，12 个用例）。

自动化页这一批把 1974 行 code-behind 压到 1394 行：节点图数据、节点增删/连线/位置/参数/模板写入、
节点库筛选（搜索 150ms 防抖 + 分类计数）、校验、运行/干跑/单步/停止、统计与预览图、运行记录、
图 JSON 导入导出、900ms 防抖自动备份、配方保存套用全部搬进 `AutomationViewModel`。
View 只剩画布控件生成与命中测试、拖动/平移/缩放、实例属性控件生成、工具栏与节点库 chip、
文件对话框与 JSON/示例/配方/帮助窗口。校验结果与运行记录由匿名类型 + 反射改强类型
（`AutomationViewModel.IssueRow` / `RecordRow`），双击定位不再 `GetProperty("NodeId")`。

视觉流水线页这一批（全项目最大的一页）把 3318 行 code-behind 压到 2747 行：
算子库数据与筛选（搜索 150ms 防抖、分类计数、无命中退回「全部」）、算子链数据
（`PipelineViewModel.ChainStep`：算子名/参数/文本/模板/输入输出图/耗时/摘要）与增删移位、
参数数组防御（`PadValues`：旧链缺位补齐 + 算子级 ROI 的 5 位）、整条链后台执行
（逐步进度、按步中止）、结果面板（`ResultRows`/`ResultStats`/`ResultBrushKey`）、
班次统计与报表、输入图与各步输出图的所有权（换图/清链/释放）、算子链导出导入、
工程师与运行期闸门全部搬进 `PipelineViewModel`。
View 只剩画布控件与鼠标交互（框选/卡尺/笔刷/几何/缩放平移）、参数/模板/模型/跟踪控件的生成、
图像位图渲染、文件对话框与弹窗；链步类型改用 `using ChainStep = PipelineViewModel.ChainStep` 别名，
画布那几百行不必逐处改名。链列表的 `SelectedItem` 是 **OneWay** 绑定 + `SelectionChanged` 显式回写，
避免"重建 ItemsSource 时清空选中被反向写回 VM"这一经典坑。

第 5 批继续把"算子实例上的业务操作"从 View 收进 VM（面板控件生成仍留 View）：
深度学习/相似度的模型加载（**当场构造 InferenceSession 验证能不能打开** + 读出输入元数据）、
标签文件解析（兼容 coco.yaml / 序号 / 引号 / 短横线）、清模型、设/清参考图、模型状态文案；
目标跟踪的框选目标初始化（类型取该步参数第 0 位）与重置、跟踪状态文案；
模板导入/裁模板/清除统一走 `Vm.ImportTemplate` / `SetTemplateFromSelection` / `ClearTemplate`
（原来 View 里自己 `Cv2.ImRead` 并直接改 `step.Template`，绕过了 VM 的释放与审计路径）。
code-behind 2747 → 2611 行，VM 1161 → 1355 行。

第 6 批（"写入口唯一化"）：
- 参数值写入只有一个入口 `Vm.SetStepValue(step, index, value)`：`step` 非空写该步 `Values`，
  为空写浏览器预览算子的值数组。原来 View 的滑块与输入框各自 `values[i] = v`，
  这个 `values` 有时是链步数组、有时是浏览器数组，靠闭包捕获——链步与预览两条路的写法不一致。
  补位后的数组也不再直接赋给 `step.Values`，改走 `Vm.SetStepValues`。
- 右键"是否保存当前图像"搬进 `Vm.SaveDisplayImage(path)`：编码复用 `ImageSaveFormat.TryEncode`
  （jpg 走 libjpeg-turbo q95、png 无损），扩展名按用户另存时选的走（不跟批量场景的全局设置混），
  失败返回原因、成功写审计日志与状态栏；View 只剩"确认一句 + 选文件名"。
- 新增 4 个 xUnit 用例：`SetStepValue_NullStep_WritesBrowserValues`（含越界静默）、
  `SetStepValue_ChainStep_WritesStepValues`、`SaveDisplayImage_NoImage_ReturnsReason`、
  `SaveDisplayImage_WritesPngAndJpeg`（真落盘并读回尺寸）。

第 7 批（主窗口：把"策略"与"收尾"从窗口里拿出来）：
- 开窗尺寸/居中策略变成 `MainWindowViewModel.PreferredWindowRect(...)` **纯函数**：
  工作区 92%×94%、上限 1680×1000、不小于最小尺寸、居中、副屏偏移跟随、取不到工作区退回最小尺寸。
  原来这四行 `Math.Max/Min` 混在构造函数里，小屏上"窗口比工作区还大"只能靠眼睛发现，现在有 5 个用例钉住。
- 状态栏右侧"屏幕/DPI/工作区/窗口"那一行的**文案口径**进 `SetScreenMetrics(dpi, waW, waH, winW, winH)`：
  View 只负责量（`PresentationSource` / `SystemParameters` 是视图操作），拼文本只此一处；
  取不到 DPI 时按 96 兜底，不让现场读到 `DPI 0 (0%)`。
- 退出收尾进 `Shutdown()`（幂等）：断开相机/PLC/MQTT/OPC 全部连接 + 审计日志。
  这是业务收尾不是窗口动作，原来直接写在 `Closed` 事件里。
- 导航高亮删掉 View 里那份"key → 按钮"字典，改成遍历 `NavHost` 按各按钮自己的
  `CommandParameter` 比对 —— 页面清单的唯一来源变成 VM 的 `PageTitles`，增删页面不会漏改两处。

> 2027-01 增量：采集页新增 Modbus 从站与 OPC UA **服务端**（两类"本软件当被读方"的能力）。
> 启停命令、端口文本、状态文本全部在 `CaptureViewModel`（`StartOpcServerCommand` / `OpcServerStatus` 等），
> XAML 只做 `{Binding}`；服务端实例挂 `CommHub.OpcServer`，随 `DisconnectAll()` 释放。
> 通信类**算子**（TCP/串口收发、Modbus 从站写、OPC 服务端写）不是 UI，仍走 `Vision/Tasks` + `AutomationGraph` 的节点约定，不进 ViewModel。

## 3. 分批计划（每批独立可编译、可验收）

1. **采集与通信页** —— 已完成（第 1 批）。
2. **训练页** —— 已完成（第 2 批，原 1960 行 → 703 行）。
3. **自动化页** —— 已完成（第 3 批，原 1974 行 → 1394 行）。
4. **视觉流水线页** —— 已完成（第 4 批，原 3318 行 → 2747 行；第 5 批 → 2611；第 6 批 → 2610）。
5. **算子实例业务（模型/参考图/跟踪/模板）** —— 已完成（第 5 批）。
6. **写入口唯一化（参数值 / 存图）** —— 已完成（第 6 批）。
7. **主窗口（开窗策略 / 状态栏口径 / 退出收尾 / 导航高亮）** —— 已完成（第 7 批）。

七批全部完成，全项目 MVVM 边界统一：9 个 View 的绑定名校验通过（`tools/check_mvvm_bindings.py`），
内存与 GDI+ 文字检查保持 ERROR 0，两个工程 `dotnet build` 均 0 error 0 warning。
测试工程新增 19 个视图模型用例：`PipelineViewModelTests` 11 个、`MainWindowViewModelTests` 8 个。

每批完成的验收条件（三条全过才算完）：
- `dotnet build` 0 error 0 warning（云端可验）；
- `python3 tools/check_mvvm_bindings.py` 通过（每个 `{Binding}` 都能在对应 VM 找到）；
- 该页 code-behind 里**没有**设备/网络/文件/配置读写代码（只剩视图职责）。

## 4. 迁移配方（照这个顺序做，别跳）

1. 读该页 `.xaml` 与 `.xaml.cs`，列出「控件名 → 用途」和「方法 → 做的事」。
2. 建 `XxxViewModel : ViewModelBase`：先把**属性**建齐（文本框存 `string`，下拉框存 `int` 的 `SelectedIndex`，
   布尔存 `bool`），状态文本建 `XxxText` 私有 set 属性。
3. 把 `Collect()/LoadConfig()` 这类"批量读控件 / 批量写控件"改成"批量读属性 / 批量写属性"。
4. 把每个 `BtnXxx_Click` 改成命令：`new RelayCommand(Method, () => CanXxx)`，字段保存实例以便
   `RaiseCanExecuteChanged()`（**不要**用 `=> new RelayCommand(...)` 每次新建）。
5. XAML：`Text/SelectedIndex/IsChecked/Visibility/Source` 全部改绑定；
   `Visibility` 用 `<BooleanToVisibilityConverter x:Key="BoolToVis"/>` + `Converter={StaticResource BoolToVis}`；
   `TextBox` 一律 `Mode=TwoWay, UpdateSourceTrigger=PropertyChanged`。
6. code-behind 只留：`InitializeComponent()`、`DataContext = _vm`、主题色点、`PasswordBox` 中转、
   `Loaded/Unloaded` 启停。**删掉所有 `x:Name` 的数据访问**。
7. 跑 `python3 tools/check_mvvm_bindings.py`，再编译，再提交。

## 5. 验收命令

```bash
# 绑定名静态校验（写错名字编译期不报错，运行时静默失效，必须靠它）
python3 tools/check_mvvm_bindings.py

# 已有的两项回归检查
python3 tools/check_memory_leaks.py
python3 tools/check_cn_putext.py
```

校验脚本的判定规则：
- 只校验**页面级**绑定；`DataTemplate`、`HierarchicalDataTemplate`、`DataGrid.Columns`、
  `DataGrid.*Style`、任意 `<Style>` 块里的 `{Binding}` 属于"条目作用域"（绑行对象），自动跳过；
- View ↔ ViewModel 命名两种都认：`SettingsPage.xaml` ↔ `SettingsViewModel.cs`（去 Page 后缀优先）；
- 找不到同名 VM 也算失败（说明业务还在 code-behind 里）。

## 6. 允许的妥协（写清楚，别反复争论）

- **`PasswordBox.Password` 不可绑定**：View 侧 `PasswordChanged` 写 VM 属性，VM 属性变化时同步回控件
  （采集页 `MqttPwdBox`/`OpcPwdBox` 就是这么做的）。这是 WPF 安全设计导致的 MVVM 标准妥协。
- **`ImageSource`/`BitmapSource` 放 VM**：预览图是"数据"，VM 里持有 `ImageSource` 属性、View 用
  `Image Source="{Binding PreviewSource}"`，比"VM 发事件让 View 贴图"更少代码且可测。
- **弹窗**：VM 里通过 `Ui.Notice/Confirm` 弹，项目既有先例（`SettingsViewModel`），不额外造 `IDialogService`。
- **主题与窗口外观**：`ThemeUi`/`ThemeManager`/`WindowChrome` 全部留在 View。

## 7. 踩过的坑（新增代码别重复）

1. `{Binding Xxx}` 名字写错**编译不报错**，界面只是不更新 —— 每次改绑定都跑校验脚本。
2. `DataTemplate` 里的 `{Binding Title}` 绑的是**条目对象**，不是页面 VM；校验脚本已排除，
   但人也别把条目字段往 VM 上搬。
3. XAML 属性值里出现中文时不要用英文双引号（`MC3000`），用「」。
4. `TextBox` 默认 `LostFocus` 才提交 —— 命令里读属性会读到旧值，必须 `UpdateSourceTrigger=PropertyChanged`。
5. VM 构造里若先调 `RefreshCommands()`，命令字段还没赋值 → 用 `?.` 防 NRE。
6. `Cv2.ImEncode` 是 void + out；`ImageEncodingParam(ImwriteFlags.JpegQuality, q)`。

## 2027-01 增量：监视墙页

- `Wpf/Views/MontagePage.xaml`（32 处绑定）+ `Wpf/ViewModels/MontageViewModel.cs`（795 行）：阵列/取图/配置全在 VM，View 只留双击预览与主题色点。
- 取图逻辑拆到纯逻辑 `Vision/Monitor/MontagePicker.cs`、配置读写拆到 `Vision/Monitor/MontageConfig.cs`，两者都不引用 WPF，可在 Linux 上单测。
- 页面对主窗口有两个钩子：`IShellPage.OnShown`（首次取图 + 起定时器）、`IPageLeaving.OnHidden`（停定时器）。主窗口 `ShowPage` 在换页前先通知旧页面。
- 后台取图统一 `Task.Run` + `OnUi` 回投；图像解码用 `FileStream + CacheOption.OnLoad`，**不用路径直开**（否则会锁住正在被产线覆盖的图）。

## 2027-01 增量：参数区与面板式 UI

参数区已经不是"code-behind 建控件"了。新增算子若要一块面板，照这个模式抄，不要再往 `PipelinePage.xaml.cs` 里加 `BuildXxxRow`：

1. **参数行**：`ParameterEditorViewModel.Load(task, values, step)` → `Rows`，XAML 用 `ItemsControl` + `GroupStyle`（按 `Group` 分组）+ `ParamRowTemplateSelector`（`IsText` 分流到数字模板/文本模板）。取值夹取与取奇只在 `SetNumber` 里做（走 `ParamCodec.Normalize`，与执行路径同一套规则），模板里禁止出现夹取算术。
2. **固定结构的提示面板**（模板/模型/跟踪/掩膜/涂抹）：在 `AttachmentPanelsViewModel` 里加一个 `AttachmentPanel`，`Load` 时决定 `Show(...)` 还是 `Hide()`，按钮用 `PanelAction{Text, Kind}`；XAML 只需摆一个 `Border` + `TextBlock` + `ItemsControl`，按钮统一挂 `PanelAction_Click` 按 `Kind` 分派。
3. **图上几何交互**：种类判定、提示文案、清除动作都放 `GeomTool`；`GeomHintViewModel` 只对外暴露 `Visible/Text/Actions/Kind`。**不要**在 View 里再写第二份"哪类算子算哪类几何"的判定。
4. **面板收起必须清空按钮集合**（`AttachmentPanel.Hide()`）：否则换算子后旧按钮还在，点下去会打到上一个算子。
5. 需要窗口/鼠标/`Mat→BitmapSource` 的事（文件对话框、图上选区、拖拽中间态、缩略图渲染）留在 View，其余全部进 VM。
6. 新增面板要配单测：断言"这个算子该显示哪块、状态文字含什么、给哪些按钮"，`AttachmentPanelsViewModelTests` / `GeomHintViewModelTests` 是现成模板。
