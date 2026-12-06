#!/usr/bin/env python3
"""Stage M2 - expanded world grid (Subnautica base + Below Zero to the north).

Subnautica and Below Zero fill the same 26x20x26 batch grid at the same
coordinates, so the merged world has to grow. This tool writes a mod-owned world
folder that the plugin serves in place of Subnautica's own files:

The folder mirrors SNUnmanagedData:
  <out>/streaming-{low,medium,high}.json   streaming settings with octreesSettings.centerMax.z raised
      (BatchOctreesStreamer clamps its center batch to centerMin..centerMax, so the old 25 would stop
      streaming at the old edge)
  <out>/Build18/index.txt                  SN index with the z size grown (default 260 trees = 52 batches)
  <out>/Build18/CompiledOctreesCache/*.optoctrees
      - SN batches on the old z edge (z=25), padded with empty trees. The loader reads
        as many trees per file as the grid bounds allow (BatchOctrees.LoadOctrees), so a
        clipped 3-layer file would be misread once the grid is deeper.
      - with --bz: every BZ batch shifted by --z-shift batches (default 26), padded the same way.
  <out>/grid_manifest.json

The origin stays (-2048, -3040, -2048), so all Subnautica coordinates are unchanged;
the BZ half occupies world z 2112 .. 6272 (with the defaults).

Only reads the game installs. Refuses to write inside StreamingAssets.

usage:
  python tools/build_world_grid.py --sn "<SN>" [--bz "<BZ>"] --out "<SN>/BepInEx/plugins/TaleOfTwoWaters/world"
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

TREES_PER_BATCH = 5
BLOCKS_PER_TREE = 32


def read_index(path: Path) -> dict:
    lines = path.read_text().split("\n")
    version = int(lines[0])
    size = tuple(int(v) for v in lines[1].split())
    trees = tuple(int(v) for v in lines[2].split())
    max_node = int(lines[3])
    tpb = tuple(int(v) for v in lines[4].split())
    if tpb != (TREES_PER_BATCH,) * 3 or max_node != BLOCKS_PER_TREE:
        die(f"unexpected index layout in {path}: treesPerBatch {tpb}, maxNodeSize {max_node}")
    bc = tuple(-(-t // TREES_PER_BATCH) for t in trees)
    values = [l.strip() for l in lines[5:5 + bc[0] * bc[1] * bc[2]]]
    if len(values) != bc[0] * bc[1] * bc[2]:
        die(f"{path}: expected {bc[0]*bc[1]*bc[2]} batch values, found {len(values)}")
    return {"version": version, "size": size, "trees": trees, "batches": bc, "values": values}


def write_index(path: Path, idx: dict, z_trees: int) -> tuple[int, int, int]:
    trees = (idx["trees"][0], idx["trees"][1], z_trees)
    size = tuple(t * BLOCKS_PER_TREE for t in trees)
    nb = tuple(-(-t // TREES_PER_BATCH) for t in trees)
    ob = idx["batches"]
    out = [str(idx["version"]), " ".join(map(str, size)), " ".join(map(str, trees)),
           str(BLOCKS_PER_TREE), " ".join([str(TREES_PER_BATCH)] * 3)]
    # Int3.Range order: x outer, y, z inner. Values are batch sizes in MB (read, never used).
    it = iter(idx["values"])
    for x in range(nb[0]):
        for y in range(nb[1]):
            for z in range(nb[2]):
                out.append(next(it) if (x < ob[0] and y < ob[1] and z < ob[2]) else "0")
    path.write_text("\n".join(out) + "\n")
    return nb


def tree_bounds_of(batch: tuple[int, int, int], grid_trees: tuple[int, int, int]):
    """Trees of a batch inside the grid, in file order (x outer, y, z inner)."""
    base = [b * TREES_PER_BATCH for b in batch]
    for x in range(TREES_PER_BATCH):
        for y in range(TREES_PER_BATCH):
            for z in range(TREES_PER_BATCH):
                p = (base[0] + x, base[1] + y, base[2] + z)
                yield p, all(0 <= p[i] < grid_trees[i] for i in range(3))


def regrid_octree(data: bytes, src_batch, src_trees, dst_batch, dst_trees) -> bytes:
    """Re-lay a batch file from the source grid's clipping to the destination grid's.

    Trees that exist in the source file are copied; trees that only the destination grid
    contains become empty (node count 0). Trees the destination clips away are dropped.
    """
    (version,) = struct.unpack_from("<i", data, 0)
    pos = 4
    records = []
    for _, inside in tree_bounds_of(src_batch, src_trees):
        if not inside:
            records.append(None)
            continue
        (n,) = struct.unpack_from("<H", data, pos)
        end = pos + 2 + n * 4
        records.append(data[pos:end])
        pos = end
    if pos != len(data):
        raise ValueError(f"octree parse consumed {pos} of {len(data)} bytes")
    out = [struct.pack("<i", version)]
    for (_, inside), rec in zip(tree_bounds_of(dst_batch, dst_trees), records):
        if inside:
            out.append(rec if rec is not None else b"\x00\x00")
    return b"".join(out)


def index_batches(d: Path) -> dict[tuple[int, int, int], Path]:
    res = {}
    for f in d.iterdir():
        m = BATCH_FILE_RE.match(f.name)
        if f.is_file() and m and m["ext"] == "optoctrees":
            res[(int(m["x"]), int(m["y"]), int(m["z"]))] = f
    return res


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install (base game)")
    ap.add_argument("--bz", type=Path, help="Below Zero install; when given, its terrain is placed north")
    ap.add_argument("--out", required=True, type=Path, help="world folder (plugins/TaleOfTwoWaters/world)")
    ap.add_argument("--z-trees", type=int, default=260, help="tree count along z (multiple of 5)")
    ap.add_argument("--z-shift", type=int, default=26, help="BZ batch z offset")
    ap.add_argument("--remap", type=Path, help="JSON {bz_type: sn_type} applied to BZ type bytes (palette merge)")
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()

    if a.z_trees % TREES_PER_BATCH:
        die("--z-trees must be a multiple of 5 so every batch is full")
    sn_data = find_data_dir(a.sn)
    datas = [sn_data] + ([find_data_dir(a.bz)] if a.bz else [])
    for d in datas:
        if is_inside(a.out, d / "StreamingAssets"):
            die("--out must not be inside a game's StreamingAssets")

    sn_oct = find_octree_dir(sn_data)
    sn_idx = read_index(sn_oct.parent / "index.txt")
    src_trees = sn_idx["trees"]
    dst_trees = (src_trees[0], src_trees[1], a.z_trees)
    if a.z_trees < src_trees[2]:
        die("grid can only grow")

    plan: list[tuple[Path, tuple, tuple, tuple, str]] = []  # src, src_batch, src_grid, dst_batch, origin
    for b, f in index_batches(sn_oct).items():
        clipped = any((b[i] + 1) * TREES_PER_BATCH > src_trees[i] for i in range(3))
        if clipped and src_trees[2] != dst_trees[2] and (b[2] + 1) * TREES_PER_BATCH > src_trees[2]:
            plan.append((f, b, src_trees, b, "sn"))

    bz_info = None
    if a.bz:
        bz_oct = find_octree_dir(datas[1])
        bz_idx = read_index(bz_oct.parent / "index.txt")
        if bz_idx["trees"][:2] != src_trees[:2]:
            die(f"BZ x/y grid {bz_idx['trees']} differs from SN {src_trees}")
        top = (a.z_shift * TREES_PER_BATCH) + bz_idx["trees"][2]
        if top > a.z_trees:
            die(f"BZ needs {top} z trees with shift {a.z_shift}; raise --z-trees")
        for b, f in index_batches(bz_oct).items():
            plan.append((f, b, bz_idx["trees"], (b[0], b[1], b[2] + a.z_shift), "bz"))
        bz_info = {"octrees": str(bz_oct), "files": sum(1 for p in plan if p[4] == "bz"),
                   "z_shift_batches": a.z_shift,
                   "world_z_range": [-2048 + a.z_shift * 160, -2048 + a.z_shift * 160 + bz_idx["size"][2]]}

    remap = None
    if a.remap:
        m = json.loads(a.remap.read_text())
        remap = bytes(int(m.get(str(i), i)) for i in range(256))

    print(f"grid z trees {src_trees[2]} -> {a.z_trees}; {sum(p[4]=='sn' for p in plan)} SN edge batches padded; "
          f"{sum(p[4]=='bz' for p in plan)} BZ batches placed")
    if a.dry_run:
        return

    world = a.out / sn_oct.parent.name          # e.g. Build18
    octdir = world / "CompiledOctreesCache"
    octdir.mkdir(parents=True, exist_ok=True)
    for old in octdir.glob("*.optoctrees"):
        old.unlink()
    for stale in ("index.txt",):
        (a.out / stale).unlink(missing_ok=True)
    old_flat = a.out / "CompiledOctreesCache"
    if old_flat.is_dir():
        for f in old_flat.glob("*.optoctrees"):
            f.unlink()
        old_flat.rmdir()
    nb = write_index(world / "index.txt", sn_idx, a.z_trees)
    if a.bz:
        bz_info["biomes"] = merge_biomes(sn_oct.parent, bz_oct.parent, world, dst_trees[2] * BLOCKS_PER_TREE,
                                         a.z_shift * TREES_PER_BATCH * BLOCKS_PER_TREE)
    unmanaged = sn_oct.parent.parent
    for js in sorted(unmanaged.glob("streaming-*.json")):
        cfg = json.loads(js.read_text())
        for key in ("octreesSettings",):
            cmax = cfg[key]["centerMax"]
            cmax["x"], cmax["y"], cmax["z"] = max(cmax["x"], nb[0] - 1), max(cmax["y"], nb[1]), max(cmax["z"], nb[2] - 1)
        (a.out / js.name).write_text(json.dumps(cfg, indent=4))

    written = 0
    for src, sb, sg, db, origin in plan:
        data = src.read_bytes()
        out = regrid_octree(data, sb, sg, db, dst_trees)
        if remap is not None and origin == "bz":
            out = apply_remap(out, remap)
        (octdir / f"compiled-batch-{db[0]}-{db[1]}-{db[2]}.optoctrees").write_bytes(out)
        written += 1

    manifest = {
        "tool": "build_world_grid", "version": 1,
        "built_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "sn_octrees": str(sn_oct), "grid_trees": dst_trees, "grid_batches": nb,
        "files": written, "bz": bz_info, "remap": str(a.remap) if a.remap else None,
    }
    (a.out / "grid_manifest.json").write_text(json.dumps(manifest, indent=2))
    print(f"wrote index.txt + {written} octree files to {a.out}")


def merge_biomes(sn_world: Path, bz_world: Path, out_world: Path, z_blocks: int, bz_z_block: int,
                 gap_biome: str = "void") -> dict:
    """Stack BZ's biome map north of SN's (same width) and append BZ's biome names to SN's biomes.csv.

    BiomeMapData: row-major bytes, index = (z/f)*width + x/f, last two bytes = width/64, height/64,
    f = landSizeX / width. Byte = row index in biomes.csv (after the header)."""
    sn_map, bz_map = (sn_world / "biomeMap.bin").read_bytes(), (bz_world / "biomeMap.bin").read_bytes()
    sw, sh = sn_map[-2] * 64, sn_map[-1] * 64
    bw, bh = bz_map[-2] * 64, bz_map[-1] * 64
    if sw != bw:
        die(f"biome map widths differ: SN {sw}, BZ {bw}")
    f = 4096 // sw
    sn_rows = (sn_world / "biomes.csv").read_text(encoding="utf-8").splitlines()
    bz_rows = (bz_world / "biomes.csv").read_text(encoding="utf-8").splitlines()
    sn_names, bz_names = [r for r in sn_rows[1:] if r.strip()], [r for r in bz_rows[1:] if r.strip()]
    dupes = set(sn_names) & set(bz_names)
    if dupes:
        die(f"biome names in both games: {dupes}")
    if len(sn_names) + len(bz_names) > 255:
        die("too many biomes for one byte")
    off = len(sn_names)
    gap = sn_names.index(gap_biome)
    height = -(-(z_blocks // f) // 64) * 64
    start = bz_z_block // f
    out = bytearray([gap]) * (sw * height)
    out[0:sw * sh] = sn_map[:sw * sh]
    for r in range(bh):
        if start + r >= height:
            break
        out[(start + r) * sw:(start + r + 1) * sw] = bytes(b + off for b in bz_map[r * sw:(r + 1) * sw])
    out += bytes([sw // 64, height // 64])
    (out_world / "biomeMap.bin").write_bytes(bytes(out))
    (out_world / "biomes.csv").write_text("\n".join([sn_rows[0]] + sn_names + bz_names) + "\n", encoding="utf-8")
    return {"width": sw, "height": height, "bz_first_row": start, "bz_index_offset": off,
            "gap_biome": gap_biome, "biomes": len(sn_names) + len(bz_names)}


def apply_remap(data: bytes, table: bytes) -> bytes:
    """Rewrite the type byte of every node (4-byte records after each uint16 count)."""
    buf = bytearray(data)
    pos = 4
    while pos < len(buf):
        (n,) = struct.unpack_from("<H", buf, pos)
        pos += 2
        for k in range(n):
            buf[pos + k * 4] = table[buf[pos + k * 4]]
        pos += n * 4
    return bytes(buf)


if __name__ == "__main__":
    main()
