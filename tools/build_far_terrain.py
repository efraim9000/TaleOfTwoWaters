#!/usr/bin/env python3
"""Far terrain for the merged world: Below Zero-style low-detail terrain (clipmap level 4) in Subnautica.

Why: Subnautica draws no terrain beyond clipmap level 3 (about +-512 m around the camera). Its shipped settings
switch level 4 off (`ignoreMeshes: true`, 1x1 chunk) and park the LOD-4 octree streamer on batch (0,0,0)
(`lowDetailOctreesSettings` 1x1x1). Below Zero ships the same engine code with level 4 on (15x3 chunks of 256 m,
about +-1920 m) and the LOD-4 streamer spanning 25x5x25 batches. In the merged world that is what lets the BZ
glaciers and islands be seen from the transition band and the SN side.

What it writes (into --out, which mirrors SNUnmanagedData like the served world folder):
  clipmaps-{low,medium,high}.json   SN's own file with the last level replaced by BZ's level-4 shape
                                    (chunksPerSide, chunksVertically, ignoreMeshes false, fadeMeshes, simplify) but
                                    WITHOUT BZ's `overrideBlockType` (SN's ClipMapManager.LevelSettings has no such
                                    field; level 4 keeps maxBlockTypes 1, like SN's level 3).
  streaming-{low,medium,high}.json  the served world's streaming settings (from --world, i.e. build_world_grid.py
                                    output) with lowDetailOctreesSettings = batchesPerSide 2R+1, batchesVertically 5,
                                    center y 19 (BZ's value) and a center range that FOLLOWS the camera over the
                                    whole grid (BZ fixes it at the middle of its 25-batch world; the merged grid is
                                    52 batches long, so a fixed center cannot cover it).

The plugin serves every file under its world folder in place of the same path under SNUnmanagedData
(OctreeRedirect mirror, FileStream hook), so copy the output files next to world/streaming-*.json.

Run AFTER build_world_grid.py (it rewrites streaming-*.json). Only reads the game installs.

usage:
  python tools/build_far_terrain.py --sn "<SN>" --bz "<BZ>" --world "<SN>/BepInEx/plugins/TaleOfTwoWaters/world" --out <dir>
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path

import sys
sys.path.insert(0, str(Path(__file__).resolve().parent))  # embedded Python (._pth) does not add the script folder

from t2w_common import die, find_data_dir, is_inside

QUALITIES = ("low", "medium", "high")
LEVEL4_KEYS = ("chunksPerSide", "chunksVertically", "ignoreMeshes", "fadeMeshes", "castShadows", "colliders",
               "grass", "entities", "maxBlockTypes", "downsamples", "visual")


def unmanaged(data_dir: Path) -> Path:
    hits = [p.parent for p in (data_dir / "StreamingAssets").rglob("clipmaps-high.json")]
    if len(hits) != 1:
        die(f"expected one clipmaps-high.json under {data_dir}, found {len(hits)}")
    return hits[0]


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", type=Path, required=True, help="Subnautica install")
    ap.add_argument("--bz", type=Path, required=True, help="Below Zero install (level-4 shape is read from it)")
    ap.add_argument("--world", type=Path, required=True, help="served world folder (build_world_grid.py --out)")
    ap.add_argument("--out", type=Path, required=True, help="output folder (copy its files into the world folder)")
    ap.add_argument("--radius", type=int, default=12, help="LOD-4 octree batches around the camera batch (default 12 = BZ's 25)")
    ap.add_argument("--center-y", type=int, default=19, help="LOD-4 streamer center batch y (BZ: 19, the sea-level batch)")
    ap.add_argument("--vertical", type=int, default=5, help="LOD-4 streamer batches vertically (BZ: 5)")
    a = ap.parse_args()

    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    for d in (sn_data, bz_data):
        if is_inside(a.out, d / "StreamingAssets"):
            die("--out must not be inside a game's StreamingAssets")
    sn_un, bz_un = unmanaged(sn_data), unmanaged(bz_data)

    manifest = a.world / "grid_manifest.json"
    if not manifest.is_file():
        die(f"{manifest} missing: run build_world_grid.py first")
    nb = json.loads(manifest.read_text())["grid_batches"]          # [x, y, z] batches

    a.out.mkdir(parents=True, exist_ok=True)
    r = a.radius
    side = 2 * r + 1

    def center_range(n: int) -> tuple[int, int]:
        lo, hi = r, n - 1 - r
        return (lo, hi) if lo <= hi else ((n - 1) // 2, (n - 1) // 2)

    cx, cz = center_range(nb[0]), center_range(nb[2])
    cy = max(0, min(nb[1] - 1, a.center_y))
    for q in QUALITIES:
        # clipmaps: SN file, last level reshaped like BZ's last level
        sn_clip = json.loads((sn_un / f"clipmaps-{q}.json").read_text())
        bz_clip = json.loads((bz_un / f"clipmaps-{q}.json").read_text())
        sn_l4, bz_l4 = sn_clip["levels"][-1], bz_clip["levels"][-1]
        if len(sn_clip["levels"]) != len(bz_clip["levels"]) or sn_l4.get("downsamples") != bz_l4.get("downsamples"):
            die(f"clipmaps-{q}: level layouts differ between the games; check by hand")
        for k in LEVEL4_KEYS:
            if k in bz_l4:
                sn_l4[k] = bz_l4[k]
        sn_l4.pop("overrideBlockType", None)                         # BZ-only field
        (a.out / f"clipmaps-{q}.json").write_text(json.dumps(sn_clip, indent=4))

        # streaming: served world's file (keeps build_world_grid's octreesSettings), LOD-4 streamer widened
        src = a.world / f"streaming-{q}.json"
        if not src.is_file():
            src = sn_un / f"streaming-{q}.json"
        cfg = json.loads(src.read_text())
        cfg["lowDetailOctreesSettings"] = {
            "batchesPerSide": side, "batchesVertically": a.vertical,
            "centerMin": {"x": cx[0], "y": cy, "z": cz[0]},
            "centerMax": {"x": cx[1], "y": cy, "z": cz[1]},
        }
        (a.out / f"streaming-{q}.json").write_text(json.dumps(cfg, indent=4))
        print(f"{q}: level 4 {sn_l4['chunksPerSide']}x{sn_l4['chunksVertically']} chunks "
              f"(ignoreMeshes {sn_l4.get('ignoreMeshes')}), LOD-4 octrees {side}x{a.vertical}x{side} "
              f"center x {cx} y {cy} z {cz}")
    print(f"wrote {a.out}")


if __name__ == "__main__":
    main()
