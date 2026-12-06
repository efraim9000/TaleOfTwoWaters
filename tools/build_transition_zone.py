#!/usr/bin/env python3
"""Stage M6 - the transition zone between Subnautica's north edge and Below Zero's south edge.

Runs AFTER build_world_grid.py (and shift_world_entities.py). It finds the void band between the two maps,
generates a seabed for it and rewrites only the files that band touches:

  <plugin>/world/Build18/CompiledOctreesCache/compiled-batch-*.optoctrees   band batches (terrain)
  <plugin>/world/Build18/biomeMap.bin, biomes.csv                           band cells -> 3 new biomes
  <plugin>/world/Build18/CellsCache/baked-batch-cells-*.bin                 band cells with loot slots
  <plugin>/data/transition/transition_water.json                            WaterBiomeManager entries (BzWater)
  <plugin>/data/transition/transition_loot.json                             loot for the slot biomes (BzLoot)
  <plugin>/data/transition/transition_band.json                             band extents, zones, parameters
  <plugin>/world/transition_manifest.json                                   what was written, validation numbers
  reports/transition/                                                       heightmap (PPM + ASCII), report copy

Everything is rebuilt from the game installs every run (SN octrees/cells for batch z <= 25, BZ octrees/cells
shifted by the grid's z shift for z >= 26), so the tool is idempotent and never reads its own output back.
Files a previous run wrote but this run does not are restored to what build_world_grid / shift_world_entities
put there (or deleted when those tools never write that file).

Formats (see docs/FACTS.md "Transition zone" and "Octree format"):
  * Octree node = [type u8][density u8][firstChild u16]; children of a node are 8 consecutive nodes, octant
    index = (x>=half)*4 + (y>=half)*2 + (z>=half); nodes are laid out depth-first like CompactOctree.SetInternal
    (root 0, its children 1..8, then child 0's children, ...). Density = VoxelandData.OctNode.EncodeDensity of the
    signed distance in blocks (positive inside): 0 = far, else floor(d*126)+126; type is 0 outside the surface.
    Nodes are collapsed like OctNode.Collapse (CanCollapse / CacheDownsampledType). The codec reproduces 37,200
    shipped SN and BZ trees byte for byte (--selftest).
  * Palette: RegionPalette swaps to BZ's palette for clipmap cells at block z >= 4096 (world z >= 2048), so trees
    with tree z < 128 use SN type ids and trees with tree z >= 128 use BZ slot ids.

Read-only on both installs. Python standard library only.

usage:
  python tools/build_transition_zone.py --sn "<SN>" --bz "<BZ>" [--plugin "<SN>/BepInEx/plugins/TaleOfTwoWaters"]
      [--seed 4546] [--jobs N] [--dry-run] [--no-entities] [--selftest]
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import struct
import sys
import time
import uuid
from array import array
from collections import Counter, deque
from concurrent.futures import ProcessPoolExecutor
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from build_world_grid import read_index, regrid_octree, apply_remap, tree_bounds_of  # noqa: E402
from t2w_common import die, find_data_dir, find_octree_dir, is_inside  # noqa: E402

TOOL_VERSION = 1
LAND_ORIGIN = (-2048, -3040, -2048)
SEA_Y = 3040                      # block y of world y = 0
TPB, BPT = 5, 32                  # trees per batch, blocks per tree
BPB = TPB * BPT                   # 160 blocks per batch
PALETTE_BOUNDARY_Z = 4096         # RegionPalette.BoundaryZ (blocks)
Y_FLOOR = 1120                    # generated solid goes down to here (SN's lowest octree batch, y = 7)
DEEP_BLOCK = SEA_Y - 1600         # height used next to the band where there is no terrain at all
SHALLOW_LIMIT = SEA_Y - 150       # a void cell whose terrain rises above this is scenery (BZ ice walls), kept
DEEP_LIMIT = SEA_Y - 1300         # neighbour terrain deeper than this (BZ void floor ~-2430 m) is an open edge
SHELF_RISE = 170.0                # metres of broad uplift in the middle of the band ("Thermocline Shelf")
RIM_DROP, RIM_WIDTH = 140.0, 220.0
RIM_LIP_DROP = 40.0               # SN rim columns more than this below the plateau become band terrain (seam at plateau depth)  # the band's surface falls off this much towards open edges (into the void)
BAND_MAX_ROW = (3300 + 2048) // 4   # biome row: the band never reaches north of world z 3300
TAPER_COLUMNS = 100               # east/west of BZ's last playable column the band narrows to nothing over 400 m
REGION_BZ = (19, 35)              # batch z range examined (world z 992 .. 3712)
Z0, Z1 = REGION_BZ[0] * BPB, (REGION_BZ[1] + 1) * BPB
NX, NZ = 4096, Z1 - Z0
NONE_H = -1.0
EMPTY_TREE = b"\x00\x00\x00\x00"      # one leaf, type 0, density 0 (how shipped files store empty trees)
REPO = Path(__file__).resolve().parent.parent
VOID_NAMES = ("void", "tundraVoid", "waterVoid", "worldEdge")
BIOMES = ("t2w_transitionWarm", "t2w_transitionTemperate", "t2w_transitionCold")
SEAM_BLEND = 16                   # metres over which the generated height eases into the neighbour's height
DETAIL_FADE = 96                  # metres over which hills/ridges/canyons fade in from the band edge
BFS_MAX = 250
MEMBRANE = 8                      # metres per membrane cell

# Surface block types per zone. SN ids are valid south of world z 2048, BZ slot ids north of it.
# Names checked against palette_Subnautica.tsv (live dump) and data/bz_palette/palette.json at run time.
TYPES = {
    "sn": {
        "warm": {"flat": 160, "steep": 163},          # GP_SandToRock, GP_SandToRock_steep (grassy plateaus)
        "temperate": {"flat": 111, "steep": 105},     # Sand01ToRock03, Sand01ToRock02_steep
        "cold": {"flat": 111, "steep": 38},           # Sand01ToRock03, RockStriated
    },
    "bz": {
        "warm": {"flat": 85, "steep": 153},           # Sand01ToRock03 (same name as SN 111), oceanridge_rock_cliff_01
        "temperate": {"flat": 85, "steep": 150},      # Sand01ToRock03, oceanridge_rock_cliff_01_capped_mud
        "cold": {"flat": 154, "steep": 155},          # oceanridge_mud_silt_01_sand_blend, oceanridge_rock_cliff_04_capped_mud
        "arctic": {"flat": 1, "flat2": 200, "steep": 151},  # ArcticSeabed_Default, ArcticSeabed_Dirt_01, cliff_02_capped_mud
    },
}
ZONE_NAMES = ("warm", "temperate", "cold")
STEEP_REACH = 1.45                # sqrt(1+g^2) above which the steep type is used (~46 degrees)

# Loot slot biome values. SN's and BZ's BiomeType both end at 10015; EntitySlotData.biomeType is read as a raw int,
# and BzLoot keys names SN does not define by this raw value.
SLOT_BIOMES = {
    "warm": {"Ground": 20110, "Rock": 20111, "Open": 20112},
    "temperate": {"Ground": 20120, "Rock": 20121, "Open": 20122},
    "cold": {"Ground": 20130, "Rock": 20131, "Open": 20132},
}
SLOT_DENSITY = {"Ground": 10.0, "Rock": 8.0, "Open": 3.0}     # medians of SN's grassy plateaus / dunes slots
SLOT_ALLOWED = {"Ground": 3, "Rock": 3, "Open": 16}            # EntitySlotData.EntitySlotType flags
CELL_ROOT_CLASS = "55d7ab35-de97-4d95-af6c-ac8d03bb54ca"       # Misc/CellRoot.prefab (both prefabs.db)
SLOTS_CLASS = "a73f17b9-2607-467a-95b9-b24bd0f65e69"           # WorldEntities/Slots/EntitySlotsPlaceholder.prefab
STREAM_SIGNATURE = 1369164567

# Loot templates: source biome names whose entries are averaged into each transition slot biome.
LOOT_SOURCES = {
    ("warm", "Ground"): {"sn": ["GrassyPlateaus_Grass", "GrassyPlateaus_Sand", "Dunes_Grass", "SafeShallows_SandFlat"]},
    ("warm", "Rock"): {"sn": ["GrassyPlateaus_Wall", "Dunes_Rock", "SafeShallows_Wall"]},
    ("warm", "Open"): {"sn": ["GrassyPlateaus_OpenShallow_CreatureOnly", "Dunes_OpenShallow_CreatureOnly",
                              "Mountains_OpenShallow_CreatureOnly"]},
    ("temperate", "Ground"): {"sn": ["Mountains_Grass", "Mountains_Sand", "Dunes_SandDune"],
                              "bz": ["LilyPads_Ground", "EastArctic_Ground", "WestArctic_Ground"]},
    ("temperate", "Rock"): {"sn": ["Mountains_Rock", "SparseReef_Wall"], "bz": ["LilyPads_Wall", "TreeSpires_Wall"]},
    ("temperate", "Open"): {"sn": ["Mountains_OpenDeep_CreatureOnly", "Dunes_OpenDeep_CreatureOnly"],
                            "bz": ["LilyPads_Open", "EastArctic_Open"]},
    ("cold", "Ground"): {"bz": ["SparseArctic_Ground", "ArcticKelp_Grass", "TwistyBridges_Ground", "WestArctic_Ground"]},
    ("cold", "Rock"): {"bz": ["SparseArctic_Rock", "ArcticKelp_Rock", "TwistyBridges_RockWall"]},
    ("cold", "Open"): {"bz": ["SparseArctic_Open", "Arctic_Open", "EastArctic_Open", "WestArctic_Open",
                              "TwistyBridges_Open"]},
}
LOOT_EXCLUDE = ("fragment", "supplycrate", "timecapsule", "leviathan", "databox", "techsite", "penguin")  # penguins: surface/ice only


# =====================================================================================================================
# octree codec (mirror of VoxelandData.OctNode / CompactOctree)

def is_below(t: int, d: int) -> bool:
    return (t > 0) if d == 0 else (d >= 126)


def decode_node(tb, nid=0):
    o = nid * 4
    c = tb[o + 2] | (tb[o + 3] << 8)
    if c == 0:
        return (tb[o], tb[o + 1], None)
    return (tb[o], tb[o + 1], [decode_node(tb, c + k) for k in range(8)])


def combine(ch):
    """OctNode.Collapse for one node whose children are built: collapse or cache the downsampled type."""
    if ch[0][2] is None and ch[1][2] is None and ch[2][2] is None and ch[3][2] is None and \
            ch[4][2] is None and ch[5][2] is None and ch[6][2] is None and ch[7][2] is None:
        below = above = False
        for c in ch:
            if is_below(c[0], c[1]):
                below = True
            else:
                above = True
        if not (below and above):
            first = -1
            for k in range(8):
                if ch[k][1] != 0:
                    first = k
                    break
            if first < 0:
                return (ch[0][0], ch[0][1], None)
            t0, d0 = ch[first][0], ch[first][1]
            ok = True
            for c in ch:
                if c[1] != 0 and (c[0] != t0 or c[1] != d0):
                    ok = False
                    break
            if ok:
                return (t0, d0, None)
    s = n = 0
    for c in ch:
        if c[1] != 0:
            s += c[1]
            n += 1
    if n == 0:
        return (ch[0][0], 0, ch)
    cnt = [0] * 8
    for i in range(8):
        c = ch[i]
        if not (c[0] > 0 and c[1] >= 126):
            continue
        for j in range(i + 1):
            if c[0] == ch[j][0]:
                cnt[j] += 1
                break
    num, b = 0, ch[0][0]
    for k in range(1, 8):
        if cnt[k] > num or (cnt[k] == num and ch[k][0] > b):
            num, b = cnt[k], ch[k][0]
    return (b, s // n, ch)


def recollapse(node):
    if node[2] is None:
        return node
    return combine([recollapse(c) for c in node[2]])


def serialize(root) -> bytes:
    recs = [None]

    def put(node, nid):
        if node[2] is None:
            recs[nid] = (node[0], node[1], 0)
            return
        first = len(recs)
        recs.extend([None] * 8)
        recs[nid] = (node[0], node[1], first)
        for k in range(8):
            put(node[2][k], first + k)

    put(root, 0)
    if len(recs) > 65535:
        raise ValueError(f"tree has {len(recs)} nodes (> 65535)")
    out = bytearray(len(recs) * 4)
    for i, (t, d, c) in enumerate(recs):
        out[i * 4:i * 4 + 4] = bytes((t, d, c & 0xFF, c >> 8))
    return bytes(out)


def split_trees(data: bytes, batch, grid) -> list:
    """[(tree_coord, node_bytes)] in file order; raises on a size mismatch."""
    (version,) = struct.unpack_from("<i", data, 0)
    if version < 4:
        raise ValueError(f"octree version {version} < 4")
    pos, out = 4, []
    for p, inside in tree_bounds_of(batch, grid):
        if not inside:
            continue
        if pos + 2 > len(data):
            raise ValueError("truncated node count")
        (n,) = struct.unpack_from("<H", data, pos)
        end = pos + 2 + n * 4
        if end > len(data):
            raise ValueError("tree past end of file")
        out.append((p, data[pos + 2:end]))
        pos = end
    if pos != len(data):
        raise ValueError(f"parse consumed {pos} of {len(data)} bytes")
    return out


def join_trees(trees, version=4) -> bytes:
    parts = [struct.pack("<i", version)]
    for _, tb in trees:
        parts.append(struct.pack("<H", len(tb) // 4))
        parts.append(tb)
    return b"".join(parts)


def column_tops(tb, ty, tops, types, stride, ox, oz, only=None):
    """Highest below-surface point per column (block y, float) and its type. tops/types are indexed
    (oz + z) * stride + (ox + x). The surface of a near voxel is estimated as y + 0.5 + dist."""
    if not tb:
        return
    st = [(0, 0, 0, 0, BPT)]
    base_y = ty * BPT
    while st:
        nid, x, y, z, s = st.pop()
        o = nid * 4
        t, d, c = tb[o], tb[o + 1], tb[o + 2] | (tb[o + 3] << 8)
        if c:
            h = s >> 1
            for k in range(8):
                st.append((c + k, x + (h if k & 4 else 0), y + (h if k & 2 else 0), z + (h if k & 1 else 0), h))
            continue
        if not is_below(t, d):
            continue
        # a near leaf of size s gives every voxel in it the same density: its surface is above the top voxel
        top = base_y + y + s if d == 0 else base_y + y + s - 0.5 + (d - 126) / 126.0
        for j in range(z, z + s):
            row = (oz + j) * stride + ox
            for i in range(x, x + s):
                k = row + i
                if only is not None and not only[k]:
                    continue
                if tops[k] < top:
                    tops[k] = top
                    types[k] = t


# =====================================================================================================================
# deterministic noise

def _hash(ix: int, iz: int, seed: int) -> float:
    h = (ix * 374761393 + iz * 668265263 + seed * 1442695041) & 0xFFFFFFFF
    h = ((h ^ (h >> 13)) * 1274126177) & 0xFFFFFFFF
    h ^= h >> 16
    return h / 4294967296.0


def vnoise(x: float, z: float, wl: float, seed: int) -> float:
    """Value noise in [0,1), smoothstep interpolation, wavelength wl."""
    fx, fz = x / wl, z / wl
    ix, iz = math.floor(fx), math.floor(fz)
    tx, tz = fx - ix, fz - iz
    tx, tz = tx * tx * (3 - 2 * tx), tz * tz * (3 - 2 * tz)
    a, b = _hash(ix, iz, seed), _hash(ix + 1, iz, seed)
    c, d = _hash(ix, iz + 1, seed), _hash(ix + 1, iz + 1, seed)
    return (a + (b - a) * tx) + ((c + (d - c) * tx) - (a + (b - a) * tx)) * tz


def smoothstep(e0: float, e1: float, v: float) -> float:
    if v <= e0:
        return 0.0
    if v >= e1:
        return 1.0
    t = (v - e0) / (e1 - e0)
    return t * t * (3 - 2 * t)


def make_canyons(seed: int, xs: list[float]) -> list[dict]:
    """A few sinuous north-south canyons (world x positions), the natural swim routes north."""
    out = []
    for k, x0 in enumerate(xs):
        out.append({"x0": x0, "a1": 40 + 40 * _hash(k, 1, seed), "w1": 500 + 400 * _hash(k, 2, seed),
                    "p1": 6.283 * _hash(k, 3, seed), "a2": 12 + 15 * _hash(k, 4, seed),
                    "w2": 160 + 120 * _hash(k, 5, seed), "p2": 6.283 * _hash(k, 6, seed),
                    "depth": 35 + 25 * _hash(k, 7, seed), "half": 28 + 20 * _hash(k, 8, seed)})
    return out


def detail_height(wx: float, wz: float, P: dict) -> tuple[float, float]:
    """Procedural relief (metres) at world (x, z) and an outcrop weight 0..1 (rock type)."""
    seed = P["seed"]
    # low-frequency hills
    h = 30.0 * (vnoise(wx, wz, 520.0, seed) - 0.5) * 2 + 10.0 * (vnoise(wx, wz, 170.0, seed + 1) - 0.5) * 2
    h += 3.0 * (vnoise(wx, wz, 45.0, seed + 2) - 0.5) * 2
    # a few ridges: ridged noise, masked so only some areas get them
    m = smoothstep(0.55, 0.75, vnoise(wx, wz, 900.0, seed + 3))
    if m > 0:
        r = 1.0 - abs(vnoise(wx, wz, 330.0, seed + 4) * 2 - 1)
        h += m * 45.0 * r * r * r
    # canyons
    for c in P["canyons"]:
        cx = c["x0"] + c["a1"] * math.sin(6.283 * wz / c["w1"] + c["p1"]) + c["a2"] * math.sin(6.283 * wz / c["w2"] + c["p2"])
        dd = abs(wx - cx)
        if dd < c["half"]:
            q = dd / c["half"]
            h -= c["depth"] * (1 - q * q) ** 2
    # rocky outcrops on a jittered 110 m grid
    g = 110.0
    gx, gz = math.floor(wx / g), math.floor(wz / g)
    rock = 0.0
    for ix in (gx - 1, gx, gx + 1):
        for iz in (gz - 1, gz, gz + 1):
            if _hash(ix, iz, seed + 10) > 0.33:
                continue
            ox = (ix + 0.15 + 0.7 * _hash(ix, iz, seed + 11)) * g
            oz = (iz + 0.15 + 0.7 * _hash(ix, iz, seed + 12)) * g
            rad = 9 + 14 * _hash(ix, iz, seed + 13)
            d = math.hypot(wx - ox, wz - oz)
            if d < rad:
                hh = 10 + 22 * _hash(ix, iz, seed + 14)
                w = min(1.0, (1 - d / rad) * 2.2)
                h += hh * w
                rock = max(rock, w)
    return h, rock


# =====================================================================================================================
# encode worker

_W = {}


def _worker_init(params):
    _W.clear()
    _W.update(params)


def load_batch(b, srcs, dst_grid):
    """Original merged content of dst batch b: [(tree_coord, bytes)] or None if no file."""
    src = srcs.get(b)
    if src is None:
        return None
    path, sb, sg, remap = src
    data = regrid_octree(Path(path).read_bytes(), sb, sg, b, dst_grid)
    if remap is not None:
        data = apply_remap(data, remap)
    return split_trees(data, b, dst_grid)


def heights_task(args):
    bx, bz, ys = args
    srcs, grid = _W["srcs"], _W["grid"]
    tops = array("f", [NONE_H]) * (BPB * BPB)
    types = bytearray(BPB * BPB)
    for by in ys:
        trees = load_batch((bx, by, bz), srcs, grid)
        if not trees:
            continue
        for (tx, ty, tz), tb in trees:
            column_tops(tb, ty, tops, types, BPB, (tx - bx * TPB) * BPT, (tz - bz * TPB) * BPT)
    return bx, bz, tops, types


def _bil(grid, nx, nz, cell, x, z):
    fx, fz = (x - cell / 2) / cell, (z - cell / 2) / cell
    ix, iz = math.floor(fx), math.floor(fz)
    tx, tz = fx - ix, fz - iz
    ix0, iz0 = min(max(ix, 0), nx - 1), min(max(iz, 0), nz - 1)
    ix1, iz1 = min(max(ix + 1, 0), nx - 1), min(max(iz + 1, 0), nz - 1)
    a, b = grid[iz0 * nx + ix0], grid[iz0 * nx + ix1]
    c, d = grid[iz1 * nx + ix0], grid[iz1 * nx + ix1]
    return (a + (b - a) * tx) + ((c + (d - c) * tx) - (a + (b - a) * tx)) * tz


def zone_u(x_block: int, z_block: int) -> float:
    c = min(max(x_block // 4, 0), 1023)
    zs, zn = _W["zs"][c], _W["zn"][c]
    return (z_block / 4.0 - zs) / max(8.0, zn - zs)


def pick_type(x: int, z: int, reach: float, rock: float, u: float, src_t: int, d: int) -> int:
    P = _W
    region = "sn" if z < PALETTE_BOUNDARY_Z else "bz"
    valid = P["valid_sn"] if region == "sn" else P["valid_bz"]
    # within 16 m of an existing edge, dither towards the neighbour's own surface type
    if src_t and d < 16 and valid[src_t] and _hash(x, z, P["seed"] + 30) < (1 - d / 16.0) * 0.85:
        return src_t
    uj = u + 0.07 * (vnoise(x, z, 60.0, P["seed"] + 31) - 0.5) * 2
    zone = "warm" if uj < 1 / 3 else ("temperate" if uj < 2 / 3 else "cold")
    if region == "bz" and uj > 0.82:
        zone = "arctic"
    if region == "sn" and zone == "arctic":
        zone = "cold"
    tbl = TYPES[region][zone]
    if reach > STEEP_REACH or rock > 0.35:
        return tbl["steep"]
    if "flat2" in tbl and vnoise(x, z, 35.0, P["seed"] + 32) > 0.6:
        return tbl["flat2"]
    return tbl["flat"]


def band_heights(bx, bz, sl):
    """Generated heights (block y), reach and surface type for the batch footprint + 1 column margin."""
    P = _W
    W = sl["w"]
    M = W + 2                      # row stride (x); rows (z) are always BPB + 2
    hm = array("f", [0.0]) * (M * (BPB + 2))
    rockm = array("f", [0.0]) * (M * (BPB + 2))
    x0, z0 = bx * BPB - 1, bz * BPB - 1
    for j in range(BPB + 2):
        z = z0 + j
        for i in range(M):
            x = x0 + i
            k = j * M + i
            base = _bil(P["g8"], P["g8nx"], P["g8nz"], MEMBRANE, x, z - Z0)
            d = sl["d"][k]
            # thermocline shelf: a broad rise through the middle of the band, strongest in the temperate zone
            u = min(1.0, max(0.0, zone_u(x, z)))
            base += SHELF_RISE * math.sin(math.pi * u) ** 1.5 * (0.45 + 0.55 * vnoise(x, z, 700.0, P["seed"] + 20)) *                 smoothstep(0.0, float(BFS_MAX), float(d))
            fade = smoothstep(8.0, float(DETAIL_FADE), float(d))
            det, rock = detail_height(x + LAND_ORIGIN[0], z + LAND_ORIGIN[2], P)
            hg = base + det * fade
            hg = min(hg, max(base, SEA_Y - 30.0))
            hg -= RIM_DROP * (1.0 - smoothstep(0.0, RIM_WIDTH, float(sl["do"][k])))   # rim towards the open void
            hg = min(max(hg, Y_FLOOR + 32.0), SEA_Y - 6.0)        # the generated part stays under water ...
            hs, dt = sl["sh"][k], sl["dt"][k]
            if hs > 0 and dt < SEAM_BLEND:                          # ... but follows a shore up near the edge
                w = smoothstep(0.0, 1.0, (dt - 1) / (SEAM_BLEND - 1.0))
                hg = hs + (hg - hs) * w
            hm[k] = max(hg, Y_FLOOR + 32.0)
            rockm[k] = rock * fade
    out_h = array("f", [NONE_H]) * (BPB * BPB)
    out_r = array("f", [1.0]) * (BPB * BPB)
    out_t = bytearray(BPB * BPB)
    for j in range(BPB):
        for i in range(W):
            k = (j + 1) * M + (i + 1)
            if not sl["mask"][k]:
                continue
            gx = (hm[k + 1] - hm[k - 1]) * 0.5
            gz = (hm[k + M] - hm[k - M]) * 0.5
            reach = math.sqrt(1 + gx * gx + gz * gz)
            x, z = bx * BPB + i, bz * BPB + j
            o = j * BPB + i
            out_h[o] = hm[k]
            out_r[o] = reach
            out_t[o] = pick_type(x, z, reach, rockm[k], zone_u(x, z), sl["st"][k], sl["dt"][k])
    return out_h, out_r, out_t


class TreeBuilder:
    """Builds one tree from original content (non-band columns, band columns below Y_FLOOR) and the band heightfield."""

    def __init__(self, tc, orig, bx, bz, h, r, t):
        self.tx, self.ty, self.tz = tc
        self.orig = orig
        self.ybase = self.ty * BPT
        lx0, lz0 = (self.tx - bx * TPB) * BPT, (self.tz - bz * TPB) * BPT
        self.h, self.r, self.t = h, r, t
        self.cols = [(lz0 + j) * BPB + lx0 for j in range(BPT)]  # row base per local z
        # pyramids: level s -> dict arrays of (32/s)^2: band count, max(h+r), min(h-r)
        self.pc, self.phi, self.plo = {}, {}, {}
        n = BPT
        cnt, hi, lo = [0] * (n * n), [-1e9] * (n * n), [1e9] * (n * n)
        for j in range(n):
            rb = self.cols[j]
            for i in range(n):
                hv = h[rb + i]
                if hv != NONE_H:
                    cnt[j * n + i] = 1
                    rv = r[rb + i]
                    hi[j * n + i] = hv + rv
                    lo[j * n + i] = hv - rv
        self.pc[1], self.phi[1], self.plo[1] = cnt, hi, lo
        s = 1
        while s < BPT:
            m = n // 2
            c2, h2, l2 = [0] * (m * m), [-1e9] * (m * m), [1e9] * (m * m)
            for j in range(m):
                for i in range(m):
                    a = [(2 * j) * n + 2 * i, (2 * j) * n + 2 * i + 1, (2 * j + 1) * n + 2 * i, (2 * j + 1) * n + 2 * i + 1]
                    c2[j * m + i] = sum(cnt[q] for q in a)
                    h2[j * m + i] = max(hi[q] for q in a)
                    l2[j * m + i] = min(lo[q] for q in a)
            s *= 2
            n = m
            cnt, hi, lo = c2, h2, l2
            self.pc[s], self.phi[s], self.plo[s] = cnt, hi, lo
        self.any_band = self.pc[BPT][0] > 0

    def orig_find(self, x, y, z, s):
        tb = self.orig
        if not tb:
            return (0, 0, None)
        nid, size, ox, oy, oz = 0, BPT, 0, 0, 0
        while True:
            o = nid * 4
            c = tb[o + 2] | (tb[o + 3] << 8)
            if c == 0:
                return (tb[o], tb[o + 1], None)
            if size == s:
                return decode_node(tb, nid)
            half = size >> 1
            k = 0
            if x >= ox + half:
                k |= 4
                ox += half
            if y >= oy + half:
                k |= 2
                oy += half
            if z >= oz + half:
                k |= 1
                oz += half
            nid, size = c + k, half

    def voxel(self, x, y, z):
        col = self.cols[z] + x
        hv = self.h[col]
        ya = self.ybase + y
        if hv == NONE_H or ya < Y_FLOOR:
            return self.orig_find(x, y, z, 1)
        dist = (hv - (ya + 0.5)) / self.r[col]
        t = self.t[col]
        if dist > 1.0:
            return (t, 0, None)
        if dist < -1.0:
            return (0, 0, None)
        d = math.floor(dist * 126) + 126
        if d <= 0:
            return (0, 0, None)
        return (t if dist >= 0 else 0, d, None)

    def node(self, x, y, z, s):
        lvl = BPT // s
        q = (z // s) * lvl + (x // s)
        cnt = self.pc[s][q]
        ya = self.ybase + y
        if cnt == 0:
            return self.orig_find(x, y, z, s)
        if cnt == s * s:
            if ya + s <= Y_FLOOR:
                return self.orig_find(x, y, z, s)
            if ya >= Y_FLOOR:
                if ya + 0.5 > self.phi[s][q]:
                    return (0, 0, None)
                if ya + s - 0.5 < self.plo[s][q]:
                    return (self.t[self.cols[z] + x], 0, None)
        if s == 1:
            return self.voxel(x, y, z)
        hs = s >> 1
        return combine([self.node(x + (hs if k & 4 else 0), y + (hs if k & 2 else 0), z + (hs if k & 1 else 0), hs)
                        for k in range(8)])

    def build(self) -> bytes:
        return serialize(self.node(0, 0, 0, BPT))


def encode_task(args):
    bx, bz, ys, sl = args
    P = _W
    grid, srcs = P["grid"], P["srcs"]
    h, r, t = band_heights(bx, bz, sl)
    W = sl["w"]
    res = {"bx": bx, "bz": bz, "files": [], "trees_rebuilt": 0, "trees_copied": 0, "type_errors": Counter(),
           "nodes_max": 0, "h": h, "t": t, "verify": None}
    new_tops = array("f", [NONE_H]) * (BPB * BPB)
    new_types = bytearray(BPB * BPB)
    only = bytearray(1 if h[k] != NONE_H else 0 for k in range(BPB * BPB))
    for by in ys:
        b = (bx, by, bz)
        orig = load_batch(b, srcs, grid)
        orig_map = dict(orig) if orig else {}
        out, changed = [], False
        for tc, inside in tree_bounds_of(b, grid):
            if not inside:
                continue
            ob = orig_map.get(tc, b"")
            tbd = TreeBuilder(tc, ob, bx, bz, h, r, t)
            if not tbd.any_band:
                nb = ob                      # byte-exact copy (a padded tree stays a 0-node record)
                res["trees_copied"] += 1
            else:
                nb = tbd.build()
                res["trees_rebuilt"] += 1
                res["nodes_max"] = max(res["nodes_max"], len(nb) // 4)
                valid = P["valid_sn"] if tc[2] * BPT < PALETTE_BOUNDARY_Z else P["valid_bz"]
                for o in range(0, len(nb), 4):
                    if not valid[nb[o]]:
                        res["type_errors"][(tc[2] * BPT >= PALETTE_BOUNDARY_Z, nb[o])] += 1
                column_tops(nb, tc[1], new_tops, new_types, BPB, (tc[0] - bx * TPB) * BPT, (tc[2] - bz * TPB) * BPT, only)
            if (nb or EMPTY_TREE) != (ob or EMPTY_TREE):
                changed = True
            out.append((tc, nb))
        all_empty = all((nb or EMPTY_TREE) == EMPTY_TREE for _, nb in out)
        data = join_trees(out)
        res["files"].append({"batch": b, "orig": orig is not None, "changed": changed, "empty": all_empty,
                             "data": data if (changed and not (orig is None and all_empty)) else None})
    # verification: decoded top of the new octrees vs the intended height, columns with gentle slopes
    diffs, worst = [], None
    for k in range(BPB * BPB):
        if h[k] != NONE_H and r[k] < 1.15:
            dv = abs(new_tops[k] - h[k]) if new_tops[k] != NONE_H else 999.0
            diffs.append(dv)
            if worst is None or dv > worst[0]:
                worst = (dv, bx * BPB + k % BPB + LAND_ORIGIN[0], bz * BPB + k // BPB + LAND_ORIGIN[2],
                         round(h[k] - SEA_Y, 2), round(new_tops[k] - SEA_Y, 2), round(r[k], 3))
    diffs.sort()
    res["verify"] = {"columns": len(diffs), "max": diffs[-1] if diffs else 0.0,
                     "p99": diffs[int(len(diffs) * 0.99)] if diffs else 0.0, "worst": worst}
    res["w"] = W
    return res


# =====================================================================================================================
# protobuf writing (entity cells)

def pb_varint(v: int) -> bytes:
    out = bytearray()
    while True:
        b = v & 0x7F
        v >>= 7
        if v:
            out.append(b | 0x80)
        else:
            out.append(b)
            return bytes(out)


def pb_int(f: int, v: int) -> bytes:
    return pb_varint(f << 3) + pb_varint(v)


def pb_bytes(f: int, b: bytes) -> bytes:
    return pb_varint((f << 3) | 2) + pb_varint(len(b)) + b


def pb_f32(f: int, v: float) -> bytes:
    return pb_varint((f << 3) | 5) + struct.pack("<f", v)


def pb_lp(b: bytes) -> bytes:
    return pb_varint(len(b)) + b


def pb_vec(f: int, v) -> bytes:
    return pb_bytes(f, pb_f32(1, v[0]) + pb_f32(2, v[1]) + pb_f32(3, v[2]))


def pb_quat(f: int, q) -> bytes:
    return pb_bytes(f, pb_f32(1, q[0]) + pb_f32(2, q[1]) + pb_f32(3, q[2]) + pb_f32(4, q[3]))


def god(obj_id: str, class_id: str, parent: str | None) -> bytes:
    """GameObjectData in the field order the shipped cells use."""
    b = pb_int(1, 0) + pb_int(2, 1) + pb_int(3, 0) + pb_bytes(4, b"Untagged") + pb_bytes(6, obj_id.encode()) + \
        pb_bytes(7, class_id.encode())
    if parent:
        b += pb_bytes(8, parent.encode())
    return b + pb_int(9, 0) + pb_int(10, 0)


def transform(pos, rot=(0.0, 0.0, 0.0, 1.0)) -> bytes:
    return pb_vec(1, pos) + pb_quat(2, rot) + pb_vec(3, (1.0, 1.0, 1.0))


def comp_header(name: str) -> bytes:
    return pb_bytes(1, name.encode()) + pb_int(2, 1)


def slot_cell_blob(cell_key, centre, slots) -> bytes:
    """serialData of a generated cell: CellRoot at the cell centre (world) + one EntitySlotsPlaceholder child."""
    ns = uuid.UUID("6f1c7b52-7d1e-4c55-9a43-2c1d7a2f0b11")
    rid = str(uuid.uuid5(ns, "root-%d-%d-%d-%d-%d-%d" % cell_key))
    cid = str(uuid.uuid5(ns, "slots-%d-%d-%d-%d-%d-%d" % cell_key))
    body = pb_int(1, 1)
    for s in slots:
        sd = pb_int(1, 1) + pb_int(2, s["biome"]) + pb_int(3, s["allowed"]) + pb_f32(4, s["density"]) + \
            pb_vec(5, s["local"]) + pb_quat(6, s["rot"])
        body += pb_bytes(2, sd)
    out = pb_lp(pb_int(1, STREAM_SIGNATURE) + pb_int(2, 4))
    out += pb_lp(pb_int(1, 2))
    out += pb_lp(god(rid, CELL_ROOT_CLASS, None)) + pb_lp(pb_int(1, 1))
    out += pb_lp(comp_header("UnityEngine.Transform")) + pb_lp(transform(centre))
    out += pb_lp(god(cid, SLOTS_CLASS, rid)) + pb_lp(pb_int(1, 2))
    out += pb_lp(comp_header("UnityEngine.Transform")) + pb_lp(transform((0.0, 0.0, 0.0)))
    out += pb_lp(comp_header("EntitySlotsPlaceholder")) + pb_lp(body)
    return out


def cell_header(cell_id, level, data_len, version) -> bytes:
    b = pb_bytes(1, pb_int(1, cell_id[0]) + pb_int(2, cell_id[1]) + pb_int(3, cell_id[2])) + pb_int(2, level) + \
        pb_int(3, data_len) + pb_int(4, 0) + pb_int(5, 0)
    if version >= 10:
        b += pb_int(6, 0)
    return b


def read_cells_raw(b: bytes):
    """CellsCache file -> (version, [{id, level, header, blob, lens}])."""
    from shift_world_entities import fields, ints, lp
    end = len(b)
    h, _, i = lp(b, 0, end)
    hd = ints(h)
    cells = []
    for _ in range(hd.get(2, 0)):
        ch, _, i = lp(b, i, end)
        c = {"id": (0, 0, 0), "level": 0, "lens": [0, 0, 0], "header": ch}
        for f, w, v, _ in fields(ch):
            if f == 1 and w == 2:
                iv = ints(v)
                c["id"] = (iv.get(1, 0), iv.get(2, 0), iv.get(3, 0))
            elif f == 2:
                c["level"] = v
            elif f in (3, 4, 5):
                c["lens"][f - 3] = v
        n = sum(c["lens"])
        c["blob"] = b[i:i + n]
        i += n
        cells.append(c)
    if i != end:
        raise ValueError(f"{end - i} trailing bytes in cells file")
    return hd.get(1, 10), cells


def write_cells_raw(version: int, cells) -> bytes:
    out = pb_lp(pb_int(1, version) + pb_int(2, len(cells)))
    for c in cells:
        out += pb_lp(c["header"]) + c["blob"]
    return out


VARIANTS: dict = {}   # BZ classId -> variant id (data/bz_aa/variants.json from tools/bz_variants.py), set in main


def load_variants(plugin: Path) -> dict:
    p = plugin / "data" / "bz_aa" / "variants.json"
    if not p.is_file():
        return {}
    return {v["classId"]: vid for vid, v in json.loads(p.read_text(encoding="utf-8"))["variants"].items()}


def shifted_bz_cells(path: Path, dz: float) -> bytes:
    """BZ cells file as the world folder holds it: parentless roots moved north (shift_world_entities.py) and
    shared classIds replaced by their BZ variant ids (bz_variants.py; same length, so a plain byte replace)."""
    from shift_world_entities import parse_cells, shift_z
    b = path.read_bytes()
    info = parse_cells(b)
    offs = [r[1] for c in info["cells"] for r in c["roots"]]
    buf = bytearray(b)
    shift_z(buf, offs, dz)
    out = bytes(buf)
    for old, new in VARIANTS.items():
        ob = old.encode("ascii")
        if ob in out:
            out = out.replace(ob, new.encode("ascii"))
    return out


def quat_mul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return (aw * bx + ax * bw + ay * bz - az * by, aw * by - ax * bz + ay * bw + az * bx,
            aw * bz + ax * by - ay * bx + az * bw, aw * bw - ax * bx - ay * by - az * bz)


def up_to_normal(n):
    x, y, z = n[2], 0.0, -n[0]
    w = 1.0 + n[1]
    l = math.sqrt(x * x + y * y + z * z + w * w)
    return (x / l, y / l, z / l, w / l)


# =====================================================================================================================
# main pipeline

def merged_biome_map(sn_world: Path, bz_world: Path, z_blocks: int, bz_z_block: int):
    """Same result as build_world_grid.merge_biomes, in memory."""
    sn_map, bz_map = (sn_world / "biomeMap.bin").read_bytes(), (bz_world / "biomeMap.bin").read_bytes()
    sw, sh = sn_map[-2] * 64, sn_map[-1] * 64
    bw, bh = bz_map[-2] * 64, bz_map[-1] * 64
    if sw != bw:
        die("biome map widths differ")
    f = 4096 // sw
    sn_names = [r for r in (sn_world / "biomes.csv").read_text(encoding="utf-8").splitlines()[1:] if r.strip()]
    bz_names = [r for r in (bz_world / "biomes.csv").read_text(encoding="utf-8").splitlines()[1:] if r.strip()]
    header = (sn_world / "biomes.csv").read_text(encoding="utf-8").splitlines()[0]
    off = len(sn_names)
    height = -(-(z_blocks // f) // 64) * 64
    start = bz_z_block // f
    out = bytearray([sn_names.index("void")]) * (sw * height)
    out[0:sw * sh] = sn_map[:sw * sh]
    for r in range(bh):
        if start + r >= height:
            break
        out[(start + r) * sw:(start + r + 1) * sw] = bytes(b + off for b in bz_map[r * sw:(r + 1) * sw])
    return out, sw, height, f, header, sn_names + bz_names, start


def load_palettes(plugin: Path, tsv: Path | None = None):
    tsv = tsv or plugin / "palette_Subnautica.tsv"
    pj = plugin / "data" / "bz_palette" / "palette.json"
    if not tsv.is_file():
        die(f"{tsv} missing (run tools/extract_sn_palette.py --tsv, or pass --sn-palette)")
    if not pj.is_file():
        die(f"{pj} missing (run tools/extract_bz_palette.py)")
    sn = {}
    for line in tsv.read_text(encoding="utf-8").splitlines()[1:]:
        c = line.split("\t")
        if c and c[0].isdigit() and len(c) > 1 and c[1] not in ("<null>", "") and int(c[0]) > 0:
            sn[int(c[0])] = c[1]
    bz = {int(t["id"]): t["name"] for t in json.loads(pj.read_text(encoding="utf-8"))["types"] if 0 < int(t["id"]) < 255}
    valid_sn = bytearray(256)
    valid_bz = bytearray(256)
    valid_sn[0] = valid_bz[0] = 1
    for k in sn:
        valid_sn[k] = 1
    for k in bz:
        valid_bz[k] = 1
    for region, zones in TYPES.items():
        names = sn if region == "sn" else bz
        for zone, tbl in zones.items():
            for role, tid in tbl.items():
                if tid not in names:
                    die(f"type {tid} ({region}/{zone}/{role}) is not a valid {region.upper()} palette slot")
    return sn, bz, bytes(valid_sn), bytes(valid_bz)


def sor_solve(vals, kind, nx, nz, iters, omega=1.8):
    """Gauss-Seidel/SOR for Laplace's equation on cells with kind 0. kind 1 = fixed height (Dirichlet), kind 2 =
    open edge (zero gradient: left out of the average), outside the grid counts as open."""
    band, nb = [], []
    for k in range(nx * nz):
        if kind[k]:
            continue
        i, j = k % nx, k // nx
        ns = tuple(q for q, ok in ((k - 1, i > 0), (k + 1, i < nx - 1), (k - nx, j > 0), (k + nx, j < nz - 1))
                   if ok and kind[q] != 2)
        if ns:
            band.append(k)
            nb.append(ns)
    for _ in range(iters):
        for k, ns in zip(band, nb):
            s = 0.0
            for q in ns:
                s += vals[q]
            vals[k] += omega * (s / len(ns) - vals[k])


def membrane(tops, mask8, nx8, nz8, cell):
    """Harmonic height field over the band (8 m cells). Cells next to the band hold the mean height of their terrain
    (Dirichlet) when it is shallower than DEEP_LIMIT; cells without terrain or with deep void floor are open edges."""
    vals = [0.0] * (nx8 * nz8)
    kind = bytearray(nx8 * nz8)           # 0 band, 1 fixed, 2 open
    fixed_vals = []
    for j in range(nz8):
        for i in range(nx8):
            k = j * nx8 + i
            if mask8[k]:
                continue
            kind[k] = 2
            near = False
            for jj in range(max(0, j - 2), min(nz8, j + 3)):
                for ii in range(max(0, i - 2), min(nx8, i + 3)):
                    if mask8[jj * nx8 + ii]:
                        near = True
            if not near:
                continue                     # only cells near the band are read (fine and coarse grid)
            s = n = 0
            for zz in range(j * cell, (j + 1) * cell):
                row = zz * NX
                for xx in range(i * cell, (i + 1) * cell):
                    v = tops[row + xx]
                    if v != NONE_H:
                        s += v
                        n += 1
            if n >= cell * cell // 4 and s / n > DEEP_LIMIT:
                kind[k] = 1
                vals[k] = s / n
                fixed_vals.append(s / n)
    fallback = sum(fixed_vals) / len(fixed_vals) if fixed_vals else SEA_Y - 500.0
    # initial guess: linear along z between the fixed ends of each run (open end -> the other end's value)
    for i in range(nx8):
        j = 0
        while j < nz8:
            if kind[j * nx8 + i]:
                j += 1
                continue
            j0 = j
            while j < nz8 and not kind[j * nx8 + i]:
                j += 1
            a = vals[(j0 - 1) * nx8 + i] if j0 > 0 and kind[(j0 - 1) * nx8 + i] == 1 else None
            b = vals[j * nx8 + i] if j < nz8 and kind[j * nx8 + i] == 1 else None
            a = a if a is not None else (b if b is not None else fallback)
            b = b if b is not None else a
            for q in range(j0, j):
                t = (q - j0 + 1) / (j - j0 + 1)
                vals[q * nx8 + i] = a + (b - a) * t
    # coarse pass at 2x cell, then refine
    cx, cz = nx8 // 2, nz8 // 2
    cv = [0.0] * (cx * cz)
    ck = bytearray(cx * cz)
    for j in range(cz):
        for i in range(cx):
            ks = [(2 * j) * nx8 + 2 * i, (2 * j) * nx8 + 2 * i + 1, (2 * j + 1) * nx8 + 2 * i, (2 * j + 1) * nx8 + 2 * i + 1]
            cv[j * cx + i] = sum(vals[k] for k in ks) / 4
            fk = [k for k in ks if kind[k] == 1]
            ok = [k for k in ks if kind[k] == 2]
            if len(fk) >= 2:
                ck[j * cx + i] = 1
                cv[j * cx + i] = sum(vals[k] for k in fk) / len(fk)
            elif len(fk) + len(ok) >= 2:
                ck[j * cx + i] = 2
    sor_solve(cv, ck, cx, cz, 500)
    for j in range(nz8):
        for i in range(nx8):
            k = j * nx8 + i
            if not kind[k]:
                vals[k] = cv[min(j // 2, cz - 1) * cx + min(i // 2, cx - 1)]
    sor_solve(vals, kind, nx8, nz8, 300)
    return vals


def bfs_from_edges(mask, tops, types):
    """Multi-source BFS from the non-band columns next to the band, up to BFS_MAX steps into it.
    Returns per column: distance to any edge (255 = farther), distance to an edge column WITH terrain, and that
    terrain column's height and surface type (the seam target). Terrain seeds are separate so an open edge (no
    terrain beside it) never hides a terrain neighbour."""
    n = NX * NZ
    seeds_t, seeds_o = [], []
    for z in range(NZ):
        row = z * NX
        for x in range(NX):
            k = row + x
            if mask[k]:
                continue
            if (x > 0 and mask[k - 1]) or (x < NX - 1 and mask[k + 1]) or (z > 0 and mask[k - NX]) or (z < NZ - 1 and mask[k + NX]):
                (seeds_t if tops[k] != NONE_H and tops[k] > DEEP_LIMIT else seeds_o).append(k)

    def run(seeds, sh=None, st=None):
        dist = bytearray([255]) * n
        q = deque()
        for k in seeds:
            dist[k] = 0
            if sh is not None:
                sh[k] = tops[k]
                st[k] = types[k]
            q.append(k)
        while q:
            k = q.popleft()
            d = dist[k] + 1
            if d > BFS_MAX:
                continue
            x = k % NX
            for nk in (k - 1 if x > 0 else -1, k + 1 if x < NX - 1 else -1, k - NX if k >= NX else -1, k + NX if k + NX < n else -1):
                if nk >= 0 and mask[nk] and dist[nk] == 255:
                    dist[nk] = d
                    if sh is not None:
                        sh[nk] = sh[k]
                        st[nk] = st[k]
                    q.append(nk)
        return dist

    sh = array("f", [NONE_H]) * n
    st = bytearray(n)
    dist_t = run(seeds_t, sh, st)
    dist_o = run(seeds_o)
    dist_a = bytearray(min(a, b) for a, b in zip(dist_t, dist_o))
    return dist_a, dist_t, dist_o, sh, st


def smooth_seam_targets(sh, dist_t):
    """Seam target = average of the edge heights within a box of radius dist_t // 2 (the edge column itself keeps
    its neighbour's exact height). Removes the jumps a nearest-seed copy makes where the original edge is jagged."""
    W1 = NX + 1
    S = array("d", bytes(8 * W1 * (NZ + 1)))
    C = array("d", bytes(8 * W1 * (NZ + 1)))
    for z in range(NZ):
        rs = rc = 0.0
        row, o, p = z * NX, (z + 1) * W1, z * W1
        for x in range(NX):
            k = row + x
            if dist_t[k] == 0:
                rs += sh[k]
                rc += 1.0
            S[o + x + 1] = S[p + x + 1] + rs
            C[o + x + 1] = C[p + x + 1] + rc
    out = array("f", sh)
    for z in range(NZ):
        row = z * NX
        for x in range(NX):
            k = row + x
            d = dist_t[k]
            if d < 2 or d > SEAM_BLEND:
                continue
            r = d
            x0, x1, z0, z1 = max(0, x - r), min(NX, x + r + 1), max(0, z - r), min(NZ, z + r + 1)
            c = C[z1 * W1 + x1] - C[z0 * W1 + x1] - C[z1 * W1 + x0] + C[z0 * W1 + x0]
            if c > 0:
                out[k] = (S[z1 * W1 + x1] - S[z0 * W1 + x1] - S[z1 * W1 + x0] + S[z0 * W1 + x0]) / c
    return out


def sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()[:16]


def selftest(srcs, grid, n_files=60) -> dict:
    import random
    rnd = random.Random(7)
    keys = sorted(srcs)
    rnd.shuffle(keys)
    ok = bad = 0
    for b in keys[:n_files]:
        for _, tb in load_batch(b, srcs, grid):
            if not tb:
                continue
            if serialize(recollapse(decode_node(tb))) == tb:
                ok += 1
            else:
                bad += 1
    return {"trees": ok + bad, "byte_identical": ok, "different": bad}


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install (base game)")
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install (read-only)")
    ap.add_argument("--plugin", type=Path, help="plugin folder (default <SN>/BepInEx/plugins/TaleOfTwoWaters)")
    ap.add_argument("--sn-palette", type=Path,
                    help="SN palette TSV (id, name, ...; tools/extract_sn_palette.py --tsv or the plugin's live dump); "
                         "default <plugin>/palette_Subnautica.tsv")
    ap.add_argument("--seed", type=int, default=4546)
    ap.add_argument("--jobs", type=int, default=max(1, min(16, (os.cpu_count() or 2) - 1)))
    ap.add_argument("--report", type=Path, default=REPO / "reports" / "transition")
    ap.add_argument("--no-entities", action="store_true", help="do not generate loot slot cells")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--selftest", action="store_true", help="only check the octree codec on shipped trees")
    ap.add_argument("--check", action="store_true",
                    help="only run the decoded-octree check (floating solid per LOD, verified test points) on the files "
                         "already in the plugin folder")
    a = ap.parse_args()
    t_start = time.time()

    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    plugin = (a.plugin or (a.sn / "BepInEx" / "plugins" / "TaleOfTwoWaters")).resolve()
    VARIANTS.update(load_variants(plugin))
    for d in (sn_data, bz_data):
        if is_inside(plugin, d):
            die("--plugin must not be inside a game's data folder")
    if is_inside(plugin, a.bz):
        die("--plugin must not be inside the Below Zero install")
    world = plugin / "world"
    gm_path = world / "grid_manifest.json"
    if not gm_path.is_file():
        die(f"{gm_path} missing: run tools/build_world_grid.py --bz first")
    gm = json.loads(gm_path.read_text())
    if not gm.get("bz"):
        die("the world grid was built without --bz")
    grid = tuple(gm["grid_trees"])
    zshift = int(gm["bz"]["z_shift_batches"])
    if grid[2] * BPT < Z1 or zshift * BPB > PALETTE_BOUNDARY_Z + BPB or zshift * BPB < PALETTE_BOUNDARY_Z:
        die(f"unexpected grid {grid} / z shift {zshift}")
    remap = None
    if gm.get("remap"):
        m = json.loads(Path(gm["remap"]).read_text())
        remap = bytes(int(m.get(str(i), i)) for i in range(256))

    sn_oct, bz_oct = find_octree_dir(sn_data), find_octree_dir(bz_data)
    sn_grid, bz_grid = read_index(sn_oct.parent / "index.txt")["trees"], read_index(bz_oct.parent / "index.txt")["trees"]
    nb = tuple(-(-g // TPB) for g in grid)
    srcs = {}
    for bx in range(nb[0]):
        for by in range(nb[1]):
            for bz in range(REGION_BZ[0], REGION_BZ[1] + 1):
                if bz < zshift:
                    p = sn_oct / f"compiled-batch-{bx}-{by}-{bz}.optoctrees"
                    if p.is_file():
                        srcs[(bx, by, bz)] = (str(p), (bx, by, bz), sn_grid, None)
                else:
                    p = bz_oct / f"compiled-batch-{bx}-{by}-{bz - zshift}.optoctrees"
                    if p.is_file():
                        srcs[(bx, by, bz)] = (str(p), (bx, by, bz - zshift), bz_grid, remap)

    if a.selftest:
        print(json.dumps(selftest(srcs, grid), indent=1))
        return
    if a.check:
        b18 = world / sn_oct.parent.name
        man = json.loads((world / "transition_manifest.json").read_text())
        names = (b18 / "biomes.csv").read_text(encoding="utf-8").splitlines()[1:]
        bdoc_p = plugin / "data" / "transition" / "transition_band.json"
        edges = None
        if bdoc_p.is_file():
            edges = json.loads(bdoc_p.read_text()).get("edges (block z of first / last generated column per block x from x0)")
        chk = octree_check(b18 / "CompiledOctreesCache", grid, man["band"], (b18 / "biomeMap.bin").read_bytes(),
                           [n.strip() for n in names if n.strip()], a.jobs, edges)
        out = {"floating_solid": chk["report"], "test_points": verified_points(chk, man["band"])}
        a.report.mkdir(parents=True, exist_ok=True)
        (a.report / "transition_check.json").write_text(json.dumps(out, indent=1))
        print(json.dumps(out, indent=1))
        print(f"done in {time.time() - t_start:.0f} s")
        return

    sn_names, bz_names, valid_sn, valid_bz = load_palettes(plugin, a.sn_palette)
    pool_params = {"srcs": srcs, "grid": grid, "valid_sn": valid_sn, "valid_bz": valid_bz, "seed": a.seed}

    # ---------------------------------------------------------------- 1. existing terrain heights
    print(f"[1/7] terrain heights, batch z {REGION_BZ[0]}..{REGION_BZ[1]} ({len(srcs)} source batches, {a.jobs} jobs)")
    tops = array("f", [NONE_H]) * (NX * NZ)
    ttypes = bytearray(NX * NZ)
    tasks = [(bx, bz, list(range(nb[1]))) for bx in range(nb[0]) for bz in range(REGION_BZ[0], REGION_BZ[1] + 1)]
    with ProcessPoolExecutor(a.jobs, initializer=_worker_init, initargs=(pool_params,)) as ex:
        for bx, bz, bt, bty in ex.map(heights_task, tasks, chunksize=2):
            w = min(BPB, NX - bx * BPB)
            for j in range(BPB):
                z = bz * BPB + j - Z0
                tops[z * NX + bx * BPB:z * NX + bx * BPB + w] = bt[j * BPB:j * BPB + w]
                ttypes[z * NX + bx * BPB:z * NX + bx * BPB + w] = bty[j * BPB:j * BPB + w]

    # ---------------------------------------------------------------- 2. band mask from the biome map + terrain
    print("[2/7] band mask")
    bmap, bw, bh, bf, csv_header, names, bz_row0 = merged_biome_map(sn_oct.parent, bz_oct.parent, grid[2] * BPT, zshift * BPB)
    voids = {names.index(n) for n in VOID_NAMES if n in names}
    r_lo, r_hi = Z0 // bf, Z1 // bf
    sn_last, bz_first = [None] * bw, [None] * bw
    for c in range(bw):
        for r in range(min(1024, bh) - 1, -1, -1):
            if bmap[r * bw + c] not in voids:
                sn_last[c] = r
                break
        for r in range(bz_row0, bh):
            if bmap[r * bw + c] not in voids:
                bz_first[c] = r
                break
    core = [sn_last[c] is not None and sn_last[c] * bf >= 3048 for c in range(bw)]
    defined = [c for c in range(bw) if bz_first[c] is not None]
    bz_eff = [None] * bw
    for c in range(bw):
        if bz_first[c] is not None:
            bz_eff[c] = bz_first[c]
        elif defined and core[c]:
            # beyond BZ's playable map the band narrows to nothing over TAPER_COLUMNS, leaving deep void
            near = min(defined, key=lambda q: abs(q - c))
            f = 1.0 - abs(near - c) / TAPER_COLUMNS
            if f > 0:
                bz_eff[c] = sn_last[c] + 1 + int(max(0, bz_first[near] - sn_last[c] - 1) * f)
    cellmask = bytearray(bw * (r_hi - r_lo))      # rows r_lo.. in biome cells
    shallow_skipped = 0
    for c in range(bw):
        if not core[c] or bz_eff[c] is None:
            continue
        for r in range(max(sn_last[c] + 1, r_lo), min(bz_eff[c], r_hi, BAND_MAX_ROW)):
            if bmap[r * bw + c] not in voids:
                continue
            mx = NONE_H
            for zz in range((r - r_lo) * bf, (r - r_lo + 1) * bf):
                for xx in range(c * bf, (c + 1) * bf):
                    mx = max(mx, tops[zz * NX + xx])
            if mx != NONE_H and mx > SHALLOW_LIMIT:
                shallow_skipped += 1
                continue
            cellmask[(r - r_lo) * bw + c] = 1

    def cell_top(r, c):
        mx = NONE_H
        for zz in range((r - r_lo) * bf, (r - r_lo + 1) * bf):
            for xx in range(c * bf, (c + 1) * bf):
                mx = max(mx, tops[zz * NX + xx])
        return mx

    # SN's playable biomes reach down its rim cliff. Where the band starts, the cells just inside SN's edge that lie
    # far below the plateau (80th percentile of the tops 80..240 m south of the edge) become band terrain too, back
    # to the plateau lip, so the band meets SN at plateau depth. They keep their SN biome (cellmask value 2).
    cliff_cells = 0
    lips = [None] * bw
    for c in range(bw):
        e = sn_last[c]
        if e is None or e + 1 >= r_hi or e - 60 < r_lo or not cellmask[(e + 1 - r_lo) * bw + c]:
            continue
        ref = sorted(v for v in (cell_top(r, c) for r in range(e - 60, e - 20)) if v != NONE_H)
        if not ref:
            continue
        lip = ref[int(len(ref) * 0.8)] - RIM_LIP_DROP
        lips[c] = lip
        r = e
        while r > e - 60:
            v = cell_top(r, c)
            if v != NONE_H and v >= lip:
                break
            cellmask[(r - r_lo) * bw + c] = 2
            cliff_cells += 1
            r -= 1
    mask = bytearray(NX * NZ)       # terrain is generated here
    biomask = bytearray(NX * NZ)    # ... and the biome becomes a transition biome here
    one = bytes([1]) * bf
    for rr in range(r_hi - r_lo):
        for c in range(bw):
            v = cellmask[rr * bw + c]
            if v:
                for zz in range(rr * bf, (rr + 1) * bf):
                    mask[zz * NX + c * bf:zz * NX + (c + 1) * bf] = one
                    if v == 1:
                        biomask[zz * NX + c * bf:zz * NX + (c + 1) * bf] = one
    # The cell pass keeps a 4 m cell if any of its columns reaches the lip, so cliff columns far below the plateau can
    # survive beside the band, and the seam blend would then pull the band down into a trench to meet them. Per column:
    # walk south from the band edge and replace every column below its cell's lip (biome stays SN).
    cliff_columns = 0
    for x in range(NX):
        lip = lips[x // bf]
        if lip is None:
            continue
        zf = next((z for z in range(NZ) if mask[z * NX + x]), None)
        if zf is None:
            continue
        for z in range(zf - 1, max(-1, zf - 241), -1):
            t_ = tops[z * NX + x]
            if t_ != NONE_H and t_ >= lip:
                break
            mask[z * NX + x] = 1
            cliff_columns += 1
    band_cols = sum(mask)
    if band_cols == 0:
        die("empty band")
    # band extents per biome column, smoothed across x -> zone parameter u
    zs_raw, zn_raw = [None] * bw, [None] * bw
    for c in range(bw):
        rows = [rr for rr in range(r_hi - r_lo) if cellmask[rr * bw + c] == 1]
        if rows:
            zs_raw[c], zn_raw[c] = rows[0] + r_lo, rows[-1] + r_lo
    zs_s, zn_s = [0.0] * bw, [0.0] * bw
    for c in range(bw):
        s1 = s2 = n = 0
        for q in range(max(0, c - 40), min(bw, c + 41)):
            if zs_raw[q] is not None:
                s1 += zs_raw[q]
                s2 += zn_raw[q]
                n += 1
        zs_s[c], zn_s[c] = (s1 / n, s2 / n) if n else (float(r_lo), float(r_hi))
    xs = [c for c in range(bw) if zs_raw[c] is not None]
    extents = {"x_world": [xs[0] * bf + LAND_ORIGIN[0], (xs[-1] + 1) * bf + LAND_ORIGIN[0]],
               "z_world": [min(v for v in zs_raw if v is not None) * bf + LAND_ORIGIN[2],
                           (max(v for v in zn_raw if v is not None) + 1) * bf + LAND_ORIGIN[2]],
               "columns_m2": band_cols, "biome_cells": sum(1 for v in cellmask if v == 1),
               "sn_rim_cliff_cells_replaced (keep SN biome)": cliff_cells,
               "sn_rim_cliff_columns_replaced (column pass, keep SN biome)": cliff_columns,
               "void_cells_kept_as_scenery": shallow_skipped}
    print(f"      band x {extents['x_world']}, z {extents['z_world']}, {band_cols / 1e6:.2f} km2")

    # ---------------------------------------------------------------- 3. membrane + edge distances
    print("[3/7] base surface (membrane) and edge distances")
    nx8, nz8 = NX // MEMBRANE, NZ // MEMBRANE
    mask8 = bytearray(nx8 * nz8)
    for j in range(nz8):
        for i in range(nx8):
            for zz in (j * MEMBRANE, j * MEMBRANE + MEMBRANE // 2):
                if mask[zz * NX + i * MEMBRANE] or mask[zz * NX + i * MEMBRANE + MEMBRANE // 2]:
                    mask8[j * nx8 + i] = 1
    g8 = membrane(tops, mask8, nx8, nz8, MEMBRANE)
    dist, dist_t, dist_o, src_h, src_t = bfs_from_edges(mask, tops, ttypes)
    src_h = smooth_seam_targets(src_h, dist_t)

    # ---------------------------------------------------------------- 4. octrees
    print("[4/7] octrees")
    canyons = make_canyons(a.seed, [-950.0, 120.0, 760.0])
    pool_params.update({"g8": g8, "g8nx": nx8, "g8nz": nz8, "zs": zs_s, "zn": zn_s, "canyons": canyons})
    enc_tasks = []
    for bx in range(nb[0]):
        for bz in range(REGION_BZ[0], REGION_BZ[1] + 1):
            w = min(BPB, NX - bx * BPB)
            any_band = False
            for j in range(BPB):
                z = bz * BPB + j - Z0
                if any(mask[z * NX + bx * BPB:z * NX + bx * BPB + w]):
                    any_band = True
                    break
            if not any_band:
                continue
            M, MZ = w + 2, BPB + 2
            sl = {"w": w, "mask": bytearray(M * MZ), "d": bytearray([255]) * (M * MZ), "dt": bytearray([255]) * (M * MZ),
                  "do": bytearray([255]) * (M * MZ),
                  "sh": array("f", [NONE_H]) * (M * MZ), "st": bytearray(M * MZ)}
            for j in range(MZ):
                z = min(max(bz * BPB - 1 + j - Z0, 0), NZ - 1)
                for i in range(M):
                    x = min(max(bx * BPB - 1 + i, 0), NX - 1)
                    k, g = j * M + i, z * NX + x
                    sl["mask"][k], sl["d"][k], sl["dt"][k], sl["do"][k] = mask[g], dist[g], dist_t[g], dist_o[g]
                    sl["sh"][k], sl["st"][k] = src_h[g], src_t[g]
            enc_tasks.append((bx, bz, [by for by in range(nb[1]) if (by + 1) * BPB > Y_FLOOR], sl))
    final_h = array("f", [NONE_H]) * (NX * NZ)
    final_t = bytearray(NX * NZ)
    files_out, type_errors, verify = [], Counter(), []
    rebuilt = copied = nodes_max = 0
    with ProcessPoolExecutor(a.jobs, initializer=_worker_init, initargs=(pool_params,)) as ex:
        for res in ex.map(encode_task, enc_tasks, chunksize=1):
            bx, bz, w = res["bx"], res["bz"], res["w"]
            for j in range(BPB):
                z = bz * BPB + j - Z0
                for i in range(w):
                    if res["h"][j * BPB + i] != NONE_H:
                        final_h[z * NX + bx * BPB + i] = res["h"][j * BPB + i]
                        final_t[z * NX + bx * BPB + i] = res["t"][j * BPB + i]
            files_out.extend(res["files"])
            type_errors.update(res["type_errors"])
            rebuilt += res["trees_rebuilt"]
            copied += res["trees_copied"]
            nodes_max = max(nodes_max, res["nodes_max"])
            verify.append(res["verify"])

    # ---------------------------------------------------------------- 5. validation
    print("[5/7] validation")
    steps, best_steps, deep_edge, open_edge = [], [], 0, 0
    worst_edge = None
    for z in range(NZ):
        row = z * NX
        for x in range(NX):
            k = row + x
            if not mask[k]:
                continue
            best = None
            for nk, ok in ((k - 1, x > 0), (k + 1, x < NX - 1), (k - NX, z > 0), (k + NX, z < NZ - 1)):
                if ok and not mask[nk]:
                    if tops[nk] == NONE_H:
                        open_edge += 1
                    elif tops[nk] <= DEEP_LIMIT:
                        deep_edge += 1
                    else:
                        st_ = abs(final_h[k] - tops[nk])
                        steps.append(st_)
                        best = st_ if best is None else min(best, st_)
                        if worst_edge is None or st_ > worst_edge[0]:
                            worst_edge = (round(st_, 2), x + LAND_ORIGIN[0], z + Z0 + LAND_ORIGIN[2],
                                          round(final_h[k] - SEA_Y, 1), round(tops[nk] - SEA_Y, 1))
            if best is not None:
                best_steps.append(best)
    steps.sort()
    best_steps.sort()
    inner, inner_core, worst_inner = [], [], None
    for z in range(0, NZ - 1):
        row = z * NX
        for x in range(0, NX - 1):
            k = row + x
            for nk in (k + 1, k + NX):
                if mask[k] and mask[nk]:
                    d_ = abs(final_h[k] - final_h[nk])
                    inner.append(d_)
                    if dist[k] >= 2 * SEAM_BLEND and dist[nk] >= 2 * SEAM_BLEND:
                        inner_core.append(d_)
                    if worst_inner is None or d_ > worst_inner[0]:
                        worst_inner = (round(d_, 2), x + LAND_ORIGIN[0], z + Z0 + LAND_ORIGIN[2])
    inner.sort()
    inner_core.sort()
    vmax = max((v["max"] for v in verify if v["columns"]), default=0.0)
    validation = {
        "edge_step_to_matching_neighbour_m": {"seam_columns": len(best_steps), "max": round(best_steps[-1], 3),
                                              "p99": round(best_steps[int(len(best_steps) * 0.99)], 3)},
        "edge_step_m": {"seam_pairs": len(steps), "max": round(steps[-1], 2) if steps else None,
                        "p99": round(steps[int(len(steps) * 0.99)], 2) if steps else None,
                        "p999": round(steps[int(len(steps) * 0.999)], 2) if steps else None,
                        "mean": round(sum(steps) / len(steps), 3) if steps else None,
                        "worst (step, x, z, band_y, neighbour_y)": worst_edge,
                        "open_edge_columns (no terrain beside them)": open_edge,
                        "void_floor_edge_columns (neighbour below -1300 m, deliberate cliff)": deep_edge},
        "interior_neighbour_step_m": {"max": round(inner[-1], 2), "p99": round(inner[int(len(inner) * 0.99)], 2),
                                      "p999": round(inner[int(len(inner) * 0.999)], 2),
                                      "worst (step, x, z)": worst_inner,
                                      "beyond_32m_from_edges": {"max": round(inner_core[-1], 2),
                                                                "p99": round(inner_core[int(len(inner_core) * 0.99)], 2)}},
        "decoded_top_vs_intended_m (slope < 30 deg)": {
            "max": round(vmax, 3), "p99_worst_batch": round(max((v["p99"] for v in verify if v["columns"]), default=0.0), 3),
            "worst (diff, x, z, intended_y, decoded_y, reach)": max((v["worst"] for v in verify if v["worst"]), default=None)},
        "trees": {"rebuilt": rebuilt, "copied_unchanged": copied, "max_nodes": nodes_max},
        "type_errors": {f"{'bz' if k[0] else 'sn'}:{k[1]}": v for k, v in type_errors.items()},
    }

    # ---------------------------------------------------------------- 6. biome map, entities, data
    print("[6/7] biome map, loot cells, runtime data")
    new_names = names + list(BIOMES)
    if len(new_names) > 255:
        die("too many biomes")
    idx0 = len(names)
    newmap = bytearray(bmap)
    zone_cells = Counter()
    for rr in range(r_hi - r_lo):
        r = rr + r_lo
        for c in range(bw):
            if cellmask[rr * bw + c] != 1:
                continue
            u = (r - zs_s[c]) / max(8.0, zn_s[c] - zs_s[c]) + 0.06 * (vnoise(c * bf, r * bf, 90.0, a.seed + 40) - 0.5) * 2
            zi = 0 if u < 1 / 3 else (1 if u < 2 / 3 else 2)
            newmap[r * bw + c] = idx0 + zi
            zone_cells[BIOMES[zi]] += 1
    biome_bin = bytes(newmap) + bytes([bw // 64, bh // 64])
    bad_idx = sum(1 for v in newmap if v >= len(new_names))
    validation["biome_map"] = {"width": bw, "height": bh, "names": len(new_names), "invalid_indices": bad_idx,
                               "band_cells_by_biome": dict(zone_cells)}

    water = build_water(a, plugin)
    validation["water_list"] = water["count_check"]
    loot = build_loot(sn_data, bz_data, a, plugin)

    cell_files, ent_stats = ({}, {"skipped": True}) if a.no_entities else build_entity_cells(
        a, sn_oct.parent, bz_oct.parent, zshift, mask, biomask, final_h, final_t, zs_s, zn_s, bf, nb)

    # ---------------------------------------------------------------- 7. write
    print("[7/7] " + ("dry run, nothing written" if a.dry_run else "writing"))
    build18 = world / sn_oct.parent.name
    octdir = build18 / "CompiledOctreesCache"
    celldir = build18 / "CellsCache"
    datadir = plugin / "data" / "transition"
    written, restored, deleted = [], [], []
    prev = {}
    man_path = world / "transition_manifest.json"
    if man_path.is_file():
        try:
            prev = json.loads(man_path.read_text())
        except ValueError:
            prev = {}
    new_oct = {}
    for f in files_out:
        b = f["batch"]
        if f["data"] is not None:
            new_oct[f"compiled-batch-{b[0]}-{b[1]}-{b[2]}.optoctrees"] = f["data"]
    rel_written = set()
    if not a.dry_run:
        for p in (octdir, celldir, datadir):
            p.mkdir(parents=True, exist_ok=True)
            if not is_inside(p, plugin):
                die(f"refusing to write outside the plugin folder: {p}")
        for name, data in new_oct.items():
            (octdir / name).write_bytes(data)
            rel_written.add(f"CompiledOctreesCache/{name}")
        for name, data in cell_files.items():
            (celldir / name).write_bytes(data)
            rel_written.add(f"CellsCache/{name}")
        # restore files a previous run wrote that this run does not
        for rel in prev.get("files_written", []):
            if rel in rel_written:
                continue
            kind, name = rel.split("/", 1)
            p = build18 / kind / name
            orig = original_bytes(kind, name, srcs, grid, sn_oct.parent, bz_oct.parent, zshift)
            if orig is None:
                if p.is_file():
                    p.unlink()
                    deleted.append(rel)
            else:
                p.write_bytes(orig)
                restored.append(rel)
        (build18 / "biomeMap.bin").write_bytes(biome_bin)
        (build18 / "biomes.csv").write_text("\n".join([csv_header] + new_names) + "\n", encoding="utf-8")
        (datadir / "transition_water.json").write_text(json.dumps(water["doc"], indent=1))
        (datadir / "transition_loot.json").write_text(json.dumps(loot["doc"], indent=1))
        # re-parse every written octree with the exact tree count of its batch
        reparsed = 0
        for name in new_oct:
            parts = name[:-len(".optoctrees")].split("-")
            b = (int(parts[-3]), int(parts[-2]), int(parts[-1]))
            split_trees((octdir / name).read_bytes(), b, grid)
            reparsed += 1
        for name in cell_files:
            read_cells_raw((celldir / name).read_bytes())
        validation["reparsed"] = {"octree_files": reparsed, "cell_files": len(cell_files)}

    # first / last generated column per x (block z), for seam checks (also saved, so --check can use it)
    ex0 = extents["x_world"][0] - LAND_ORIGIN[0]
    ex1 = extents["x_world"][1] - LAND_ORIGIN[0]
    edges = {"x0": ex0, "sn": [], "bz": []}
    for x in range(ex0, ex1):
        zs_ = [z for z in range(NZ) if mask[z * NX + x]]
        edges["sn"].append(zs_[0] + Z0 if zs_ else -1)
        edges["bz"].append(zs_[-1] + Z0 if zs_ else -1)
    band_doc = {
        "format": "t2w-transition-band/1", "edges (block z of first / last generated column per block x from x0)": edges, "biomes": list(BIOMES), "biome_indices": [idx0, idx0 + 1, idx0 + 2],
        "extents": extents, "zones": {"warm": "u < 1/3", "temperate": "1/3 <= u < 2/3", "cold": "u >= 2/3"},
        "u": "(biome row - smoothed band start row) / (smoothed band end row - start row), per 4 m column",
        "water_temperature_c": {b: water["temps"][i] for i, b in enumerate(BIOMES)},
        "slot_biomes": SLOT_BIOMES, "seed": a.seed, "canyons_world_x0": [c["x0"] for c in canyons],
        "palette_boundary_world_z": PALETTE_BOUNDARY_Z + LAND_ORIGIN[2],
    }
    if a.dry_run:
        test_points = pick_test_points(mask, final_h, extents)       # from the height field, not verified
    else:
        # decoded-octree check of what was just written: floating solid per LOD, seam notches, verified test points
        chk = octree_check(octdir, grid, extents, biome_bin, new_names, a.jobs, edges)
        validation["octree_check"] = chk["report"]
        test_points = verified_points(chk, extents)
    band_doc["test_points"] = test_points
    if not a.dry_run:
        (datadir / "transition_band.json").write_text(json.dumps(band_doc, indent=1))

    files_by_kind = Counter(r.split("/")[0] for r in rel_written)
    manifest = {
        "tool": "build_transition_zone", "version": TOOL_VERSION,
        "built_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"), "seconds": round(time.time() - t_start, 1),
        "dry_run": a.dry_run, "seed": a.seed, "inputs": {"sn_octrees": str(sn_oct), "bz_octrees": str(bz_oct),
                                                           "grid_trees": grid, "z_shift_batches": zshift},
        "band": extents, "test_points": test_points, "validation": validation,
        "octree_files": {"written": len(new_oct), "unchanged_or_empty_skipped": len(files_out) - len(new_oct),
                         "new (no file before)": sum(1 for f in files_out if f["data"] is not None and not f["orig"])},
        "entities": ent_stats, "water": {k: v for k, v in water.items() if k != "doc"}, "loot": loot["stats"],
        "files_written": sorted(rel_written), "files_restored": restored, "files_deleted": deleted,
        "files_by_kind": dict(files_by_kind),
        "data_files": [] if a.dry_run else ["data/transition/transition_water.json", "data/transition/transition_loot.json",
                                            "data/transition/transition_band.json"],
    }
    if not a.dry_run:
        man_path.write_text(json.dumps(manifest, indent=1))
    a.report.mkdir(parents=True, exist_ok=True)
    (a.report / "transition_manifest.json").write_text(json.dumps(manifest, indent=1))
    render(a.report, mask, tops, final_h, final_t, extents, test_points, valid_sn)
    print(json.dumps({"band": extents, "validation": validation, "octree_files": manifest["octree_files"],
                      "entities": ent_stats, "test_points": test_points}, indent=1))
    print(f"done in {time.time() - t_start:.0f} s")


def original_bytes(kind, name, srcs, grid, sn_world, bz_world, zshift):
    """What build_world_grid / shift_world_entities leave in the world folder for this file, or None."""
    parts = name.rsplit(".", 1)[0].split("-")
    b = (int(parts[-3]), int(parts[-2]), int(parts[-1]))
    if kind == "CompiledOctreesCache":
        if b[2] < zshift - 1:
            return None                      # SN batch build_world_grid never copies
        trees = load_batch(b, srcs, grid)
        return join_trees(trees) if trees is not None else None
    if kind == "CellsCache":
        if b[2] < zshift:
            return None
        p = bz_world / "CellsCache" / f"baked-batch-cells-{b[0]}-{b[1]}-{b[2] - zshift}.bin"
        return shifted_bz_cells(p, zshift * float(BPB)) if p.is_file() else None
    return None


# =====================================================================================================================
# water, loot, entities, render

def build_water(a, plugin: Path) -> dict:
    rep = REPO / "reports" / "bz_atmosphere"
    sn_doc = json.loads((rep / "sn_water_biomes.json").read_text())
    bz_doc = json.loads((rep / "bz_water_biomes.json").read_text())
    sn = {e["name"]: e["settings"] for e in sn_doc["waterBiomeManager"]["biomeSettings"]}
    bz = {e["name"]: e["settings"] for e in bz_doc["waterBiomeManager"]["biomeSettings"]}

    def avg(ss):
        out = {}
        for k in ss[0]:
            if isinstance(ss[0][k], list):
                out[k] = [sum(s[k][i] for s in ss) / len(ss) for i in range(len(ss[0][k]))]
            else:
                out[k] = sum(s[k] for s in ss) / len(ss)
        return out

    south = avg([sn["grassyPlateaus"], sn["mountains"]])
    north = avg([bz["EastArctic"], bz["WestArctic"]])
    temps = [24.0, 14.0, 6.0]
    entries = []
    for i, (name, t, sky) in enumerate(zip(BIOMES, (0.15, 0.5, 0.85), ("SkyGrassyPlateaus", "SkyDunes", "SkyMountains"))):
        s = {}
        for k in south:
            if isinstance(south[k], list):
                s[k] = [round(south[k][q] + (north[k][q] - south[k][q]) * t, 4) for q in range(len(south[k]))]
            else:
                s[k] = round(south[k] + (north[k] - south[k]) * t, 4)
        s["temperature"] = temps[i]
        entries.append({"name": name, "settings": s, "skyPrefab": {"name": sky}})
    # list size the plugin ends up with: SN list + BZ entries SN lacks + synthetic BZ names + ours
    sn_names = {n.lower() for n in sn}
    bz_add = [n for n in bz if n.lower() not in sn_names]
    bz_csv = [r for r in (find_data_dir(a.bz) / "StreamingAssets" / "SNUnmanagedData" / "Expansion" / "biomes.csv")
              .read_text(encoding="utf-8").splitlines()[1:] if r.strip()]
    have = sn_names | {n.lower() for n in bz_add}
    synth = [n for n in bz_csv if n.lower() not in have]
    total = len(sn) + len(bz_add) + len(entries) + len(synth)
    if total > 254:
        die(f"WaterBiomeManager list would have {total} entries (> 254)")
    return {"doc": {"format": "t2w-water-biomes/1", "source": "tools/build_transition_zone.py",
                    "note": "interpolated: SN grassyPlateaus+mountains -> BZ EastArctic+WestArctic",
                    "waterBiomeManager": {"biomeSettings": entries}},
            "temps": temps, "count_check": {"sn": len(sn), "bz_added": len(bz_add), "transition": len(entries),
                                            "bz_synthetic": len(synth), "total": total, "cap": 254}}


def bz_loadable_prefabs(plugin: Path) -> tuple[dict, str]:
    """Prefab file base name (lower) -> True if every BZ bundle named after it is 'loadable' (script_hashes.py)."""
    p = REPO / "reports" / "scripts_bz_to_sn" / "script_hashes.json"
    if not p.is_file():
        return {}, "reports/scripts_bz_to_sn/script_hashes.json missing: no BZ prefabs in transition loot"
    bundles = json.loads(p.read_text())["bundles"]
    res = {}
    for name, info in bundles.items():
        if ".prefab_" not in name:
            continue
        base = name.split(".prefab_")[0]
        ok = info.get("verdict") == "loadable"
        res[base] = res.get(base, True) and ok
    # bundles tools/convert_bz_bundles.py rewrote for SN load too (BzAddressables serves them)
    conv = plugin / "data" / "bz_aa" / "converted.json"
    if conv.is_file():
        for name in json.loads(conv.read_text(encoding="utf-8")).get("converted", []):
            if ".prefab_" in name:
                res[name.split(".prefab_")[0]] = True
        return res, f"{p} + {conv}"
    return res, str(p)


def build_loot(sn_data: Path, bz_data: Path, a, plugin: Path) -> dict:
    from extract_bz_loot import read_text_asset, parse_loot, LOOT_NAME
    from unity_assets import AssetDir
    from dotnet_types import enum_values
    sn_res, bz_res = AssetDir(sn_data).open("resources.assets"), AssetDir(bz_data).open("resources.assets")
    sn_loot, _ = parse_loot(read_text_asset(sn_res, LOOT_NAME))
    bz_loot, _ = parse_loot(read_text_asset(bz_res, LOOT_NAME))
    enums = {"sn": enum_values(sn_data / "Managed" / "Assembly-CSharp.dll", "BiomeType"),
             "bz": enum_values(bz_data / "Managed" / "Assembly-CSharp.dll", "BiomeType")}
    for v in (vv for z in SLOT_BIOMES.values() for vv in z.values()):
        if v in enums["sn"].values() or v in enums["bz"].values():
            die(f"slot biome value {v} is defined by a game")
    loadable, lsrc = bz_loadable_prefabs(plugin)
    tables = {"sn": sn_loot, "bz": bz_loot}
    merged: dict[str, dict] = {}
    stats = {"bz_loadability_source": lsrc, "entries": 0, "by_biome": {}, "bz_refused_or_unknown": Counter()}
    for (zone, kind), srcs in LOOT_SOURCES.items():
        bval = SLOT_BIOMES[zone][kind]
        bname = f"T2W_{zone.capitalize()}_{kind}"
        weight = 1.0 / max(1, len(srcs))       # temperate mixes SN and BZ at half weight each
        acc = {}
        for game, biome_names in srcs.items():
            vals = [enums[game][n] for n in biome_names if n in enums[game]]
            for cid, src in tables[game].items():
                path = src.get("prefabPath") or ""
                if cid == "None" or any(x in path.lower() for x in LOOT_EXCLUDE):
                    continue
                for d in src.get("distribution") or []:
                    if d["biome"] not in vals or float(d["probability"]) <= 0:
                        continue
                    if game == "bz":
                        base = path.rsplit("/", 1)[-1].rsplit(".", 1)[0].lower()
                        if not loadable.get(base, False):
                            stats["bz_refused_or_unknown"][base] += 1
                            continue
                    if game == "bz":
                        cid = VARIANTS.get(cid, cid)     # shared classId: spawn BZ's variant, not SN's prefab
                    e = acc.setdefault(cid, {"path": path, "count": int(d["count"]), "p": 0.0, "game": game})
                    e["p"] += float(d["probability"]) * weight / len(vals)
        stats["by_biome"][bname] = {"value": bval, "prefabs": len(acc),
                                    "sn": sum(1 for e in acc.values() if e["game"] == "sn"),
                                    "bz": sum(1 for e in acc.values() if e["game"] == "bz"),
                                    "probability_sum": round(sum(e["p"] for e in acc.values()), 3)}
        for cid, e in acc.items():
            m = merged.setdefault(cid, {"classId": cid, "prefabPath": e["path"], "distribution": []})
            m["distribution"].append({"biome": bname, "biomeValue": bval, "count": e["count"],
                                      "probability": round(e["p"], 4)})
            stats["entries"] += 1
    stats["prefabs"] = len(merged)
    stats["bz_refused_or_unknown"] = dict(stats["bz_refused_or_unknown"].most_common())
    doc = {"format": 1, "notes": "Transition-zone loot for BzLoot (same layout as bz_loot.json). Biome names are not "
                                 "BiomeType names; biomeValue is the raw slot value written into the generated cells.",
           "loot": sorted(merged.values(), key=lambda m: m["prefabPath"]), "worldEntityInfos": []}
    return {"doc": doc, "stats": stats}


def build_entity_cells(a, sn_world, bz_world, zshift, mask, biomask, final_h, final_t, zs_s, zn_s, bf, nb):
    """Level-3 cells (32 m) with one EntitySlotsPlaceholder each, over the band; merged into the original files."""
    import random
    cells = {}   # (batch, cellId) -> {"centre", "slots"}
    stats = Counter()
    for z0 in range(0, NZ, 32):
        for x0 in range(0, NX, 32):
            cols = [(x, z) for z in range(z0, min(z0 + 32, NZ)) for x in range(x0, x0 + 32) if biomask[z * NX + x]]
            if len(cols) < 32 * 32 * 0.3:
                continue
            rnd = random.Random(hash((a.seed, x0, z0)) & 0xFFFFFFFF)
            c = min(max((x0 + 16) // 4, 0), 1023)
            u = ((z0 + Z0 + 16) / 4.0 - zs_s[c]) / max(8.0, zn_s[c] - zs_s[c])
            zone = "warm" if u < 1 / 3 else ("temperate" if u < 2 / 3 else "cold")
            plan = [("Ground", 10), ("Open", 3)]
            steep = [p for p in cols if slope_at(final_h, p) > 1.3]
            if steep:
                plan.append(("Rock", min(6, 1 + len(steep) // 40)))
            for kind, n in plan:
                pool = steep if kind == "Rock" else cols
                for _ in range(n):
                    x, z = pool[rnd.randrange(len(pool))]
                    k = z * NX + x
                    hy = final_h[k]
                    if kind == "Open":
                        y = min(hy + 4 + 14 * rnd.random(), SEA_Y - 3)
                        rot = (0.0, 0.0, 0.0, 1.0)
                    else:
                        y = hy + 0.15
                        n_ = normal_at(final_h, x, z)
                        yaw = rnd.random() * 6.2832
                        rot = quat_mul(up_to_normal(n_), (0.0, math.sin(yaw / 2), 0.0, math.cos(yaw / 2)))
                    pos = (x + 0.5, y, z + Z0 + 0.5)      # block coords
                    b = tuple(int(pos[i] // BPB) for i in range(3))
                    cid = tuple(int((pos[i] - b[i] * BPB) // 32) for i in range(3))
                    key = (b, cid)
                    centre = tuple(LAND_ORIGIN[i] + b[i] * BPB + cid[i] * 32 + 16.0 for i in range(3))
                    e = cells.setdefault(key, {"centre": centre, "slots": []})
                    world = tuple(LAND_ORIGIN[i] + pos[i] for i in range(3))
                    e["slots"].append({"biome": SLOT_BIOMES[zone][kind], "allowed": SLOT_ALLOWED[kind],
                                       "density": SLOT_DENSITY[kind],
                                       "local": tuple(world[i] - centre[i] for i in range(3)), "rot": rot})
                    stats[f"slots_{zone}_{kind}"] += 1
    by_batch = {}
    for (b, cid), e in cells.items():
        by_batch.setdefault(b, []).append((cid, e))
    out = {}
    for b, lst in sorted(by_batch.items()):
        name = f"baked-batch-cells-{b[0]}-{b[1]}-{b[2]}.bin"
        if b[2] < zshift:
            p = sn_world / "CellsCache" / name
            raw = p.read_bytes() if p.is_file() else None
        else:
            p = bz_world / "CellsCache" / f"baked-batch-cells-{b[0]}-{b[1]}-{b[2] - zshift}.bin"
            raw = shifted_bz_cells(p, zshift * float(BPB)) if p.is_file() else None
        version, ocells = read_cells_raw(raw) if raw else (10, [])
        keep = []
        for oc in ocells:
            size = 16 if oc["level"] == 0 else 32
            cx = b[0] * BPB + oc["id"][0] * size + size // 2
            cz = b[2] * BPB + oc["id"][2] * size + size // 2 - Z0
            top = b[1] * BPB + (oc["id"][1] + 1) * size
            if sum(oc["lens"]) and 0 <= cz < NZ and 0 <= cx < NX and mask[cz * NX + cx] and top < final_h[cz * NX + cx] - 1:
                stats["original_cells_dropped_buried"] += 1
                continue
            keep.append(oc)
        taken = {(oc["id"], oc["level"]): i for i, oc in enumerate(keep)}
        for cid, e in sorted(lst):
            blob = slot_cell_blob(b + cid, e["centre"], e["slots"])
            cell = {"id": cid, "level": 3, "header": cell_header(cid, 3, len(blob), version), "blob": blob,
                    "lens": [len(blob), 0, 0]}
            i = taken.get((cid, 3))
            if i is not None:
                if sum(keep[i]["lens"]):
                    stats["generated_cells_skipped_existing"] += 1
                    continue
                keep[i] = cell
            else:
                keep.append(cell)
            stats["generated_cells"] += 1
        if raw:
            stats["files_merged"] += 1
        else:
            stats["files_new"] += 1
        out[name] = write_cells_raw(version, keep)
    stats["files"] = len(out)
    return out, dict(stats)


def slope_at(h, p) -> float:
    x, z = p
    k = z * NX + x
    if x <= 0 or x >= NX - 1 or z <= 0 or z >= NZ - 1:
        return 1.0
    vals = [h[k - 1], h[k + 1], h[k - NX], h[k + NX]]
    if any(v == NONE_H for v in vals):
        return 1.0
    gx, gz = (vals[1] - vals[0]) / 2, (vals[3] - vals[2]) / 2
    return math.sqrt(1 + gx * gx + gz * gz)


def normal_at(h, x, z):
    k = z * NX + x
    vals = [h[k - 1] if x > 0 else h[k], h[k + 1] if x < NX - 1 else h[k],
            h[k - NX] if z > 0 else h[k], h[k + NX] if z < NZ - 1 else h[k]]
    vals = [v if v != NONE_H else h[k] for v in vals]
    gx, gz = (vals[1] - vals[0]) / 2, (vals[3] - vals[2]) / 2
    l = math.sqrt(gx * gx + 1 + gz * gz)
    return (-gx / l, 1 / l, -gz / l)


def pick_test_points(mask, h, extents) -> list:
    """Four points on one south->north line through the band at 10/37/63/90 %: the column within 600 m of x = 0 with
    the longest contiguous band run (SN's centre north to BZ's lily pads / tree spires)."""
    best = None
    for x in range(2048 - 600, 2048 + 601, 16):
        run, cur = [], []
        for z in range(NZ):
            if mask[z * NX + x]:
                cur.append(z)
            else:
                if len(cur) > len(run):
                    run = cur
                cur = []
        zs = run if len(run) >= len(cur) else cur
        if zs and (best is None or len(zs) > len(best[1])):
            best = (x, zs)
    if not best:
        return []
    x, zs = best
    pts = []
    for f in (0.1, 0.37, 0.63, 0.9):
        z = zs[int(f * (len(zs) - 1))]
        hy = h[z * NX + x]
        pts.append({"fraction": f, "world": [x + LAND_ORIGIN[0], round(hy - SEA_Y + 3, 1), z + Z0 + LAND_ORIGIN[2]],
                    "seabed_y": round(hy - SEA_Y, 1)})
    return pts



# =====================================================================================================================
# decoded-octree checks: floating solid / overhangs (per LOD) and verified test points

CHECK_LODS = (1, 2, 4, 8)          # node sizes the clipmap levels 0..3 mesh (a node this size acts as one voxel)


def _check_task(task):
    """Worker: solid runs per block column of one batch column (bx, bz), read from the files on disk.
    Returns {"multi": {lod: [(gx, gz, runs)]}, "tops": (gx0, gz0, w, h, array of top block y or NONE_H)}."""
    octdir, grid, bx, bz, ny = task
    gx0, gz0 = bx * BPB, bz * BPB
    w = min(BPB, grid[0] * BPT - gx0)
    files = []
    for by in range(ny):
        f = Path(octdir) / f"compiled-batch-{bx}-{by}-{bz}.optoctrees"
        if f.is_file():
            files.append(split_trees(f.read_bytes(), (bx, by, bz), grid))
    out = {"multi": {}, "tops": None}
    for lod in CHECK_LODS:
        cols = {}
        for trees in files:
            for p, tb in trees:
                if not tb:
                    continue
                st = [(0, 0, 0, 0, BPT)]
                while st:
                    nid, x, y, z, sz = st.pop()
                    o = nid * 4
                    t, d, c = tb[o], tb[o + 1], tb[o + 2] | (tb[o + 3] << 8)
                    if c and sz > lod:
                        h = sz >> 1
                        for k in range(8):
                            st.append((c + k, x + (h if k & 4 else 0), y + (h if k & 2 else 0), z + (h if k & 1 else 0), h))
                        continue
                    if not is_below(t, d):
                        continue
                    y0 = p[1] * BPT + y
                    for gx in range(p[0] * BPT + x, p[0] * BPT + x + sz):
                        for gz in range(p[2] * BPT + z, p[2] * BPT + z + sz):
                            cols.setdefault((gx, gz), []).append((y0, y0 + sz))
        multi = []
        tops = array("f", [NONE_H]) * (w * BPB) if lod == 1 else None
        for (gx, gz), iv in cols.items():
            iv.sort()
            runs = []
            for a_, b_ in iv:
                if runs and a_ <= runs[-1][1]:
                    if b_ > runs[-1][1]:
                        runs[-1][1] = b_
                else:
                    runs.append([a_, b_])
            # runs that end below Y_FLOOR are the games' deep filler (BZ keeps solid at -3040..-2400 m under its map,
            # under an air gap): never visible, so they are ignored; anything above the lowest visible run is floating
            vis = [r for r in runs if r[1] > Y_FLOOR]
            if len(vis) > 1:
                multi.append((gx, gz, [tuple(r) for r in vis]))
            if tops is not None:
                tops[(gz - gz0) * w + (gx - gx0)] = float(runs[-1][1])
        out["multi"][lod] = multi
        if tops is not None:
            out["tops"] = (gx0, gz0, w, BPB, tops)
    return out


def octree_check(octdir: Path, grid, band: dict, biome_bin: bytes, names: list, jobs: int, edges=None) -> dict:
    """Columns with more than one solid run (floating solid, sheets, overhangs) inside the band rectangle, per LOD, split
    into generated band (t2w biome cells) and original terrain; plus the decoded top of every column (lod 1)."""
    bw = 1024
    t2w = {i for i, n in enumerate(names) if n.startswith("t2w_")}
    x0b, x1b = band["x_world"][0] - LAND_ORIGIN[0], band["x_world"][1] - LAND_ORIGIN[0]
    z0b, z1b = band["z_world"][0] - LAND_ORIGIN[2], band["z_world"][1] - LAND_ORIGIN[2]
    tasks = [(str(octdir), grid, bx, bz, -(-grid[1] // TPB))
             for bx in range(x0b // BPB, x1b // BPB + 1) for bz in range(z0b // BPB, z1b // BPB + 1)]
    tops = {}
    res = {"lods": {}, "batch_columns": len(tasks)}
    per_lod = {lod: [] for lod in CHECK_LODS}
    with ProcessPoolExecutor(jobs) as ex:
        for r in ex.map(_check_task, tasks, chunksize=2):
            for lod in CHECK_LODS:
                per_lod[lod] += r["multi"][lod]
            gx0, gz0, w, h, arr = r["tops"]
            tops[(gx0 // BPB, gz0 // BPB)] = (w, arr)

    def in_t2w(gx, gz):
        k = (gz // 4) * bw + gx // 4
        return k < len(biome_bin) - 2 and biome_bin[k] in t2w

    for lod in CHECK_LODS:
        gen, orig = [], []
        for gx, gz, runs in per_lod[lod]:
            if x0b <= gx <= x1b and z0b <= gz <= z1b:
                (gen if in_t2w(gx, gz) else orig).append((gx, gz, runs))
        # floating runs: every run above the lowest; "thin" = under 4 blocks
        thin = sum(1 for _, _, runs in gen for a_, b_ in runs[1:] if b_ - a_ < 4)
        # connected groups (8-neighbour in x/z) of generated multi-run columns
        cells = {(gx, gz) for gx, gz, _ in gen}
        seen, groups = set(), 0
        for c in cells:
            if c in seen:
                continue
            groups += 1
            stack = [c]
            seen.add(c)
            while stack:
                cx, cz = stack.pop()
                for dx in (-1, 0, 1):
                    for dz in (-1, 0, 1):
                        n = (cx + dx, cz + dz)
                        if n in cells and n not in seen:
                            seen.add(n)
                            stack.append(n)
        res["lods"][str(lod)] = {
            "generated_multi_run_columns": len(gen), "generated_groups": groups, "generated_thin_floating_runs": thin,
            "original_terrain_multi_run_columns": len(orig),
            "generated_samples": [(gx + LAND_ORIGIN[0], gz + LAND_ORIGIN[2],
                                   [(a_ + LAND_ORIGIN[1], b_ + LAND_ORIGIN[1]) for a_, b_ in runs])
                                  for gx, gz, runs in sorted(gen)[:: max(1, len(gen) // 10)][:10]]}
    multi1 = {(gx, gz) for gx, gz, _ in per_lod[1]}
    # baseline: how often a coarse LOD shows floating solid where full resolution has none, generated vs original terrain
    n_gen = n_orig = 0
    for (bx, bz), (w, arr) in tops.items():
        for lz in range(BPB):
            gz = bz * BPB + lz
            if not z0b <= gz <= z1b:
                continue
            for lx in range(w):
                gx = bx * BPB + lx
                if x0b <= gx <= x1b and arr[lz * w + lx] != NONE_H:
                    if in_t2w(gx, gz):
                        n_gen += 1
                    else:
                        n_orig += 1
    res["columns_with_terrain"] = {"generated": n_gen, "original": n_orig}
    for lod in CHECK_LODS[1:]:
        g = o = 0
        for gx, gz, _ in per_lod[lod]:
            if (gx, gz) in multi1 or not (x0b <= gx <= x1b and z0b <= gz <= z1b):
                continue
            if in_t2w(gx, gz):
                g += 1
            else:
                o += 1
        res["lods"][str(lod)]["coarse_only_floating_per_1000_columns"] = {
            "generated": round(1000.0 * g / max(1, n_gen), 2), "original_terrain": round(1000.0 * o / max(1, n_orig), 2)}
    chk = {"report": res, "tops": tops, "multi1": multi1, "in_t2w": in_t2w, "edges": edges}
    res["seam_dips_m"] = seam_dips(chk, band)
    return chk


def _edge(chk, gx, south, z0b, z1b):
    """Block z of the band's first (south) / last (north) generated column at x: from the saved mask edges when known
    (generated terrain meets original terrain there), else from the transition biome."""
    ed = chk.get("edges")
    if ed:
        i = gx - ed["x0"]
        if 0 <= i < len(ed["sn"]):
            v = ed["sn"][i] if south else ed["bz"][i]
            return None if v < 0 else v
        return None
    rows = [gz for gz in range(z0b, z1b + 1) if chk["in_t2w"](gx, gz)]
    return (rows[0] if south else rows[-1]) if rows else None


def seam_dips(chk, band: dict) -> dict:
    """Notches along the two seams: for every 4th column x, the seabed profile along z across the SN seam (first
    transition-biome row, -96..+64 m, which covers the replaced SN rim cells) and the BZ seam (last row, -64..+96 m).
    dip = lower of the two profile ends minus the profile minimum (> 0: the seabed sinks below both sides)."""
    x0b, x1b = band["x_world"][0] - LAND_ORIGIN[0], band["x_world"][1] - LAND_ORIGIN[0]
    z0b, z1b = band["z_world"][0] - LAND_ORIGIN[2], band["z_world"][1] - LAND_ORIGIN[2]
    out = {}
    for name, south in (("sn_rim", True), ("bz_shelf", False)):
        dips = []
        for gx in range(x0b, x1b + 1, 4):
            e = _edge(chk, gx, south, z0b, z1b)
            if e is None:
                continue
            rng = range(e - 96, e + 65) if south else range(e - 64, e + 97)
            prof = [_top(chk, gx, gz) for gz in rng]
            if any(v == NONE_H for v in (prof[0], prof[-1])):
                continue
            prof = [v for v in prof if v != NONE_H]
            lo = min(prof)
            dips.append((round(min(prof[0], prof[-1]) - lo, 1), gx + LAND_ORIGIN[0], e + LAND_ORIGIN[2]))
        if not dips:
            continue
        v = sorted(d[0] for d in dips)
        out[name] = {"profiles": len(v), "p50": v[len(v) // 2], "p90": v[int(len(v) * 0.9)], "p99": v[int(len(v) * 0.99)],
                     "max": v[-1], "over_20m": sum(1 for d in v if d > 20),
                     "worst (dip, x, seam z)": sorted(dips, reverse=True)[:5]}
    return out


def _top(chk, gx, gz):
    e = chk["tops"].get((gx // BPB, gz // BPB))
    if e is None:
        return NONE_H
    w, arr = e
    lx, lz = gx % BPB, gz % BPB
    return arr[lz * w + lx] if lx < w else NONE_H


def _open_water(chk, gx, gz, y, r_clear=3, r_roof=14):
    """y (block) is open water: no column within r_roof blocks has more than one solid run (no overhang, roof or floating
    solid above the seabed), and every column within r_clear blocks has terrain whose top is at least 1 block below y."""
    for dx in range(-r_roof, r_roof + 1):
        for dz in range(-r_roof, r_roof + 1):
            d2 = dx * dx + dz * dz
            if d2 > r_roof * r_roof:
                continue
            c = (gx + dx, gz + dz)
            if c in chk["multi1"]:
                return False
            if d2 <= r_clear * r_clear:
                t = _top(chk, *c)
                if t == NONE_H or t > y - 1:
                    return False
    return True


def verified_points(chk, band: dict) -> list:
    """Four points on one south->north line in the generated band (15/38/62/85 % of its run) plus one point on each seam
    (SN north rim, BZ south shelf), each checked against the decoded octrees: open water, 3 m above the seabed."""
    x0b, x1b = band["x_world"][0] - LAND_ORIGIN[0], band["x_world"][1] - LAND_ORIGIN[0]
    z0b, z1b = band["z_world"][0] - LAND_ORIGIN[2], band["z_world"][1] - LAND_ORIGIN[2]
    best = None
    for gx in range(2048 - 600, 2048 + 601, 8):
        if not x0b <= gx <= x1b:
            continue
        run, cur = [], []
        for gz in range(z0b, z1b + 1):
            if chk["in_t2w"](gx, gz):
                cur.append(gz)
            else:
                if len(cur) > len(run):
                    run = cur
                cur = []
        if len(cur) > len(run):
            run = cur
        if len(run) < 400:
            continue
        # both ends must touch original terrain that is not a deep void floor
        s_top, n_top = _top(chk, gx, run[0] - 4), _top(chk, gx, run[-1] + 4)
        if s_top == NONE_H or n_top == NONE_H or s_top < DEEP_LIMIT or n_top < DEEP_LIMIT:
            continue
        if best is None or len(run) > len(best[1]):
            best = (gx, run)
    if not best:
        return []
    gx, run = best
    pts = []

    def world(gx_, gz_, y_):
        return [gx_ + LAND_ORIGIN[0], round(y_ + LAND_ORIGIN[1], 1), gz_ + LAND_ORIGIN[2]]

    for name, f in (("t_warm", 0.15), ("t_mid_sn", 0.38), ("t_mid_bz", 0.62), ("t_cold", 0.85)):
        target = run[int(f * (len(run) - 1))]
        found = None
        for off in sorted(range(-60, 61), key=abs):
            for dx in (0, -8, 8, -16, 16):
                gz_ = target + off
                if gz_ not in run[0:1] and not chk["in_t2w"](gx + dx, gz_):
                    continue
                t = _top(chk, gx + dx, gz_)
                if t != NONE_H and _open_water(chk, gx + dx, gz_, t + 3):
                    found = (gx + dx, gz_, t)
                    break
            if found:
                break
        if found:
            pts.append({"name": name, "fraction": f, "world": world(found[0], found[1], found[2] + 3),
                        "seabed_y": round(found[2] + LAND_ORIGIN[1], 1), "verified_open_water": True})
    for name, south, step in (("seam_sn_rim", True, -1), ("seam_bz_shelf", False, 1)):
        gz_edge = _edge(chk, gx, south, z0b, z1b)
        if gz_edge is None:
            continue
        found = None
        for off in range(0, 24):
            gz_ = gz_edge - step * off          # walk back into the band if the exact edge is crowded
            for dx in (0, -8, 8, -16, 16):
                hi = max(_top(chk, gx + dx + i, gz_ + j) for i in range(-8, 9) for j in range(-8, 9))
                if hi != NONE_H and _open_water(chk, gx + dx, gz_, hi + 3):
                    found = (gx + dx, gz_, hi, _top(chk, gx + dx, gz_), _top(chk, gx + dx, gz_ + step * 4))
                    break
            if found:
                break
        if found:
            prof = {}
            for o in range(-24, 25, 4):                # seabed along the line across the seam, outside (-) to inside (+)
                t = _top(chk, found[0], gz_edge - step * o)
                prof[str(o)] = None if t == NONE_H else round(t + LAND_ORIGIN[1], 1)
            pts.append({"name": name, "world": world(found[0], found[1], found[2] + 3),
                        "seam_world_z": gz_edge + LAND_ORIGIN[2],
                        "seabed_profile_across_seam (m from seam: negative = original terrain, positive = band)": prof,
                        "note": "3 m above the highest seabed within 8 m; look along the line (north/south) to see the join",
                        "verified_open_water": True})
    return pts


def render(out: Path, mask, tops, h, t, extents, pts, valid_sn) -> None:
    """Top-down heightmap (PPM, 4 m per pixel) and an ASCII overview (64 m per character)."""
    s = 4
    W, H = NX // s, NZ // s
    img = bytearray(W * H * 3)
    zone_tint = [(1.0, 0.85, 0.6), (0.75, 1.0, 0.75), (0.65, 0.8, 1.0)]
    for py in range(H):
        z = NZ - 1 - py * s            # north up
        for px in range(W):
            x = px * s
            k = z * NX + x
            o = (py * W + px) * 3
            if mask[k] and h[k] != NONE_H:
                v = min(1.0, max(0.0, (h[k] - (SEA_Y - 1200)) / 1200))
                zi = 0 if (z + Z0) < PALETTE_BOUNDARY_Z and t[k] in (160, 163) else (1 if t[k] in (111, 105, 85, 153, 150, 38) else 2)
                tint = zone_tint[zi]
                img[o:o + 3] = bytes(int(min(255, 40 + 215 * v * c)) for c in tint)
            elif tops[k] != NONE_H:
                g = int(min(1.0, max(0.0, (tops[k] - (SEA_Y - 1600)) / 1600)) * 160)
                img[o:o + 3] = bytes((g, g, g))
    for p in pts:
        px, py = (p["world"][0] - LAND_ORIGIN[0]) // s, (NZ - 1 - (p["world"][2] - LAND_ORIGIN[2] - Z0)) // s
        for dx in range(-3, 4):
            for dy in range(-3, 4):
                if 0 <= px + dx < W and 0 <= py + dy < H and (dx == 0 or dy == 0):
                    o = ((py + dy) * W + px + dx) * 3
                    img[o:o + 3] = b"\xff\x20\x20"
    (out / "transition_heightmap.ppm").write_bytes(f"P6 {W} {H} 255\n".encode() + bytes(img))
    chars = " .:-=+*#%@"
    lines = [f"Transition band, 64 m per char, north up. Band: depth digit 0..9 = seabed -1000..0 m (9 shallowest); "
             f"terrain outside band: '{chars}' by height; '!' test point. x from {LAND_ORIGIN[0]} to {LAND_ORIGIN[0] + NX}."]
    tp = {((p["world"][0] - LAND_ORIGIN[0]) // 64, (p["world"][2] - LAND_ORIGIN[2] - Z0) // 64) for p in pts}
    for zc in range(NZ // 64 - 1, -1, -1):
        row = []
        for xc in range(NX // 64):
            if (xc, zc) in tp:
                row.append("!")
                continue
            x, z = xc * 64 + 32, zc * 64 + 32
            k = z * NX + x
            if mask[k] and h[k] != NONE_H:
                row.append(str(int(min(9, max(0, (h[k] - (SEA_Y - 1000)) / 100)))))
            elif tops[k] != NONE_H:
                row.append(chars[int(min(9, max(1, (tops[k] - (SEA_Y - 2000)) / 200)))])
            else:
                row.append(" ")
        lines.append(f"z={zc * 64 + Z0 + LAND_ORIGIN[2] + 32:5d} |" + "".join(row) + "|")
    (out / "transition_heightmap.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
