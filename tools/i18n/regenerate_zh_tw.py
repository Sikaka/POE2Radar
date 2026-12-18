#!/usr/bin/env python3
"""Regenerate the Traditional Chinese (zh-TW) game-name tables from the official PoE2 client data.

Source of truth: the game's own .datc64 tables in their "Traditional Chinese" language variant, pulled
straight from GGG's patch CDN (patch-poe2.poecdn.com) by the `pathofexile-dat` exporter (SnosMe /
poe-tool-dev; needs Node.js + npx). Nothing here is hand-translated except the curated-landmark
phrases in `landmarks_manual.zh-TW.json` (community labels that have no in-game equivalent).

Outputs (embedded into POE2Radar.Core, see POE2Radar.Core.csproj):
  src/POE2Radar.Core/Game/i18n/zh-TW/entities.json  lowercase metadata path -> zh name
                                                        (same keys as Game/entity_names.json)
  src/POE2Radar.Core/Game/i18n/zh-TW/areas.json   WorldAreas code -> zh name (all areas, incl.
                                                        atlas maps)
  src/POE2Radar.Core/Game/i18n/zh-TW/items_to_en.json    zh item/unique name -> English name (REVERSE map:
                                                        lets the poe.ninja price lookup work when the
                                                        client itself runs in Traditional Chinese)
  src/POE2Radar.Core/Game/i18n/zh-TW/landmark_labels.json     English curated-landmark label -> zh label
  src/POE2Radar.Core/Game/i18n/zh-TW/client_strings.json       English game UI string -> zh (the few client
                                                        strings the reader matches on, e.g. ritual shop)

Usage (run after a patch, from the repo root):
  python tools/i18n/regenerate_zh_tw.py                 # asks the patch server for the live version
  python tools/i18n/regenerate_zh_tw.py --patch 1.0.0.2.8
  python tools/i18n/regenerate_zh_tw.py --export-dir C:/tmp/poe2dat --skip-download   # reuse an export
Prints the entity names / landmark labels it could not translate (they fall back to English).
"""
from __future__ import annotations

import argparse
import collections
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
GAME = os.path.join(REPO, "src", "POE2Radar.Core", "Game")
OUT = os.path.join(GAME, "i18n", "zh-TW")
EXPORTER = "pathofexile-dat@16.1.1"
ZH = "Traditional Chinese"

TABLES = [
    {"name": "WorldAreas", "columns": ["Id", "Name"]},
    {"name": "MonsterVarieties", "columns": ["Id", "Name"]},
    {"name": "NPCs", "columns": ["Id", "Name", "ShortName"]},
    {"name": "Chests", "columns": ["Id", "Name"]},
    {"name": "Characters", "columns": ["Id", "Name"]},
    {"name": "BaseItemTypes", "columns": ["Id", "Name"]},
    {"name": "ClientStrings", "columns": ["Id", "Text"]},
    {"name": "Words", "columns": ["Wordlist", "Text", "Text2"]},
]

# Client strings the overlay matches against UI text read from memory (ClientStrings Id -> purpose).
UI_STRING_IDS = ["RitualRewardWindowRemainingEncounters", "TributeButtonText"]


def live_patch_version() -> str:
    """Ask the PoE2 patch server for the current CDN version (same handshake the launcher uses)."""
    with socket.create_connection(("patch.pathofexile2.com", 13060), timeout=15) as s:
        s.sendall(bytes([1, 7]))
        data = s.recv(4096)
    for off in range(8):
        m = re.search(r"https?://[\x21-\x7e]+?/([0-9.]+)/", data[off:].decode("utf-16-le", errors="replace"))
        if m:
            return m.group(1)
    raise RuntimeError("could not parse the patch server reply; pass --patch explicitly")


def export(patch: str, out_dir: str) -> None:
    os.makedirs(out_dir, exist_ok=True)
    cfg = {"patch": patch, "files": [], "translations": ["English", ZH], "tables": TABLES}
    with open(os.path.join(out_dir, "config.json"), "w", encoding="utf-8") as f:
        json.dump(cfg, f, indent=1)
    npx = shutil.which("npx") or shutil.which("npx.cmd")
    if not npx:
        sys.exit("npx (Node.js) is required to download the game tables")
    print(f"Exporting PoE2 {patch} tables (English + {ZH}) into {out_dir} ...")
    subprocess.run([npx, "--yes", EXPORTER], cwd=out_dir, check=True)


def load_pair(export_dir: str, table: str):
    def rd(lang):
        with open(os.path.join(export_dir, "tables", lang, f"{table}.json"), encoding="utf-8") as f:
            return json.load(f)
    en, zh = rd("English"), rd(ZH)
    if len(en) != len(zh):
        raise RuntimeError(f"{table}: row count mismatch ({len(en)} vs {len(zh)})")
    return list(zip(en, zh))


def clean(s: str | None) -> str:
    return s.strip() if isinstance(s, str) else ""


DNT = re.compile(r"^\[DNT[^\]]*\]\s*")
QUEST = re.compile(r"^<questitem>\{(.*)\}$")


def strip_markup(s: str) -> str:
    return QUEST.sub(r"\1", DNT.sub("", s)).strip()


def write(name: str, data: dict) -> None:
    os.makedirs(OUT, exist_ok=True)
    path = os.path.join(OUT, name)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(dict(sorted(data.items())), f, ensure_ascii=False, indent=0, separators=(",", ":"))
        f.write("\n")
    print(f"  wrote {os.path.relpath(path, REPO)} ({len(data)} entries)")


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--patch", help="CDN patch version (default: ask the patch server)")
    ap.add_argument("--export-dir", help="where the raw table export goes (default: a temp dir)")
    ap.add_argument("--skip-download", action="store_true", help="reuse an existing --export-dir")
    a = ap.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")

    export_dir = a.export_dir or os.path.join(tempfile.gettempdir(), "poe2radar-dat-export")
    if not a.skip_download:
        export(a.patch or live_patch_version(), export_dir)

    # ── name lookups: by metadata id (exact) and by English name (fallback) ───────────────────────
    by_id: dict[str, tuple[str, str]] = {}                      # lower id -> (en, zh)
    by_name: dict[str, collections.Counter] = collections.defaultdict(collections.Counter)

    def add_name(en: str, zh: str) -> None:
        en, zh = clean(en), clean(zh)
        if en and zh:
            by_name[en][zh] += 1

    for table in ("MonsterVarieties", "NPCs", "Chests", "Characters"):
        for e, z in load_pair(export_dir, table):
            by_id[clean(e["Id"]).lower()] = (clean(e["Name"]), clean(z["Name"]))
            add_name(e["Name"], z["Name"])
            if table == "NPCs":
                add_name(e.get("ShortName"), z.get("ShortName"))
    areas = load_pair(export_dir, "WorldAreas")
    for e, z in areas:
        add_name(e["Name"], z["Name"])
    items = load_pair(export_dir, "BaseItemTypes")
    words = load_pair(export_dir, "Words")
    for e, z in items:
        add_name(e["Name"], z["Name"])
    for e, z in words:                                          # unique names only: other word lists
        if e.get("Wordlist") in (6, "6", "UniqueItem"):         # are affix fragments ("of the ...")
            add_name(e["Text2"] or e["Text"], z["Text2"] or z["Text"])
    client = load_pair(export_dir, "ClientStrings")
    for e, z in client:
        add_name(e["Text"], z["Text"])

    def zh_of(en: str) -> str | None:
        c = by_name.get(strip_markup(en))
        return c.most_common(1)[0][0] if c else None

    # ── entity names (keys mirror Game/entity_names.json) ─────────────────────────────────────────
    with open(os.path.join(GAME, "entity_names.json"), encoding="utf-8-sig") as f:
        ent_en: dict[str, str] = json.load(f)
    ent_zh, ent_miss = {}, []
    for key, en in ent_en.items():
        row = by_id.get(key.lower())
        zh = row[1] if row and row[1] and (row[0] == en or zh_of(en) is None) else zh_of(en)
        if zh and zh != en:
            ent_zh[key] = strip_markup(zh)
        elif not zh:
            ent_miss.append(en)
    write("entities.json", ent_zh)

    # ── world areas: every WorldAreas row, plus legacy codes in world_areas.json matched by name ──
    wa_zh = {clean(e["Id"]): clean(z["Name"]) for e, z in areas if clean(z["Name"])}
    with open(os.path.join(GAME, "world_areas.json"), encoding="utf-8-sig") as f:
        for code, v in json.load(f).items():
            if code not in wa_zh and (zh := zh_of(v.get("name", ""))):
                wa_zh[code] = zh
    write("areas.json", wa_zh)

    # ── item names, REVERSED (zh -> en) for price lookups on a zh client ─────────────────────────
    rev: dict[str, collections.Counter] = collections.defaultdict(collections.Counter)
    for e, z in items:
        en, zh = clean(e["Name"]), clean(z["Name"])
        if en and zh and en != zh and not en.startswith("[") and not zh.startswith("["):
            rev[zh][en] += 1
    for e, z in words:
        if e.get("Wordlist") not in (6, "6", "UniqueItem"):      # 6 = unique item names
            continue
        en, zh = clean(e["Text2"] or e["Text"]), clean(z["Text2"] or z["Text"])
        if en and zh and en != zh and not en.startswith("[") and not zh.startswith("["):
            rev[zh][en] += 1
    item_rev = {zh: c.most_common(1)[0][0] for zh, c in rev.items() if len(c) == 1}
    write("items_to_en.json", item_rev)

    # ── game UI strings the reader matches on ─────────────────────────────────────────────────────
    ui = {}
    for e, z in client:
        if e["Id"] in UI_STRING_IDS and clean(z["Text"]):
            ui[clean(e["Text"])] = clean(z["Text"])
    write("client_strings.json", ui)

    # ── curated landmarks: official names for the head, hand phrases for the rest ────────────────
    with open(os.path.join(HERE, "landmarks_manual.zh-TW.json"), encoding="utf-8") as f:
        manual: dict[str, str] = {k: v for k, v in json.load(f).items() if not k.startswith("//")}
    with open(os.path.join(GAME, "CustomLandmarks.json"), encoding="utf-8-sig") as f:
        labels = sorted({v.strip() for area in json.load(f).values() for v in area.values() if v.strip()})

    def tr_part(s: str) -> str | None:
        s = s.strip()
        if not s:
            return ""
        if s in manual:
            return manual[s]
        if (z := zh_of(s)) is not None:
            return z
        if s.lower().startswith("the ") and (z := zh_of(s[4:])) is not None:
            return z
        return None

    def tr_label(lbl: str) -> str | None:
        if (z := tr_part(lbl)) is not None:
            return z
        m = re.match(r"^(.*?)\s*\((.*)\)\s*$", lbl)                # "Head (Suffix)"
        if m and (h := tr_part(m.group(1))) is not None and (t := tr_part(m.group(2))) is not None:
            return f"{h}（{t}）"
        for sep in (" - ", " / ", ", "):                            # "Head - Suffix"
            if sep in lbl:
                parts = [tr_part(p) for p in lbl.split(sep)]
                if all(p is not None for p in parts):
                    return (" - " if sep == " - " else "／" if sep == " / " else "，").join(parts)  # type: ignore[arg-type]
        m = re.match(r"^To (.+)$", lbl)
        if m and (h := tr_part(m.group(1))) is not None:
            return f"前往{h}"
        return None

    lm_zh, lm_miss = {}, []
    for lbl in labels:
        z = tr_label(lbl)
        if z:
            lm_zh[lbl] = z
        else:
            lm_miss.append(lbl)
    write("landmark_labels.json", lm_zh)

    if ent_miss:
        print(f"\n{len(ent_miss)} entity names have no official zh-TW text (shown in English):")
        print("  " + "; ".join(sorted(set(ent_miss))))
    if lm_miss:
        print(f"\n{len(lm_miss)} landmark labels untranslated — add them to landmarks_manual.zh-TW.json:")
        for l in lm_miss:
            print(f"  {l!r}")


if __name__ == "__main__":
    main()
