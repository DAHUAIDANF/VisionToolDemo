#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
防回归检查：任何用 Cv2.PutText 画中文的调用都必须拦下来。

为什么需要它
------------
OpenCV 的 PutText 只有 Hershey 笔画字体（8 套硬编码线段表，字符集是 ASCII + 少量符号），
遇到中文会直接画成 "?"。它没有字形引擎，任何参数都调不出中文 —— 这不是"字体没选对"，
所以只能靠约定：含中文的图上标注一律走 MatDraw.DrawText（GDI+ 渲染到位图再 alpha 混合）。
本项目历史上 7 处含中文的标注就是这么漏掉的（卡尺 NG 尺寸、圆拟合圆度、质量助手建议行……），
肉眼只看代码是发现不了的，只有现场看图才发现是一串问号。本脚本把这件事变成可自动执行的检查。

判定口径
--------
对每个 Cv2.PutText / Cv2.RotatedText 调用的**文字参数**（第 2 个实参）做静态判定：

  ERROR  文字参数里出现了中文字面量（含插值字符串 / string.Format 的格式串），或能回溯到
         本文件内一条含中文的赋值 —— 这类一定画成问号，必须改。
  WARN   来源无法静态判定（来自方法返回值、属性、集合元素、方法参数等），需要人工确认一次；
         确认无害后写进 tools/cn_putext_baseline.txt 豁免，之后不再报。
  OK     纯 ASCII 字面量 / 数值 ToString / 已知数值类型变量 —— 这类继续用 OpenCV 是对的（比 GDI+ 快）。

用法
----
    python tools/check_cn_putext.py                 # 扫描整个仓库
    python tools/check_cn_putext.py --warn-only     # WARN 不算失败（只看 ERROR）
    python tools/check_cn_putext.py --json          # 机器可读，便于接 CI
    python tools/check_cn_putext.py --list-ok       # 连"确认安全"的调用也列出来，用于审计

退出码：0 = 通过（无 ERROR，且无未豁免的 WARN）；1 = 有问题；2 = 用法/路径错误。
Windows 上直接 `python tools\\check_cn_putext.py` 即可，不需要任何第三方包。
"""

import argparse
import json
import os
import re
import sys

CJK = re.compile(r"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]")
# 只检查"图上画字"的入口；PutText 与 RotatedText 的字体限制完全相同
CALL = re.compile(r"\bCv2\.(PutText|RotatedText)\s*\(")
SKIP_DIRS = {"bin", "obj", ".git", ".vs", "packages", "node_modules"}

# 同文件内声明为这些类型的变量，画出来只可能是数字/符号，不会含中文
NUMERIC_TYPES = ("int", "long", "short", "byte", "double", "float", "decimal",
                 "uint", "ulong", "ushort", "sbyte", "Int32", "Double", "Single", "Int64")


def strip_comment(line):
    """把 // 之后的内容切掉（不处理字符串内的 //，绘图调用里极少出现，够用）"""
    i = line.find("//")
    return line if i < 0 else line[:i]


def read_sources(root):
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in SKIP_DIRS]
        for name in sorted(filenames):
            if name.endswith(".cs"):
                yield os.path.join(dirpath, name)


def parse_args(text, open_idx):
    """从 open_idx 处的 '(' 开始配平括号，返回 (实参列表, 结束位置)，跳过字符串字面量"""
    args, depth, cur, i, n = [], 1, [], open_idx + 1, len(text)
    while i < n:
        ch = text[i]
        if ch == '"':
            # 字符串：支持 $"..." / @"..." / 普通字符串；转义 \" 不算结束
            verbatim = i > 0 and text[i - 1] == "@"
            cur.append(ch)
            i += 1
            while i < n:
                if not verbatim and text[i] == "\\" and i + 1 < n:
                    cur.append(text[i:i + 2])
                    i += 2
                    continue
                cur.append(text[i])
                if text[i] == '"':
                    i += 1
                    break
                i += 1
            continue
        if ch == "'":
            cur.append(ch)
            i += 1
            while i < n and text[i] != "'":
                if text[i] == "\\":
                    cur.append(text[i])
                    i += 1
                    if i < n:
                        cur.append(text[i])
                        i += 1
                    continue
                cur.append(text[i])
                i += 1
            if i < n:
                cur.append("'")
                i += 1
            continue
        if ch in "([{":
            depth += 1
            cur.append(ch)
            i += 1
            continue
        if ch in ")]}":
            depth -= 1
            if depth == 0:
                args.append("".join(cur).strip())
                return args, i
            cur.append(ch)
            i += 1
            continue
        if ch == "," and depth == 1:
            args.append("".join(cur).strip())
            cur = []
            i += 1
            continue
        cur.append(ch)
        i += 1
    return None, n


def find_assignment(lines, name):
    """在同一个文件里找 `name = ...`（含 var/类型声明），返回右值文本或 None"""
    pat = re.compile(r"(?:^|[^\w.])" + re.escape(name) + r"\s*=(?!=)\s*(.+)$")
    decl = re.compile(r"\b(?:var|string|String|object)\s+" + re.escape(name) + r"\s*=(?!=)\s*(.+)$")
    for idx, raw in enumerate(lines):
        line = strip_comment(raw).rstrip()
        m = decl.search(line)
        if not m:
            m = pat.search(line)
        if not m:
            continue
        rhs = m.group(1)
        # 跨行赋值（三元表达式、string.Format 换行）向下续到括号/引号配平
        def needs_more(cur, nxt_line):
            depth = cur.count("(") - cur.count(")") + cur.count("{") - cur.count("}")
            if depth > 0 or cur.count('"') % 2:
                return True
            tail = cur.rstrip()
            head = nxt_line.strip()
            # `string text = mm` + 下一行 `? string.Format(...)` 这种三元续写
            if tail.endswith(("?", ",", "+", "=", "||", "&&")):
                return True
            if head.startswith(("?", ":", ",", ".", "+", "||", "&&")):
                return True
            return False

        j = idx + 1
        while j < len(lines) and j < idx + 10:
            nxt = strip_comment(lines[j]).rstrip()
            if not needs_more(rhs, nxt):
                break
            rhs += " " + nxt.strip()
            j += 1
        return rhs.strip(), idx + 1
    return None


def classify(arg, lines, depth=0):
    """返回 (级别, 说明)。级别 ∈ ERROR / WARN / OK"""
    text = arg.strip()
    if not text:
        return "WARN", "文字参数为空，无法判定"

    # 1) 直接含中文
    if CJK.search(text):
        return "ERROR", "文字参数里有中文字面量，Hershey 会画成 ?"

    body = text
    # 字面量或字符串拼接：只含 ASCII 就一定安全（构造函数里的常量）
    if body.startswith("$") or body.startswith('"') or body.startswith("@") or body.startswith("string.Format"):
        return "OK", "纯 ASCII 字符串"

    # 2) 数值转字符串：x.ToString() / x.ToString("F2") / (i + 1).ToString()
    if re.search(r"\.ToString\s*\(", body):
        return "OK", "数值 ToString"

    # 3) 简单标识符 / 索引 / 成员访问 —— 回溯本文件内的一次赋值
    ident = re.fullmatch(r"[A-Za-z_]\w*(?:\s*[\.\?]\s*\w+)*(?:\s*\[[^\]]*\])?", body)
    if ident and depth < 3:
        name = re.split(r"[\.\?\[]", body, 1)[0].strip()
        # 先看声明类型：数值类型直接判安全（它不可能是字符串）
        for raw in lines:
            if re.search(r"\b(" + "|".join(NUMERIC_TYPES) + r")\s+" + re.escape(name) + r"\b", raw):
                return "OK", "数值类型变量（%s）" % name
        hit = find_assignment(lines, name)
        if hit:
            rhs, line_no = hit
            lvl, why = classify(rhs, lines, depth + 1)
            return lvl, "回溯到第 %d 行赋值：%s" % (line_no, why)
        return "WARN", "变量 %s 的来源不在本文件内（可能在别的文件/来自识别结果）" % name

    # 4) 拼接：右侧全是 ASCII 字面量，但带了变量
    if '"' in body and not CJK.search(body):
        return "OK", "ASCII 字面量拼接"

    return "WARN", "表达式来源无法静态判定"


def load_baseline(path):
    """基线：每行 `相对路径 :: 第二参数 :: 理由`；# 开头为注释"""
    items = {}
    if not os.path.isfile(path):
        return items
    with open(path, encoding="utf-8") as f:
        for raw in f:
            line = raw.strip()
            if not line or line.startswith("#") or "::" not in line:
                continue
            parts = [p.strip() for p in line.split("::")]
            if len(parts) >= 2:
                items[(parts[0], parts[1])] = parts[2] if len(parts) > 2 else ""
    return items


def main():
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass

    ap = argparse.ArgumentParser(description="检查是否有 Cv2.PutText 在画中文")
    ap.add_argument("--root", default=None, help="仓库根目录（默认从脚本位置上溯两级）")
    ap.add_argument("--warn-only", action="store_true", help="WARN 不算失败")
    ap.add_argument("--json", action="store_true", help="输出 JSON")
    ap.add_argument("--list-ok", action="store_true", help="把判定为安全的调用也列出来")
    args = ap.parse_args()

    root = args.root or os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
    if not os.path.isdir(root):
        print("找不到仓库根目录：%s" % root, file=sys.stderr)
        return 2

    baseline = load_baseline(os.path.join(root, "tools", "cn_putext_baseline.txt"))
    findings, checked = [], 0
    for path in read_sources(root):
        rel = os.path.relpath(path, root).replace("\\", "/")
        with open(path, encoding="utf-8-sig", errors="replace") as f:
            text = f.read()
        lines = text.splitlines()
        for m in CALL.finditer(text):
            args_list, _ = parse_args(text, m.end() - 1)
            if not args_list or len(args_list) < 2:
                continue
            checked += 1
            line_no = text.count("\n", 0, m.start()) + 1
            text_arg = args_list[1]
            level, why = classify(text_arg, lines)
            key = (rel, text_arg)
            exempt = baseline.get(key)
            if exempt is not None and level in ("WARN", "ERROR"):
                level, why = "OK", "基线豁免（%s）" % (exempt or "已人工确认")
            if level != "OK" or args.list_ok:
                findings.append({
                    "file": rel, "line": line_no, "api": "Cv2.%s" % m.group(1),
                    "arg": text_arg, "level": level, "why": why,
                })

    errs = [f for f in findings if f["level"] == "ERROR"]
    warns = [f for f in findings if f["level"] == "WARN"]

    if args.json:
        print(json.dumps({"checked": checked, "errors": errs, "warnings": warns,
                          "baseline_entries": len(baseline)}, ensure_ascii=False, indent=2))
    else:
        print("扫描 Cv2.PutText / Cv2.RotatedText 调用：%d 处（基线豁免 %d 条）" % (checked, len(baseline)))
        for f in errs:
            print("\n[ERROR] %s:%d  %s" % (f["file"], f["line"], f["api"]))
            print("        参数: %s" % f["arg"])
            print("        原因: %s" % f["why"])
            print("        处理: 改成 MatDraw.DrawText(...)（x/y 用左上角，y 要减约 0.8×字号）")
        for f in warns:
            print("\n[WARN ] %s:%d  %s" % (f["file"], f["line"], f["api"]))
            print("        参数: %s" % f["arg"])
            print("        原因: %s" % f["why"])
            print("        处理: 人工确认不含中文后，把「路径 :: 参数 :: 理由」加进 tools/cn_putext_baseline.txt")
        if args.list_ok and not errs and not warns:
            for f in findings:
                print("\n[ OK   ] %s:%d  %s -> %s" % (f["file"], f["line"], f["api"], f["why"]))
        print("\n结论：ERROR %d 条，WARN %d 条。" % (len(errs), len(warns)))
        if errs:
            print("失败：含中文的标注必须走 MatDraw.DrawText。")
        elif warns and not args.warn_only:
            print("失败：存在未豁免的 WARN，需要人工确认后写进基线。")
        else:
            print("通过。")

    if errs:
        return 1
    if warns and not args.warn_only:
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
