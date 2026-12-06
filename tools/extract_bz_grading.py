#!/usr/bin/env python3
"""Extract both games' camera post-processing (Unity Post-processing Stack v1) settings (offline, read-only).

The final image of each game goes through the MainCamera's ``PostProcessingBehaviour`` (profile chosen by
``UwePostProcessingManager``) and then ``ColorCorrection``. Both live in the Main scene (GameObject
"MainCamera" in the scene file of ``main.unity_<hash>.bundle``); the ``PostProcessingProfile`` assets they point at
are in another bundle and are resolved through the CAB index.

  SN  UwePostProcessingManager.defaultProfile = PostProcessingBehaviour.profile = "default_Post-FXProfile"
      (colour grading off in the asset; the Graphics > Color Grading option turns it on with Neutral or ACES)
  BZ  UwePostProcessingManager.filmicProfile  = PostProcessingBehaviour.profile = "filmic_Post-FXProfile"
      (BZ's UwePostProcessingManager always uses it, always ACES)

The tool records the parts that shape the image (bloom, colour grading basics and tonemapper, eye adaptation,
ColorCorrection exposures), checks that curves / channel mixer / colour wheels are identity, and lists every
serialized field that differs between SN's and BZ's profile. The plugin's BzGrading module reads the output.

Read-only on the installs. Python stdlib only. Writes only --out (and its manifest) unless --dry-run.

usage:
  python tools/extract_bz_grading.py --sn "C:/.../Subnautica" --bz "C:/.../SubnauticaZero"
         [--out "<SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_grading/bz_grading.json"] [--dry-run]

Layouts: reports/layouts/{sn,bz}.json (tools/LayoutDump); every parse must consume the object exactly.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from t2w_common import die, find_data_dir, is_inside  # noqa: E402
from unity_assets import PPtr, read_gameobject, read_monobehaviour_header  # noqa: E402
from unity_layouts import Layouts, LayoutError, Ref  # noqa: E402
from extract_bz_atmosphere import AaFolder, script_class  # noqa: E402

FORMAT = "t2w-bz-grading/1"
ASM = "Assembly-CSharp.dll|"
PROFILE = ASM + "UnityEngine.PostProcessing.PostProcessingProfile"
WANTED = ("UwePostProcessingManager", "UnityEngine.PostProcessing.PostProcessingBehaviour", "ColorCorrection")
TONEMAPPERS = {0: "None", 1: "ACES", 2: "Neutral"}


def plain(v):
    if isinstance(v, Ref):
        return [v.fid, v.pid]
    if isinstance(v, dict):
        return {k: plain(x) for k, x in v.items()}
    if isinstance(v, list):
        return [plain(x) for x in v]
    return v


def diff(a, b, path="", out=None):
    out = [] if out is None else out
    if isinstance(a, dict) and isinstance(b, dict):
        for k in sorted(set(a) | set(b)):
            if k not in a or k not in b:
                out.append({"field": path + "." + k, "sn": a.get(k), "bz": b.get(k)})
            else:
                diff(a[k], b[k], path + "." + k, out)
    elif a != b:
        out.append({"field": path, "sn": a, "bz": b})
    return out


def identity_grading(cg: dict) -> bool:
    s = cg["m_Settings"]
    cm = s["channelMixer"]
    mixer_ok = (cm["red"] == {"x": 1.0, "y": 0.0, "z": 0.0} and cm["green"] == {"x": 0.0, "y": 1.0, "z": 0.0}
                and cm["blue"] == {"x": 0.0, "y": 0.0, "z": 1.0})
    w = s["colorWheels"]
    ones = {"r": 1.0, "g": 1.0, "b": 1.0, "a": 0.0}
    zeros = {"r": 0.0, "g": 0.0, "b": 0.0, "a": 0.0}
    wheels_ok = (all(w["log"][k] == ones for k in ("slope", "power", "offset"))
                 and all(w["linear"][k] == zeros for k in ("lift", "gamma", "gain")))
    curves_ok = True
    for name in ("master", "red", "green", "blue"):
        keys = s["curves"][name]["curve"]["m_Curve"]
        if [(k["time"], k["value"]) for k in keys] != [(0.0, 0.0), (1.0, 1.0)]:
            curves_ok = False
    for name in ("hueVShue", "hueVSsat", "satVSsat", "lumVSsat"):
        if s["curves"][name]["curve"]["m_Curve"]:
            curves_ok = False
    return mixer_ok and wheels_ok and curves_ok


def summary(p: dict) -> dict:
    cg, bl, ea = p["colorGrading"], p["bloom"], p["eyeAdaptation"]
    tm = cg["m_Settings"]["tonemapping"]
    return {
        "bloom": {"enabled": bool(bl["m_Enabled"]), **bl["m_Settings"]["bloom"],
                  "lensDirtIntensity": bl["m_Settings"]["lensDirt"]["intensity"]},
        "colorGrading": {"enabled": bool(cg["m_Enabled"]), "tonemapper": TONEMAPPERS.get(tm["tonemapper"], tm["tonemapper"]),
                         "tonemapping": tm, "basic": cg["m_Settings"]["basic"],
                         "identityCurvesMixerWheels": identity_grading(cg)},
        "eyeAdaptation": {"enabled": bool(ea["m_Enabled"]), **ea["m_Settings"]},
        "enabledModels": sorted(k for k, v in p.items() if isinstance(v, dict) and v.get("m_Enabled")),
    }


def read_game(name: str, data_dir: Path, layouts: Path) -> dict:
    lay = Layouts(layouts)
    aa = AaFolder(data_dir / "StreamingAssets" / "aa" / "StandaloneWindows64")
    hits = sorted(p.name for p in aa.folder.glob("main.unity_*.bundle"))
    if len(hits) != 1:
        die(f"{name}: expected one main.unity bundle, found {len(hits)}")
    b = aa.bundle(hits[0])
    comps: dict[str, dict] = {}
    profiles: dict[str, dict] = {}
    for n in b.nodes.values():
        if not n.flags & 4 or n.path.endswith("sharedAssets"):
            continue
        sf = b.serialized(n.path)
        for o in sf.of_class(114):
            cls = script_class(aa, sf, o)
            if cls not in WANTED:
                continue
            h, _ = read_monobehaviour_header(sf, o)
            go = aa.resolve(sf, h["gameobject"])
            go_name = read_gameobject(*go)["name"] if go else None
            if go_name != "MainCamera":
                continue
            _, val = lay.parse(sf.data[o.offset:o.offset + o.size], ASM + cls)
            rec = {"pathId": o.path_id, "byteSize": o.size, "enabled": bool(h["enabled"]), "fields": {}}
            for k, v in val.items():
                if isinstance(v, Ref):
                    rec["fields"][k] = [v.fid, v.pid]
                    if k in ("profile", "defaultProfile", "filmicProfile") and not v.null:
                        hit = aa.resolve(sf, PPtr(v.fid, v.pid))
                        if hit is None:
                            die(f"{name}: {cls}.{k} does not resolve")
                        pf, po = hit
                        ph, pv = lay.parse(pf.data[po.offset:po.offset + po.size], PROFILE)
                        profiles.setdefault(ph["m_Name"], {"pathId": po.path_id, "byteSize": po.size,
                                                           "bundle": aa.bundle_of(pf), "value": plain(pv)})
                        rec["fields"][k] = ph["m_Name"]
                else:
                    rec["fields"][k] = plain(v)
            comps[cls] = rec
    missing = [c for c in WANTED if c not in comps]
    if missing:
        die(f"{name}: MainCamera components not found: {missing}")
    active = comps["UnityEngine.PostProcessing.PostProcessingBehaviour"]["fields"]["profile"]
    return {"scene": hits[0], "components": comps, "activeProfile": active, "profiles": profiles}


def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with open(p, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 22), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install root (or its *_Data folder)")
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install root (or its *_Data folder)")
    ap.add_argument("--layouts", type=Path, default=Path("reports/layouts"), help="folder with sn.json / bz.json")
    ap.add_argument("--out", type=Path, default=Path("reports/bz_grading/bz_grading.json"), help="output JSON")
    ap.add_argument("--dry-run", action="store_true", help="parse and print, write nothing")
    a = ap.parse_args()
    t0 = time.time()
    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    for root in (sn_data.parent, bz_data.parent):
        if is_inside(a.out, root) and not is_inside(a.out, root / "BepInEx"):
            die(f"refusing to write inside a game install: {a.out}")
    try:
        sn = read_game("sn", sn_data, a.layouts / "sn.json")
        bz = read_game("bz", bz_data, a.layouts / "bz.json")
    except LayoutError as e:
        die(f"layout mismatch: {e}")
    snp = sn["profiles"][sn["activeProfile"]]["value"]
    bzp = bz["profiles"][bz["activeProfile"]]["value"]
    out = {
        "format": FORMAT,
        "tool": "tools/extract_bz_grading.py",
        "generated": time.strftime("%Y-%m-%dT%H:%M:%S"),
        "note": ("Final image: PostProcessingBehaviour (profile) then ColorCorrection. SN ColorCorrection blits "
                 "colour * _Exposure * 2 (Hidden/Waterscape/ColorCorrection); BZ ColorCorrection sets "
                 "colorGrading.basic.brightness = exposure * 2 (applied after tonemapping in BZ's uber shader). "
                 "Exposure moves to aboveWaterExposure above the ocean level and underWaterExposure below."),
        "sn": {"activeProfile": sn["activeProfile"], **summary(snp),
               "colorCorrection": sn["components"]["ColorCorrection"]["fields"],
               "postProcessingManager": sn["components"]["UwePostProcessingManager"]["fields"]},
        "bz": {"activeProfile": bz["activeProfile"], **summary(bzp),
               "colorCorrection": bz["components"]["ColorCorrection"]["fields"],
               "postProcessingManager": bz["components"]["UwePostProcessingManager"]["fields"]},
        "profileDiff": diff(snp, bzp),
    }
    manifest = {
        "tool": out["tool"], "format": FORMAT, "generated": out["generated"], "seconds": round(time.time() - t0, 2),
        "inputs": {"sn": {"scene": sn["scene"], "profiles": {k: {kk: v[kk] for kk in ("pathId", "byteSize", "bundle")}
                                                               for k, v in sn["profiles"].items()}},
                   "bz": {"scene": bz["scene"], "profiles": {k: {kk: v[kk] for kk in ("pathId", "byteSize", "bundle")}
                                                               for k, v in bz["profiles"].items()}},
                   "layouts": {g: sha256_file(a.layouts / f"{g}.json") for g in ("sn", "bz")}},
        "differences": len(out["profileDiff"]),
    }
    for d in out["profileDiff"]:
        print(f"  {d['field']}: SN {d['sn']} -> BZ {d['bz']}")
    print(f"SN profile {sn['activeProfile']}, BZ profile {bz['activeProfile']}; {len(out['profileDiff'])} differing fields")
    if a.dry_run:
        return 0
    a.out.parent.mkdir(parents=True, exist_ok=True)
    a.out.write_text(json.dumps(out, indent=1), encoding="utf-8")
    a.out.with_name(a.out.stem + ".manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    print(f"wrote {a.out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
