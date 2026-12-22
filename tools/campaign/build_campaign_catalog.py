"""Generate the embedded campaign catalog from a local Bundles2 extraction."""
import argparse
import json
import re
import struct
from pathlib import Path


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def monster_names(source):
    schema = read_json(source / "schema.json")
    table = next(t for t in schema["tables"] if t["name"] == "MonsterVarieties" and t["validFor"] & 2)
    widths = {"bool": 1, "string": 8, "i16": 2, "u16": 2, "i32": 4, "u32": 4,
              "f32": 4, "enumrow": 4, "row": 8, "foreignrow": 16}
    offset = 0
    for column in table["columns"]:
        if column["name"] == "Name":
            break
        offset += 16 if column["array"] else widths[column["type"]] * (2 if column["interval"] else 1)
    data = (source / "MonsterVarieties.datc64").read_bytes()
    count = struct.unpack_from("<I", data)[0]
    boundary = data.find(b"\xbb" * 8, 4)
    while boundary >= 0 and (boundary - 4) % count:
        boundary = data.find(b"\xbb" * 8, boundary + 1)
    if boundary < 0 or offset + 8 > (boundary - 4) // count:
        raise ValueError("MonsterVarieties layout could not be validated")
    stride = (boundary - 4) // count
    variable = data[boundary:]
    names = []
    for index in range(count):
        start = struct.unpack_from("<I", data, 4 + index * stride + offset)[0]
        end = start
        while end + 2 <= len(variable) and variable[end:end + 2] != b"\0\0":
            end += 2
        if start >= len(variable) or end + 2 > len(variable):
            raise ValueError(f"Invalid monster name pointer in row {index}")
        names.append(variable[start:end].decode("utf-16le"))
    return names


def build(source, build_id):
    tables = source / "tables" / "English"
    world = read_json(tables / "WorldAreas.json")
    icons = read_json(tables / "MinimapIcons.json")
    topologies = read_json(tables / "Topologies.json")
    names = monster_names(source)
    by_code = {row["Id"].casefold(): row for row in world if 1 <= row["Act"] <= 6}
    areas = {}
    for row in by_code.values():
        areas[row["Id"]] = dict(Name=row["Name"], Act=row["Act"], Level=row["AreaLevel"],
                                Waypoint=row["HasWaypoint"], Town=row["IsTown"], Icons={},
                                Entities={}, Rooms={}, Tiles={}, Topologies=[topologies[i]["DGRFile"] for i in row["Topologies"]])
    keys = sorted(areas, key=len, reverse=True)
    ids = {i["Id"].casefold(): i["Id"] for i in icons}
    icon_rows = {i["Id"]: i for i in icons}
    # Cross-reference the former curated terrain labels with the actual local icon objects.
    # Multiple cellar IDs intentionally share an alias; their room bounds distinguish them.
    legacy_labels = {
        "G5_1_CannoneerActive": ["Rare cannoneer"],
        "G5_1_FaustusBoatActive": ["Faustus's Boat"],
        "G5_2_NunActive": ["Nun encounter"],
        "G5_2_Cellar1Active": ["Cellar", "Basement"],
        "G5_2_Cellar2Active": ["Cellar", "Basement"],
        "G5_2_Cellar3Active": ["Cellar", "Basement"],
        "G5_3_1_CockroachManActive": ["Cockroach den"],
        "G5_3_1_WaterwheelActive": ["Waterwheel"],
        "G5_5_SculptorActive": ["Sculptor"],
        "G5_8_1_GroundskeeperActive": ["Caretaker", "Groundskeeper"],
        "G5_8_2_ParasiteActive": ["Blighted nest"],
        "G5_9_GreenhouseActive": ["Greenhouse"],
        "G5_9_ChessBoardActive": ["Chess puzzle"],
        "G5_11_MapDeviceActive": ["Map device chest", "Map Device"],
        "G5_12_PrisonerActive": ["Prison"],
        "G5_12_SpiderAmbushActive": ["Spider ambush"],
        "G6_2_AmbushActive": ["Underground ambush"],
        "G6_2_WaterPriestessActive": ["Waterfall room"],
    }

    def area_for_icon(icon):
        return next((area for area in keys if icon.casefold().startswith(area.casefold() + "_")), None)

    def area_for_path(path):
        match = re.search(r"/act([1-6])/([1-6]_[^/]+)/", path, re.I)
        if match:
            row = by_code.get(("G" + match[2]).casefold())
            return row["Id"] if row else None
        return None

    def ensure_objective(area, ident, name=None):
        row = icon_rows.get(ident, {})
        label = name or row.get("Name", "")
        if not label or label.startswith("[DNT"):
            return None
        previous = areas[area]["Icons"].get(ident)
        if previous:
            return ident
        base = re.sub(r"Active$", "", ident, flags=re.I)
        inactive = ids.get((base + "Inactive").casefold()) if ident.lower().endswith("active") and not ident.lower().endswith("inactive") else None
        row_area = by_code[area.casefold()]
        bosses = list(dict.fromkeys(names[i] for i in row_area["Bosses_MonsterVarietiesKeys"] if i is not None and i < len(names)))
        if re.search(r"_boss(?:active)?$", ident, re.I) or ident == "MissionBoss":
            kind = "Boss"
            if len(bosses) == 1:
                label = bosses[0]
            if area == "G6_5":
                label += " (+2 Weapon Set Passive Skill Points)"
        elif label in {v["Name"] for v in areas.values()}:
            kind = "Transition"
        elif re.search(r"chest|stash|tithing|reliquary|essence|currency|gemcutting|felicitous toll|hopeful toll|auspicious toll", label, re.I):
            kind = "Reward"
        else:
            kind = "Mechanic"
        if area == "G5_8_1" and ident == "G4_5_2_SealedVampireActive":
            label = "Sanguar Tomb"
        definition = dict(Label=label, Kind=kind, InactiveId=inactive)
        if ident in legacy_labels:
            definition["Aliases"] = legacy_labels[ident]
        areas[area]["Icons"][ident] = definition
        return ident

    for icon in icons:
        area = area_for_icon(icon["Id"])
        if area and not icon["Id"].lower().endswith("inactive"):
            ensure_objective(area, icon["Id"])
    for path, icon in read_json(source / "poi-objects.json").items():
        area = area_for_path(path + "/") or area_for_icon(icon["Id"])
        if area and (ident := ensure_objective(area, icon["Id"])):
            areas[area]["Entities"][path] = ident
    for room in read_json(source / "poi-rooms.json"):
        path = room["path"]
        area = area_for_path(path)
        if not area or "/overlays/" in path:
            continue
        objectives = list(dict.fromkeys(obj["icon"] for obj in room["objects"]))
        # Large rooms can contain multiple independent icons. Use the boss placement when
        # it is the sole major objective; the remaining entities retain their own live labels.
        if len(objectives) > 1:
            bosses = [i for i in objectives if re.search(r"_bossactive$", i, re.I)]
            if len(bosses) != 1:
                continue
            objectives = bosses
        if objectives and (ident := ensure_objective(area, objectives[0])):
            areas[area]["Rooms"][path] = ident
    asset_paths = set(read_json(source / "later-assets.json"))
    for tile in read_json(source / "poi-placements.json"):
        path = tile["path"][:-4] + ".tdt"
        if path not in asset_paths:
            continue
        for obj in tile["objects"]:
            area = area_for_icon(obj["icon"])
            if area and obj["coord"] and (ident := ensure_objective(area, obj["icon"])):
                x, y = (int(v // 23) for v in obj["coord"])
                if 0 <= x <= 255 and 0 <= y <= 255:
                    areas[area]["Tiles"][f"{path}x:{x}-y:{y}"] = ident
    # Conquerors missions are distinct internal world-area IDs. Their area topology identifies
    # the exact battlefield room directory; the mission boss is from WorldAreas/MonsterVarieties.
    mission_rooms = {"Conquerors_Docks": "arena_01.arm", "Conquerors_QuarryCamp": "boss.arm",
                     "Conquerors_Temples": "boss_01.arm", "Conquerors_Lighthouse": "lighthouse_01.arm",
                     "Conquerors_Lighthouse2": "lighthouse_01.arm", "Conquerors_EstateSiege": "arena_01.arm"}
    for area, file in mission_rooms.items():
        if area not in areas or not areas[area]["Topologies"]:
            continue
        roots = {path.lower().split("/graphs/")[0] for path in areas[area]["Topologies"]}
        for root in roots:
            path = f"{root}/rooms/unique/{file}"
            if path not in asset_paths:
                continue
            label = areas[area]["Name"] + " (Arena)"
            ident = ensure_objective(area, "MissionBoss", label)
            if ident:
                areas[area]["Rooms"][path] = ident
    return {"SteamBuild": build_id, "MinimapIconIds": [row["Id"] for row in icons], "Areas": areas}


def build_sekhemas(source, build_id):
    tables = source / "tables" / "English"
    rooms = read_json(tables / "SanctumRooms.json")
    effects = read_json(tables / "SanctumPersistentEffects.json")
    chests = read_json(tables / "Chests.json")
    return {
        "build": build_id,
        "rooms": [r["Id"] for r in rooms],
        "afflictions": [
            {"id": r["Id"], "name": r["Name"], "description": r["CurseDesc"]}
            for r in effects if r["CurseDesc"] and r["Name"] and r["Name"] != "[UNUSED]"
        ],
        "rewardChests": {
            r["Id"]: r["Name"] for r in chests
            if r["InheritsFrom"] == "Metadata/Chests/MarakethSanctum/MarakethChestBase"
            and r["Id"].startswith("Metadata/Chests/MarakethSanctum/") and r["Name"]
        },
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("--build", required=True)
    parser.add_argument("--out", type=Path, default=Path(__file__).resolve().parents[2] / "src/POE2Radar.Core/Game/CampaignPoiData.json")
    parser.add_argument("--sekhemas-out", type=Path, help="Also generate the embedded trial room and affliction catalog")
    args = parser.parse_args()
    result = build(args.source, args.build)
    args.out.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    if args.sekhemas_out:
        trial = build_sekhemas(args.source, args.build)
        args.sekhemas_out.write_text(json.dumps(trial, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(f"Sekhemas: {len(trial['rooms'])} rooms, {len(trial['afflictions'])} afflictions, {len(trial['rewardChests'])} reward chests")
    for act in range(1, 7):
        rows = [a for a in result["Areas"].values() if a["Act"] == act]
        print(f"Act {act}: {len(rows)} areas, " + ", ".join(f"{sum(len(a[k]) for a in rows)} {k.lower()}" for k in ("Icons", "Entities", "Rooms", "Tiles")))
