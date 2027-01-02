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
