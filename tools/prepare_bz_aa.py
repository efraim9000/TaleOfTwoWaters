"""Prepare the data the plugin needs to load Below Zero prefabs inside Subnautica (BzAddressables.cs).

Writes into <out> (normally <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_aa):
  bz_catalog.json.gz  BZ's decoded binary Addressables catalog (tools/decode_bz_catalog.py), copied as is.
  bundle_map.json     {"same_cab": {bz_bundle: sn_bundle}, "refused": [bz_bundle, ...]}
                      same_cab: BZ bundles whose CAB names SN already uses (byte-identical or not). Unity cannot load
                      both, so the plugin points them at SN's copy. refused: bundles Unity will refuse in SN (script
                      layout hashes differ), counted in the plugin status only.

Inputs come from reports/ (git-ignored): tools/decode_bz_catalog.py, tools/identical_bundles.py --direction bz-to-sn,
tools/script_hashes.py --direction bz-to-sn. Nothing from either game is written to tracked files.
"""
import argparse
import json
import shutil
from pathlib import Path


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--reports", default="reports", help="reports folder (default: reports)")
    ap.add_argument("--sn", help="SN install: also map BZ bundles that share ANY CAB name with an SN bundle (Unity refuses to load both)")
    ap.add_argument("--bz", help="BZ install (needed with --sn)")
    ap.add_argument("--out", required=True, help="output folder, e.g. <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_aa")
    a = ap.parse_args()
    rep = Path(a.reports)
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)

    cat = rep / "bz_catalog" / "bz_catalog.json.gz"
    ident = json.loads((rep / "scripts_bz_to_sn" / "identical_bundles_bz-to-sn.json").read_text(encoding="utf-8"))
    hashes = json.loads((rep / "scripts_bz_to_sn" / "script_hashes.json").read_text(encoding="utf-8"))

    same_cab = {bz: v["sn"] for bz, v in ident["same_cab_names"].items()}
    if a.sn and a.bz:
        # identical_bundles.py lists bundles whose CAB sets match; a single shared CAB is enough for Unity to refuse
        # the second bundle ("another AssetBundle with the same files is already loaded"), e.g. fonts_assets_all.
        import sys
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        from unity_bundle import Bundle
        def cabs(p):
            try:
                return [n.path for n in Bundle(p, header_only=True).nodes if "." not in n.path]
            except Exception:
                return []
        sub = Path("StreamingAssets") / "aa" / "StandaloneWindows64"
        sn_dir = Path(a.sn) / "Subnautica_Data" / sub
        bz_dir = Path(a.bz) / "SubnauticaZero_Data" / sub
        sn_cab = {c: f.name for f in sn_dir.glob("*.bundle") for c in cabs(f)}
        extra = 0
        for f in bz_dir.glob("*.bundle"):
            if f.name in same_cab:
                continue
            hit = next((sn_cab[c] for c in cabs(f) if c in sn_cab), None)
            if hit:
                same_cab[f.name] = hit
                extra += 1
        print(f"bz_aa: {extra} more bundles share at least one CAB name with an SN bundle")
    refused = sorted(n for n, v in hashes["bundles"].items() if v.get("verdict") == "refused" and n not in same_cab)
    shutil.copyfile(cat, out / "bz_catalog.json.gz")
    (out / "bundle_map.json").write_text(json.dumps({"same_cab": same_cab, "refused": refused}, indent=0), encoding="utf-8")
    print(f"bz_aa: catalog copied; {len(same_cab)} bundles mapped to SN's copy; {len(refused)} refused in SN -> {out}")


if __name__ == "__main__":
    main()
