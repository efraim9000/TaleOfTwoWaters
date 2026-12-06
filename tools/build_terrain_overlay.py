#!/usr/bin/env python3
"""Stage T1 - Terrain overlay builder (proof of concept).

Takes a block of Below Zero terrain batches (CompiledOctreesCache) and writes
them, renamed to new batch coordinates, into an overlay folder. The plugin's
Overlay mode makes Subnautica (the base game) read those files instead of its
own for the same coordinates. Game files are only read, never modified.

Get coordinates with the plugin's probe key (F9) in each game:
  - in Below Zero, at the spot you want to bring over -> --bz-center
  - in Subnautica, at the spot where it should appear -> --sn-center

usage:
  python tools/build_terrain_overlay.py \
      --sn "D:/Steam/steamapps/common/Subnautica" \
      --bz "D:/Steam/steamapps/common/SubnauticaZero" \
      --bz-center 10,15,10 --sn-center 12,22,2 --radius 2 \
      --out "D:/Steam/steamapps/common/Subnautica/BepInEx/plugins/TaleOfTwoWaters/overlay"
"""
from __future__ import annotations

import argparse
import json
import shutil
from datetime import datetime, timezone
from pathlib import Path

from t2w_common import BATCH_FILE_RE, die, find_data_dir, find_octree_dir, is_inside, parse_triplet


def index_dir(d: Path) -> tuple[dict[tuple[int, int, int], Path], tuple[str, str]]:
    idx, patterns = {}, set()
    for f in d.iterdir():
        m = BATCH_FILE_RE.match(f.name)
        if f.is_file() and m:
            idx[(int(m["x"]), int(m["y"]), int(m["z"]))] = f
            patterns.add((m["prefix"], m["ext"]))
    if len(patterns) != 1:
        die(f"expected one file naming pattern in {d}, found {patterns}")
    return idx, patterns.pop()


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install (base game, receives terrain)")
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install (terrain source)")
    ap.add_argument("--bz-center", required=True, help="BZ batch x,y,z to center on")
    ap.add_argument("--sn-center", required=True, help="SN batch x,y,z where that center should land")
    ap.add_argument("--radius", type=int, default=2, help="horizontal radius in batches (2 -> 5x5 columns)")
    ap.add_argument("--y-mode", choices=["all", "radius"], default="all",
                    help="all: take every vertical batch of each column; radius: only center.y +/- radius")
    ap.add_argument("--sn-grid", help="SN batch grid size x,y,z (from the F9 dump) to warn about clipped batches")
    ap.add_argument("--out", required=True, type=Path, help="overlay folder (usually plugins/TaleOfTwoWaters/overlay)")
    ap.add_argument("--clean", action="store_true", help="empty the overlay folder first")
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()

    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    for game_dir in (sn_data, bz_data):
        if is_inside(a.out, game_dir / "StreamingAssets"):
            die("--out must not be inside a game's StreamingAssets; originals are never touched")

    sn_oct, bz_oct = find_octree_dir(sn_data), find_octree_dir(bz_data)
    src_idx, src_pat = index_dir(bz_oct)   # source: Below Zero
    dst_idx, dst_pat = index_dir(sn_oct)   # destination grid: Subnautica
    if src_pat != dst_pat:
        die(f"file naming differs between games: BZ {src_pat} vs SN {dst_pat}; the loader will need a rename rule")
    prefix, ext = dst_pat

    sc, dc = parse_triplet(a.bz_center), parse_triplet(a.sn_center)
    off = tuple(d - s for s, d in zip(sc, dc))
    grid = parse_triplet(a.sn_grid) if a.sn_grid else None

    plan, clipped, overwrites = [], [], 0
    for (x, y, z), src in sorted(src_idx.items()):
        if abs(x - sc[0]) > a.radius or abs(z - sc[2]) > a.radius:
            continue
        if a.y_mode == "radius" and abs(y - sc[1]) > a.radius:
            continue
        dst = (x + off[0], y + off[1], z + off[2])
        if grid and not all(0 <= d < g for d, g in zip(dst, grid)):
            clipped.append(dst)
            continue
        overwrites += dst in dst_idx
        plan.append((src, dst))

    if not plan:
        die("nothing selected; check --bz-center against the BZ range in reports/inventory.md")

    print(f"offset {off}; {len(plan)} batches selected, {overwrites} replace existing SN batches, "
          f"{len(clipped)} fall outside the SN grid and are skipped")

    if a.dry_run:
        for src, dst in plan[:20]:
            print(f"  {src.name} -> {prefix}-{dst[0]}-{dst[1]}-{dst[2]}.{ext}")
        return

    if a.clean and a.out.exists():
        for f in a.out.iterdir():
            if f.is_file():
                f.unlink()
    a.out.mkdir(parents=True, exist_ok=True)
    for src, dst in plan:
        shutil.copy2(src, a.out / f"{prefix}-{dst[0]}-{dst[1]}-{dst[2]}.{ext}")

    manifest = {
        "tool": "build_terrain_overlay", "version": 2, "direction": "below_zero -> subnautica",
        "built_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "bz_octrees": str(bz_oct), "sn_octrees": str(sn_oct),
        "bz_center": sc, "sn_center": dc, "offset": off, "radius": a.radius, "y_mode": a.y_mode,
        "files": len(plan), "replaced_sn_batches": overwrites, "clipped": clipped,
    }
    (a.out / "overlay_manifest.json").write_text(json.dumps(manifest, indent=2))
    # read by the plugin's teleport key (F10)
    (a.out / "warp_target.txt").write_text(f"{dc[0]} {dc[1]} {dc[2]}\n")
    print(f"wrote {len(plan)} files + overlay_manifest.json + warp_target.txt to {a.out}")


if __name__ == "__main__":
    main()
