# tools/：提交前检查

## check_cn_putext.py

**现状**：算子层 59 处绘图调用已全部改为 `MatDraw.PutText`（GDI+，签名与 `Cv2.PutText` 一致），
仓库里剩下的 `Cv2.PutText` 只有三类：`MatDraw` 内部的逃生阀（`UseGdiForAscii=false` 时回落）、
测试工程里造合成图样的代码。本脚本的作用因此从"找漏网的中文标注"变成**防回归**。

**拦什么**：`Cv2.PutText` / `Cv2.RotatedText` 的**文字参数**里出现中文。

**为什么**：OpenCV 的 PutText 只有 Hershey 笔画字体（8 套硬编码线段表，字符集 ASCII + 少量符号），
没有字形引擎，中文一律画成 `?`。这不是字体没选对，任何参数都救不了。含中文的图上标注必须走
`MatDraw.DrawText`（GDI+ 渲染到位图再 alpha 混合）。本项目历史上漏过 7 处，代码看着完全正常，
只有现场看图才发现是一串问号，所以做成可执行的检查。

**怎么跑**

```bat
tools\check_cn_putext.bat                :: Windows，正常检查
tools\check_cn_putext.bat --list-ok      :: 连判定为安全的调用也列出来（审计用）
python tools\check_cn_putext.py          :: 直接调 Python 也一样
python tools\check_cn_putext.py --json   :: 机器可读，便于接 CI
```

退出码：`0` 通过；`1` 有 ERROR 或未豁免的 WARN；`2` 路径/用法错误。
不需要任何第三方包，Python 3.8+ 即可（Windows 上装了 Python 就能跑）。

**判定口径**

| 级别 | 含义 | 处理 |
|---|---|---|
| ERROR | 文字参数含中文字面量，或回溯到本文件内含中文的赋值 | 必改：换成 `MatDraw.DrawText`（y 由基线改左上角，减约 0.8×字号） |
| WARN | 来源无法静态判定（方法返回值 / 属性 / 集合元素 / 跨文件变量） | 人工确认一次，确认不含中文后写进基线 |
| OK | 纯 ASCII 字面量、数值 `ToString()`、已知数值类型变量 | 不用改，继续用 OpenCV 更快 |

会做一层（最多三层）赋值回溯，所以 `var t = $"圆度 {rp}%"; PutText(dst, t, ...)` 这种也能抓到。

**基线：`cn_putext_baseline.txt`**

格式 `文件相对路径 :: 第二参数原文 :: 理由`，一行为一条，`#` 开头是注释。
只有逐个确认过不含中文的才能写；判断不了先别写，去查来源。
基线按"文件 + 参数原文"精确匹配，不是按行号，所以代码上下挪动不会失效。

## check_memory_leaks.py

**拦什么**（三类"改代码时最容易重新引入"的形状）

| 规则 | 含义 | 典型后果 |
|---|---|---|
| `L1 WEAK_PAGE_ROOT` | 调了 `ThemeManager.RegisterPage`，但不是一次性页面、也没 `UnregisterPage` | 关掉的窗口被静态表钉住，每开关一次泄漏一个窗口（含位图缓存、定时器、线程闭包） |
| `L2 MAT_NO_RELEASE` | 局部 `var m = new Mat(...)`，同文件既无 `m.Dispose()` 也无 `return m` | 每执行一次泄漏一张图（4K 8UC3 ≈ 24MB），等 GC + finalizer 才回收，7×24 跑会堆到爆 |
| `L3 STATIC_UNBOUNDED` | `static readonly Dictionary/List` 没有上限也没有 `Clear()/Remove()` | 静态表随运行小时数线性长 |

**为什么**：项目每次执行算子都在原生堆上分配 OpenCvSharp `Mat`，单次泄漏看不出来，
只有跑几小时内存曲线才露头；而现场最怕的正是"昨天还好、今天跑一夜就占用 6GB"。
静态检查抓不住全部（真正的打开/关闭配对要跑起来看），但它能挡住同一种错误被重新写回来。

**已实现的容量上限**（脚本之外的运行期保护）：`MatDraw.HersheyMetrics` 512 条、
`CharRecognizer._cache` 4096 条、`Ecc200Decoder.MapCache` 64 条、`SafeFile` 写锁闸引用计数归零即摘除。

**怎么跑**

```bat
tools\check_memory_leaks.bat               :: Windows，正常检查，有问题返回 1
python3 tools/check_memory_leaks.py         :: Linux / CI
tools\check_memory_leaks.bat --json        :: 机器可读
tools\check_memory_leaks.bat --warn-only   :: 只报告不阻断
```

基线在 `tools/memory_leak_baseline.txt`（格式 `规则码 :: 位置 :: 理由`，理由必须写清为什么可以不修）。
问题修好后基线里那条会变成 `STALE`，提示删掉它——不删就等于永久豁免。

---

## check_mvvm_bindings.py —— XAML 绑定名校验

**抓什么**：WPF 的 `{Binding Xxx}` 是运行时按名字解析的，名字写错**编译不报错**，
界面只是悄悄不更新——这类回归肉眼极难发现（改了属性名忘了改 XAML、VM 重构漏字段）。

**做什么**：把每个 `Wpf/Views/*.xaml`、`Wpf/MainWindow.xaml` 里的绑定名取出来，
与同名 ViewModel（`XxxPage.xaml` ↔ `XxxViewModel.cs`，去 Page 后缀优先）的公开成员比对；
找不到同名 VM 也算失败（说明业务还在 code-behind）。

**作用域**：`DataTemplate` / `HierarchicalDataTemplate` / `DataGrid.Columns` /
`DataGrid.*Style` / 任意 `<Style>` 块里的绑定属于"条目作用域"（绑行对象，不是页面 VM），自动跳过。

```bat
python tools\check_mvvm_bindings.py            :: 只报结论，有问题返回 1
python tools\check_mvvm_bindings.py --verbose  :: 连带列出每个 View 的绑定名数量
python3 tools/check_mvvm_bindings.py           :: Linux / CI
```

规范与分批迁移计划见 `docs/MVVM规范.md`。
