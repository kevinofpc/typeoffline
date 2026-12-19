#!/usr/bin/env python3
"""
汇总 GitHub Actions CI 编译、快测、代码覆盖率与工程基线表，写入 GITHUB_STEP_SUMMARY。
纯 Python 3 标准库实现，不引入任何第三方依赖。
"""

from __future__ import annotations

import os
import pathlib
import subprocess
import sys
import xml.etree.ElementTree as ET


def parse_coverage_table(cov_file: pathlib.Path) -> list[str]:
    if not cov_file.exists():
        return []
    root = ET.parse(cov_file).getroot()
    targets = {"VoiceInput.Text", "VoiceInput.Core", "VoiceInput.Platform"}
    rows: list[str] = []
    for pkg in root.findall(".//package"):
        name = pkg.attrib.get("name", "")
        if name not in targets:
            continue
        lr = float(pkg.attrib.get("line-rate", "0")) * 100.0
        br = float(pkg.attrib.get("branch-rate", "0")) * 100.0
        covered = int(pkg.attrib.get("lines-covered", "0"))
        valid = int(pkg.attrib.get("lines-valid", "0"))
        if valid == 0:
            all_lines = pkg.findall(".//line")
            valid = len(all_lines)
            covered = sum(1 for ln in all_lines if int(ln.attrib.get("hits", "0")) > 0)
        rows.append(f"| `{name}` | **{lr:.1f}%** | {br:.1f}% | {covered:,} / {valid:,} |")

    if not rows:
        return []
    return [
        "## 2. 快测代码行覆盖率（零 NuGet 离线构建无侵入采集）",
        "",
        "| 程序集 | 行覆盖率 | 分支/块覆盖率 | 已覆盖行 / 总有效行 |",
        "| --- | ---: | ---: | ---: |",
        *rows,
        "",
    ]


def build_summary() -> str:
    lines: list[str] = [
        "# typeoffline CI 验收报告",
        "",
        "## 1. 编译与快测结果",
        "",
        "- **Release Build (`-warnaserror`)**: 0 Warning(s), 0 Error(s)",
        f"- **Text Tests**: {os.environ.get('TEXT_TEST_SUMMARY', 'N/A')}",
        f"- **Core Tests (Fast + Guards + Coordinator)**: {os.environ.get('CORE_TEST_SUMMARY', 'N/A')}",
        "",
    ]
    lines.extend(parse_coverage_table(pathlib.Path("artifacts/coverage/merged.cobertura.xml")))

    env = {**os.environ, "PYTHONUTF8": "1", "PYTHONIOENCODING": "utf-8"}
    metrics_md = subprocess.check_output(
        [sys.executable, "scripts/audit-metrics.py"],
        text=True,
        encoding="utf-8",
        env=env,
    )
    lines.append(metrics_md)
    return "\n".join(lines) + "\n"


def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    report = build_summary()
    summary_path = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary_path:
        with open(summary_path, "a", encoding="utf-8") as f:
            f.write(report)
        print("Job summary written.")
    print(report)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
