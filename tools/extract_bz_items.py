#!/usr/bin/env python3
"""Export what the plugin's BzItems / BzPda modules need to make Below Zero items, PDA logs, databank entries and
scanner entries work in Subnautica. Read-only on both installs; output goes to the SN plugin's data folder.

Sources (all checked offline 2026-12-06; see docs/FACTS.md "BZ items, text and PDA in SN"):
  * TechType names/values: each game's Assembly-CSharp.dll (tools/dotnet_types.py enum_values).
  * TechData: TextAsset "TechData" (Balance/TechData) in each game's resources.assets. Same JSON format in both games
    (SN TechData.Deserialize: {"entries": [{"techType": int, ...}]}). Only entries whose techType is a BZ-only value are
    exported; BZ-only EquipmentType values (OldFood 17, HoverbikeModule 18, SeaTruckModule 19) become None (0).
  * EntTechData (Resources "EntTechData", ScriptableObject: entTechMap [{prefabName, techType}]) + BZ prefabs.db:
    BZ-only TechType -> classId, so SN's CraftData can spawn/craft the item.
  * PDADataV2 (PDAData asset "PDADataV2" in BZ's main.unity scene bundle, the one GameDataV2 uses): log,
    encyclopedia, scanner and analysisTech entries. FMODAsset references are resolved to event paths (the plugin
    builds FMODAssets at run time; BzAudio resolves BZ paths). Sprites/Texture2D references are not exported.
  * --icons: a copy of BZ's sprite-atlas bundle (atlases_*.bundle, SpriteAtlas "Items" etc.) with its CAB name
    changed, so it can be loaded next to SN's own atlases bundle (same file name and same CAB name in both games, so
    Unity refuses BZ's copy as shipped). Written to the plugin data folder only (game data, never tracked).
  * Icon map (always; bz_items.json "icons"): sprite names of both games' atlases bundles (SpriteAtlas
    m_PackedSpriteNamesToIndex). BZ's SpriteManager looks sprites up case-insensitively (atlas sprite names are
    mostly lower case, e.g. "thumper" for TechType Thumper), so the map gives, per BZ-only TechType, the BZ "Items"
    sprite name; fragments without an own sprite fall back to their scanner blueprint's sprite (BZ shows "Unknown"
    for those). PDA log entries get "icon" = the BZ sprite name (Log atlas) their PDADataV2 icon points to.

Outputs (never tracked): <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_items/{bz_items.json, bz_pda.json,
bz_atlases.bundle} and a manifest copy in reports/bz_items/. Python stdlib only.

usage:
  python tools/extract_bz_items.py --sn "<Subnautica dir>" --bz "<SubnauticaZero dir>" [--icons] [--dry-run]
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from decode_bz_catalog import read_prefabs_db  # noqa: E402
from dotnet_types import enum_values  # noqa: E402
from extract_bz_loot import read_text_asset  # noqa: E402
from t2w_common import die, find_data_dir, is_inside  # noqa: E402
from unity_assets import AssetDir, CLASS_MONOBEHAVIOUR, read_monobehaviour_header, read_monoscript  # noqa: E402
from unity_assets import Reader  # noqa: E402
from unity_bundle import Bundle, SFile, SFileRW, read_serialized_nodes, write_unityfs  # noqa: E402
from unity_layouts import Layouts, Ref  # noqa: E402

PLUGIN_REL = Path("BepInEx/plugins/TaleOfTwoWaters")
C_MONOBEHAVIOUR, C_MONOSCRIPT = 114, 115
BZ_ONLY_EQUIPMENT = {17, 18, 19}
SN_MAX_LOG_TYPE = 3          # PDALog.EntryType Default, LowPriDefer, NowOrNever, Invalid (same in both games)


def strip_comments(text: str) -> str:
    """TechData is LitJson with // comments on their own lines and after values; strings never contain //."""
    out = []
    for line in text.splitlines():
        i = line.find("//")
        out.append(line if i < 0 else line[:i])
    return "\n".join(out)


def read_ent_tech(ad: AssetDir, res) -> dict[str, int]:
    hit = None
    for o in res.of_class(CLASS_MONOBEHAVIOUR):
        head, r = read_monobehaviour_header(res, o)
        if head["name"] != "EntTechData":
            continue
        script = AssetDir.resolve(ad, res, head["script"])
        if not script or read_monoscript(*script)["class"] != "EntTechData":
            continue
        if hit is not None:
            die("more than one EntTechData")
        hit = {}
        for _ in range(r.count()):
            name = r.string()
            hit[name] = r.i32()
        if r.p != r.end:
            die(f"EntTechData: {r.end - r.p} unread bytes (layout mismatch)")
    if hit is None:
        die("EntTechData not found")
    return hit


class BundleObjects:
    """Resolves PPtrs of the BZ main scene to FMODAsset paths, across bundles (node key -> bundle via
    reports/bz_convert/index_bz.json, built by tools/convert_bz_bundles.py)."""

    def __init__(self, aa: Path, lay: Layouts, index: dict):
        self.aa, self.lay = aa, lay
        self.node_to_bundle = {n: b for b, nodes in index["bundles"].items() for n in nodes}
        self.monoscripts = index["monoscripts"]
        self.files: dict[str, SFileRW] = {}
        self.fmod_cache: dict[tuple[str, int], dict | None] = {}

    def file(self, node: str) -> SFileRW | None:
        node = node.lower()
        if node not in self.files:
            self.files[node] = None
            b = self.node_to_bundle.get(node)
            if b:
                for name, d in read_serialized_nodes(self.aa / b):
                    if name.lower() == node:
                        self.files[node] = SFileRW(d, name)
        return self.files[node]

    def script_of(self, s: SFileRW, node: str, type_index: int) -> str | None:
        t = s.types[type_index]
        if t.class_id != C_MONOBEHAVIOUR or t.script_index < 0:
            return None
        fi, pid = s.script_types[t.script_index]
        host = node if fi == 0 else s.externals[fi - 1].path.replace("\\", "/").rsplit("/", 1)[-1].lower()
        return self.monoscripts.get(host, {}).get(str(pid))

    def fmod(self, owner: SFileRW, owner_node: str, ref) -> dict | None:
        if not isinstance(ref, Ref) or ref.null:
            return None
        node = owner_node if ref.fid == 0 else owner.externals[ref.fid - 1].path.replace("\\", "/").rsplit("/", 1)[-1].lower()
        key = (node, ref.pid)
        if key in self.fmod_cache:
            return self.fmod_cache[key]
        res = None
        s = self.file(node)
        if s is not None:
            o = next((x for x in s.objects if x.path_id == ref.pid), None)
            if o is not None:
                k = self.script_of(s, node, o.type_index)
                if k and k.endswith("|FMODAsset"):
                    _, val = self.lay.parse(o.data, k)
                    res = {"path": val["path"], "id": val["id"]}
        self.fmod_cache[key] = res
        return res


def find_pda_v2(aa: Path, bo: BundleObjects):
    main = sorted(aa.glob("main.unity_*.bundle"))
    if len(main) != 1:
        die(f"expected one main.unity_*.bundle in {aa}, found {len(main)}")
    for name, d in read_serialized_nodes(main[0]):
        s = SFileRW(d, name)
        node = name.lower()
        bo.files[node] = s
        for o in s.objects:
            k = bo.script_of(s, node, o.type_index)
            if k and k.endswith("|PDAData"):
                hdr, val = bo.lay.parse(o.data, k)
                if hdr["m_Name"] == "PDADataV2":
                    return s, node, val
    die("PDADataV2 not found in the BZ main scene bundle")


def export_pda(s, node, val, bo: BundleObjects, bz_tech_by_val, bz_only_vals,
               atlas_cab: str = "", atlas_sprites: dict | None = None) -> tuple[dict, Counter]:
    st = Counter()

    def sprite(ref):
        # PPtr<Sprite> into BZ's sprite-atlas bundle -> sprite name (the plugin finds it in BzItems' atlases).
        if not isinstance(ref, Ref) or ref.null or ref.fid == 0 or not atlas_cab:
            return None
        if atlas_cab.lower() not in s.externals[ref.fid - 1].path.lower():
            st["log icons outside the atlas bundle"] += 1
            return None
        return (atlas_sprites or {}).get(ref.pid)

    def fpath(ref):
        f = bo.fmod(s, node, ref)
        if f is None and isinstance(ref, Ref) and not ref.null:
            st["fmod refs unresolved"] += 1
        return f["path"] if f else None

    def tname(v):
        return bz_tech_by_val.get(v, str(v))

    log = []
    for e in val["log"]:
        t = e["type"] if 0 <= e["type"] <= SN_MAX_LOG_TYPE else 0
        le = {"key": e["key"], "type": t, "sound": fpath(e["sound"])}
        icon = sprite(e.get("icon"))
        if icon:
            le["icon"] = icon
        log.append(le)
    ency = []
    for e in val["encyclopedia"]:
        ency.append({"key": e["key"], "path": e["path"], "kind": e["kind"], "unlocked": bool(e["unlocked"]),
                     "hidden": bool(e.get("hidden", 0)), "sound": fpath(e["sound"]), "audio": fpath(e["audio"]),
                     "hasImage": not e["image"].null, "hasPopup": not e["popup"].null})
    scanner = []
    for e in val["scanner"]:
        scanner.append({"key": e["key"], "keyName": tname(e["key"]), "locked": bool(e["locked"]),
                        "totalFragments": e["totalFragments"], "destroyAfterScan": bool(e["destroyAfterScan"]),
                        "encyclopedia": e["encyclopedia"], "blueprint": e["blueprint"],
                        "blueprintName": tname(e["blueprint"]), "scanTime": e["scanTime"],
                        "isFragment": bool(e["isFragment"])})
    analysis = []
    for e in val["analysisTech"]:
        analysis.append({"techType": e["techType"], "techTypeName": tname(e["techType"]),
                         "unlockMessage": e["unlockMessage"], "unlockSound": fpath(e["unlockSound"]),
                         "unlockTechTypes": list(e["unlockTechTypes"]),
                         "unlockTechTypeNames": [tname(v) for v in e["unlockTechTypes"]]})
    st["log"], st["encyclopedia"], st["scanner"], st["analysisTech"] = len(log), len(ency), len(scanner), len(analysis)
    st["log with sound"] = sum(1 for e in log if e["sound"])
    st["log with icon"] = sum(1 for e in log if e.get("icon"))
    st["encyclopedia with voice audio"] = sum(1 for e in ency if e["audio"])
    st["scanner keys BZ-only"] = sum(1 for e in scanner if e["key"] in bz_only_vals)
    return {"log": log, "encyclopedia": ency, "scanner": scanner, "analysisTech": analysis}, st


C_SPRITE, C_SPRITEATLAS = 213, 687078895


def read_atlases(path: Path) -> tuple[str, dict[str, list[str]], dict[int, str]]:
    """Sprite-atlas bundle -> (its CAB name, {atlas name: packed sprite names}, {sprite path id: sprite name}).
    SpriteAtlas (2019.4, no type tree) starts with m_Name, m_PackedSprites (PPtr<Sprite>[]),
    m_PackedSpriteNamesToIndex (string[]); only those are read."""
    b = Bundle(path)
    files = b.serialized_files()
    if len(files) != 1:
        die(f"{path.name}: expected one serialized file, found {len(files)}")
    name, d = files[0]
    s = SFile(d, name)
    atlases, sprites = {}, {}
    for o in s.objects:
        cid = s.types[o.type_index].class_id
        r = Reader(s.obj_bytes(o))
        if cid == C_SPRITE:
            sprites[o.path_id] = r.string()
        elif cid == C_SPRITEATLAS:
            an = r.string()
            n = r.count()
            for _ in range(n):
                r.i32(); r.i64()
            atlases[an] = [r.string() for _ in range(r.count())]
            if len(atlases[an]) != n:
                die(f"{path.name}: atlas {an}: {n} sprites but {len(atlases[an])} names")
    return name, atlases, sprites


def icon_map(bz_atl: dict, sn_atl: dict, bz_only: dict, sn_tech: dict, scanner: list) -> tuple[dict, Counter]:
    """BZ-only TechType -> sprite, the way BZ's SpriteManager.Get(TechType) finds it (Items atlas, name =
    TechType.AsString(), case-insensitive), plus fragment -> blueprint fallbacks and the leftovers."""
    st = Counter()
    bz_items = {n.lower(): n for n in bz_atl.get("Items", [])}
    sn_items = {n.lower() for n in sn_atl.get("Items", [])}
    items = {n: bz_items[n.lower()] for n in sorted(bz_only) if n.lower() in bz_items}
    frag = {}
    for e in scanner:
        n, bp = e["keyName"], e["blueprintName"]
        if (n in bz_only and n not in items and n not in frag and e["isFragment"]
                and (bp.lower() in bz_items or bp.lower() in sn_items)):
            frag[n] = bp
    no_icon = sorted(n for n in bz_only if n not in items and n not in frag)
    other = {}
    for an, names in sorted(bz_atl.items()):
        have = {x.lower() for x in sn_atl.get(an, [])}
        miss = sorted(x for x in names if x.lower() not in have)
        if miss:
            other[an] = miss
    sn_names = {n.lower() for n in sn_tech}
    shared = sorted(x for x in other.get("Items", []) if x.lower() in sn_names)
    st["icons: BZ-only with BZ Items sprite"] = len(items)
    st["icons: BZ-only exact-case match"] = sum(1 for k, v in items.items() if k == v)
    st["icons: fragment -> blueprint fallback"] = len(frag)
    st["icons: BZ-only without icon in BZ"] = len(no_icon)
    st["icons: SN TechTypes with a BZ sprite but none in SN"] = len(shared)
    return {"atlas": "Items", "items": items, "fragmentFallback": frag, "noIcon": no_icon,
            "snTechTypesWithoutSnSprite": shared, "bzSpritesSnLacks": other}, st


def rename_cab_bundle(src: Path, dst: Path) -> dict:
    """Copy a bundle with every CAB-<32 hex> name of its own nodes replaced by an MD5-derived one of the same length
    (node names and all in-file references such as archive:/CAB-x/CAB-x.resS). External CABs stay."""
    b = Bundle(src)
    own = sorted({m.group(1) for n in b.nodes for m in [re.match(r"CAB-([0-9a-f]{32})", n.path)] if m})
    # Also the AssetBundle object's m_AssetBundleName ("<32 hex>.bundle", same length), so nothing in the copy
    # matches SN's atlases bundle.
    for n in b.nodes:
        if not n.path.endswith(".resS"):
            own += [m.decode() for m in re.findall(rb"([0-9a-f]{32})\.bundle", b.file(n))]
    repl = {c: hashlib.md5(("t2w-bz-" + c).encode()).hexdigest() for c in sorted(set(own))}
    nodes = []
    for n in b.nodes:
        blob = b.file(n)
        name = n.path
        for old, new in repl.items():
            blob = blob.replace(old.encode(), new.encode())
            name = name.replace(old, new)
        nodes.append((name, blob, n.flags))
    dst.parent.mkdir(parents=True, exist_ok=True)
    write_unityfs(dst, nodes)
    return {"source": src.name, "cabs": repl, "nodes": [n[0] for n in nodes], "bytes": dst.stat().st_size}


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path)
    ap.add_argument("--bz", required=True, type=Path)
    ap.add_argument("--out", type=Path, help="output folder; default <SN>/" + str(PLUGIN_REL / "data/bz_items"))
    ap.add_argument("--report", type=Path, default=Path("reports/bz_items"))
    ap.add_argument("--layouts", type=Path, default=Path("reports/layouts/bz.json"))
    ap.add_argument("--index", type=Path, default=Path("reports/bz_convert/index_bz.json"))
    ap.add_argument("--icons", action="store_true", help="also write the CAB-renamed BZ sprite-atlas bundle (~43 MB)")
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()

    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    out = a.out or (a.sn / PLUGIN_REL / "data" / "bz_items")
    for p in (out, a.report):
        for root in (a.sn, a.bz):
            if is_inside(p, root) and not is_inside(p, a.sn / PLUGIN_REL):
                die(f"refusing to write into a game install outside {a.sn / PLUGIN_REL}: {p}")
    for f in (a.layouts, a.index):
        if not f.is_file():
            die(f"{f} missing (tools/LayoutDump and tools/convert_bz_bundles.py build it)")

    sn_tech = enum_values(sn_data / "Managed" / "Assembly-CSharp.dll", "TechType")
    bz_tech = enum_values(bz_data / "Managed" / "Assembly-CSharp.dll", "TechType")
    sn_vals = set(sn_tech.values())
    sn_max = max(sn_vals)
    bz_tech_by_val = {}
    for n, v in bz_tech.items():
        bz_tech_by_val.setdefault(v, n)
    # BZ-only = name SN lacks AND value SN does not define AND value not in Nautilus' range (> SN's largest value).
    bz_only = {n: v for n, v in bz_tech.items() if n not in sn_tech and v not in sn_vals and v <= sn_max}
    skipped = {n: v for n, v in bz_tech.items() if n not in sn_tech and n not in bz_only}
    bz_only_vals = set(bz_only.values())

    # ---- TechData ----
    bz_ad = AssetDir(bz_data)
    bz_res = bz_ad.open("resources.assets")
    if bz_res is None:
        die("BZ resources.assets not readable")
    td = json.loads(strip_comments(read_text_asset(bz_res, "TechData")))
    td_out, st = [], Counter()
    for e in td["entries"]:
        if e.get("techType") not in bz_only_vals:
            continue
        if e.get("equipmentType") in BZ_ONLY_EQUIPMENT:
            st["equipmentType BZ-only -> None"] += 1
            e["equipmentType"] = 0
        td_out.append(e)
    st["techdata entries"] = len(td_out)

    # ---- EntTechData + prefabs.db -> classId ----
    ent = read_ent_tech(bz_ad, bz_res)
    bz_prefabs = read_prefabs_db(bz_data / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db")
    sn_prefabs = read_prefabs_db(sn_data / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db")
    by_stem: dict[str, list[str]] = {}
    for cid, key in bz_prefabs.items():
        by_stem.setdefault(Path(key).stem.lower(), []).append(cid)
    class_ids, ambiguous = {}, []
    for prefab, v in ent.items():
        if v not in bz_only_vals or str(v) in class_ids:
            continue
        cids = [c for c in by_stem.get(prefab.lower(), []) if c not in sn_prefabs]
        if len(cids) == 1:
            class_ids[str(v)] = cids[0]
        elif cids:
            ambiguous.append(prefab)
    st["classIds"] = len(class_ids)

    # ---- PDADataV2 ----
    lay = Layouts(a.layouts)
    index = json.loads(a.index.read_text(encoding="utf-8"))
    aa = bz_data / "StreamingAssets" / "aa" / "StandaloneWindows64"
    bo = BundleObjects(aa, lay, index)
    atl = sorted(aa.glob("atlases_*.bundle"))
    if len(atl) != 1:
        die(f"expected one atlases_*.bundle in {aa}, found {len(atl)}")
    sn_atl_files = sorted((sn_data / "StreamingAssets" / "aa" / "StandaloneWindows64").glob("atlases_*.bundle"))
    if len(sn_atl_files) != 1:
        die(f"expected one SN atlases_*.bundle, found {len(sn_atl_files)}")
    atlas_cab, bz_atl, bz_sprites = read_atlases(atl[0])
    _, sn_atl, _ = read_atlases(sn_atl_files[0])
    s, node, val = find_pda_v2(aa, bo)
    pda, pst = export_pda(s, node, val, bo, bz_tech_by_val, bz_only_vals, atlas_cab, bz_sprites)
    st.update(pst)
    icons, ist = icon_map(bz_atl, sn_atl, bz_only, sn_tech, pda["scanner"])
    st.update(ist)

    items = {
        "format": 1,
        "notes": "BZ-only TechTypes (name -> BZ value), TechData entries for them (SN TechData format), and "
                 "BZ value -> BZ-only classId. Built by tools/extract_bz_items.py; game data, never tracked.",
        "snMaxTechType": sn_max,
        "techTypes": bz_only,
        "skippedTechTypes": skipped,
        "techData": {"entries": td_out},
        "classIds": class_ids,
        "icons": icons,
    }
    pda_doc = {"format": 1, "source": "BZ PDADataV2 (main.unity)", **pda}
    manifest = {"stats": dict(st), "bzOnlyTechTypes": len(bz_only), "skipped": skipped,
                "ambiguousPrefabNames": ambiguous[:50]}
    if not a.dry_run:
        for d in (out, a.report):
            d.mkdir(parents=True, exist_ok=True)
            (d / "bz_items.json").write_text(json.dumps(items, indent=1), encoding="utf-8")
            (d / "bz_pda.json").write_text(json.dumps(pda_doc, indent=1), encoding="utf-8")
        if a.icons:
            manifest["icons"] = rename_cab_bundle(atl[0], out / "bz_atlases.bundle")
        (a.report / "manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    print(f"BZ-only TechTypes {len(bz_only)} (skipped {sorted(skipped)})")
    print(f"  BZ atlases: { {k: len(v) for k, v in bz_atl.items()} }")
    print(f"  BZ-only without icon in BZ ({len(icons['noIcon'])}): {', '.join(icons['noIcon'])}")
    for k, v in sorted(st.items()):
        print(f"  {k}: {v}")
    if "icons" in manifest:
        print(f"  icons: {manifest['icons']['nodes']} ({manifest['icons']['bytes']} bytes)")
    print("dry run, nothing written" if a.dry_run else f"wrote {out} and {a.report}")


if __name__ == "__main__":
    main()
