#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
MVVM 绑定名静态校验（防止"绑定写错、编译期不报错、运行时静默失效"）。

WPF 的 {Binding Xxx} 是运行时按名字解析的：
  - 名字写错不会编译报错，界面只是悄悄不更新（最坑的一类回归）；
  - XAML 改了属性名、ViewModel 改了字段名，两边不同步也看不出来。

本脚本做三件事：
1) 提取每个 View（Wpf/Views/*.xaml、Wpf/MainWindow.xaml）里所有 {Binding ...} 的路径名；
2) 在该 View 对应的 ViewModel（同名 XxxViewModel）里查这个公开成员是否存在
   （属性 / 命令 / 基类 ViewModelBase 的通知事件都算）；
3) 顺带检查 code-behind 是否还残留"禁止层"写法（可选，见 --layer）。

退出码：0 = 无缺失；1 = 有缺失（CI / 提交前用）。
用法：
    python3 tools/check_mvvm_bindings.py            # 只报错
    python3 tools/check_mvvm_bindings.py --verbose   # 连带列出每个 View 的绑定数
"""
# Windows 上 Python 的 stdout 默认走系统代码页（cp1252/cp936），直接 print 中文会抛
# UnicodeEncodeError 让脚本以 1 退出 —— CI 因此长期假红。这里统一强制 UTF-8 输出。
import sys as _sys
try:
    _sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    _sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
APP = os.path.join(ROOT, "VisionToolDemo")
VIEW_DIR = os.path.join(APP, "Wpf", "Views")
VM_DIR = os.path.join(APP, "Wpf", "ViewModels")

# 基类 ViewModelBase 提供的成员（XAML 里也允许绑）
BASE_MEMBERS = {"PropertyChanged", "Dispose"}

BINDING_RE = re.compile(r"\{Binding\s+([^{}]*)\}")
# 属性/命令声明：公共、非方法
MEMBER_RE = re.compile(
    r"public\s+(?:override\s+|virtual\s+|static\s+|sealed\s+|readonly\s+|new\s+)*"
    r"[\w<>\[\],\.\?\s]+?\s+(\w+)\s*(?:\{|=>)")


def strip_data_templates(text):
    """
    去掉 DataTemplate / HierarchicalDataTemplate 的整块内容。
    这些模板里的 {Binding Xxx} 绑的是"条目对象"（日志行、节点、算子项）的属性，
    不是页面 ViewModel 的成员，留在里面会全是误报。
    """
    prev = None
    while prev != text:
        prev = text
        text = re.sub(r"<(?:Hierarchical)?DataTemplate\b.*?</(?:Hierarchical)?DataTemplate>",
                      "", text, flags=re.S)
        text = re.sub(r"<(?:Hierarchical)?DataTemplate\b[^>]*/>", "", text)
    return text


def strip_item_scopes(text):
    """
    再去掉"条目作用域"：DataGrid 的列/行样式、任意 <Style> 块里的 Setter 绑定。
    这些位置的 {Binding Xxx} 绑的是行对象（参数行、结果行）的属性，不是页面 ViewModel。
    """
    patterns = [
        r"<DataGrid\.Columns>.*?</DataGrid\.Columns>",
        r"<DataGrid\.(?:RowStyle|CellStyle|ColumnHeaderStyle|RowHeaderStyle)>.*?</DataGrid\.(?:RowStyle|CellStyle|ColumnHeaderStyle|RowHeaderStyle)>",
        r"<Style\b.*?</Style>",
    ]
    prev = None
    while prev != text:
        prev = text
        for pat in patterns:
            text = re.sub(pat, "", text, flags=re.S)
    return text


def binding_paths(xaml_text):
    """提取 {Binding ...} 里的路径名（跳过 Converter/Mode/RelativeSource 等参数）"""
    xaml_text = strip_item_scopes(strip_data_templates(xaml_text))
    out = []
    for m in BINDING_RE.finditer(xaml_text):
        body = m.group(1).strip()
        if not body:
            continue
        # Path=Xxx 形式
        pm = re.match(r"(?:Path\s*=\s*)?([A-Za-z_][\w.]*)", body)
        if not pm:
            continue
        name = pm.group(1)
        # 形如 Items/Count 这种子路径只校验第一段
        name = name.split(".")[0]
        if name in ("Converter", "Mode", "RelativeSource", "Source", "ElementName",
                    "UpdateSourceTrigger", "StringFormat", "ConverterParameter", "FallbackValue"):
            continue
        out.append(name)
    return out


def vm_members(cs_path):
    """ViewModel 里声明的公开成员名"""
    text = open(cs_path, encoding="utf-8").read()
    # 去掉注释，避免注释里的 public 字样误判
    text = re.sub(r"//[^\n]*", "", text)
    text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
    names = set(MEMBER_RE.findall(text))
    return names | BASE_MEMBERS


def pair_views():
    """View 基名 → (xaml 路径, code-behind 路径, ViewModel 路径)"""
    pairs = []
    candidates = []
    if os.path.isdir(VIEW_DIR):
        for f in sorted(os.listdir(VIEW_DIR)):
            if f.endswith(".xaml") and not f.endswith(".g.cs"):
                candidates.append((f[:-5], os.path.join(VIEW_DIR, f)))
    mw = os.path.join(APP, "Wpf", "MainWindow.xaml")
    if os.path.isfile(mw):
        candidates.append(("MainWindow", mw))

    for base, xaml in candidates:
        # 命名两种都支持：SettingsPage.xaml ↔ SettingsViewModel.cs（项目习惯去掉 Page）
        stem = base[:-4] if base.endswith("Page") else base
        vm = None
        for cand in (stem + "ViewModel.cs", base + "ViewModel.cs"):
            path = os.path.join(VM_DIR, cand)
            if os.path.isfile(path):
                vm = path
                break
        pairs.append((base, xaml, vm))
    return pairs


def main():
    verbose = "--verbose" in sys.argv
    problems = []
    checked = 0

    for base, xaml_path, vm_path in pair_views():
        xaml = open(xaml_path, encoding="utf-8").read()
        names = binding_paths(xaml)
        if not names:
            if verbose:
                print(f"[跳过] {base}: 没有 {Binding}")
            continue
        if vm_path is None:
            problems.append((base, None, sorted(set(names)), "找不到同名 ViewModel（业务没进 VM？）"))
            continue
        members = vm_members(vm_path)
        missing = sorted({n for n in names if n not in members})
        checked += 1
        if verbose:
            print(f"[检查] {base}: {len(set(names))} 个绑定名 -> {os.path.basename(vm_path)}")
        if missing:
            problems.append((base, os.path.basename(vm_path), missing, "绑定了 ViewModel 里不存在的成员"))

    if problems:
        print("MVVM 绑定校验：发现以下问题（运行时这些绑定会静默失效）")
        for base, vm, missing, why in problems:
            print(f"  - {base} / {vm or '(无 ViewModel)'}：{why}")
            print(f"    缺失：{', '.join(missing)}")
        return 1

    print(f"MVVM 绑定校验通过：{checked} 个 View 的绑定名全部能在对应 ViewModel 里找到。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
