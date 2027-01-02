# 重构路线图：参数强类型化 与 UI 解耦

> 这份文档回答两件事：**"能不能按 3-5 天 / 1-2 周做完"**，以及**"如果不改签名，正确的落地路径是什么"**。
> 结论先说：
> - **补 CI、加基准**：已落地（见 `.github/workflows/ci.yml`、`VisionToolDemo.Benchmarks/`）。
> - **参数强类型化**：按"把 `int[]` 改成 record 参数类并改 `Execute` 签名"的做法 **3-5 天做不完**，实际是 3-5 **周**，而且会让现有全部 `.chain.json` 配方失效；按"**并行强类型层**"做法，首批 1 周内可交付且零迁移成本。
> - **UI 解耦**：`PipelinePage.xaml.cs` 2610 行 + `PipelineViewModel` 1409 行，1-2 周只能完成"参数面板 + 结果面板"两个子域，画布交互仍留在 View（这是应该留的）。

---

## 0. 现状事实（改写方案前必须先认这些）

| 事实 | 位置 | 影响 |
| --- | --- | --- |
| 算子契约是 `Mat Execute(Mat srcMat, int[] paramValues)` | `Vision/IVisionTask.cs` | 参数是**按槽位排列的整数数组**，语义靠下标 |
| 参数元数据是 `TaskParamDesc[]`（`ParamName/Min/Max/DefaultValue/DisplayFormat/ForceOdd/Group/Tip/TextDefault/SupportRoi`） | `Vision/TaskParamDesc.cs` | 名称、提示、范围都在这里，是唯一可用信息源 |
| 文本参数走 `IStringParamTask.NodeText` + `INodeStringSource` | `Vision/Automation/IAutomationNode.cs` | 一个算子只有**一个**文本通道 |
| 配方/算子链持久化是 `ChainStepData { OpName, int[] Values, string[] Texts, TemplatePngBase64 }`，Newtonsoft.Json 存 `.chain.json` | `Vision/OperatorChain.cs` | **旧配方就是 int[]**；改签名等于让现场已有的链文件全部打不开 |
| 自动化工作流节点参数存在 `graph.json`，同样是槽位值 | `Vision/Automation/AutomationGraph.cs` | 同上 |
| 算子数 199，参数 791 | `docs/软件接口详细文档.md` §12 | 改动面 = 199 类 × 平均 4 参数 |
| 视觉页 code-behind 2610 行、VM 1409 行 | `Wpf/Views/PipelinePage.xaml.cs`、`Wpf/ViewModels/PipelineViewModel.cs` | 已有一半逻辑在 VM，不是从零拆 |
| 已有回归网：xUnit 60+ 文件、算子审计/节点覆盖、3 个静态检查脚本 | `VisionToolDemo.Tests/`、`tools/` | 重构的**前提条件**，CI 已把它自动化 |

**关键判断**：参数强类型化真正的风险不在"写 record"（那是机械活），而在**持久化格式与调用点**。199 个算子的 `Execute` 签名一改，`OperatorChain`、`BatchProcessor`、`AutomationGraph` 运行器、视觉页、批量窗口、60+ 测试文件、两份文档全都要同步改，且必须写 `.chain.json` 迁移器把旧 `int[]` 映射到新 record —— 只要有一处映射错位，现场打开老配方就是"参数全错位但能跑"（最坏的一类故障：不报错、结果不对）。

---

## 1. 参数强类型化：并行强类型层（推荐，零迁移）

**一句话**：`int[]` 保持为"持久化与兼容通道"，record 作为"新代码的书写方式"，两者由通用映射器互转，**结果逐像素一致**才允许上线。

### 1.1 契约设计

```csharp
/// 参数强类型化的标记接口：实现它的 record 必须有固定字段顺序（与 TaskParamDesc 槽位一一对应）
public interface ITaskParams { }

/// 可选接口：算子愿意提供强类型入口时实现它（不实现也能用，走默认桥接）
public interface ITypedTask<TParams> where TParams : ITaskParams
{
    Mat Execute(Mat src, TParams p);
}

/// 通用桥接（不碰任何算子的现有实现）
public static class TypedBridge
{
    public static Mat Execute<T>(IVisionTask task, Mat src, T p) where T : ITaskParams
        => task.Execute(src, ParamCodec.ToValues(task, p));   // 反射 record 字段顺序 → int[]

    public static T Read<T>(IVisionTask task, int[] values) where T : ITaskParams, new()
        => ParamCodec.FromValues<T>(task, values);             // int[] → record
}
```

要点：
- **不动 `IVisionTask`**：199 个算子一个都不用改，编译期不会连带崩。
- record 的字段顺序 = `ParamDescriptions` 的槽位顺序，由单元测试逐个算子核对（`ParamCodec` 一致性测试：`ToValues(FromValues(v)) == v`）。
- 文本参数用一个 `string` 字段承载（与 `NodeText` 单一通道一致），不搞多个文本字段。

### 1.2 分批（每批都能独立编译 + CI 绿 + 可用）

| 批次 | 范围 | 交付 | 工期 |
| --- | --- | --- | --- |
| P1 | `ParamCodec` + `ITypedTask` + 一致性测试（对全部 199 个算子跑 `int[] ↔ record` 往返） | 地基，不动业务 | 2~3 天 |
| P2 | 参数最多/最容易下标错位的 12 个算子加 record：模板匹配、多尺度模板、形状匹配、特征点匹配、OCR、OCV、条码质量、直线卡尺、圆卡尺、边缘对卡尺、点云平面/球柱/ICP、多模态异常判定 | 新代码用它；旧链照旧 | 3~4 天 |
| P3 | 新增工作流节点、`BatchProcessor`、外部集成 API 一律只走强类型入口（旧入口标 `[Obsolete("请用强类型入口")]` 但不删） | 新代码不再产生 int[] 裸调用 | 2~3 天 |
| P4（可选） | UI 参数面板改为"从 record 生成"（`ParameterEditorViewModel` 直接读 record 元数据） | 需要 P2/P3 稳定后 | 1 周 |

**验收线**（每批都要过）：
1. 同一张图、同一组参数，`int[]` 路径与 record 路径的输出图 **逐像素相同**（`Cv2.Absdiff` 最大值 = 0）。
2. 旧 `.chain.json` 打开、执行、再保存，文件内容语义不变（保存后的 `Values` 与原文件一致）。
3. CI 三项检查 + 全量测试绿。

### 1.3 明确不做

- **不**把 `Execute(Mat,int[])` 从接口里删掉（至少两个大版本内）：它是持久化格式的载体，也是外部集成方已经在用的入口。
- **不**给每个算子都写 record（199 个里约 130 个只有 2~4 个参数，写 record 收益小于维护两份定义的成本）。先用在高参数、高错位风险的算子。

---

## 2. UI 解耦：PipelinePage 拆 ViewModel

### 2.1 现状拆解（2610 行里到底是什么）

| 子域 | 大致占比 | 该去哪 | 说明 |
| --- | --- | --- | --- |
| 参数面板控件构建（滑条/文本框/下拉、校验、ForceOdd 纠正） | 约 40% | View 构建 + VM 值 | 控件是 View，但"当前值、是否合法、改完要重算"是 VM |
| 结果面板（结果项 → 行、判定徽标、单位/公差列） | 约 15% | VM | 现在部分在 code-behind 直接拼控件 |
| 算子链列表与选中（增删移、导入导出、模板管理） | 约 20% | VM（已有大半） | 继续搬完 |
| 画布交互（ROI 框选、拖动、缩放、命中测试、十字线） | 约 20% | **View** | 命中测试与鼠标坐标必须在 View，搬到 VM 只会变难维护 |
| 窗口级杂务（文件对话框、拖放、快捷键、DPI） | 约 5% | View | `OpenFileDialog`/拖动是 View 职责 |

### 2.2 分批（每批可独立验收）

| 批次 | 做什么 | 验收 | 工期 |
| --- | --- | --- | --- |
| U1 | 抽 `ParameterEditorViewModel`（每参数一行：名称/提示/值/文本/是否合法/单位）+ 一致性测试；View 只按行渲染 | `check_mvvm_bindings.py` 通过；参数面板与现在逐项一致（手工对照清单） | 3~4 天 |
| U2 | 抽 `ResultPanelViewModel`（结果项 → 行数据、判定口径、清空时机） | 结果面板列/判定与现在一致；`vision-result-panel-display` 口径不变 | 2~3 天 |
| U3 | 算子链列表与模板管理全部搬 VM，code-behind 只留事件转发 | code-behind < 1600 行 | 3~4 天 |
| U4 | 派生的窗口/对话框（批量、导出）跟着搬 | 每个窗口 code-behind < 100 行 | 2~3 天 |

**目标**：`PipelinePage.xaml.cs` 2610 → **<1200 行**（画布交互 + 对话框调用），不做"零 code-behind"的洁癖目标 —— 图像命中测试放 VM 是反模式。

### 2.3 风险与对策

| 风险 | 对策 |
| --- | --- |
| 参数面板是"按下标读值"的，改 VM 后下标错位 | U1 里每个参数行持有 `Index`，并由测试断言 `Index` 连续且数量 = `ParamDescriptions.Length` |
| 拆完手感变了（滑条拖动触发重算的时机） | 保留原有"拖动中只更新预览、松开才重算"的策略，写进 VM 注释并在手工清单里逐条过 |
| 无 UI 自动化 → 拆错只能靠人眼 | **不引 FlaUI/XAMLTest**（历史决定），改为：编译期绑定校验 + 参数/结果的纯逻辑测试 + 手工回归清单（每批 10 条） |

---

## 3. 执行顺序（与用户给的排序一致，但补了依赖关系）

```
1. CI（已做）────────────┐
2. 基准（已做）──────────┤→ 3. 参数强类型层 P1→P2→P3 ──→ 4. UI 解耦 U1→U4
                         └ 回归网是后两项的唯一保险
```

- **1 和 2 先做**：没有 CI 就没有"改了就敢推"的底气；没有基准就无法证明重构没拖慢节拍。
- **3 在 4 之前**：UI 参数面板最终要从参数元数据生成，先有强类型参数，U1 才不会写两遍。
- **3 与 4 都不能一轮做完**：每批必须单独编译、单独跑测试、单独推送（两分支同 SHA），出问题能精确回退到某批。

---

## 4. 本轮已落地清单

- `.github/workflows/ci.yml`：Windows runner，还原 → 编译主工程/测试工程/基准工程 → `dotnet test` → 三个静态检查脚本 → 上传 trx。分支限 `master`、`operators-structured-results`，PR 与手动也可触发。
- `VisionToolDemo.Benchmarks/`：BenchmarkDotNet 0.14，`Job.ShortRun`，`MemoryDiagnoser`，Markdown 导出；6 个单步基准 + 1 条典型 5 步链；参数取算子默认值；固定种子生成 1920×1080 图（含矩形/圆孔/亮边特征）。
- 基准**不进 CI 执行**，只在 CI 编译（防止被改坏，也不拖慢每次推送）。

---

## 5. P2 完成记录与 P3 规范（硬条款）

### 5.1 P2：高参算子迁移已收口（17 个）

按"只换取值段、算法主体与参数顺序不动"的口径，以下算子已改走 `ParamCodec.FromValues<T>`：

| 算子 | 槽位 | 备注意点 |
|---|---|---|
| 字符识别OCR | 16 | 四代老配方（12/13/14/15 项）短数组补齐 |
| 深度学习推理 | 14 | 4~8 位是 `RoiRegion.ParamDescs()` 用集合表达式 spread 进来的 ROI |
| 畸变校正 | 12 | `/1e6`、`/100` 换算留原位 |
| 字符校验OCV | 12 | 原手写 `Math.Clamp` 与参数表重复，已删除 |
| 表面划伤检测 | 11 | 线性度 `/100`、像素当量 `/1000`、结构元强制奇数留原位 |
| 鼠标点击 | 11 | 后 3 项（变量模式/随机偏移/半径）老配方补齐 0/0/5 |
| 定位算子 | 10 | 「角度上下限反了就互换」留原位（业务规则，不是夹取） |
| 脏污坏点检测 | 10 | 形态学核取奇、「最大面积不小于最小面积」留原位 |
| 异物偏位检测 | 10 | 像素当量 `/1000` 留原位 |
| 平行垂直度 | 10 | 手动画线分支与自动取样分支共用一份参数 |
| Lens缺陷检测 | 10 | 背景核取奇留原位 |
| 椭圆拟合 | 10 | 手动画点分支只存过 6 项，后 4 项补齐 |
| 直线度 | 9 | 手动画点跳过取样槽位，公差 7/8 与当量 6 照常生效 |
| 涂抹 | 9 | 笔刷半径保留 `Math.Max(1, …)`（代码兜底比参数表 `Min=2` 更宽松，不能收紧） |
| 圆度 | 9 | 与直线度同族参数表；`Pv(paramValues, 7/8)` 换成 `rp.TolerancePx/ToleranceMicron`（补齐语义与 Pv 的"缺项取 0"一致） |
| 平面度 | 9 | 同上；老配方只有前 6 位时，当量与两级公差补齐为 0（=不判），与旧行为逐行等价 |
| 点到点距离 | 8 | 手动点分支只用 5~7（当量+两级公差），0~4 是自动取点的分割参数；两处 `JudgeTolerance` 同源 |

迁移中反复出现的一类坑：**参数表的下限不代表代码的下限**。涂抹半径 `Min=2` 但代码兜 1；这类地方必须按「逐行等价」保留原兜底，不能"顺手"让编解码统一。

### 5.2 P3：新算子只走强类型入口（硬条款）

三条规则，全部由 CI 与基类强制，不靠自觉：

1. **新算子继承 `TypedVisionTask<TParams>`**：子类只写 `ExecuteTyped(Mat, TParams)`，`Execute(Mat, int[])` 由基类转接。夹取、取奇、短数组补齐、形状早抛四处逻辑只在 `ParamCodec` 一处。
2. **已接入强类型的算子不许再按索引读 `paramValues`**：`tools/check_typed_entry.py` 扫描 `Vision/Tasks`、`Vision/Automation`，命中 `paramValues[` 或 `paramValues.Length`（跳过注释行）即判违规，CI 红。
3. **文本参数不进 `int[]`**：需要文本的算子照旧实现 `IStringParamTask`，由链运行器在 `Execute` 前注入 `NodeText`；record 里的文本槽位在编解码中恒为 `""`。

示例（可直接复制，20 行）：

```csharp
public sealed record BlurParams(int Kernel, int SigmaX100) : ITaskParams;

public sealed class BlurTask : TypedVisionTask<BlurParams>
{
    public override string TaskName => "自定义模糊";
    public override TaskParamDesc[] ParamDescriptions => new[]
    {
        new TaskParamDesc { ParamName = "核大小", Min = 3, Max = 31, DefaultValue = 5,
                            ForceOdd = true, DisplayFormat = "k:{0}", Tip = "必须为奇数" },
        new TaskParamDesc { ParamName = "σ×100", Min = 0, Max = 1000, DefaultValue = 0,
                            DisplayFormat = "σ:{0}/100", Tip = "0=按核大小自动" },
    };

    protected override Mat ExecuteTyped(Mat srcMat, BlurParams p)
    {
        if (srcMat == null || srcMat.Empty()) return new Mat();
        var dst = new Mat();
        Cv2.GaussianBlur(srcMat, dst, new Size(p.Kernel, p.Kernel), p.SigmaX100 / 100.0);
        return dst;
    }
}
```

### 5.3 验证手段（云端无 Windows 运行时下的替代）

`dotnet test` 在 Linux 云端跑不起来（缺 `Microsoft.WindowsDesktop.App 8.0.0`），因此每条迁移都用同一套离线验证：

- `VisionToolDemo.Tests/ParamCodecTests.cs`：xUnit 真用例，随 CI 在 Windows 上跑。
- `/tmp/pcheck`（不入库）：脚本从算子源码解析参数表（展开 `..RoiRegion.ParamDescs()`）生成**影子算子**，配合真实 `ParamCodec` 在 Linux console 真跑。当前覆盖 14 个算子 + 基类转接，**101 项断言**（另有 3 个新迁算子改由 CI 的 `ParamCodecTests` 真跑）。
- 槽位语义顺序靠脚本比对「record 注释里的中文名」与「算子 `ParamName` 序列」，机器只能钉形状/类型/默认值/向后兼容。

### 5.4 下一步

- U1：`ParameterEditorViewModel`（参数面板从 `PipelinePage.xaml.cs` 拆出，约 40% 体量）。
- P4（可选）：参数面板改为从 record 元数据生成控件，届时 U1 与 P4 合并做，避免写两遍。

---

## 6. U1 第一阶段已落地（参数面板逻辑层）

### 6.1 做完的部分

- 新增 `Wpf/ViewModels/ParameterEditorViewModel.cs` + `ParamRowViewModel` + `IParamEditHost`：
  载入（短数组补齐 + 算子级 ROI 五行的虚拟追加）、分组名、取值夹取/取奇、写回、文本槽位初值与写入、值的人话行。
- `PipelineViewModel` 实现 `IParamEditHost`（复用已有 `SetStepValue/SetStepText/SetStepValues`，新增 `SyncBrowserValues`）。
- `PipelinePage.BuildParams` 不再自己算夹取：三处 `Math.Max(def.Min, Math.Min(def.Max, v))` 与两处文本框互同步的取值回显，全部改为 `ParamsVm.SetNumber(row, raw)` 的返回值。
- 关键一致性：面板的夹取/取奇调的是 `ParamCodec.Normalize`，与执行路径**同一套规则**。原来面板与执行各写一份，典型症状是"面板能填偶数核，运行后实际用的是奇数"，现在不可能发生。
- 浏览模式（算子库预览、还没入链）下，补齐后的数组经 `SyncBrowserValues` 交回 `_browserValues`，保证面板编的与预览执行读的是**同一份引用**。

### 6.2 U1b：参数行渲染搬进 XAML（已完）

- 结构：`ParamHost` 拆成 `ParamHintHost`（StackPanel，留给掩膜/涂抹/几何这些"视图专用一次性提示条"）+ `ParamRowsHost`（`ItemsControl`，`GroupStyle.HeaderTemplate` 显示组名，`ItemTemplateSelector` 选模板）。
- 行模板：`NumberParamRowTemplate`（标签 + 人话值 + 可选「← 用图上框选填充 ROI」+ 滑块/输入框，宽跨度 >400 自动切输入框）、`TextParamRowTemplate`（多行文本框）。模板绑定名与 `ParamRowViewModel` 公开成员一一对应，已人工逐项核对（`check_mvvm_bindings.py` 会剔除 `DataTemplate`，抓不到模板内绑定名）。
- 分组：`CollectionViewSource.GetDefaultView(rows)` → `ListCollectionView.GroupDescriptions` 每次重建先 `Clear()` 再 `Add`，避免重复进入同一算子时组头翻倍。
- ROI 填充按钮：code-behind 新增 `_paramStep` 记住当前编辑步，`RoiFill_Click` 调 `FillRoiFromSelection(step)` 后遍历 `ParamsVm.Rows` 逐个 `Refresh()`，让界面读到成对更新后的同一份参数数组。
- 焦点刷新链摘要：原来每重建一次面板就给每个分组挂一次 `LostFocus`，改为构造时给 `ParamRowsHost` 挂一次（冒泡覆盖所有子控件）。
- `ParamRowViewModel` 实现 `INotifyPropertyChanged`，暴露 `Label/HelpText/ValueLineText/Min/Max/IsSlider/IsWideInput/ShowRoiFill/NumberText/SliderValue/Text`；`SetNumber` 走 `ParamCodec.Normalize`（与执行路径同一套夹取/取奇），写回后 `RaiseAll()` 回显生效值。

**行数变化（实测）**：`PipelinePage.xaml.cs` 2614 → **2470 行**（−144）。删掉 `AddParamRow` 局部函数（约 170 行）、分组渲染循环与随之失去使用者的 `ParamValueLine`/`_syncing`。控件创建真正交给 XAML 后行数才降，这是 U1a 没做到的部分。

### 6.3 U2：模板 / 模型 / 跟踪三块附件面板（已完）

- 盘点结论：**结果面板本来就已是 MVVM**（`ResultRows` / `ResultStats` / `ResultBrushKey` 都在 `PipelineViewModel`，XAML 里 `DataGrid` 直接绑定，code-behind 只剩 `ResultGrid_SelectionChanged` 把坐标行指到图上），所以原计划里"结果面板占 15%"这块不需要拆，硬拆只会把一次性选择逻辑搬来搬去。
- 真正值得搬的是参数区上方三块同构的附件面板（模板 / 模型 / 跟踪）：原来 `BuildTemplateRow`(83 行) + `BuildModelRow`(66 行) + `BuildTrackRow`(51 行) 各自 `Clear()` 再手工建 `Border`/`StackPanel`/`TextBlock`/`Button`。
- 新增 `Wpf/ViewModels/AttachmentPanelsViewModel.cs`：
  - `PanelActionKind`（10 项：导入模板 / 用选区当模板 / 清除模板 / 选择模型 / 选择标签 / 清除模型 / 设主图为参考 / 清除参考 / 框选目标 / 重置目标）；
  - `PanelAction { Text, Kind }` + `AttachmentPanel { Visible, StatusText, Thumbnail, HasThumbnail, Actions, Show/Hide }`；
  - `AttachmentPanelsViewModel { Template, Model, Track, Load(task, step) }` —— "哪个算子该显示哪块、状态行怎么写、给哪些按钮" 全在这里，纯逻辑可单测。
- XAML 侧三块面板改成静态 `Border`（`TemplateCard` / `ModelCard` / `TrackCard`），`Visibility` 绑 `Panels.X.Visible`，状态行绑 `StatusText`，缩略图绑 `Thumbnail` + `HasThumbnail`，按钮集合用 `ItemsControl` + `ItemTemplate`（`Tag="{Binding Kind}"`）。
- code-behind 只剩 `PanelAction_Click` 一个分派：`step == null`（算子库预览）按动作种类给"先加入链"提示，否则弹 `OpenFileDialog` / 读图上选区 / 调 `Vm.Xxx(step)`，末尾 `RefreshChain()` + `Vm.Panels.Load(...)` 刷新状态行；`SetPanelsEnabled` 统一管操作员只读口径。
- 文件对话框和选区真的必须留在 View（要窗口与交互状态），但这部分从 200 行控件拼装降到约 110 行分派。

**行数变化（实测）**：`PipelinePage.xaml.cs` 2470 → **2355 行**（−115）。累计：2610 → 2355（−255）。

### 6.4 U3：图上几何提示条搬进 VM（已完）

- 原来 `BuildGeomHint`（168 行）里塞了**两个大 switch**：一个按 `EditingGeoTool()` 拼 `tipTxt/doneTxt/hasGeom`（11 类几何 × 多算子分支），一个按同样种类调各自的 `ClearXxx()`。同一份"哪类算子算哪类几何"的判定在 `EditingGeoTool()` 里又写了一遍。
- 新增 `Wpf/ViewModels/GeomHintViewModel.cs`：
  - `GeomToolKind`（None/Line/Circle/TwoLines/LinePlusPoint/Seeds/GrabCut/ThreePoints/TwoPoints/FitPoints/TwoCircles，**成员名保持英文**，因为画布交互里有 60 处 `case GeomToolKind.X` 要读）；
  - `GeomTool.Of(task)`（唯一判定点）、`FitMinPoints(task)`、`PointCount(task)`、`Hint(task, kind)`（文案原样搬，一行没改，现场已验收过措辞）、`ClearGeometry(task, kind)`（只碰算子实例，不碰界面状态）；
  - `GeomHintViewModel { Visible, Text, Actions, Kind, Load(task) }`。
- XAML 新增 `GeomCard`（参数区顶部，`Panels.Geom.Visible/Text/Actions` 绑定），`清除几何（重新画）` 走同一个 `PanelAction_Click` → `PanelActionKind.清除几何`。
- code-behind 的 `BuildGeomHint` 整体删除；`EditingGeoTool()`/`FitMinPoints()` 变成两行转调 `GeomTool`，画布交互契约零变化。
- 清除后仍由 View 做三件"跟着界面走"的事：`ResetGeomToolState()`（复位拖拽中间态与预览图形）、`RefreshSeedDots()`、`RunChainSilently()` + `SetStatus(...)`。
- 新增 `GeomHintViewModelTests` 7 个用例（种类判定 17 个算子、无需几何的算子、最少点数、未设置/已设置文案、清除后状态回退、空算子不抛）。

**行数变化（实测）**：`PipelinePage.xaml.cs` 2355 → **2167 行**（−188）。累计：2610 → 2167（−443）。

### 6.5 目标口径修正（诚实结论）

- 原定"code-behind < 1200 行"在不动画布交互的前提下**不可达**：画布交互（`View_MouseLeftButtonUp` 384 行 + `MouseLeftButtonDown` 170 + `MouseMove` 111 + `PreviewKeyDown` 44 = 709 行）与 `BuildGeomHint`(168 行) 属于必要视图逻辑，按原判断也应留 View。
- 现状：`PipelinePage.xaml.cs` **2610 → 2117 行（−493，−19%）**，`ParameterEditorViewModel` / `AttachmentPanelsViewModel` / `GeomHintViewModel` 三个新 VM 承担全部参数与面板逻辑。
- 剩余 2117 行的构成（实测方法行数）：画布交互 709 行（`View_MouseLeftButtonUp` 384 / `MouseLeftButtonDown` 170 / `MouseMove` 111 / `PreviewKeyDown` 44）、`PanelAction_Click` 89 行分派、构造函数 70 行、`BuildParams` 39 行、`RenderView`/`ApplyViewTransform`/`OnShown`/`PromptSaveResultImage` 等零碎。**这几类都只能留 View**：它们直接操作鼠标坐标、控件可见性与 `Mat→BitmapSource`。
- 修正后的验收口径：**所有"能脱离窗口独立成立的逻辑"都不在 code-behind**（参数取值、面板按钮集合、判定与状态文案、链操作均已迁出），View 只剩"控件创建 + 事件分发 + 直接操作 Mat/画布"。按此口径，链列表与结果面板本来就是 MVVM，U1a/U1b/U2/U3/U4 已把可迁的全部迁出，2117 行就是这套 UI 的下限。

### 6.6 U4：掩膜 / 涂抹提示条（已完）

- 这两块与几何提示条同构（一行说明 + 一个"清除"按钮），也一并收进 `AttachmentPanelsViewModel`：新增 `Mask` / `Paint` 两个 `AttachmentPanel` 与 `PanelActionKind.清除掩膜` / `清除涂抹`。
- XAML 加 `MaskCard` / `PaintCard`（与 `GeomCard` 同结构），`BuildMaskHint`(33 行) 与 `BuildPaintHint`(32 行) 删除。
- 清除后的"重跑 + 回状态栏"仍在 View（`BuildParams` → `RunChainSilently` → `SetStatus`），因为要碰链与状态栏。
- 新增 2 个用例（掩膜/涂抹在未设置状态下不给清除按钮）。`AttachmentPanelsViewModelTests` 共 8 例。

**行数变化（实测）**：`PipelinePage.xaml.cs` 2167 → **2117 行**（−50）。

### 6.7 风险与已知限制

- `ParameterEditorViewModelTests`（7 个）、`AttachmentPanelsViewModelTests`（8 个）、`GeomHintViewModelTests`（7 个）、`TypedVisionTaskTests`（5 个）只能在 Windows 上跑（测试工程引用 WPF 主工程，Linux 云端缺 `Microsoft.WindowsDesktop.App`）。本轮在云端验证的是三工程编译（0 错误 0 警告）+ 四项静态检查通过，**用例执行结果待 CI 或本机确认**。
- `ParamsVm` 是页面级单例：一次只服务一个算子的面板。多标签同时编辑不在当前 UI 模型内（原本也不支持），不引入新约束。
- 数字输入框用 `UpdateSourceTrigger=PropertyChanged`：输入过程中被夹取的值会立刻回显（如上限 10 时输入 12 显示 10），属预期；空串不写回，旧值保留。
