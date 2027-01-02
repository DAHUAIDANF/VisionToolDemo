# 基准工程（VisionToolDemo.Benchmarks）

核心算子耗时基准。**必须在 Windows 上跑**（目标框架 `net8.0-windows`，运行时需要 WindowsDesktop）。

## 跑法

```bash
# 全部（约几十秒）
dotnet run --project VisionToolDemo.Benchmarks -c Release -- --filter *

# 只看定位类（改模板匹配前后对照）
dotnet run --project VisionToolDemo.Benchmarks -c Release -- --filter *Template*

# 更稳的数字（BenchmarkDotNet 的 LongRun 预设）
dotnet run --project VisionToolDemo.Benchmarks -c Release -- --filter * --job long
```

- 结果表格在控制台输出，同时写入 `bin\Release\net8.0-windows\BenchmarkDotNet.Artifacts\results\*.md`。
- 参数一律取算子自己声明的默认值（`TaskParamDesc.DefaultValue`），不硬编码参数数组。
- 图是固定随机种子生成的 1920×1080 灰阶 + 若干产品特征（矩形/圆孔/亮边），所以两次跑可比。

## 口径

| 基准 | 说明 |
| --- | --- |
| 模板匹配（Baseline） | 1920×1080 源图 + 340×260 真实模板，最贵的一步 |
| 二值化 / 高斯模糊 / 形态学 | 常见预处理，链上会叠好几次 |
| 斑点检测 / 直线卡尺 | 测量类 |
| 典型 5 步链 | 灰度 → 高斯 → 二值化 → 形态学 → 斑点，产线节拍的真实口径 |

## 注意

- 基准**不进** CI 的执行步骤，只在 CI 里编译（保证不被改坏）。
- 别用基准数字对外承诺节拍：同一算法在不同 CPU（工控机常见 4 核低压 U）上差别很大，要以目标机实测为准。
