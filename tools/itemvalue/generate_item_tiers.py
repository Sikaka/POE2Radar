"""Generate src/POE2Radar.Core/Game/poe2_item_tiers.json from the RePoE PoE2 export.

The table lets the overlay rank a rolled item mod against the other tiers of the same mod type that
can roll on the same base (T1 = best). Re-run after a content patch:

    python tools/itemvalue/generate_item_tiers.py mods.min.json base_items.min.json

Inputs: https://repoe-fork.github.io/poe2/mods.min.json and .../base_items.min.json.

Output shape:
    {
      "bases": { "<base metadata path>": [["tag", ...], top] },      # top: 1 = best base of its kind
      "mods":  { "<mod id>": ["<type>", <required level>, [["tag", weight], ...]] }
    }
Only naturally rollable prefixes/suffixes are kept (domain "item", at least one positive spawn
weight). Spawn weights keep their order and zero weights: the first tag the base has decides.
"""
import json
import os
import sys

OUT = os.path.join(os.path.dirname(__file__), "..", "..", "src", "POE2Radar.Core", "Game", "poe2_item_tiers.json")


def main(mods_path: str, bases_path: str) -> None:
    with open(mods_path, encoding="utf-8") as f:
        mods = json.load(f)
    with open(bases_path, encoding="utf-8") as f:
        bases = json.load(f)

    out_bases = {
        path: [b["tags"], 0]
        for path, b in bases.items()
        if b.get("domain") == "item" and b.get("tags")
    }

    # "Top" bases: the highest drop level of each armour class + defence type (Drakeskin Boots, …), and
    # weapons within 2 drop levels of their class's best. Jewellery/belts/quivers are valued by implicit,
    # not drop level, so they never count as top. Used for the unidentified-rare ground flag.
    defence = {"str_armour", "dex_armour", "int_armour", "str_dex_armour", "str_int_armour",
               "dex_int_armour", "str_dex_int_armour"}
    groups = {}
    for path, b in bases.items():
        tags = set(b.get("tags") or [])
        if path not in out_bases or b.get("release_state") != "released":
            continue
        if "armour" in tags and tags & defence:
            slack = 0
        elif "weapon" in tags:
            slack = 2
        else:
            continue
        key = (b["item_class"], tuple(sorted(tags & defence)))
        groups.setdefault(key, []).append((path, b.get("drop_level", 0), slack))
    for members in groups.values():
        best = max(level for _, level, _ in members)
        for path, level, slack in members:
            if level >= best - slack:
                out_bases[path][1] = 1

    out_mods = {}
    for mod_id, m in mods.items():
        if m.get("domain") != "item" or m.get("generation_type") not in ("prefix", "suffix"):
            continue
        weights = [[w["tag"], w["weight"]] for w in m.get("spawn_weights", [])]
        if not any(w for _, w in weights):
            continue
        out_mods[mod_id] = [m["type"], m.get("required_level", 0), weights]

    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        json.dump({"bases": out_bases, "mods": out_mods}, f, ensure_ascii=False, separators=(",", ":"))
    tops = sum(1 for _, top in out_bases.values() if top)
    print(f"{len(out_bases)} bases ({tops} top), {len(out_mods)} mods -> {os.path.normpath(OUT)}")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2])
