#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Собирает корпус строк для оффлайн-прогона через движок мода.

Кладёт в папку мода:
  selftest_input.json   — массив строк для перевода;
  selftest_sources.json — {строка: [файлы-источники]}.

После запуска игры рядом появляется selftest_output.json
(см. TranslationSelfTest в RussianLocalization.cs).

Источники:
  * Base/ExampleLanguage/*.xml  — официальный localizable-корпус 2.0.213;
  * DLC/**/*.xml                — контент DLC (Diaspora и др.);
  * Base/**/*.xml (опционально) — текстовые атрибуты blueprint'ов.

Запуск:
  python build_input.py [--with-base] [--limit N]
"""
import argparse
import io
import json
import os
import re
import sys
import xml.etree.ElementTree as ET

GAME = r"D:\steam\steamapps\common\Caves of Qud\CoQ_Data\StreamingAssets"
MOD = r"C:\Users\Lecoo\AppData\LocalLow\Freehold Games\CavesOfQud\Mods\RussianLocalization"

TEXT_ATTRS = {
    "title", "displayname", "name", "description", "shortdescription",
    "longdescription", "text", "caption", "label", "short", "long",
    "message", "help", "gospel", "hagiograph", "accomplishment",
}

word_re = re.compile(r"[A-Za-z]{2,}")


def human(s):
    s = (s or "").strip()
    if len(s) < 2 or not word_re.search(s):
        return False
    if s.startswith(("&", "{{", "<", "=", "#", "%")):
        return False
    if " " not in s and re.match(r"^[A-Za-z0-9_.:/\\-]+$", s):
        return False
    return True


def collect(path, out, seen, sources, rel):
    try:
        tree = ET.parse(path)
    except Exception:
        return
    for el in tree.iter():
        values = []
        if el.text:
            values.append(el.text)
        for k, v in el.attrib.items():
            if k.lower() in TEXT_ATTRS:
                values.append(v)
        for v in values:
            s = (v or "").strip()
            if human(s):
                if s not in seen:
                    seen.add(s)
                    out.append(s)
                    sources.setdefault(s, [])
                lst = sources[s]
                if rel not in lst and len(lst) < 4:
                    lst.append(rel)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--with-base", action="store_true", help="включить Base/ObjectBlueprints и прочее")
    ap.add_argument("--limit", type=int, default=0)
    args = ap.parse_args()

    out, seen, sources = [], set(), {}

    ex = os.path.join(GAME, "Base", "ExampleLanguage")
    if os.path.isdir(ex):
        for fn in sorted(os.listdir(ex)):
            if fn.lower().endswith(".xml") and not fn.lower().startswith("naming"):
                collect(os.path.join(ex, fn), out, seen, sources, "ExampleLanguage/" + fn)

    dlc = os.path.join(GAME, "DLC")
    if os.path.isdir(dlc):
        for root, _, files in os.walk(dlc):
            for fn in sorted(files):
                if fn.lower().endswith(".xml"):
                    p = os.path.join(root, fn)
                    rel = os.path.relpath(p, dlc).replace("\\", "/")
                    collect(p, out, seen, sources, "DLC/" + rel)

    if args.with_base:
        base = os.path.join(GAME, "Base")
        for root, _, files in os.walk(base):
            if os.path.basename(root).lower() == "examplelanguage":
                continue
            for fn in sorted(files):
                if fn.lower().endswith(".xml"):
                    p = os.path.join(root, fn)
                    rel = os.path.relpath(p, base).replace("\\", "/")
                    collect(p, out, seen, sources, "Base/" + rel)

    if args.limit:
        out = out[: args.limit]

    dst = os.path.join(MOD, "selftest_input.json")
    io.open(dst, "w", encoding="utf-8", newline="\n").write(
        json.dumps(out, ensure_ascii=False, indent=0))

    dst2 = os.path.join(MOD, "selftest_sources.json")
    io.open(dst2, "w", encoding="utf-8", newline="\n").write(
        json.dumps(sources, ensure_ascii=False, indent=0))

    print("strings:", len(out))
    print("written:", dst)
    print("sources:", dst2)


if __name__ == "__main__":
    sys.exit(main())
