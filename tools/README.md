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
