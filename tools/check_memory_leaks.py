#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
内存风险静态检查（VisionToolDemo）

跑法（在仓库根）：
    python3 tools/check_memory_leaks.py
    python3 tools/check_memory_leaks.py --root C:\\Users\\huang\\Desktop\\VisionToolDemo
    python3 tools/check_memory_leaks.py --warn-only       # 只报告，不阻断
    python3 tools/check_memory_leaks.py --update-baseline # 需要人工确认的项写进基线

为什么要有这个脚本：本项目每次执行算子都在原生堆上分配 OpenCvSharp Mat，
7×24 跑下来"每跑一轮漏一点"根本看不出来，只有跑几小时后内存曲线才会露出来。
静态检查抓不住所有问题，但能抓住三类"改代码时最容易重新引入"的形状：

  L1 WEAK_PAGE_ROOT   窗口 / 页面调了 ThemeManager.RegisterPage，却不是一次性对象（会在
                      运行时被反复 new），却没有配套 UnregisterPage。
                      强引用表钉住已关闭的窗口 = 每开关一次泄漏一个窗口（含位图缓存、定时器、线程闭包）。
  L2 MAT_NO_RELEASE   局部 var m = new Mat(...)，同文件里既没有 m.Dispose() 也没有 return m。
                      即"分配了但谁都不负责释放"。
  L3 STATIC_UNBOUNDED static readonly Dictionary/List 既没有上限常量，也没有 Clear()/Remove()。
                      只增不删的静态表会随运行小时数线性长。

退出码：0 = 通过（基线内的项不算失败）；1 = 有不在基线里的问题。
"""
# Windows 上 Python 的 stdout 默认走系统代码页（cp1252/cp936），直接 print 中文会抛
# UnicodeEncodeError 让脚本以 1 退出 —— CI 因此长期假红。这里统一强制 UTF-8 输出。
import sys as _sys
try:
    _sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    _sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

import argparse
import io
import json
import os
import re
import sys

BASELINE_NAME = "memory_leak_baseline.txt"

# 一次性创建、长期存在的页面/窗口：注册主题后不需要注销（程序生命周期内只 new 一次）
ONESHOT_PAGE_HINTS = (
    "MainWindow.xaml.cs",
    "PipelinePage.xaml.cs",
    "CapturePage.xaml.cs",
    "CatalogPage.xaml.cs",
    "HistoryPage.xaml.cs",
    "HelpPage.xaml.cs",
    "TrainPage.xaml.cs",
    "SettingsPage.xaml.cs",
    "AutomationPage.xaml.cs",
    "MontagePage.xaml.cs",
)

SKIP_DIRS = {"obj", "bin", ".git", ".vs", "packages"}


def walk_cs(root):
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in SKIP_DIRS]
        for name in filenames:
            if name.endswith(".cs"):
                yield os.path.join(dirpath, name)


def read_text(path):
    try:
        with io.open(path, "r", encoding="utf-8-sig", errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def rel(root, path):
    try:
        return os.path.relpath(path, root).replace(os.sep, "/")
    except ValueError:
        return path


# ---------------------------------------------------------------- L1
def check_weak_page_roots(root):
    problems = []
    for path in walk_cs(root):
        text = read_text(path)
        if "ThemeManager.RegisterPage(" not in text:
            continue
        name = os.path.basename(path)
        if any(name.endswith(h) for h in ONESHOT_PAGE_HINTS):
            continue
        if "ThemeManager.UnregisterPage(" in text:
            continue
        problems.append((
            "L1 WEAK_PAGE_ROOT",
            rel(root, path),
            "调了 RegisterPage 但没有 UnregisterPage，且不是一次性页面 —— "
            "关掉的窗口会被 ThemeManager 的静态表钉住",
        ))
    return problems


# ---------------------------------------------------------------- L2
NEW_MAT = re.compile(r"(?:var|Mat|OpenCvSharp\.Mat)\s+([A-Za-z_]\w*)\s*=\s*new\s+Mat\s*\(")


def check_mat_no_release(root):
    problems = []
    for path in walk_cs(root):
        if "/Tests/" in path.replace(os.sep, "/") or path.replace(os.sep, "/").endswith("Tests.cs"):
            continue
        lines = read_text(path).split("\n")
        text = "\n".join(lines)
        for idx, line in enumerate(lines):
            if "using" in line:
                continue
            m = NEW_MAT.search(line)
            if not m:
                continue
            var = m.group(1)
            has_dispose = re.search(r"\b" + re.escape(var) + r"\s*\.?\??\s*Dispose\s*\(", text)
            has_return = re.search(r"return\s+" + re.escape(var) + r"\b", text)
            # 交给字段（所有权转出到对象状态）也算有人负责，由字段释放逻辑管
            assigned_to_field = re.search(
                r"\b[A-Z][A-Za-z0-9_]*\s*=\s*" + re.escape(var) + r"\s*;", text
            )
            # 交给本方法另一个变量、而那个变量被 return（如 dst = canvas; return dst）也是所有权转出
            takeover = re.search(r"\b([A-Za-z_]\w*)\s*=\s*" + re.escape(var) + r"\s*;", text)
            if has_dispose or has_return or assigned_to_field:
                continue
            if takeover and re.search(r"return\s+" + re.escape(takeover.group(1)) + r"\b", text):
                continue
            problems.append((
                "L2 MAT_NO_RELEASE",
                "%s:%d" % (rel(root, path), idx + 1),
                "var %s = new Mat(...) 在本文件内既没有 Dispose 也没有 return" % var,
            ))
    return problems


# ---------------------------------------------------------------- L3
STATIC_COLL = re.compile(
    r"static\s+readonly\s+(?:System\.Collections\.Generic\.)?(?:Dictionary|List|ConcurrentDictionary|ConcurrentQueue|ConcurrentBag)<"
)


def check_static_unbounded(root):
    problems = []
    for path in walk_cs(root):
        text = read_text(path)
        lines = text.split("\n")
        for idx, line in enumerate(lines):
            if not STATIC_COLL.search(line):
                continue
            if line.strip().startswith(("//", "///")):
                continue
            # 同一文件里出现过 Clear()/Remove()/上限常量，就认为作者已经考虑过容量
            bounded = re.search(r"\.Clear\(\)|\.Remove\(|MaxRing|Max[A-Z]|_limit|Capacity", text)
            if bounded:
                continue
            problems.append((
                "L3 STATIC_UNBOUNDED",
                "%s:%d" % (rel(root, path), idx + 1),
                "静态集合没有任何上限/清理路径：" + line.strip()[:80],
            ))
    return problems


def load_baseline(path):
    entries = set()
    if not os.path.exists(path):
        return entries
    with io.open(path, "r", encoding="utf-8-sig") as f:
        for line in f:
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            # 格式：规则码 :: 位置 :: 理由
            parts = [p.strip() for p in line.split("::")]
            if len(parts) >= 2:
                entries.add((parts[0], parts[1]))
    return entries


def save_baseline(path, problems):
    header = (
        '# 内存风险检查基线：只有人工确认"这处不是泄漏"的项才允许写进来。\n'
        '# 格式：规则码 :: 位置 :: 理由（理由必须写清楚为什么可以不修）\n'
    )
    with io.open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(header)
        for code, where, msg in sorted(problems):
            f.write("%s :: %s :: 待确认\n" % (code, where))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", default=".")
    ap.add_argument("--warn-only", action="store_true")
    ap.add_argument("--json", action="store_true")
    ap.add_argument("--update-baseline", action="store_true")
    args = ap.parse_args()

    root = os.path.abspath(args.root)
    problems = []
    problems += check_weak_page_roots(root)
    problems += check_mat_no_release(root)
    problems += check_static_unbounded(root)

    baseline_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), BASELINE_NAME)
    if args.update_baseline:
        save_baseline(baseline_path, problems)
        print("已写入基线：%s（%d 条）" % (baseline_path, len(problems)))
        return 0

    known = load_baseline(baseline_path)
    fresh = [p for p in problems if (p[0], p[1]) not in known]
    stale = sorted(k for k in known if not any((p[0], p[1]) == k for p in problems))

    if args.json:
        print(json.dumps({
            "total": len(problems),
            "fresh": [{"rule": c, "at": w, "msg": m} for c, w, m in fresh],
            "stale_baseline": ["%s :: %s" % k for k in stale],
        }, ensure_ascii=False, indent=2))
    else:
        for code, where, msg in problems:
            tag = "ERROR" if (code, where) not in known else "BASE "
            print("%-5s %-20s %s\n      %s" % (tag, code, where, msg))
        for code, where in stale:
            print("STALE %-20s %s\n      基线条目已不成立，删掉它（问题可能已被修好）" % (code, where))
        print("\n合计 %d 项，其中未入基线 %d 项，失效基线条目 %d 条" % (len(problems), len(fresh), len(stale)))

    if fresh and not args.warn_only:
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
