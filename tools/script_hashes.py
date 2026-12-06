#!/usr/bin/env python3
"""Script layout hashes: which Addressables bundles of one game the other game would refuse.

Both games' bundles were built without type trees. Each MonoBehaviour type entry in a bundle stores an old type hash
of the script's serialized layout, next to a reference to its MonoScript (assembly, namespace, class). When the
running game's class has another layout, Unity refuses the WHOLE bundle ("references scripts that are not compatible
with the currently loaded ones").

--direction names the source (bundles being loaded) and the target (the running game):
  bz-to-sn (default): BZ bundles loaded into Subnautica (Subnautica is the base game)
  sn-to-bz: SN bundles loaded into Below Zero (the earlier BZ-base measurement)

Target hashes come from the target's own bundles and, unless --no-target-assets, from its other serialized files in
<Data> (globalgamemanagers*, level*, sharedassets*, resources.assets). Whether a class exists in the target at all is
read from the target's Managed assemblies (tools/dotnet_types.py).

Class status (source class vs target):
  same            a target hash equals the source hash
  different       the target class is in target serialized files, only with other hashes   -> bundle refused
  target-unseen   the class exists in the target's assemblies but no target file uses it (hash unknown). If decompiles
                  are given, "source_identical" says whether both decompiled .cs files are equal (a hint, not proof)
  missing         the class (or its assembly) does not exist in the target                  -> MonoBehaviour can't bind
  unresolved      the MonoScript reference could not be resolved

Bundle verdict (first that applies): refused (any 'different'), missing (any 'missing'; Unity's behaviour for a
missing class without type trees is unverified, the component is at best a missing script), unknown (any
'target-unseen'/'unresolved'), loadable (all same, or no scripts).

Source bundles are grouped with tools/identical_bundles.py's method: byte-identical to a target bundle (target already
has it), same CAB names but other content (conflicts with the target copy, only one of the two can be loaded), and
the rest (must be loaded from the source game). Counts are given for the rest and for all.

Writes <out>/script_hashes.json and script_hashes.md. Read-only on both installs; refuses to write inside either.

usage: python tools/script_hashes.py --sn "<SN dir>" --bz "<BZ dir>" [--direction bz-to-sn] [--out reports/scripts_bz_to_sn]
"""
from __future__ import annotations

import argparse
import json
import re
import struct
import sys
from collections import Counter, defaultdict
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # embedded Python (._pth) does not add the script folder

from dotnet_types import type_names
from identical_bundles import DIRECTIONS, aa_dir, match, _sha
from t2w_common import die, find_data_dir, is_inside
from unity_bundle import Bundle, BundleError, SFile

DECOMP_SUFFIX = {"Assembly-CSharp.dll": "", "Assembly-CSharp-firstpass.dll": "_fp", "Unity.Addressables.dll": "_aa",
                 "Unity.ResourceManager.dll": "_rm"}


def _monoscript(s: SFile, o) -> tuple[str, str]:
    d = s.obj_bytes(o); p = 0

    def st():
        nonlocal p
        n, = struct.unpack_from("<i", d, p)
        v = d[p + 4:p + 4 + n].decode("utf-8", "replace")
        p = (p + 4 + n + 3) & ~3
        return v
    st(); p += 4 + 16                      # m_Name, m_ExecutionOrder, m_PropertiesHash
    cls, ns, asm = st(), st(), st()
    return asm, (ns + "." if ns else "") + cls


def _ref_name(path: str) -> str:
    return path.replace("\\", "/").rsplit("/", 1)[-1].lower()


def scan_file(name: str, data: bytes):
    """-> (script refs [(file key, path id, hash)], monoscripts {(file key, path id): (asm, class)})"""
    s = SFile(data, name)
    me = _ref_name(name)
    refs, ms = [], {}
    for t in s.types:
        if t.class_id != 114 or t.script_index < 0:
            continue
        fi, pid = s.script_types[t.script_index]
        key = me if fi == 0 else _ref_name(s.externals[fi - 1])
        refs.append((key, pid, t.old_hash.hex()))
    ms_types = {i for i, t in enumerate(s.types) if t.class_id == 115}
    for o in s.objects:
        if o.type_index in ms_types:
            try:
                ms[(me, o.path_id)] = _monoscript(s, o)
            except (struct.error, UnicodeError):
                pass
    return refs, ms


def _scan_bundle(f: Path):
    try:
        b = Bundle(f)
        refs, ms = [], {}
        for name, data in b.serialized_files():
            try:
                r, m = scan_file(name, data)
            except BundleError:
                continue
            refs += r; ms.update(m)
        return f.name, refs, ms, None
    except Exception as e:
        return f.name, [], {}, f"{type(e).__name__}: {e}"


def scan_bundles(d: Path, jobs: int | None):
    """-> {bundle: [(asm, class, hash)]}, {(asm, class): {hash}}, unresolved count"""
    files = sorted(d.glob("*.bundle"))
    raw, table = {}, {}
    with ProcessPoolExecutor(jobs) as ex:
        for name, refs, ms, err in ex.map(_scan_bundle, files, chunksize=16):
            if err:
                print("skip", name, err, file=sys.stderr)
            raw[name] = refs; table.update(ms)
    return _resolve(raw, table)


def _resolve(raw, table):
    out, hashes, unresolved = {}, defaultdict(set), 0
    for name, refs in raw.items():
        rows = []
        for key, pid, h in refs:
            k = table.get((key, pid))
            if k is None:
                unresolved += 1
                k = ("?", f"{key}:{pid}")
            hashes[k].add(h)
            rows.append((k[0], k[1], h))
        out[name] = rows
    return out, hashes, unresolved


def scan_data_dir(data: Path):
    """Target's non-Addressables serialized files (MonoScripts usually live in globalgamemanagers.assets)."""
    raw, table = {}, {}
    for f in sorted(data.iterdir()):
        n = f.name.lower()
        if not f.is_file() or n.endswith((".ress", ".resource", ".config", ".info")):
            continue
        if not (n.startswith(("globalgamemanagers", "level", "sharedassets", "resources.assets"))):
            continue
        try:
            refs, ms = scan_file(f.name, f.read_bytes())
        except (BundleError, struct.error) as e:
            print("skip", f.name, e, file=sys.stderr); continue
        raw[f.name] = refs; table.update(ms)
    return _resolve(raw, table)


def assembly_types(managed: Path, assemblies: set[str]) -> dict[str, set[str] | None]:
    out = {}
    for asm in assemblies:
        dll = managed / (asm if asm.lower().endswith(".dll") else asm + ".dll")
        try:
            out[asm] = type_names(dll) if dll.is_file() else None
        except Exception as e:
            print("cannot read", dll, e, file=sys.stderr); out[asm] = None
    return out


def _norm(text: str) -> str:
    return re.sub(r"\s+", " ", text).strip()


def source_identical(decomp: Path, src_tag: str, dst_tag: str, asm: str, cls: str):
    suf = DECOMP_SUFFIX.get(asm)
    if suf is None:
        return None
    ns, _, name = cls.rpartition(".")
    rel = Path(ns, name + ".cs") if ns else Path(name + ".cs")
    a, b = decomp / (src_tag + suf) / rel, decomp / (dst_tag + suf) / rel
    if not a.is_file() or not b.is_file():
        return None
    return _norm(a.read_text(encoding="utf-8", errors="replace")) == _norm(b.read_text(encoding="utf-8", errors="replace"))


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path)
    ap.add_argument("--bz", required=True, type=Path)
    ap.add_argument("--direction", choices=DIRECTIONS, default="bz-to-sn")
    ap.add_argument("--out", type=Path, help="default reports/scripts_<src>_to_<dst>")
    ap.add_argument("--decomp", type=Path, default=Path("decomp"), help="ilspy -p output dirs <game>[_fp|_aa|_rm]")
    ap.add_argument("--no-decomp", action="store_true",
                    help="skip the source_identical hint (no decompiles needed; verdicts are unchanged)")
    ap.add_argument("--no-target-assets", action="store_true", help="use target bundles only for target hashes")
    ap.add_argument("--no-hash", action="store_true", help="skip SHA-256 when grouping identical bundles")
    ap.add_argument("--jobs", type=int)
    a = ap.parse_args()
    src_tag, dst_tag = a.direction.split("-to-")
    out = a.out or Path("reports") / f"scripts_{src_tag}_to_{dst_tag}"
    for root in (a.sn, a.bz):
        if is_inside(out, root):
            die(f"refusing to write inside a game install: {out}")
    games = {"sn": a.sn, "bz": a.bz}
    src_data, dst_data = find_data_dir(games[src_tag]), find_data_dir(games[dst_tag])
    src_aa, dst_aa = aa_dir(games[src_tag]), aa_dir(games[dst_tag])

    print("grouping identical bundles ...", file=sys.stderr)
    _, _, pairs = match(src_aa, dst_aa, a.jobs)
    byte_same, cab_conflict = set(), set()
    for s_name, d_name in pairs.items():
        sf, df = src_aa / s_name, dst_aa / d_name
        same = sf.stat().st_size == df.stat().st_size and (a.no_hash or _sha(sf) == _sha(df))
        (byte_same if same else cab_conflict).add(s_name)

    print(f"scanning {src_tag} bundles ...", file=sys.stderr)
    src_b, src_h, src_unres = scan_bundles(src_aa, a.jobs)
    print(f"scanning {dst_tag} bundles ...", file=sys.stderr)
    dst_b, dst_h, dst_unres = scan_bundles(dst_aa, a.jobs)
    dst_h = {k: set(v) for k, v in dst_h.items()}
    dst_from_assets = Counter()
    if not a.no_target_assets:
        _, asset_h, _ = scan_data_dir(dst_data)
        for k, v in asset_h.items():
            if k not in dst_h:
                dst_from_assets["new class"] += 1
            dst_h.setdefault(k, set()).update(v)

    asms = {k[0] for k in src_h if k[0] != "?"}
    dst_types = assembly_types(dst_data / "Managed", asms)

    classes = {}
    for k, hs in sorted(src_h.items()):
        asm, cls = k
        tgt = dst_h.get(k)
        e = {"assembly": asm, "class": cls, src_tag: sorted(hs), dst_tag: sorted(tgt or [])}
        if asm == "?":
            st = "unresolved"
        elif tgt:
            st = "same" if hs & tgt else "different"
        else:
            types = dst_types.get(asm)
            st = "missing" if types is None or cls not in types else "target-unseen"
        e["status"] = st
        if st in ("target-unseen", "different") and not a.no_decomp and a.decomp.is_dir():
            e["source_identical"] = source_identical(a.decomp, src_tag, dst_tag, asm, cls)
        classes[f"{asm}|{cls}"] = e

    def verdict(rows):
        sts = {classes[f"{r[0]}|{r[1]}"]["status"] for r in rows}
        if "different" in sts:
            return "refused"
        if "missing" in sts:
            return "missing"
        if sts & {"target-unseen", "unresolved"}:
            return "unknown"
        return "loadable"

    bundles = {}
    for name, rows in sorted(src_b.items()):
        group = "byte_identical" if name in byte_same else "cab_conflict" if name in cab_conflict else "load_from_source"
        bad = sorted({f"{r[0]}|{r[1]}" for r in rows if classes[f"{r[0]}|{r[1]}"]["status"] != "same"})
        bundles[name] = {"group": group, "verdict": verdict(rows), "scripts": len({(r[0], r[1]) for r in rows}),
                         "non_matching": bad}

    def tally(sel):
        return dict(Counter(b["verdict"] for b in sel))
    load = [b for b in bundles.values() if b["group"] == "load_from_source"]
    st_count = Counter(c["status"] for c in classes.values())
    block_diff = Counter(c for b in load for c in b["non_matching"] if classes[c]["status"] == "different")
    block_miss = Counter(c for b in load for c in b["non_matching"] if classes[c]["status"] == "missing")
    block_unseen = Counter(c for b in load for c in b["non_matching"] if classes[c]["status"] == "target-unseen")
    # bundles held back by exactly one class: fixing that one class would free them
    sole = Counter(b["non_matching"][0] for b in load if len(b["non_matching"]) == 1 and b["verdict"] in ("refused", "missing"))
    summary = {
        "direction": a.direction,
        f"{src_tag}_script_classes": dict(st_count),
        f"{src_tag}_bundles": len(bundles),
        "groups": dict(Counter(b["group"] for b in bundles.values())),
        "verdicts_load_from_source": tally(load),
        "verdicts_load_from_source_with_scripts": tally([b for b in load if b["scripts"]]),
        "load_from_source_any_missing_class": sum(1 for b in load
                                                  if any(classes[c]["status"] == "missing" for c in b["non_matching"])),
        "verdicts_scene_bundles": tally([b for n, b in bundles.items() if "_scenes_" in n or ".unity" in n]),
        "verdicts_all": tally(bundles.values()),
        "verdicts_cab_conflict": tally([b for b in bundles.values() if b["group"] == "cab_conflict"]),
        "unresolved_script_refs": {src_tag: src_unres, dst_tag: dst_unres},
        "target_classes_only_in_data_files": dst_from_assets["new class"],
        "target_unseen_source_identical": dict(Counter(str(c.get("source_identical")) for c in classes.values()
                                                       if c["status"] == "target-unseen")),
        "different_source_identical": dict(Counter(str(c.get("source_identical")) for c in classes.values()
                                                   if c["status"] == "different")),
    }
    out.mkdir(parents=True, exist_ok=True)
    (out / "script_hashes.json").write_text(json.dumps({
        "summary": summary, "classes": classes, "bundles": bundles,
        "blocking_different": dict(block_diff.most_common()), "blocking_missing": dict(block_miss.most_common()),
        "unknown_target_unseen": dict(block_unseen.most_common()), "sole_blocker": dict(sole.most_common()),
        f"{dst_tag}_hashes": {"|".join(k): sorted(v) for k, v in sorted(dst_h.items())},
    }, indent=1), encoding="utf-8")

    both = Counter(); both.update(block_diff); both.update(block_miss)
    L = [f"# Script layout hashes, {a.direction}", "", "```", json.dumps(summary, indent=1), "```", "",
         f"## Classes blocking most {src_tag}-only bundles (bundles that contain the class; status)", ""]
    L += [f"    {n:5}  {k}  ({classes[k]['status']})" for k, n in both.most_common(60)]
    L += ["", f"## Blocking, class exists in {dst_tag} with a different layout ({len(block_diff)})", ""]
    L += [f"    {n:5}  {k}  source_identical={classes[k].get('source_identical')}" for k, n in block_diff.most_common()]
    L += ["", f"## Blocking, class does not exist in {dst_tag} ({len(block_miss)})", ""]
    L += [f"    {n:5}  {k}" for k, n in block_miss.most_common()]
    L += ["", f"## Unknown: class exists in {dst_tag} but no {dst_tag} file uses it ({len(block_unseen)})", ""]
    L += [f"    {n:5}  {k}  source_identical={classes[k].get('source_identical')}" for k, n in block_unseen.most_common()]
    L += ["", "## Sole blocker (bundles held back by this one class only)", ""]
    L += [f"    {n:5}  {k}  ({classes[k]['status']})" for k, n in sole.most_common(60)]
    (out / "script_hashes.md").write_text("\n".join(L) + "\n", encoding="utf-8")
    print("\n".join(L[:6 + json.dumps(summary, indent=1).count("\n")]))
    print("->", out)


if __name__ == "__main__":
    main()
