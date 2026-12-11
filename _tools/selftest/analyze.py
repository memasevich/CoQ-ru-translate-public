#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Разбор selftest_output.json: что переведено, что нет, где сломана разметка.

Запуск:
  python analyze.py [--top N] [--batches DIR]
"""
import argparse
import io
import json
import os
import re
import sys
from collections import Counter, defaultdict

MOD = r"C:\Users\Lecoo\AppData\LocalLow\Freehold Games\CavesOfQud\Mods\RussianLocalization"
DEFAULT_BATCHES = r"D:\temp\opencode\selftest_batches"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--json", default=os.path.join(MOD, "selftest_output.json"))
    ap.add_argument("--sources", default=os.path.join(MOD, "selftest_sources.json"))
    ap.add_argument("--txt", default=os.path.join(MOD, "selftest_report.txt"))
    ap.add_argument("--top", type=int, default=200)
    ap.add_argument("--batches", default=DEFAULT_BATCHES)
    args = ap.parse_args()

    data = json.load(io.open(args.json, encoding="utf-8-sig"))
    sources = {}
    if os.path.exists(args.sources):
        sources = json.load(io.open(args.sources, encoding="utf-8-sig"))

    total = len(data)
    unchanged = [d for d in data if not d.get("changed")]

    token_rx = re.compile(r"\{\{[^{}]*\}\}|<[^>]*>|=[^=\n]{1,200}=|&[A-Za-z]|\u25b6|\[\[|\]\]")
    punct = set(" \t\r\n-–—.,:;!?()[]{}<>«»\"'|/\\*+%$#@~`^")

    def is_token_only(s):
        rest = token_rx.sub("", s or "")
        return all(c in punct or c.isdigit() for c in rest)

    no_cyr = [d for d in data if not d.get("cyr") and not is_token_only(d["in"])]
    token_only_items = [d for d in data if not d.get("cyr") and is_token_only(d["in"])]
    token_bad = [d for d in data if not d.get("tokensOk")]
    latin = [d for d in data if d.get("latin")]

    lines = []
    lines.append(f"total={total}")
    lines.append(f"changed={total - len(unchanged)}  unchanged={len(unchanged)}")
    lines.append(f"cyrillic={total - len(no_cyr) - len(token_only_items)}  no_cyrillic={len(no_cyr)}  token_only={len(token_only_items)}")
    lines.append(f"token_mismatch={len(token_bad)}  with_latin={len(latin)}")
    lines.append("")

    # группировка непереведённого по файлам-источникам
    groups = defaultdict(list)
    for d in no_cyr:
        srcs = sources.get(d["in"]) or ["(unknown)"]
        groups[srcs[0]].append(d)
    lines.append("===== NO CYRILLIC BY SOURCE =====")
    for src, items in sorted(groups.items(), key=lambda kv: -len(kv[1])):
        lines.append(f"{len(items):5}  {src}")
    lines.append("")

    def dump(title, items, fmt):
        lines.append(f"===== {title} ({len(items)}) =====")
        for d in items[: args.top]:
            lines.append(fmt(d))
        if len(items) > args.top:
            lines.append(f"... and {len(items) - args.top} more")
        lines.append("")

    dump("NO CYRILLIC (не переведено)", no_cyr,
         lambda d: "IN : " + d["in"].replace("\n", "\\n")[:220] + "\nOUT: " + d["out"].replace("\n", "\\n")[:220] + "\n")
    dump("TOKEN MISMATCH (сломана разметка)", token_bad,
         lambda d: "IN : " + d["in"].replace("\n", "\\n")[:220] + "\nOUT: " + d["out"].replace("\n", "\\n")[:220] + "\n")
    dump("WITH LATIN (остались англ. слова)", latin,
         lambda d: "IN : " + d["in"].replace("\n", "\\n")[:180] + "\nOUT: " + d["out"].replace("\n", "\\n")[:180]
                   + "\nLAT: " + ", ".join(d["latin"][:12]) + "\n")

    cnt = Counter()
    for d in latin:
        for w in d.get("latin", []):
            cnt[w.lower()] += 1
    lines.append("===== TOP LATIN WORDS =====")
    for w, c in cnt.most_common(60):
        lines.append(f"{c:5}  {w}")

    io.open(args.txt, "w", encoding="utf-8", newline="\n").write("\n".join(lines))
    print("\n".join(lines[:10]))
    print("report:", args.txt)

    # батчи для переводчиков
    if args.batches:
        os.makedirs(args.batches, exist_ok=True)
        for src, items in groups.items():
            safe = re.sub(r"[^A-Za-z0-9_.-]+", "_", src)[:60]
            dst = os.path.join(args.batches, safe + ".json")
            io.open(dst, "w", encoding="utf-8", newline="\n").write(
                json.dumps([d["in"] for d in items], ensure_ascii=False, indent=0))
        print("batches:", args.batches)


if __name__ == "__main__":
    sys.exit(main())
