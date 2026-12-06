#!/usr/bin/env python3
"""Roadmap step 3 (offline): decode Below Zero's binary Addressables catalog.

BZ ships a modified Addressables whose ``aa/catalog.json`` is not JSON but a
BinaryReader stream (read by BZ's ContentCatalogProvider). Subnautica's stock
Addressables cannot read it, so this tool turns it into a plain, mod-owned JSON
file the SN-side plugin can turn into ResourceLocationBase entries.

Read-only on the install. Python stdlib only.

usage:
  python tools/decode_bz_catalog.py --bz "C:/.../SubnauticaZero" \
                                    --out reports/bz_catalog/bz_catalog.json
  (an --out ending in .gz is written gzip-compressed)

Binary layout (all integers little-endian; "str" = .NET BinaryReader string,
i.e. a 7-bit-encoded byte length followed by UTF-8 bytes; "arr<T>" = int32
count followed by that many T):

  str            locator id
  objinit        instance provider       objinit = str id, str assembly, str class, str data
  objinit        scene provider
  arr<objinit>   resource providers
  arr<str>       provider ids            (indexed by entries)
  arr<str>       internal ids            (indexed by entries; no prefix table in
                                          the binary form, ids are stored whole)
  arr<byte>      key data                (tagged objects, see below; starts with
                                          an int32 key count)
  arr<bucket>    buckets                 bucket = int32 key offset in key data,
                                          arr<int32> entry indices
  arr<byte>      entry data              int32 count, then 7 int32 per entry:
                                          internal id idx, provider idx,
                                          dependency key idx (bucket, -1 = none),
                                          dependency hash, extra data offset
                                          (-1 = none), primary key idx (bucket),
                                          resource type idx
  arr<byte>      extra data              tagged objects
  arr<stype>     resource types          stype = str assembly, str class

Tagged object = 1 type byte, then
  0 ascii string   int32 len + bytes        1 utf-16le string  int32 len + bytes
  2 uint16         3 uint32                 4 int32
  5 Hash128        byte len + ascii text    6 Type   byte len + ascii guid
  7 JSON object    byte len + ascii assembly, byte len + ascii class,
                   int32 len + utf-16le JsonUtility text
This tagged form is the same as stock Addressables' SerializationUtilities.

Output (JSON, version 1): see the "format" note written into the file and the
summary printed at the end.
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import io
import json
import re
import struct
import sys
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from t2w_common import die, find_data_dir, is_inside  # noqa: E402

TOOL_VERSION = 1
PLACEHOLDER_RE = re.compile(r"\{[^{}]+\}")
ABRO_CLASS = "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions"


class Reader:
    def __init__(self, data: bytes):
        self.b = data
        self.p = 0

    def need(self, n: int) -> None:
        if self.p + n > len(self.b):
            raise ValueError(f"read past end at {self.p} (+{n}) of {len(self.b)}")

    def i32(self) -> int:
        self.need(4)
        v = struct.unpack_from("<i", self.b, self.p)[0]
        self.p += 4
        return v

    def u8(self) -> int:
        self.need(1)
        v = self.b[self.p]
        self.p += 1
        return v

    def raw(self, n: int) -> bytes:
        if n < 0:
            raise ValueError(f"negative length {n} at {self.p}")
        self.need(n)
        v = self.b[self.p:self.p + n]
        self.p += n
        return v

    def dotnet_str(self) -> str:
        n = shift = 0
        while True:
            c = self.u8()
            n |= (c & 0x7F) << shift
            shift += 7
            if not c & 0x80:
                break
            if shift > 35:
                raise ValueError("bad 7-bit length")
        return self.raw(n).decode("utf-8")

    def arr(self, fn):
        n = self.i32()
        if n < 0 or n > len(self.b):
            raise ValueError(f"bad array count {n} at {self.p - 4}")
        return [fn() for _ in range(n)]

    def bytes_arr(self) -> bytes:
        n = self.i32()
        return self.raw(n)

    def objinit(self) -> dict:
        return {"id": self.dotnet_str(), "assembly": self.dotnet_str(),
                "class": self.dotnet_str(), "data": self.dotnet_str()}

    def stype(self) -> dict:
        return {"assembly": self.dotnet_str(), "class": self.dotnet_str()}

    def bucket(self) -> tuple[int, list[int]]:
        off = self.i32()
        return off, self.arr(self.i32)


def read_object(data: bytes, off: int):
    """Decode one tagged object; returns (kind, value). kind is the .NET type name."""
    r = Reader(data)
    r.p = off
    t = r.u8()
    if t == 0:
        return "String", r.raw(r.i32()).decode("ascii")
    if t == 1:
        return "String", r.raw(r.i32()).decode("utf-16-le")
    if t == 2:
        r.need(2)
        return "UInt16", struct.unpack_from("<H", data, r.p)[0]
    if t == 3:
        r.need(4)
        return "UInt32", struct.unpack_from("<I", data, r.p)[0]
    if t == 4:
        return "Int32", r.i32()
    if t == 5:
        return "Hash128", r.raw(r.u8()).decode("ascii")
    if t == 6:
        return "Type", r.raw(r.u8()).decode("ascii")
    if t == 7:
        asm = r.raw(r.u8()).decode("ascii")
        cls = r.raw(r.u8()).decode("ascii")
        text = r.raw(r.i32()).decode("utf-16-le")
        try:
            val = json.loads(text)
        except ValueError:
            val = text
        return "Json", {"assembly": asm, "class": cls, "json": val}
    raise ValueError(f"unknown object tag {t} at {off}")


def encode_key(kind: str, value):
    # Strings stay plain JSON strings; everything else keeps its .NET type so the
    # plugin can rebuild the exact key object (ResourceLocationMap keys compare with Equals).
    if kind == "String":
        return value
    return {"type": kind, "value": value}


def decode(raw: bytes) -> dict:
    r = Reader(raw)
    cat = {
        "locatorId": r.dotnet_str(),
        "instanceProvider": r.objinit(),
        "sceneProvider": r.objinit(),
        "resourceProviders": r.arr(r.objinit),
        "providerIds": r.arr(r.dotnet_str),
        "internalIds": r.arr(r.dotnet_str),
    }
    key_data = r.bytes_arr()
    buckets = r.arr(r.bucket)
    entry_data = r.bytes_arr()
    extra_data = r.bytes_arr()
    cat["resourceTypes"] = r.arr(r.stype)
    cat["_trailing"] = len(raw) - r.p
    cat["_key_data"], cat["_buckets"], cat["_entry"], cat["_extra"] = key_data, buckets, entry_data, extra_data
    return cat


def build(cat: dict) -> tuple[dict, dict]:
    key_data, buckets = cat["_key_data"], cat["_buckets"]
    entry, extra = cat["_entry"], cat["_extra"]
    stats: dict = {}

    key_count_hdr = struct.unpack_from("<i", key_data, 0)[0]
    keys = []
    key_kinds = Counter()
    for off, _ in buckets:
        kind, val = read_object(key_data, off)
        key_kinds[kind] += 1
        keys.append(encode_key(kind, val))
    stats["key_count_header"] = key_count_hdr
    stats["key_kinds"] = dict(key_kinds)

    n = struct.unpack_from("<i", entry, 0)[0]
    if len(entry) != 4 + n * 28:
        raise ValueError(f"entry data size {len(entry)} != 4 + {n}*28")
    ids, provs, types = cat["internalIds"], cat["providerIds"], cat["resourceTypes"]
    locs = []
    data_kinds = Counter()
    for e in range(n):
        iid, prov, dep, dhash, doff, pk, ty = struct.unpack_from("<7i", entry, 4 + e * 28)
        loc = {"id": ids[iid], "p": prov, "t": ty, "pk": pk}
        if dep >= 0:
            loc["dk"] = dep
            loc["d"] = list(buckets[dep][1])
            loc["dh"] = dhash
        if doff >= 0:
            kind, val = read_object(extra, doff)
            if kind == "Json":
                data_kinds[val["class"]] += 1
                if val["class"] == ABRO_CLASS and isinstance(val["json"], dict):
                    loc["o"] = val["json"]  # AssetBundleRequestOptions fields (m_Hash, m_Crc, m_BundleName, m_BundleSize, ...)
                else:
                    loc["x"] = val
            else:
                data_kinds[kind] += 1
                loc["x"] = {"type": kind, "value": val}
        loc["k"] = []
        locs.append(loc)
    stats["data_kinds"] = dict(data_kinds)

    for ki, (_, ents) in enumerate(buckets):
        for e in ents:
            locs[e]["k"].append(ki)

    # Check: primary key of a location should be one of its keys.
    stats["primary_key_not_in_keys"] = sum(1 for l in locs if l["pk"] not in l["k"])
    stats["empty_provider"] = sum(1 for l in locs if not provs[l["p"]])
    cats = {
        "locatorId": cat["locatorId"],
        "instanceProvider": cat["instanceProvider"],
        "sceneProvider": cat["sceneProvider"],
        "resourceProviders": cat["resourceProviders"],
        "providerIds": provs,
        "resourceTypes": types,
        "keys": keys,
        "keyLocations": [list(ents) for _, ents in buckets],
        "locations": locs,
    }
    return cats, stats


def read_prefabs_db(path: Path) -> dict[str, str]:
    r = Reader(path.read_bytes())
    n = r.i32()
    out = {}
    for _ in range(n):
        k = r.dotnet_str()
        out[k] = r.dotnet_str()
    return out


def validate(out: dict, sa: Path, aa: Path) -> dict:
    res: dict = {}
    keys, locs, provs = out["keys"], out["locations"], out["providerIds"]
    str_keys = {k: i for i, k in enumerate(keys) if isinstance(k, str)}

    # Dependencies: indices in range and acyclic.
    bad_dep = sum(1 for l in locs for d in l.get("d", ()) if not 0 <= d < len(locs))
    res["dependency_index_out_of_range"] = bad_dep
    state = [0] * len(locs)
    cycles = 0
    for s in range(len(locs)):
        if state[s]:
            continue
        stack = [(s, iter(locs[s].get("d", ())))]
        state[s] = 1
        while stack:
            node, it = stack[-1]
            nxt = next(it, None)
            if nxt is None:
                state[node] = 2
                stack.pop()
            elif state[nxt] == 1:
                cycles += 1
            elif state[nxt] == 0:
                state[nxt] = 1
                stack.append((nxt, iter(locs[nxt].get("d", ()))))
    res["dependency_cycles"] = cycles

    # Bundle files present in the aa folder.
    bundle_locs = [l for l in locs if "AssetBundleProvider" in provs[l["p"]]]
    missing, placeholders = [], Counter()
    for l in locs:
        for m in PLACEHOLDER_RE.findall(l["id"]):
            placeholders[m] += 1
    for l in bundle_locs:
        rel = PLACEHOLDER_RE.sub("", l["id"]).lstrip("/\\")
        f = aa / rel
        if not f.is_file():
            missing.append(l["id"])
    res["placeholders"] = dict(placeholders)
    res["bundle_locations"] = len(bundle_locs)
    res["bundle_files_missing"] = len(missing)
    res["bundle_files_missing_sample"] = missing[:10]
    res["bundle_with_options"] = sum(1 for l in bundle_locs if "o" in l)
    sizes_ok = size_bad = 0
    for l in bundle_locs:
        o = l.get("o")
        if not o or "m_BundleSize" not in o:
            continue
        f = aa / PLACEHOLDER_RE.sub("", l["id"]).lstrip("/\\")
        if f.is_file():
            if f.stat().st_size == o["m_BundleSize"]:
                sizes_ok += 1
            else:
                size_bad += 1
    res["bundle_size_matches"] = sizes_ok
    res["bundle_size_mismatches"] = size_bad
    files_on_disk = {p.name for p in (aa).rglob("*.bundle")}
    referenced = {Path(PLACEHOLDER_RE.sub("", l["id"])).name for l in bundle_locs}
    res["bundle_files_on_disk"] = len(files_on_disk)
    res["bundle_files_on_disk_unreferenced"] = len(files_on_disk - referenced)

    # prefabs.db: every classId's prefab path should be a key.
    db = sa / "SNUnmanagedData" / "prefabs.db"
    if db.is_file():
        pdb = read_prefabs_db(db)
        unresolved = []
        gameobject_ok = 0
        type_names = [t["class"] for t in out["resourceTypes"]]
        for cid, path in pdb.items():
            ki = str_keys.get(path)
            if ki is None:
                unresolved.append((cid, path))
                continue
            if any(type_names[locs[e]["t"]] == "UnityEngine.GameObject" for e in out["keyLocations"][ki]):
                gameobject_ok += 1
        res["prefabs_db_entries"] = len(pdb)
        res["prefabs_db_resolved"] = len(pdb) - len(unresolved)
        res["prefabs_db_resolved_as_gameobject"] = gameobject_ok
        res["prefabs_db_unresolved"] = len(unresolved)
        res["prefabs_db_unresolved_sample"] = unresolved[:10]
    else:
        res["prefabs_db"] = f"not found: {db}"
    return res


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install root (or its *_Data folder)")
    ap.add_argument("--out", type=Path, default=Path("reports/bz_catalog/bz_catalog.json"),
                    help="output file; .gz suffix writes gzip")
    ap.add_argument("--indent", action="store_true", help="pretty-print (large)")
    args = ap.parse_args()

    data_dir = find_data_dir(args.bz)
    sa = data_dir / "StreamingAssets"
    aa = sa / "aa"
    src = aa / "catalog.json"
    if not src.is_file():
        die(f"catalog not found: {src}")
    out_path = args.out.resolve()
    for root in (args.bz.resolve(), data_dir):
        if is_inside(out_path, root):
            die("refusing to write inside the game install")

    raw = src.read_bytes()
    if raw[:1] in (b"{", b"["):
        die("catalog.json looks like stock JSON, not BZ's binary format")
    cat = decode(raw)
    if cat["_trailing"]:
        print(f"warning: {cat['_trailing']} trailing bytes after the catalog", file=sys.stderr)
    out, stats = build(cat)
    val = validate(out, sa, aa)

    manifest = {
        "tool": "tools/decode_bz_catalog.py",
        "version": TOOL_VERSION,
        "format": "t2w-bz-catalog/1",
        "input": {
            "file": "StreamingAssets/aa/catalog.json",
            "size": len(raw),
            "sha256": hashlib.sha256(raw).hexdigest(),
        },
        "counts": {
            "keys": len(out["keys"]),
            "locations": len(out["locations"]),
            "internalIds": len(cat["internalIds"]),
            "providerIds": len(out["providerIds"]),
            "resourceTypes": len(out["resourceTypes"]),
            "resourceProviders": len(out["resourceProviders"]),
            "trailingBytes": cat["_trailing"],
        },
        "stats": stats,
        "validation": val,
        "notes": (
            "keys[i] is a string or {type,value} (Int32/UInt16/UInt32/Hash128/Type); keyLocations[i] lists location "
            "indices for keys[i] in catalog order. locations[j]: id = internal id with {..} placeholders kept, "
            "p = providerIds index, t = resourceTypes index, pk = primary key (keys index), dk = dependency key "
            "(keys index), d = dependency location indices (= keyLocations[dk]), dh = dependency hash, "
            "o = AssetBundleRequestOptions JsonUtility fields, x = other extra data, k = keys mapping to it."
        ),
    }
    doc = {"manifest": manifest, **out}

    out_path.parent.mkdir(parents=True, exist_ok=True)
    text = json.dumps(doc, ensure_ascii=False, indent=1 if args.indent else None,
                      separators=None if args.indent else (",", ":"))
    if out_path.suffix == ".gz":
        with gzip.open(out_path, "wt", encoding="utf-8") as fh:
            fh.write(text)
    else:
        out_path.write_text(text, encoding="utf-8")

    summary = dict(manifest)
    print(json.dumps({k: summary[k] for k in ("input", "counts", "stats", "validation")}, indent=1, ensure_ascii=False))
    print(f"wrote {out_path} ({out_path.stat().st_size:,} bytes)")


if __name__ == "__main__":
    main()
