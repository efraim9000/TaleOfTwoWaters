#!/usr/bin/env python3
"""Export Below Zero's entity loot distribution and world entity infos for the plugin's BzLoot module.

Both games store the two tables the same way (verified in decomp/sn and decomp/bz; the classes are identical):
  * Loot: ``LootDistributionData.Load("Balance/EntityDistributions")`` reads a JSON TextAsset from Resources
    (``resources.assets``), parsed by LitJson into ``Dictionary<string classId, SrcData{prefabPath, distribution:
    [BiomeData{biome (BiomeType as int), count, probability}]}>``. ``//`` comment lines name each biome.
  * World entity infos: ``UWE.WorldEntityDatabase`` loads ``Resources/WorldEntities/WorldEntityData`` (MonoBehaviour of
    the ScriptableObject ``UWE.WorldEntityData``): ``WorldEntityInfo[] infos`` = string classId, i32 techType,
    i32 slotType, bool prefabZUp (padded to 4), i32 cellLevel, Vector3 localScale.

Enums differ between the games, so this tool writes them by NAME, with BZ's value next to them. Names and values come
from each game's own Assembly-CSharp.dll (tools/dotnet_types.py enum_values), not from a decompile:
  * BiomeType: SN's 495 names all exist in BZ with the same value; BZ adds 262 names whose values SN does not define.
    EntitySlotData.biomeType is read as a raw int (ProtobufSerializerPrecompiled), so a BZ slot in SN carries BZ's
    value; the plugin keys BZ-only biomes by that raw value. Each biome records its SN value (or null).
  * TechType: written as BZ's name; the plugin resolves it against SN's enum by name and uses TechType.None when SN
    has no such name. ``snTechType`` here is that resolution, for reference.
  * EntitySlot.Type and LargeWorldEntity.CellLevel are identical in both games and stay ints.

Output (never tracked; game data): <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_loot/bz_loot.json and a copy in
reports/bz_loot/. Read-only on both installs. Python stdlib only.

usage:
  python tools/extract_bz_loot.py --sn "<Subnautica dir>" --bz "<SubnauticaZero dir>" [--out <file>] [--report <file>]
"""
from __future__ import annotations

import argparse
import json
import sys
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from decode_bz_catalog import read_prefabs_db  # noqa: E402
from dotnet_types import enum_values  # noqa: E402
from t2w_common import die, find_data_dir, is_inside  # noqa: E402
from unity_assets import AssetDir, CLASS_MONOBEHAVIOUR, read_monobehaviour_header, read_monoscript  # noqa: E402

CLASS_TEXTASSET = 49
LOOT_NAME = "EntityDistributions"
PLUGIN_REL = Path("BepInEx/plugins/TaleOfTwoWaters")
SLOT_TYPES = ["Small", "Medium", "Large", "Tall", "Creature"]
CELL_LEVELS = {0: "Near", 1: "Medium", 2: "Far", 3: "VeryFar", 10: "Batch", 100: "Global"}


def read_text_asset(res, name: str) -> str:
    hits = []
    for o in res.of_class(CLASS_TEXTASSET):
        r = res.reader(o)
        if r.string() != name:
            continue
        r.align()
        hits.append(r.bytes_(r.i32()))
    if len(hits) != 1:
        die(f"expected one TextAsset '{name}', found {len(hits)}")
    return hits[0].decode("utf-8-sig")


def parse_loot(text: str) -> tuple[dict, dict[int, str]]:
    """LitJson accepts // comment lines; strip them for Python. Also returns the comment biome label per value."""
    lines = text.splitlines()
    labels: dict[int, str] = {}
    pending = None
    for l in lines:
        s = l.strip()
        if s.startswith("//"):
            pending = s[2:].strip()
        elif s.startswith('"biome"') and pending is not None:
            v = int(s.split(":", 1)[1].strip().rstrip(","))
            labels.setdefault(v, pending)
            pending = None
    data = json.loads("\n".join(l for l in lines if not l.lstrip().startswith("//")))
    return data, labels


def read_world_entity_infos(ad: AssetDir, res) -> list[dict]:
    infos = None
    for o in res.of_class(CLASS_MONOBEHAVIOUR):
        head, r = read_monobehaviour_header(res, o)
        if head["name"] != "WorldEntityData":
            continue
        script = AssetDir.resolve(ad, res, head["script"])
        if not script or read_monoscript(*script)["class"] != "WorldEntityData":
            continue
        if infos is not None:
            die("more than one WorldEntityData")
        infos = []
        for _ in range(r.count()):
            cid = r.string()
            tech, slot = r.i32(), r.i32()
            zup = r.u8() != 0
            r.align()
            level = r.i32()
            scale = [r.f32(), r.f32(), r.f32()]
            infos.append({"classId": cid, "techTypeValue": tech, "slotType": slot, "prefabZUp": zup,
                          "cellLevel": level, "localScale": scale})
        if r.p != r.end:
            die(f"WorldEntityData: {r.end - r.p} unread bytes (layout mismatch)")
    if infos is None:
        die("WorldEntityData not found")
    bad = [i for i in infos if i["slotType"] not in range(len(SLOT_TYPES)) or i["cellLevel"] not in CELL_LEVELS]
    if bad:
        die(f"WorldEntityData: {len(bad)} implausible entries, e.g. {bad[0]}")
    return infos


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install root")
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install root")
    ap.add_argument("--out", type=Path, help="default: <SN>/" + str(PLUGIN_REL / "data/bz_loot/bz_loot.json"))
    ap.add_argument("--report", type=Path, default=Path("reports/bz_loot/bz_loot.json"),
                    help="copy for offline inspection (git-ignored reports/)")
    a = ap.parse_args()

    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    out = a.out or (a.sn / PLUGIN_REL / "data" / "bz_loot" / "bz_loot.json")
    for p in filter(None, (out, a.report)):
        for root in (a.sn, a.bz):
            if is_inside(p, root) and not is_inside(p, a.sn / PLUGIN_REL):
                die(f"refusing to write into a game install outside {a.sn / PLUGIN_REL}: {p}")

    # Enums from each game's own assembly.
    sn_biome = enum_values(sn_data / "Managed" / "Assembly-CSharp.dll", "BiomeType")
    bz_biome = enum_values(bz_data / "Managed" / "Assembly-CSharp.dll", "BiomeType")
    sn_tech = enum_values(sn_data / "Managed" / "Assembly-CSharp.dll", "TechType")
    bz_tech = enum_values(bz_data / "Managed" / "Assembly-CSharp.dll", "TechType")
    bz_biome_by_val = {}
    for n, v in bz_biome.items():
        bz_biome_by_val.setdefault(v, n)
    bz_tech_by_val = {}
    for n, v in bz_tech.items():
        bz_tech_by_val.setdefault(v, n)
    sn_biome_vals = {}
    for n, v in sn_biome.items():
        sn_biome_vals.setdefault(v, n)
    sn_tech_vals = set(sn_tech.values())

    bz_ad = AssetDir(bz_data)
    bz_res = bz_ad.open("resources.assets")
    sn_ad = AssetDir(sn_data)
    sn_res = sn_ad.open("resources.assets")
    if bz_res is None or sn_res is None:
        die("resources.assets not readable")

    bz_loot, labels = parse_loot(read_text_asset(bz_res, LOOT_NAME))
    sn_loot, _ = parse_loot(read_text_asset(sn_res, LOOT_NAME))
    bz_infos = read_world_entity_infos(bz_ad, bz_res)
    sn_infos = read_world_entity_infos(sn_ad, sn_res)
    sn_info_ids = {i["classId"] for i in sn_infos}
    sn_prefabs = read_prefabs_db(sn_data / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db")
    bz_prefabs = read_prefabs_db(bz_data / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db")

    # ---- biomes ----
    bz_used = Counter()
    label_mismatch = []
    for cid, src in bz_loot.items():
        for d in src.get("distribution") or []:
            bz_used[d["biome"]] += 1
    unknown = sorted(v for v in bz_used if v not in bz_biome_by_val)
    if unknown:
        die(f"BZ loot uses biome values not in BZ's BiomeType: {unknown[:10]}")
    for v, lab in labels.items():
        if v in bz_biome_by_val and lab != bz_biome_by_val[v]:
            label_mismatch.append((v, lab, bz_biome_by_val[v]))
    sn_loot_biomes = {d["biome"] for src in sn_loot.values() for d in (src.get("distribution") or [])}
    biomes = {}
    collisions = []
    for v in sorted(bz_used):
        name = bz_biome_by_val[v]
        sn_v = sn_biome.get(name)
        if sn_v is None and v in sn_biome_vals:
            collisions.append((name, v, sn_biome_vals[v]))
        biomes[name] = {"bz": v, "sn": sn_v, "inSnLoot": v in sn_loot_biomes if sn_v is not None else False,
                        "entries": bz_used[v]}
    if collisions:
        die(f"BZ-only biome names whose value SN uses for another name: {collisions[:10]}")

    # ---- loot ----
    loot = []
    for cid, src in bz_loot.items():
        dist = []
        for d in src.get("distribution") or []:
            dist.append({"biome": bz_biome_by_val[d["biome"]], "biomeValue": d["biome"],
                         "count": int(d["count"]), "probability": float(d["probability"])})
        loot.append({"classId": cid, "prefabPath": src.get("prefabPath"), "distribution": dist})

    # ---- world entity infos ----
    wei = []
    tech_missing = Counter()
    for i in bz_infos:
        tname = bz_tech_by_val.get(i["techTypeValue"])
        if tname is None:
            die(f"WorldEntityInfo {i['classId']}: techType {i['techTypeValue']} not in BZ's TechType")
        sn_t = sn_tech.get(tname)
        if sn_t is None and i["classId"] not in sn_info_ids:
            tech_missing[tname] += 1
        wei.append({"classId": i["classId"], "techType": tname, "techTypeValue": i["techTypeValue"],
                    "snTechType": tname if sn_t is not None else "None",
                    "slotType": i["slotType"], "cellLevel": i["cellLevel"], "prefabZUp": i["prefabZUp"],
                    "localScale": i["localScale"]})

    # ---- stats (what the plugin will add; SN wins on conflict) ----
    loot_ids = [e["classId"] for e in loot if e["classId"] != "None"]
    sn_loot_ids = set(sn_loot)
    bz_only_biome_entries = sum(1 for e in loot for d in e["distribution"] if biomes[d["biome"]]["sn"] is None)
    shared_biome_entries = sum(1 for e in loot for d in e["distribution"]
                               if biomes[d["biome"]]["sn"] is not None and biomes[d["biome"]]["inSnLoot"])
    shared_biome_unowned = sum(1 for e in loot for d in e["distribution"]
                               if biomes[d["biome"]]["sn"] is not None and not biomes[d["biome"]]["inSnLoot"])
    wei_ids = {w["classId"] for w in wei}
    stats = {
        "bzLootPrefabs": len(bz_loot),
        "bzLootEntries": sum(len(e["distribution"]) for e in loot),
        "bzLootBiomes": len(biomes),
        "bzLootBiomesBzOnly": sum(1 for b in biomes.values() if b["sn"] is None),
        "bzLootBiomesNamedInSn": sum(1 for b in biomes.values() if b["sn"] is not None),
        "bzLootBiomesAlsoInSnLoot": sum(1 for b in biomes.values() if b["inSnLoot"]),
        "entriesInBzOnlyBiomes": bz_only_biome_entries,
        "entriesInBiomesSnLootOwns(dropped)": shared_biome_entries,
        "entriesInSnNamedBiomesSnLootLacks(added)": shared_biome_unowned,
        "bzLootClassIdsAlsoInSnLoot": len(set(loot_ids) & sn_loot_ids),
        "bzLootClassIdsWithoutAnyWorldEntityInfo": sorted(c for c in loot_ids if c not in wei_ids and c not in sn_info_ids),
        "bzLootClassIdsNotInSnPrefabsDb": sum(1 for c in loot_ids if c not in sn_prefabs),
        "bzLootClassIdsInNeitherPrefabsDb": sorted(c for c in loot_ids if c not in sn_prefabs and c not in bz_prefabs),
        "snLootPrefabs": len(sn_loot),
        "bzWorldEntityInfos": len(bz_infos),
        "snWorldEntityInfos": len(sn_infos),
        "bzWorldEntityInfosMissingInSn": sum(1 for w in wei if w["classId"] not in sn_info_ids),
        "bzOnlyInfosWithTechTypeNotInSn": sum(tech_missing.values()),
        "bzOnlyInfosTechTypeNotInSnDistinct": len(tech_missing),
        "biomeLabelMismatches": label_mismatch[:20],
    }
    doc = {
        "format": 1,
        "notes": "BZ loot + world entity infos for BzLoot. Enums by name; biomeValue = BZ BiomeType value "
                 "(SN keys BZ-only biomes by it). techType = BZ name, resolved by name in SN, else None.",
        "biomes": biomes,
        "loot": loot,
        "worldEntityInfos": wei,
        "stats": stats,
    }
    text = json.dumps(doc, indent=1)
    for p in filter(None, (out, a.report)):
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf-8")
        print(f"wrote {p} ({len(text)} chars)")
    for k, v in stats.items():
        print(f"  {k}: {v if not isinstance(v, list) or len(v) <= 8 else f'{len(v)} e.g. {v[:8]}'}")


if __name__ == "__main__":
    main()
