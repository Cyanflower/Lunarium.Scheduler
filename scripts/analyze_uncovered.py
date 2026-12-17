#!/usr/bin/env python3
"""Analyze Cobertura coverage XML files under TestResults/ and emit CoverageReport/UncoveredLines.txt & Summary.txt."""

from __future__ import annotations

import xml.etree.ElementTree as ET
from collections import defaultdict
from pathlib import Path

PROJECT_ROOT = Path(__file__).resolve().parent.parent
RESULTS_PATH = PROJECT_ROOT / "TestResults"
REPORT_DIR = PROJECT_ROOT / "CoverageReport"
OUTPUT_PATH = REPORT_DIR / "UncoveredLines.txt"
SUMMARY_PATH = REPORT_DIR / "Summary.txt"


def normalize_class_name(raw_name: str) -> str:
    """Fold compiler-generated async state machine classes into their declaring class."""
    return raw_name.split("/", 1)[0]


def main() -> int:
    REPORT_DIR.mkdir(parents=True, exist_ok=True)

    if not RESULTS_PATH.exists():
        print(f"Directory not found: {RESULTS_PATH}")
        return 0

    cobertura_files = sorted(RESULTS_PATH.rglob("coverage.cobertura.xml"))
    if not cobertura_files:
        print("No coverage.cobertura.xml files found.")
        return 0

    # Merge hits across all test projects (unit + integration) per (class_name, line_number)
    raw_line_hits: dict[str, dict[int, int]] = defaultdict(dict)
    raw_branch_stats: dict[str, dict[int, tuple[int, int]]] = defaultdict(dict)
    decl_line_hits: dict[str, dict[tuple[str, int], int]] = defaultdict(dict)
    decl_methods: dict[str, dict[tuple[str, str], int]] = defaultdict(dict)

    for cobertura_file in cobertura_files:
        try:
            tree = ET.parse(cobertura_file)
            root = tree.getroot()
        except Exception as exc:
            print(f"Error parsing {cobertura_file}: {exc}")
            continue

        for cls in root.findall(".//class"):
            filename = cls.get("filename", "")
            if filename.endswith(".g.cs"):
                continue

            cls_name = cls.get("name", "")
            decl_name = normalize_class_name(cls_name)

            methods_elem = cls.find("methods")
            if methods_elem is not None:
                for m in methods_elem.findall("method"):
                    m_key = (m.get("name", ""), m.get("signature", ""))
                    m_lines = m.find("lines")
                    m_hits = 0
                    if m_lines is not None:
                        m_hits = sum(int(l.get("hits", "0")) for l in m_lines.findall("line"))
                    decl_methods[decl_name][m_key] = decl_methods[decl_name].get(m_key, 0) + m_hits

            lines_elem = cls.find("lines")
            if lines_elem is None:
                continue

            for line in lines_elem.findall("line"):
                num = int(line.get("number", "0"))
                hits = int(line.get("hits", "0"))
                raw_line_hits[cls_name][num] = raw_line_hits[cls_name].get(num, 0) + hits
                decl_line_hits[decl_name][(cls_name, num)] = (
                    decl_line_hits[decl_name].get((cls_name, num), 0) + hits
                )

                if line.get("branch", "").lower() == "true":
                    cond = line.get("condition-coverage", "")
                    if "(" in cond and "/" in cond and ")" in cond:
                        frac = cond.split("(", 1)[1].split(")", 1)[0]
                        covered_s, total_s = frac.split("/", 1)
                        cov, tot = int(covered_s), int(total_s)
                        prev_cov, prev_tot = raw_branch_stats[cls_name].get(num, (0, tot))
                        raw_branch_stats[cls_name][num] = (max(prev_cov, cov), max(prev_tot, tot))

    total_lines = 0
    covered_lines = 0
    total_branches = 0
    covered_branches = 0

    with OUTPUT_PATH.open("w", encoding="utf-8") as out_file:
        for cls_name in sorted(raw_line_hits.keys()):
            line_map = raw_line_hits[cls_name]
            total_lines += len(line_map)
            covered_lines += sum(1 for h in line_map.values() if h > 0)

            uncovered = [str(n) for n, h in sorted(line_map.items()) if h == 0]
            if uncovered:
                out_file.write(f"[{cls_name}] UncoveredLine: {', '.join(uncovered)}\n")

            branch_map = raw_branch_stats.get(cls_name, {})
            for line_num, (cov, tot) in sorted(branch_map.items()):
                total_branches += tot
                covered_branches += cov
                if cov < tot:
                    out_file.write(f"[{cls_name}] PartialBranch(L{line_num}): {cov}/{tot}\n")

    total_methods = sum(len(m) for m in decl_methods.values())
    covered_methods = sum(1 for m in decl_methods.values() for h in m.values() if h > 0)

    line_pct = (covered_lines / total_lines * 100.0) if total_lines else 0.0
    branch_pct = (covered_branches / total_branches * 100.0) if total_branches else 0.0
    method_pct = (covered_methods / total_methods * 100.0) if total_methods else 0.0

    summary_lines = [
        "Summary",
        f"  Cobertura reports merged: {len(cobertura_files)}",
        f"  Classes: {len(decl_line_hits)}",
        f"  Line coverage:   {line_pct:.1f}% ({covered_lines} of {total_lines})",
        f"  Branch coverage: {branch_pct:.1f}% ({covered_branches} of {total_branches})",
        f"  Method coverage: {method_pct:.1f}% ({covered_methods} of {total_methods})",
        "",
        "Per-Class Line Coverage:",
    ]

    for decl_name in sorted(decl_line_hits.keys()):
        hits_map = decl_line_hits[decl_name]
        c_tot = len(hits_map)
        c_cov = sum(1 for h in hits_map.values() if h > 0)
        c_pct = (c_cov / c_tot * 100.0) if c_tot else 0.0
        summary_lines.append(f"  {decl_name:<52} {c_pct:5.1f}% ({c_cov}/{c_tot})")

    summary_text = "\n".join(summary_lines) + "\n"
    if not SUMMARY_PATH.exists():
        SUMMARY_PATH.write_text(summary_text, encoding="utf-8")

    print(summary_text, end="")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
