#!/usr/bin/env python3
"""Stage M3 - Below Zero entity cells and batch objects, moved north with the terrain.

build_world_grid.py places BZ terrain --z-shift batches north (BZ batch (x,y,z) -> (x,y,z+shift),
world z + shift*160). This tool does the same for BZ's baked entity data and writes it into the
mod's world folder (which the plugin serves in place of Build18):

  <out>/Build18/CellsCache/baked-batch-cells-x-y-(z+shift).bin
  <out>/Build18/BatchObjectsCache/batch-objects-x-y-(z+shift).bin
  <out>/Build18/entity_manifest.json

Format (see docs/FACTS.md "Entity cell and batch-object files"): every record is a
varint-length-prefixed protobuf message. Object trees are LoopHeader, then per object
GameObjectData + LoopHeader + (ComponentHeader + component body) per component.
A UnityEngine.Transform body stores localPosition/localRotation/localScale; a Vector3 is three
fixed32 floats. Objects without a Parent id are placed in world space when deserialized:
those are the cell roots (serialized at the cell centre in world coordinates) and the
batch-object roots (batch origin). All other objects are local to their parent.

Only the z float of each parentless object's Transform.localPosition is rewritten, in place
(fixed32, so no length changes). Everything else stays byte-identical. Cell ids in the cell
headers are local to the batch, and no batch id is stored, so nothing else changes.

Only reads the game installs. Refuses to write inside StreamingAssets.

usage:
  python tools/shift_world_entities.py --bz "<BZ>" --out "<SN>/BepInEx/plugins/TaleOfTwoWaters/world" [--z-shift 26] [--dry-run]
"""
from __future__ import annotations

import argparse
import json
import struct
from datetime import datetime, timezone
from pathlib import Path

import sys
sys.path.insert(0, str(Path(__file__).resolve().parent))  # embedded Python (._pth) does not add the script folder

from t2w_common import BATCH_FILE_RE, die, find_data_dir, find_octree_dir, is_inside

BLOCKS_PER_BATCH = 160
CELLS_PER_BATCH = 10
LAND_ORIGIN = (-2048, -3040, -2048)
STREAM_SIGNATURE = 1369164567
TRANSFORM = b"UnityEngine.Transform"
CELLS_DIR, OBJECTS_DIR = "CellsCache", "BatchObjectsCache"


class FormatError(Exception):
    pass


# ---------------------------------------------------------------- protobuf wire helpers

def varint(b: bytes, i: int) -> tuple[int, int]:
    r = s = 0
    while True:
        if i >= len(b):
            raise FormatError("varint past end")
        c = b[i]
        i += 1
        r |= (c & 0x7F) << s
        s += 7
        if c < 0x80:
            return r, i
        if s > 63:
            raise FormatError("varint too long")


def fields(b: bytes, base: int = 0):
    """Yield (field, wire, value, abs_offset). value: int for varint, bytes otherwise."""
    i = 0
    while i < len(b):
        key, i = varint(b, i)
        f, w = key >> 3, key & 7
        if w == 0:
            v, i = varint(b, i)
            yield f, w, v, base + i
        elif w == 1:
            yield f, w, b[i:i + 8], base + i
            i += 8
        elif w == 5:
            yield f, w, b[i:i + 4], base + i
            i += 4
        elif w == 2:
            n, i = varint(b, i)
            if i + n > len(b):
                raise FormatError("length-delimited field past end")
            yield f, w, b[i:i + n], base + i
            i += n
        else:
            raise FormatError(f"unsupported wire type {w}")
    if i != len(b):
        raise FormatError("message overrun")


def ints(msg: bytes) -> dict[int, int]:
    return {f: v for f, w, v, _ in fields(msg) if w == 0}


def lp(b: bytes, i: int, end: int) -> tuple[bytes, int, int]:
    """Length-prefixed message at i -> (body, body_start, next)."""
    n, j = varint(b, i)
    if j + n > end:
        raise FormatError("length prefix past end")
    return b[j:j + n], j, j + n


# ---------------------------------------------------------------- object trees

def parse_tree(b: bytes, i: int, end: int) -> tuple[list[dict], int]:
    """ProtobufSerializer object tree at i. Returns objects and the offset after it."""
    m, _, i = lp(b, i, end)
    count = ints(m).get(1, 0)
    objs = []
    for _ in range(count):
        god, _, i = lp(b, i, end)
        gd = {f: v for f, w, v, _ in fields(god)}
        m, _, i = lp(b, i, end)
        ncomp = ints(m).get(1, 0)
        comps = []
        for _ in range(ncomp):
            ch, _, i = lp(b, i, end)
            name = next((v for f, w, v, _ in fields(ch) if f == 1 and w == 2), b"")
            body, bstart, i = lp(b, i, end)
            comps.append((name, body, bstart))
        objs.append({"class": gd.get(7, b"").decode("ascii", "replace"),
                     "parent": gd.get(8, b""), "comps": comps})
    return objs, i


def position_z_offset(obj: dict) -> tuple[int, tuple[float, float, float]]:
    """Absolute offset of Transform.localPosition.z (fixed32) and the position."""
    for name, body, bstart in obj["comps"]:
        if name != TRANSFORM:
            continue
        for f, w, v, off in fields(body, bstart):
            if f == 1 and w == 2:
                vec, zoff = {}, None
                for vf, vw, vv, voff in fields(v, off):
                    if vw == 5:
                        vec[vf] = struct.unpack("<f", vv)[0]
                        if vf == 3:
                            zoff = voff
                if zoff is None:
                    raise FormatError("Transform.localPosition without z")
                return zoff, (vec.get(1, 0.0), vec.get(2, 0.0), vec[3])
        raise FormatError("Transform without localPosition")
    raise FormatError(f"parentless object {obj['class']} has no Transform")


def tree_roots(b: bytes, start: int, end: int, header: bool, many: bool):
    """Parentless objects of the tree(s) in b[start:end] -> list of (zoff, pos, is_first, class)."""
    i = start
    if header:
        sh, _, i = lp(b, i, end)
        h = ints(sh)
        if h.get(1) != STREAM_SIGNATURE:
            raise FormatError("bad stream header signature")
    out, nobj, ntree = [], 0, 0
    while i < end:
        objs, i = parse_tree(b, i, end)
        ntree += 1
        nobj += len(objs)
        for k, o in enumerate(objs):
            if not o["parent"]:
                zoff, pos = position_z_offset(o)
                out.append((zoff, pos, k == 0, o["class"]))
        if not many:
            break
    if i != end:
        raise FormatError(f"{end - i} trailing bytes after object tree")
    return out, nobj, ntree


# ---------------------------------------------------------------- files

def parse_cells(b: bytes) -> dict:
    end = len(b)
    h, _, i = lp(b, 0, end)
    hd = ints(h)
    cells = []
    for _ in range(hd.get(2, 0)):
        ch, _, i = lp(b, i, end)
        c = {"cellId": (0, 0, 0), "level": 0, "lens": [0, 0, 0]}
        for f, w, v, _ in fields(ch):
            if f == 1 and w == 2:
                iv = ints(v)
                c["cellId"] = (iv.get(1, 0), iv.get(2, 0), iv.get(3, 0))
            elif f == 2:
                c["level"] = v
            elif f in (3, 4, 5):
                c["lens"][f - 3] = v
        roots, nobj = [], 0
        for kind, ln in zip(("serial", "legacy", "waiter"), c["lens"]):
            if ln:
                # serial and legacy: stream header + one tree; waiter: concatenated trees, no header
                r, n, _ = tree_roots(b, i, i + ln, header=kind != "waiter", many=kind == "waiter")
                roots += [(kind,) + x for x in r]
                nobj += n
            i += ln
            if i > end:
                raise FormatError("cell data past end of file")
        c["roots"], c["objects"] = roots, nobj
        cells.append(c)
    if i != end:
        raise FormatError(f"{end - i} trailing bytes after {len(cells)} cells")
    return {"version": hd.get(1), "cells": cells}


def parse_batch_objects(b: bytes) -> dict:
    roots, nobj, _ = tree_roots(b, 0, len(b), header=True, many=False)
    return {"roots": roots, "objects": nobj}


def cell_center(batch, cell_id, level) -> tuple[float, float, float]:
    size = BLOCKS_PER_BATCH // CELLS_PER_BATCH * (1 if level == 0 else 2)  # BatchCells.GetCellSize
    return tuple(LAND_ORIGIN[a] + batch[a] * BLOCKS_PER_BATCH + cell_id[a] * size + size / 2 for a in range(3))


def shift_z(buf: bytearray, offsets, dz: float) -> int:
    inexact = 0
    for off in offsets:
        z = struct.unpack_from("<f", buf, off)[0]
        nz = struct.unpack("<f", struct.pack("<f", z + dz))[0]
        if nz - z != dz:
            inexact += 1
        struct.pack_into("<f", buf, off, nz)
    return inexact


def same_outside(a: bytes, b: bytes, offsets) -> bool:
    """True if a and b differ only inside the 4-byte windows at offsets."""
    if len(a) != len(b):
        return False
    ma, mb = bytearray(a), bytearray(b)
    for off in offsets:
        ma[off:off + 4] = mb[off:off + 4] = bytes(4)
    return ma == mb


def batch_files(d: Path, prefix: str) -> dict[tuple[int, int, int], Path]:
    out = {}
    for p in d.glob("*.bin"):
        m = BATCH_FILE_RE.match(p.name)
        if m and m["prefix"] == prefix:
            out[(int(m["x"]), int(m["y"]), int(m["z"]))] = p
    return out


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install")
    ap.add_argument("--out", required=True, type=Path, help="world folder (plugins/TaleOfTwoWaters/world)")
    ap.add_argument("--z-shift", type=int, default=26, help="BZ batch z offset (same as build_world_grid.py)")
    ap.add_argument("--world-name", default="Build18", help="SN world folder name under --out")
    ap.add_argument("--dry-run", action="store_true", help="parse, shift and validate in memory; write nothing")
    a = ap.parse_args()

    bz_data = find_data_dir(a.bz)
    if is_inside(a.out, bz_data / "StreamingAssets") or "StreamingAssets" in a.out.resolve().parts:
        die("--out must not be inside a game's StreamingAssets")
    bz_world = find_octree_dir(bz_data).parent
    dz = float(a.z_shift * BLOCKS_PER_BATCH)
    world = a.out / a.world_name
    if not a.dry_run and not (world / "index.txt").is_file():
        print(f"warning: {world / 'index.txt'} not found; run build_world_grid.py first")

    stats = {"cells": {"files": 0, "cells": 0, "cells_with_data": 0, "objects": 0, "roots_shifted": 0,
                       "roots_by_kind": {}, "parentless_non_first": 0, "versions": {},
                       "root_not_at_cell_center": 0, "root_outside_dst_batch": 0, "inexact": 0},
             "batch_objects": {"files": 0, "objects": 0, "roots_shifted": 0, "parentless_non_first": 0,
                               "root_not_at_batch_origin": [], "inexact": 0}}
    outputs: dict[str, dict[Path, bytes]] = {CELLS_DIR: {}, OBJECTS_DIR: {}}

    # ---- entity cells
    cs = stats["cells"]
    for src_b, path in sorted(batch_files(bz_world / CELLS_DIR, "baked-batch-cells").items()):
        dst_b = (src_b[0], src_b[1], src_b[2] + a.z_shift)
        raw = path.read_bytes()
        try:
            info = parse_cells(raw)
        except FormatError as e:
            die(f"{path.name}: {e}")
        buf = bytearray(raw)
        offs = [r[1] for c in info["cells"] for r in c["roots"]]
        cs["inexact"] += shift_z(buf, offs, dz)
        out = bytes(buf)
        # validate: re-parse, same structure, only the root z floats differ
        re_info = parse_cells(out)
        if len(re_info["cells"]) != len(info["cells"]):
            die(f"{path.name}: cell count changed")
        if not same_outside(raw, out, offs):
            die(f"{path.name}: bytes outside root positions changed")
        lo_z = LAND_ORIGIN[2] + dst_b[2] * BLOCKS_PER_BATCH
        for c in re_info["cells"]:
            cs["cells"] += 1
            cs["objects"] += c["objects"]
            cs["cells_with_data"] += bool(c["roots"])
            for kind, _, pos, first, _cls in c["roots"]:
                cs["roots_by_kind"][kind] = cs["roots_by_kind"].get(kind, 0) + 1
                cs["parentless_non_first"] += not first
                if kind == "serial" and first and tuple(pos) != cell_center(dst_b, c["cellId"], c["level"]):
                    cs["root_not_at_cell_center"] += 1
                if not (lo_z <= pos[2] <= lo_z + BLOCKS_PER_BATCH):
                    cs["root_outside_dst_batch"] += 1
        cs["roots_shifted"] += len(offs)
        cs["versions"][str(info["version"])] = cs["versions"].get(str(info["version"]), 0) + 1
        cs["files"] += 1
        outputs[CELLS_DIR][Path(f"baked-batch-cells-{dst_b[0]}-{dst_b[1]}-{dst_b[2]}.bin")] = out

    # ---- batch objects
    bo = stats["batch_objects"]
    for src_b, path in sorted(batch_files(bz_world / OBJECTS_DIR, "batch-objects").items()):
        dst_b = (src_b[0], src_b[1], src_b[2] + a.z_shift)
        raw = path.read_bytes()
        try:
            info = parse_batch_objects(raw)
        except FormatError as e:
            die(f"{path.name}: {e}")
        buf = bytearray(raw)
        offs = [r[0] for r in info["roots"]]
        bo["inexact"] += shift_z(buf, offs, dz)
        out = bytes(buf)
        re_info = parse_batch_objects(out)
        if not same_outside(raw, out, offs):
            die(f"{path.name}: bytes outside root positions changed")
        expect = tuple(float(LAND_ORIGIN[k] + dst_b[k] * BLOCKS_PER_BATCH) for k in range(3))
        for _, pos, first, _cls in re_info["roots"]:
            bo["parentless_non_first"] += not first
            if first and tuple(pos) != expect:
                # informational: LargeWorldStreamer.OnBatchObjectsLoaded resets the root to the batch origin
                bo["root_not_at_batch_origin"].append({"file": path.name, "root": pos, "origin": expect})
        bo["objects"] += re_info["objects"]
        bo["roots_shifted"] += len(offs)
        bo["files"] += 1
        outputs[OBJECTS_DIR][Path(f"batch-objects-{dst_b[0]}-{dst_b[1]}-{dst_b[2]}.bin")] = out

    print(f"cells: {cs['files']} files, {cs['cells']} cells ({cs['cells_with_data']} with data), "
          f"{cs['objects']} objects, {cs['roots_shifted']} root positions shifted {cs['roots_by_kind']}, "
          f"versions {cs['versions']}")
    print(f"  roots off destination cell centre: {cs['root_not_at_cell_center']}, outside destination batch: "
          f"{cs['root_outside_dst_batch']}, parentless non-root objects: {cs['parentless_non_first']}, "
          f"inexact floats: {cs['inexact']}")
    print(f"batch objects: {bo['files']} files, {bo['objects']} objects, {bo['roots_shifted']} roots shifted, "
          f"roots off batch origin (as shipped): {len(bo['root_not_at_batch_origin'])}, inexact floats: {bo['inexact']}")
    if cs["root_outside_dst_batch"] or cs["inexact"] or bo["inexact"]:
        die("validation failed")
    if a.dry_run:
        print("dry run: nothing written")
        return

    for sub, files in outputs.items():
        d = world / sub
        d.mkdir(parents=True, exist_ok=True)
        prefix = "baked-batch-cells" if sub == CELLS_DIR else "batch-objects"
        for old in batch_files(d, prefix).values():
            old.unlink()
        for name, data in files.items():
            (d / name).write_bytes(data)

    manifest = {
        "tool": "shift_world_entities", "version": 1,
        "built_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "bz_world": str(bz_world), "z_shift_batches": a.z_shift, "z_shift_metres": dz,
        "rewritten": "z of Transform.localPosition on parentless objects (cell roots, batch-object roots)",
        **stats,
    }
    (world / "entity_manifest.json").write_text(json.dumps(manifest, indent=2))
    print(f"wrote {cs['files']} cell files and {bo['files']} batch-object files to {world}")


if __name__ == "__main__":
    main()
