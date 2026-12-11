#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Проверка ЦВЕТНОСТИ: не потерялись/не добавились ли цветовые теги при переводе.

Сравнивает IN и OUT из selftest_output.json:
  * <color=...> и </color>  — точное совпадение набора;
  * &X цветовые коды        — точное совпадение набора;
  * {{TAG|...}}             — совпадение имён тегов (содержимое может меняться);
  * баланс открытых/закрытых <color>.

Пишет отчёт color_report.txt и печатает сводку.
"""
import argparse
import io
import json
import os
import re
import sys
from collections import Counter

MOD = r"C:\Users\Lecoo\AppData\LocalLow\Freehold Games\CavesOfQud\Mods\RussianLocalization"

COLOR_OPEN = re.compile(r"<color=#[0-9A-Fa-f]{6,8}>", re.I)
COLOR_CLOSE = re.compile(r"</color>", re.I)
AMP = re.compile(r"&[A-Za-z]")
BRACE_TAG = re.compile(r"\{\{([A-Za-z0-9_]+)\|")


def sig(s):
    opens = Counter(m.group(0).lower() for m in COLOR_OPEN.finditer(s))
    closes = len(COLOR_CLOSE.findall(s))
    amps = Counter(m.group(0) for m in AMP.finditer(s))
    tags = Counter(m.group(1).lower() for m in BRACE_TAG.finditer(s))
    return opens, closes, amps, tags


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--json", default=os.path.join(MOD, "selftest_output.json"))
    ap.add_argument("--txt", default=os.path.join(MOD, "color_report.txt"))
    ap.add_argument("--top", type=int, default=200)
    args = ap.parse_args()

    data = json.load(io.open(args.json, encoding="utf-8-sig"))
    mismatches = []
    unbalanced = []

    for d in data:
        src, out = d.get("in", ""), d.get("out", "")
        if not src:
            continue
        o1, c1, a1, t1 = sig(src)
        o2, c2, a2, t2 = sig(out)
        if o1 != o2 or c1 != c2 or a1 != a2 or t1 != t2:
            mismatches.append((d, o1, c1, a1, t1, o2, c2, a2, t2))
        # баланс в самом OUT
        if sum(o2.values()) != c2:
            unbalanced.append(d)

    lines = []
    lines.append(f"total={len(data)}")
    lines.append(f"color_mismatch={len(mismatches)}")
    lines.append(f"unbalanced_out={len(unbalanced)}")
    lines.append("")

    lines.append(f"===== COLOR MISMATCH ({len(mismatches)}) =====")
    for d, o1, c1, a1, t1, o2, c2, a2, t2 in mismatches[: args.top]:
        lines.append("IN : " + d["in"].replace("\n", "\\n")[:260])
        lines.append("OUT: " + d["out"].replace("\n", "\\n")[:260])
        if o1 != o2:
            lines.append(f"  <color>: {dict(o1)} -> {dict(o2)}")
        if c1 != c2:
            lines.append(f"  </color>: {c1} -> {c2}")
        if a1 != a2:
            lines.append(f"  &codes: {dict(a1)} -> {dict(a2)}")
        if t1 != t2:
            lines.append(f"  tags: {dict(t1)} -> {dict(t2)}")
        lines.append("---")
    if len(mismatches) > args.top:
        lines.append(f"... and {len(mismatches) - args.top} more")
    lines.append("")

    lines.append(f"===== UNBALANCED OUT ({len(unbalanced)}) =====")
    for d in unbalanced[: args.top]:
        lines.append("OUT: " + d["out"].replace("\n", "\\n")[:260])
        lines.append("---")

    io.open(args.txt, "w", encoding="utf-8", newline="\n").write("\n".join(lines))
    print("\n".join(lines[:4]))
    print("report:", args.txt)


if __name__ == "__main__":
    sys.exit(main())
