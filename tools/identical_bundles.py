#!/usr/bin/env python3
"""Find which Addressables bundles of one game are the same build as a bundle of the other game.

Matching is by the set of CAB file names inside the bundle (the prepare_sn_bundles.py method), not by file name:
many bundle file names exist in both games with different CAB names (duplicateassetssorted_assets_bundleNNN_*), and a
bundle could also exist under another file name. Unity refuses to load a second bundle whose CAB names are already
loaded, so a source bundle that shares its CAB names with a target bundle can only be used through the target's copy.

Measured 2026-12-06: the CAB name is NOT a content hash. Bundles with the same CAB names can still differ (other
objects, other script hashes), so matched pairs are also compared byte for byte: file size, then SHA-256.

--direction says which game's bundles are listed (the source, loaded into the other game, the target):
  bz-to-sn (default): BZ bundles loaded into Subnautica (Subnautica is the base game)
  sn-to-bz: SN bundles loaded into Below Zero (the old prepare_sn_bundles.py check)

Per matched pair: "byte_identical" true/false (false at once when sizes differ; null with --no-hash and equal sizes).

Writes <out>/identical_bundles_<direction>.json. Read-only on both installs; refuses to write inside either install.

usage: python tools/identical_bundles.py --sn "<SN dir>" --bz "<BZ dir>" [--direction bz-to-sn] [--out reports]
"""
from __future__ import annotations

import argparse
import hashlib
import json
import sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # embedded Python (._pth) does not add the script folder

from t2w_common import die, find_data_dir, is_inside
from unity_bundle import Bundle

DIRECTIONS = ("bz-to-sn", "sn-to-bz")


def aa_dir(game: Path) -> Path:
    return find_data_dir(game) / "StreamingAssets" / "aa" / "StandaloneWindows64"


def _cabs(f: Path):
    try:
        return f.name, tuple(sorted(n.path for n in Bundle(f, header_only=True).nodes)), None
    except Exception as e:  # report and go on
        return f.name, None, f"{type(e).__name__}: {e}"


def cab_names(d: Path, jobs: int | None = None) -> dict[str, tuple[str, ...]]:
    files = sorted(d.glob("*.bundle"))
    out = {}
    with ProcessPoolExecutor(jobs) as ex:
        for name, cabs, err in ex.map(_cabs, files, chunksize=64):
            if cabs is None:
                print("skip", name, err, file=sys.stderr)
            else:
                out[name] = cabs
    return out


def _sha(f: Path) -> str:
    h = hashlib.sha256()
    with open(f, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def match(src_dir: Path, dst_dir: Path, jobs: int | None = None):
    """Returns (src cabs, dst cabs, {src bundle: dst bundle}) for source bundles whose CAB set equals a target's."""
    src, dst = cab_names(src_dir, jobs), cab_names(dst_dir, jobs)
    by_cabs = {}
    for name, cabs in dst.items():
        by_cabs.setdefault(cabs, []).append(name)
    pairs = {}
    for name, cabs in src.items():
        cands = by_cabs.get(cabs)
        if cands:
            pairs[name] = name if name in cands else sorted(cands)[0]
    return src, dst, pairs


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path)
    ap.add_argument("--bz", required=True, type=Path)
    ap.add_argument("--direction", choices=DIRECTIONS, default="bz-to-sn")
    ap.add_argument("--out", type=Path, default=Path("reports"))
    ap.add_argument("--no-hash", action="store_true", help="skip SHA-256 of matched pairs")
    ap.add_argument("--jobs", type=int)
    a = ap.parse_args()
    for root in (a.sn, a.bz):
        if is_inside(a.out, root):
            die(f"refusing to write inside a game install: {a.out}")
    src_game, dst_game = (a.bz, a.sn) if a.direction == "bz-to-sn" else (a.sn, a.bz)
    src_tag, dst_tag = a.direction.split("-to-")
    src_dir, dst_dir = aa_dir(src_game), aa_dir(dst_game)
    src, dst, pairs = match(src_dir, dst_dir, a.jobs)

    same_name = {n for n in src if n in dst}
    identical = {}
    size_diff, hash_diff = [], []
    for s_name, d_name in sorted(pairs.items()):
        sf, df = src_dir / s_name, dst_dir / d_name
        e = {dst_tag: d_name, "size": sf.stat().st_size, "byte_identical": None}
        if sf.stat().st_size != df.stat().st_size:
            e["size_" + dst_tag] = df.stat().st_size
            e["byte_identical"] = False
            size_diff.append(s_name)
        elif not a.no_hash:
            e["byte_identical"] = _sha(sf) == _sha(df)
            if not e["byte_identical"]:
                hash_diff.append(s_name)
        identical[s_name] = e
    summary = {
        f"{src_tag}_bundles": len(src),
        f"{dst_tag}_bundles": len(dst),
        "same_file_name": len(same_name),
        "same_file_name_same_cab": sum(1 for n in pairs if pairs[n] == n),
        "same_file_name_different_cab": sum(1 for n in same_name if pairs.get(n) != n),
        "same_cab_other_file_name": sum(1 for n in pairs if pairs[n] != n),
        "same_cab_names_total": len(pairs),
        "same_cab_byte_identical": None if a.no_hash else sum(1 for e in identical.values() if e["byte_identical"]),
        "same_cab_size_differs": len(size_diff),
        "same_cab_same_size_bytes_differ": None if a.no_hash else len(hash_diff),
        f"{src_tag}_bundles_to_load_from_{src_tag}": len(src) - len(pairs),
    }
    a.out.mkdir(parents=True, exist_ok=True)
    path = a.out / f"identical_bundles_{a.direction}.json"
    path.write_text(json.dumps({
        "direction": a.direction,
        "method": "same sorted CAB file name set inside the bundle",
        "summary": summary,
        "same_cab_names": identical,
        "byte_identical": sorted(n for n, e in identical.items() if e["byte_identical"]),
        "same_file_name_different_cab": sorted(n for n in same_name if pairs.get(n) != n),
        "size_differs": size_diff,
        "sha256_differs": hash_diff,
    }, indent=1), encoding="utf-8")
    for k, v in summary.items():
        print(f"{k}: {v}")
    print("->", path)


if __name__ == "__main__":
    main()
