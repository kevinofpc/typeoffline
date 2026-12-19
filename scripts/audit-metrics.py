#!/usr/bin/env python3
"""
typeoffline 工程健康基线采集脚本（纯 Python 3 标准库，零外部依赖）。

用法：
  python scripts/audit-metrics.py
  python scripts/audit-metrics.py --json
"""

from __future__ import annotations

import argparse
import ast
import json
import re
import subprocess
import sys
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent


def list_tracked_files(repo_root: Path) -> list[Path]:
    """优先使用 git ls-files（排除被忽略的本地产物与副本），无 git 环境时回退目录遍历。"""
    try:
        out = subprocess.check_output(
            ["git", "ls-files"],
            cwd=str(repo_root),
            text=True,
            encoding="utf-8",
            stderr=subprocess.DEVNULL,
        )
        return [repo_root / line for line in out.splitlines() if line and (repo_root / line).is_file()]
    except Exception:
        result: list[Path] = []
        skip_dirs = {".git", ".tools", "bin", "obj", "dist", "promo", "models", "native", "artifacts", "__pycache__"}
        for p in repo_root.rglob("*"):
            if p.is_file() and not any(part in skip_dirs for part in p.parts):
                result.append(p)
        return sorted(result)


def scan_src_csharp(files: list[Path], repo_root: Path) -> dict[str, Any]:
    src_cs = [
        p for p in files
        if p.suffix.lower() == ".cs" and len(p.relative_to(repo_root).parts) >= 2 and p.relative_to(repo_root).parts[0] == "src"
    ]
    total_lines = 0
    file_sizes: list[tuple[int, str]] = []
    empty_catch_total = 0
    empty_catch_uncommented = 0
    empty_catch_by_file: dict[str, int] = {}
    null_bang_assign = 0
    null_forgiving_total = 0
    unsafe_classes: list[str] = []
    intptr_total = 0
    raw_native_handle_fields: list[str] = []

    native_model_classes = {"DirectSenseVoiceRecognizer.cs", "Polisher.cs", "SpeechDenoiser.cs"}
    # _vocab 为 llama_model 内部借用指针（非拥有型句柄，不需单独释放）
    borrowed_fields = {"_vocab"}

    for p in src_cs:
        rel = p.relative_to(repo_root).as_posix()
        lines = p.read_text(encoding="utf-8", errors="ignore").splitlines()
        n_lines = len(lines)
        total_lines += n_lines
        file_sizes.append((n_lines, rel))

        for lineno, raw in enumerate(lines, 1):
            s = raw.strip()
            if s.startswith("//"):
                continue

            # 空 catch（单行形式）
            m_catch = re.search(r"\bcatch\s*(?:\([^)]*\))?\s*\{\s*(/\*.*?\*/|//.*)?\s*\}", s)
            if m_catch:
                empty_catch_total += 1
                if not m_catch.group(1):
                    empty_catch_uncommented += 1
                empty_catch_by_file[rel] = empty_catch_by_file.get(rel, 0) + 1

            # null! / default! 与所有 null-forgiving 操作符
            null_bang_assign += len(re.findall(r"\b(?:null|default)!", s))
            null_forgiving_total += len(re.findall(r"(?:\w|\)|\]|\bdefault|\bnull)!(?!=)", s))

            # unsafe 类声明
            if re.search(r"\bunsafe\s+(?:partial\s+)?class\s+(\w+)", s):
                cls_name = re.search(r"\bunsafe\s+(?:partial\s+)?class\s+(\w+)", s).group(1)  # type: ignore[union-attr]
                unsafe_classes.append(f"{rel}:{lineno} ({cls_name})")

            # IntPtr / nint 出现次数
            intptr_total += len(re.findall(r"\b(?:IntPtr|UIntPtr|nint|nuint)\b", s))

            # 推理核心类中的拥有型裸 IntPtr 字段检查
            if p.name in native_model_classes:
                m_fld = re.match(r"private\s+(?:readonly\s+)?(?:IntPtr|nint)\s+(_\w+)\s*;", s)
                if m_fld and m_fld.group(1) not in borrowed_fields:
                    raw_native_handle_fields.append(f"{rel}:{lineno} ({m_fld.group(1)})")

    file_sizes.sort(reverse=True)
    return {
        "file_count": len(src_cs),
        "total_lines": total_lines,
        "top5_largest": [{"path": path, "lines": lines} for lines, path in file_sizes[:5]],
        "empty_catch_total": empty_catch_total,
        "empty_catch_uncommented": empty_catch_uncommented,
        "empty_catch_top_files": sorted(empty_catch_by_file.items(), key=lambda kv: -kv[1])[:5],
        "null_bang_literals": null_bang_assign,
        "null_forgiving_total": null_forgiving_total,
        "unsafe_class_count": len(unsafe_classes),
        "unsafe_classes": unsafe_classes,
        "intptr_occurrences": intptr_total,
        "raw_model_intptr_fields": raw_native_handle_fields,
    }


def count_test_cases(test_file: Path) -> dict[str, int]:
    """解析 [Fact]、[Theory]/[InlineData] 与 [Trait("Category", "SlowModel")]，统计精确用例数。"""
    lines = test_file.read_text(encoding="utf-8", errors="ignore").splitlines()
    fast_methods = 0
    slow_methods = 0
    fast_cases = 0
    slow_cases = 0

    pending_attrs: list[str] = []
    for raw in lines:
        s = raw.strip()
        if s.startswith("["):
            pending_attrs.append(s)
            continue
        if re.match(r"public\s+(?:static\s+)?(?:async\s+)?(?:void|Task)\s+\w+\s*\(", s):
            attr_blob = "\n".join(pending_attrs)
            is_fact = bool(re.search(r"\[Fact\b", attr_blob))
            is_theory = bool(re.search(r"\[Theory\b", attr_blob))
            if is_fact or is_theory:
                is_slow = bool(re.search(r'\[Trait\(\s*"Category"\s*,\s*"SlowModel"\s*\)\]', attr_blob))
                inline_cnt = len(re.findall(r"\[InlineData\(", attr_blob))
                cases = inline_cnt if is_theory and inline_cnt > 0 else 1
                if is_slow:
                    slow_methods += 1
                    slow_cases += cases
                else:
                    fast_methods += 1
                    fast_cases += cases
            pending_attrs.clear()
        elif s and not s.startswith("//"):
            pending_attrs.clear()

    return {
        "fast_methods": fast_methods,
        "slow_methods": slow_methods,
        "fast_cases": fast_cases,
        "slow_cases": slow_cases,
        "total_cases": fast_cases + slow_cases,
    }


def scan_python_typing(files: list[Path], repo_root: Path) -> dict[str, Any]:
    target_roots = {"scripts", "installer", "training"}
    py_files = [
        p for p in files
        if p.suffix.lower() == ".py" and len(p.relative_to(repo_root).parts) >= 2 and p.relative_to(repo_root).parts[0] in target_roots
    ]
    total_funcs = 0
    return_typed = 0
    fully_typed = 0
    parse_errors: list[str] = []

    for p in py_files:
        rel = p.relative_to(repo_root).as_posix()
        try:
            tree = ast.parse(p.read_text(encoding="utf-8"), filename=rel)
        except SyntaxError as exc:
            parse_errors.append(f"{rel}:{exc.lineno}: {exc.msg}")
            continue
        for node in ast.walk(tree):
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
                total_funcs += 1
                has_ret = node.returns is not None
                if has_ret:
                    return_typed += 1
                all_args = [
                    a for a in (node.args.posonlyargs + node.args.args + node.args.kwonlyargs)
                    if a.arg not in ("self", "cls")
                ]
                if node.args.vararg:
                    all_args.append(node.args.vararg)
                if node.args.kwarg:
                    all_args.append(node.args.kwarg)
                if has_ret and all(a.annotation is not None for a in all_args):
                    fully_typed += 1

    return {
        "py_files": len(py_files),
        "total_functions": total_funcs,
        "return_typed": return_typed,
        "return_typed_pct": round(return_typed * 100.0 / max(1, total_funcs), 1),
        "fully_typed": fully_typed,
        "fully_typed_pct": round(fully_typed * 100.0 / max(1, total_funcs), 1),
        "syntax_errors": parse_errors,
    }


def scan_website_external_links(files: list[Path], repo_root: Path) -> dict[str, Any]:
    web_files = [
        p for p in files
        if len(p.relative_to(repo_root).parts) >= 2
        and p.relative_to(repo_root).parts[0] == "website"
        and p.suffix.lower() in {".html", ".htm", ".css", ".js"}
    ]
    # 排除 SVG 标准命名空间 xmlns="http://www.w3.org/2000/svg"
    url_re = re.compile(r"https?://[^\s\"'<>)]+", re.IGNORECASE)
    allowed_namespaces = {"http://www.w3.org/2000/svg", "http://www.w3.org/1999/xlink"}
    external_hits: list[str] = []

    for p in web_files:
        rel = p.relative_to(repo_root).as_posix()
        for lineno, line in enumerate(p.read_text(encoding="utf-8", errors="ignore").splitlines(), 1):
            for match in url_re.findall(line):
                cleaned = match.rstrip(";,.")
                if cleaned in allowed_namespaces:
                    continue
                external_hits.append(f"{rel}:{lineno}: {cleaned}")

    return {
        "files_checked": [p.relative_to(repo_root).as_posix() for p in web_files],
        "external_link_count": len(external_hits),
        "external_links": external_hits,
        "zero_external_links": len(external_hits) == 0,
    }


def count_test_cases_in_dir(test_dir: Path) -> dict[str, int]:
    """统计测试工程目录下全部 .cs 文件的精确用例数（不含 bin/obj）。"""
    totals = {"fast_methods": 0, "slow_methods": 0, "fast_cases": 0, "slow_cases": 0, "total_cases": 0}
    for cs in sorted(test_dir.rglob("*.cs")):
        if any(part in ("bin", "obj") for part in cs.parts):
            continue
        sub = count_test_cases(cs)
        for k in totals:
            totals[k] += sub[k]
    return totals


def collect_metrics(repo_root: Path) -> dict[str, Any]:
    tracked = list_tracked_files(repo_root)
    text_tests = count_test_cases_in_dir(repo_root / "tests" / "VoiceInput.Text.Tests")
    core_tests = count_test_cases_in_dir(repo_root / "tests" / "VoiceInput.Core.Tests")
    return {
        "tracked_files": len(tracked),
        "csharp_src": scan_src_csharp(tracked, repo_root),
        "tests": {
            "text_tests": text_tests,
            "core_tests": core_tests,
            "total_fast_cases": text_tests["fast_cases"] + core_tests["fast_cases"],
            "total_slow_cases": text_tests["slow_cases"] + core_tests["slow_cases"],
            "total_cases": text_tests["total_cases"] + core_tests["total_cases"],
        },
        "python": scan_python_typing(tracked, repo_root),
        "website": scan_website_external_links(tracked, repo_root),
    }


def render_markdown(data: dict[str, Any]) -> str:
    cs = data["csharp_src"]
    ts = data["tests"]
    tt = ts["text_tests"]
    ct = ts["core_tests"]
    py = data["python"]
    web = data["website"]

    lines: list[str] = []
    lines.append("# typeoffline 工程健康基线报告")
    lines.append("")
    lines.append("## 1. 核心指标总览")
    lines.append("")
    lines.append("| 维度 | 指标 | 当前基线 |")
    lines.append("| --- | --- | --- |")
    lines.append(f"| 仓库规模 | Git 追踪文件数 | `{data['tracked_files']}` |")
    lines.append(f"| 自研 C#（`src/`） | 文件数 / 总行数 | `{cs['file_count']}` 文件 / `{cs['total_lines']:,}` 行 |")
    lines.append(
        f"| 异常处理卫生 | 空 `catch`（无注释 / 总计） | `{cs['empty_catch_uncommented']}` 无注释 / `{cs['empty_catch_total']}` 总计 |"
    )
    lines.append(
        f"| 可空与不安全边界 | `null!`/`default!` 字面量 / `!` 断言总计 | `{cs['null_bang_literals']}` / `{cs['null_forgiving_total']}` |"
    )
    lines.append(
        f"| 原生推理安全 | `unsafe` 类数 / 推理类裸 `IntPtr` 拥有句柄 / 全 `src/` `IntPtr` 提及 | `{cs['unsafe_class_count']}` / `{len(cs['raw_model_intptr_fields'])}` / `{cs['intptr_occurrences']}` |"
    )
    lines.append(
        f"| `VoiceInput.Text.Tests` | 快测 / 慢测用例数 | `{tt['fast_cases']}` 快测 / `{tt['slow_cases']}` 慢测（共 `{tt['total_cases']}`） |"
    )
    lines.append(
        f"| `VoiceInput.Core.Tests` | 快测 / `SlowModel` 慢测用例数 | `{ct['fast_cases']}` 快测 / `{ct['slow_cases']}` 慢测（共 `{ct['total_cases']}`） |"
    )
    lines.append(
        f"| 自动化测试合计 | 全部快测 / 全部慢测 / 总用例数 | `{ts['total_fast_cases']}` / `{ts['total_slow_cases']}` / `{ts['total_cases']}` |"
    )
    lines.append(
        f"| Python 类型覆盖 | 返回值标注 / 全参+返回值标注（`{py['py_files']}` 文件） | `{py['return_typed']}/{py['total_functions']}` (`{py['return_typed_pct']}%`) / `{py['fully_typed']}/{py['total_functions']}` (`{py['fully_typed_pct']}%`) |"
    )
    web_status = "PASS（0 外链）" if web["zero_external_links"] else f"FAIL（发现 {web['external_link_count']} 处外链）"
    lines.append(
        f"| 官网零外链（`website/`） | 外部 `http(s)://` 资源加载检测 | **{web_status}** |"
    )

    lines.append("")
    lines.append("## 2. `src/` Top 5 最大 C# 文件")
    lines.append("")
    lines.append("| 排名 | 文件 | 行数 |")
    lines.append("| ---: | --- | ---: |")
    for idx, item in enumerate(cs["top5_largest"], 1):
        lines.append(f"| {idx} | `{item['path']}` | {item['lines']:,} |")

    if cs["empty_catch_top_files"]:
        lines.append("")
        lines.append("## 3. `src/` 空 `catch` 分布（Top 5）")
        lines.append("")
        for path, cnt in cs["empty_catch_top_files"]:
            lines.append(f"- `{path}`: {cnt} 处")

    if cs["unsafe_classes"]:
        lines.append("")
        lines.append("## 4. `unsafe` 类清单")
        lines.append("")
        for item in cs["unsafe_classes"]:
            lines.append(f"- `{item}`")

    if cs["raw_model_intptr_fields"]:
        lines.append("")
        lines.append("## 5. 推理类裸 `IntPtr` 拥有型字段（需改造为 `SafeHandle`）")
        lines.append("")
        for item in cs["raw_model_intptr_fields"]:
            lines.append(f"- `{item}`")

    if web["external_links"]:
        lines.append("")
        lines.append("## 6. 官网检测到的外链")
        lines.append("")
        for item in web["external_links"]:
            lines.append(f"- `{item}`")

    return "\n".join(lines) + "\n"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="采集 typeoffline 工程健康基线指标")
    parser.add_argument("--json", action="store_true", help="以 JSON 格式输出")
    args = parser.parse_args(argv)

    data = collect_metrics(REPO_ROOT)
    if args.json:
        print(json.dumps(data, ensure_ascii=False, indent=2))
    else:
        print(render_markdown(data), end="")
    return 0


if __name__ == "__main__":
    sys.exit(main())
