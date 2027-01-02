#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""强类型入口守卫（P3）。

规则：一个算子只要已经接入强类型层（调用 ParamCodec.FromValues<...>，或继承 TypedVisionTask<...>），
就不许再在 Execute 里按索引读 paramValues[i] 或按长度判断 paramValues.Length ——
两条路并存意味着某段取值没走编解码，短数组补齐/夹取/取奇会漏掉，正是强类型化要消灭的错位来源。

自动跳过注释行（// 与 ///），避免把说明文字当代码。

退出码 0 = 合规；1 = 有违规（CI 会红）。
"""
# Windows 上 Python 的 stdout 默认走系统代码页（cp1252/cp936），直接 print 中文会抛
# UnicodeEncodeError 让脚本以 1 退出 —— CI 因此长期假红。这里统一强制 UTF-8 输出。
import sys as _sys
try:
    _sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    _sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

import os, re, sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, "VisionToolDemo")
TASK_DIRS = [os.path.join(SRC, "Vision", "Tasks"), os.path.join(SRC, "Vision", "Automation")]

TYPED = re.compile(r"ParamCodec\.FromValues<|TypedVisionTask<|ExecuteTyped\(")
INDEXED = re.compile(r"paramValues\s*\[|paramValues\s*\?\.\s*\[\s*\w|paramValues\s*\.\s*Length")

def strip_comments(line):
    s = line
    # 去掉行尾 // 注释（不处理字符串里的 //，本项目里极少，保守起见只在明显时切）
    q = False
    out = []
    i = 0
    while i < len(s):
        c = s[i]
        if c == '"':
            q = not q
            out.append(c)
        elif not q and c == '/' and i + 1 < len(s) and s[i + 1] == '/':
            break
        else:
            out.append(c)
        i += 1
    return ''.join(out)

def main():
    problems = []
    scanned = 0
    for d in TASK_DIRS:
        if not os.path.isdir(d):
            continue
        for name in sorted(os.listdir(d)):
            if not name.endswith(".cs"):
                continue
            path = os.path.join(d, name)
            raw = open(path, encoding="utf-8-sig").read()
            code = "\n".join(strip_comments(l) for l in raw.splitlines())
            if not TYPED.search(code):
                continue
            scanned += 1
            for ln, line in enumerate(code.splitlines(), 1):
                if INDEXED.search(line):
                    problems.append(f"{name}:{ln}: {line.strip()}")
    print(f"强类型入口校验：已接入强类型的算子文件 {scanned} 个")
    if problems:
        print("违规（已接入强类型层却仍按索引/长度读 paramValues）：")
        for p in problems:
            print("  " + p)
        print(f"合计 {len(problems)} 处")
        return 1
    print("通过：这些文件里没有残留的索引式读取。")
    return 0

if __name__ == "__main__":
    sys.exit(main())
