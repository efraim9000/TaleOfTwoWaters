#!/usr/bin/env python3
"""Stage 0 - Discovery.

Inventories the StreamingAssets of both installs and compares them:
Unity version, world-data folders, batch coordinate ranges and file headers.
Read-only. Writes reports/inventory.json and reports/inventory.md.

usage:
  python tools/inventory.py --sn "D:/Steam/steamapps/common/Subnautica" \
                            --bz "D:/Steam/steamapps/common/SubnauticaZero"
"""
from __future__ import annotations

import argparse
import json
from collections import Counter, defaultdict
from pathlib import Path

from t2w_common import BATCH_FILE_RE, find_data_dir, unity_version

HEADER_BYTES = 16


def scan(data_dir: Path) -> dict:
    sa = data_dir / "StreamingAssets"
    top = defaultdict(lambda: {"files": 0, "bytes": 0, "ext": Counter()})
    groups: dict[str, dict] = {}

    for f in sa.rglob("*"):
        if not f.is_file():
            continue
        rel = f.relative_to(sa)
        size = f.stat().st_size
        t = top[rel.parts[0] if len(rel.parts) > 1 else "."]
        t["files"] += 1
        t["bytes"] += size
        t["ext"][f.suffix.lower()] += 1

        m = BATCH_FILE_RE.match(f.name)
        if not m:
            continue
        key = f"{rel.parent.as_posix()}|{m['prefix']}|{m['ext']}"
        g = groups.setdefault(key, {
            "dir": rel.parent.as_posix(), "prefix": m["prefix"], "ext": m["ext"],
            "count": 0, "bytes": 0, "min": [10**9] * 3, "max": [-10**9] * 3,
            "magic": Counter(), "samples": [],
        })
        xyz = (int(m["x"]), int(m["y"]), int(m["z"]))
        g["count"] += 1
        g["bytes"] += size
        g["min"] = [min(a, b) for a, b in zip(g["min"], xyz)]
        g["max"] = [max(a, b) for a, b in zip(g["max"], xyz)]
        with f.open("rb") as fh:
            head = fh.read(HEADER_BYTES)
        g["magic"][head[:4].hex()] += 1
        if len(g["samples"]) < 3:
            g["samples"].append({"file": f.name, "size": size, "head": head.hex(" ")})

    for g in groups.values():
        g["magic"] = dict(g["magic"].most_common(5))
    return {
        "data_dir": str(data_dir),
        "unity_version": unity_version(data_dir),
        "addressables_catalog": any((sa / "aa").glob("catalog*.json")) if (sa / "aa").is_dir() else False,
        "top_level": {k: {**v, "ext": dict(v["ext"].most_common(8))} for k, v in sorted(top.items())},
        "batch_groups": groups,
    }


def group_id(g: dict) -> str:
    # compare across games by folder *name* + prefix + ext (parent paths may differ)
    return f"{g['dir'].split('/')[-1]}|{g['prefix']}|{g['ext']}"


def report_md(sn: dict, bz: dict) -> str:
    out = ["# Tale of Two Waters - install inventory", ""]
    out += ["| | Subnautica | Below Zero |", "|---|---|---|",
            f"| Data dir | `{sn['data_dir']}` | `{bz['data_dir']}` |",
            f"| Unity | {sn['unity_version']} | {bz['unity_version']} |",
            f"| Addressables catalog | {sn['addressables_catalog']} | {bz['addressables_catalog']} |", ""]
    same_unity = sn["unity_version"] and sn["unity_version"] == bz["unity_version"]
    out.append(f"**Unity versions match:** {'yes' if same_unity else 'NO - check before anything else'}")
    out += ["", "## Batch-coordinate file groups", "",
            "| Group | SN count | SN range (x,y,z) | BZ count | BZ range (x,y,z) | Top magic SN / BZ | Magic match |",
            "|---|---|---|---|---|---|---|"]
    sn_g = {group_id(g): g for g in sn["batch_groups"].values()}
    bz_g = {group_id(g): g for g in bz["batch_groups"].values()}
    for gid in sorted(set(sn_g) | set(bz_g)):
        a, b = sn_g.get(gid), bz_g.get(gid)
        rng = lambda g: f"{tuple(g['min'])} -> {tuple(g['max'])}" if g else "-"
        mag = lambda g: next(iter(g["magic"]), "-") if g else "-"
        match = "yes" if a and b and mag(a) == mag(b) else ("-" if not (a and b) else "NO")
        out.append(f"| `{gid}` | {a['count'] if a else '-'} | {rng(a)} | {b['count'] if b else '-'} | {rng(b)} "
                   f"| {mag(a)} / {mag(b)} | {match} |")
    out += ["", "## What to look at", "",
            "- `CompiledOctreesCache` group: matching magic bytes is a good sign that Below Zero can read Subnautica's terrain.",
            "- Compare the BZ y-range with the SN y-range: if SN's terrain needs more vertical batches than BZ's grid has, "
            "the overlay will be clipped until the grid is expanded (pipeline stage T2).",
            "- Full per-group samples (first 16 bytes) are in `inventory.json`.", ""]
    return "\n".join(out)


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install folder")
    ap.add_argument("--bz", required=True, type=Path, help="Subnautica: Below Zero install folder")
    ap.add_argument("--out", type=Path, default=Path("reports"))
    a = ap.parse_args()

    sn_dir, bz_dir = find_data_dir(a.sn), find_data_dir(a.bz)
    if sn_dir == bz_dir:
        raise SystemExit("error: --sn and --bz point at the same install")
    print(f"scanning {sn_dir} ...")
    sn = scan(sn_dir)
    print(f"scanning {bz_dir} ...")
    bz = scan(bz_dir)

    a.out.mkdir(parents=True, exist_ok=True)
    (a.out / "inventory.json").write_text(json.dumps({"subnautica": sn, "below_zero": bz}, indent=2))
    (a.out / "inventory.md").write_text(report_md(sn, bz))
    print(f"wrote {a.out / 'inventory.md'} and {a.out / 'inventory.json'}")


if __name__ == "__main__":
    main()
