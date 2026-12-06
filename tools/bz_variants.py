"""Give Below Zero's own prefab to BZ entities whose classId Subnautica also uses ("BZ variants").

BZ reuses 2,547 SN classIds; 1,069 of them point at a different prefab in BZ (re-skins: BZ's Arctic Kelp bulbs use
the classIds of SN's coral-reef kelp), and others have the same key but a different build. PrefabDatabase lookups
have no position, and SN's catalog answers shared keys first, so the BZ half showed SN's versions.

For each such classId C this tool makes a variant id: C with its first character replaced by 'z' (all classIds in
both games are 36-char hex GUIDs, so the variant can never collide and has the same length), then:
  - rewrites C -> variant in place in the BZ entity files the mod serves (<world>/Build18/CellsCache and
    BatchObjectsCache, written by tools/shift_world_entities.py; run this tool AFTER that one). Same length, so no
    protobuf lengths change. Idempotent.
  - rewrites BZ loot entries (data/bz_loot/bz_loot.json, tools/extract_bz_loot.py) to the variant and adds a
    WorldEntityInfo copy for each variant.
  - writes data/bz_aa/variants.json {variant: {"classId": C, "key": BZ prefab key}}. BzAddressables registers
    prefabFiles[variant] = "bz/" + key and an alias key "bz/<key>" that only BZ's catalog answers.

A shared classId is NOT a variant when BZ's key equals SN's and BZ's own bundle for it is mapped to SN's copy
(same CAB names, data/bz_aa/bundle_map.json "same_cab"): then both games have the same prefab.

usage: python tools/bz_variants.py --sn <SN> --bz <BZ> --plugin <SN>/BepInEx/plugins/TaleOfTwoWaters [--dry-run]
"""
import argparse
import gzip
import json
import struct
from pathlib import Path


def read_prefabs_db(p: Path) -> dict:
    d = p.read_bytes()
    pos = 4
    count, = struct.unpack_from("<i", d, 0)

    def rs():
        nonlocal pos
        n = s = 0
        while True:
            b = d[pos]; pos += 1
            n |= (b & 0x7F) << s; s += 7
            if b < 128:
                break
        v = d[pos:pos + n].decode("utf-8"); pos += n
        return v

    out = {}
    for _ in range(count):
        k = rs(); out[k] = rs()
    return out


def variant_id(cid: str) -> str:
    return "z" + cid[1:]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True)
    ap.add_argument("--bz", required=True)
    ap.add_argument("--plugin", required=True, help="<SN>/BepInEx/plugins/TaleOfTwoWaters")
    ap.add_argument("--reports", default="reports")
    ap.add_argument("--world-name", default="Build18")
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()
    plugin = Path(a.plugin)
    sn = read_prefabs_db(Path(a.sn) / "Subnautica_Data" / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db")
    bz = read_prefabs_db(Path(a.bz) / "SubnauticaZero_Data" / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db")
    for k in list(sn) + list(bz):
        if len(k) != 36 or k[0] not in "0123456789abcdef":
            raise SystemExit(f"unexpected classId format {k!r}: variant scheme needs 36-char hex GUIDs")
    same_cab = json.loads((plugin / "data" / "bz_aa" / "bundle_map.json").read_text(encoding="utf-8"))["same_cab"]
    cat = json.load(gzip.open(Path(a.reports) / "bz_catalog" / "bz_catalog.json.gz"))
    L = cat["locations"]
    kidx = {k: i for i, k in enumerate(cat["keys"]) if isinstance(k, str)}

    def own_bundle_shared(key: str) -> bool:
        i = kidx.get(key)
        if i is None:
            return False
        base = key.rsplit("/", 1)[-1].lower()
        for li in cat["keyLocations"][i]:
            for d in L[li].get("d", []):
                name = L[d]["id"].replace("\\", "/").rsplit("/", 1)[-1]
                if name.lower().startswith(base):
                    return name in same_cab
        return False

    variants = {}
    same_path_diff_build = 0
    for cid, key in bz.items():
        if cid not in sn:
            continue
        if sn[cid] == key and own_bundle_shared(key):
            continue
        if sn[cid] == key:
            same_path_diff_build += 1
        variants[variant_id(cid)] = {"classId": cid, "key": key}
    print(f"variants: {len(variants)} of {sum(1 for c in bz if c in sn)} shared classIds "
          f"({len(variants) - same_path_diff_build} different key, {same_path_diff_build} same key / different build)")

    # 1. entity files
    pairs = [(v["classId"].encode("ascii"), vid.encode("ascii")) for vid, v in variants.items()]
    world = plugin / "world" / a.world_name
    files = changed = repl = 0
    for sub in ("CellsCache", "BatchObjectsCache"):
        for f in sorted((world / sub).glob("*.bin")):
            files += 1
            data = f.read_bytes()
            new = data
            n = 0
            for old, nv in pairs:
                c = new.count(old)
                if c:
                    new = new.replace(old, nv); n += c
            if n:
                changed += 1; repl += n
                assert len(new) == len(data)
                if not a.dry_run:
                    f.write_bytes(new)
    print(f"entity files: {files} scanned, {changed} rewritten, {repl} classId references -> variants")

    # 2. loot + infos
    lp = plugin / "data" / "bz_loot" / "bz_loot.json"
    loot = json.loads(lp.read_text(encoding="utf-8"))
    rev = {v["classId"]: vid for vid, v in variants.items()}
    lr = 0
    for e in loot["loot"]:
        if e["classId"] in rev:
            e["classId"] = rev[e["classId"]]; lr += 1
    have = {i["classId"] for i in loot["worldEntityInfos"]}
    added = 0
    for i in list(loot["worldEntityInfos"]):
        vid = rev.get(i["classId"])
        if vid and vid not in have:
            c = dict(i); c["classId"] = vid
            loot["worldEntityInfos"].append(c); have.add(vid); added += 1
    print(f"loot: {lr} loot prefabs -> variants; {added} WorldEntityInfo copies for variants")

    if not a.dry_run:
        lp.write_text(json.dumps(loot, indent=0), encoding="utf-8")
        out = plugin / "data" / "bz_aa" / "variants.json"
        out.write_text(json.dumps({"format": 1, "scheme": "first char -> 'z'", "variants": variants}, indent=0), encoding="utf-8")
        print(f"wrote {out}")


if __name__ == "__main__":
    main()
