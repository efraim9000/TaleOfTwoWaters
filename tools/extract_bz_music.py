#!/usr/bin/env python3
"""Extract Below Zero's biome music and biome ambience data for BzMusic (offline, read-only on both installs).

What BZ plays by biome (decomp/bz):
  * Music: ``MusicManager`` (GameObject "Music" in BZ's Main scene) holds ``MusicBiomePlaylist[] musicBiomePlaylists``.
    A playlist is picked by **prefix** on ``Player.GetBiomeString()`` (OrdinalIgnoreCase, longest ``biomeId`` wins).
    Each playlist has ``playbackOrder`` (FirstThenRandom / Random), ``fadeOutDuration``, ``transitionDuration`` and
    ``MusicTrackData[] tracks`` (``FMODAsset track``, ``bool startLocked``). Gaps between songs are tracks too
    (``event:/bz/music/mus_silence_*``).
  * Ambience: ``FMODGameParams`` components (prefabs in the Main scene's .sharedAssets) with ``onlyInBiome``
    (prefix), ``interiorState``, ``alwaysActive`` and the BZ extras (alien base distance, cave entrance distance,
    meteor intensity), each driving one ``FMOD_CustomLoopingEmitter``.
Subnautica has no MusicManager; its biome music and ambience are FMODGameParams loops in its own Main scene. Their
``onlyInBiome`` prefixes are written too, so the plugin can tell SN's scene emitters apart in the BZ half.

The scene reads reuse tools/extract_bz_atmosphere.py (same parsers, same exact-byte checks). With ``--fmod`` (default
on) every event path is also described with Subnautica's own fmodstudio.dll (NOSOUND output, a separate Studio system
that loads only BZ's banks, so nothing clashes and nothing is played): 3D or 2D, one-shot or looping, length and
parameters (name, min, max, default). Nothing is written into either install except, with --deploy, the plugin's
data folder under BepInEx/plugins.

usage:
  python tools/extract_bz_music.py --sn "C:/.../Subnautica" --bz "C:/.../SubnauticaZero"
         [--out reports/bz_music/bz_music.json] [--deploy <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_music]
         [--no-fmod] [--dry-run]
"""
from __future__ import annotations

import argparse
import ctypes as C
import hashlib
import json
import os
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from t2w_common import die, find_data_dir, is_inside  # noqa: E402
import extract_bz_atmosphere as atm  # noqa: E402

FORMAT = "t2w-bz-music/1"
INTERIOR = ["Always", "OnlyOutside", "OnlyInside", "OnlyInSubOrBase", "OnlyInSub", "OnlyInBase"]  # FMODGameParams.InteriorState
HEADER_VERSION = 0x00020115  # FMOD 2.01.15, the version SN's fmodstudio.dll reports (tools/fmod_banks.py)


def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()


# ---------------------------------------------------------------- FMOD (offline, NOSOUND)

class _Guid(C.Structure):
    _fields_ = [("d", C.c_ubyte * 16)]


class _ParamId(C.Structure):
    _fields_ = [("data1", C.c_uint), ("data2", C.c_uint)]


class _ParamDesc(C.Structure):  # FMOD_STUDIO_PARAMETER_DESCRIPTION (2.01: no guid field)
    _fields_ = [("name", C.c_char_p), ("id", _ParamId), ("minimum", C.c_float), ("maximum", C.c_float),
                ("defaultvalue", C.c_float), ("type", C.c_int), ("flags", C.c_uint)]


def describe_events(sn_data: Path, bz_data: Path, paths: list[str]) -> tuple[dict, dict]:
    """Loads BZ's banks (all of them, BZ's own mixer) into a fresh NOSOUND Studio system and describes each path."""
    dll = sn_data / "Plugins" / "x86_64" / "fmodstudio.dll"
    if not dll.is_file():
        die(f"fmodstudio.dll not found: {dll} (use --no-fmod)")
    fm = C.WinDLL(str(dll))
    P = C.c_void_p
    s, core = P(), P()

    def ck(r, what):
        if r != 0:
            raise RuntimeError(f"{what}: FMOD error {r}")

    ck(fm.FMOD_Studio_System_Create(C.byref(s), HEADER_VERSION), "create")
    ck(fm.FMOD_Studio_System_GetCoreSystem(s, C.byref(core)), "core")
    ck(fm.FMOD_System_SetOutput(core, 2), "nosound")
    ck(fm.FMOD_Studio_System_Initialize(s, 256, 0, 0, None), "init")
    sa = bz_data / "StreamingAssets"
    banks = sorted(sa.glob("*.bank"), key=lambda p: (not p.name.startswith("Master Bank"), p.name.lower()))
    loaded, failed = [], {}
    for b in banks:
        h = P()
        r = fm.FMOD_Studio_System_LoadBankFile(s, str(b).encode("utf-8"), 0, C.byref(h))
        (loaded.append(b.name) if r == 0 else failed.__setitem__(b.name, r))
    out = {}
    for p in paths:
        gid, d = _Guid(), P()
        if fm.FMOD_Studio_System_LookupID(s, p.encode("utf-8"), C.byref(gid)) != 0:
            out[p] = {"found": False}
            continue
        if fm.FMOD_Studio_System_GetEventByID(s, C.byref(gid), C.byref(d)) != 0:
            out[p] = {"found": False, "note": "path known, event not loaded"}
            continue
        is3d, one, length, n = C.c_int(), C.c_int(), C.c_int(), C.c_int()
        maxd = C.c_float()
        fm.FMOD_Studio_EventDescription_Is3D(d, C.byref(is3d))
        fm.FMOD_Studio_EventDescription_IsOneshot(d, C.byref(one))
        fm.FMOD_Studio_EventDescription_GetLength(d, C.byref(length))
        fm.FMOD_Studio_EventDescription_GetMaximumDistance(d, C.byref(maxd))
        fm.FMOD_Studio_EventDescription_GetParameterDescriptionCount(d, C.byref(n))
        params = []
        for i in range(n.value):
            pd = _ParamDesc()
            if fm.FMOD_Studio_EventDescription_GetParameterDescriptionByIndex(d, i, C.byref(pd)) == 0:
                params.append({"name": (pd.name or b"").decode("utf-8", "replace"), "min": round(pd.minimum, 4),
                               "max": round(pd.maximum, 4), "default": round(pd.defaultvalue, 4), "type": pd.type})
        out[p] = {"found": True, "is3D": bool(is3d.value), "oneshot": bool(one.value), "lengthMs": length.value,
                  "maxDistance": round(maxd.value, 2), "params": params}
    fm.FMOD_Studio_System_Release(s)
    return out, {"dll": str(dll), "banksLoaded": loaded, "banksFailed": failed}


# ---------------------------------------------------------------- main

def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install root (or its *_Data folder)")
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install root (or its *_Data folder)")
    ap.add_argument("--out", type=Path, default=Path("reports/bz_music/bz_music.json"))
    ap.add_argument("--deploy", type=Path, default=None,
                    help="also copy the JSON here (allowed inside an install only under BepInEx/plugins)")
    ap.add_argument("--bz-catalog", type=Path, default=Path("reports/bz_catalog/bz_catalog.json"))
    ap.add_argument("--no-fmod", action="store_true", help="skip the offline FMOD event description")
    ap.add_argument("--dry-run", action="store_true", help="read and print, write nothing")
    a = ap.parse_args()

    t0 = time.time()
    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    targets = [a.out, a.out.with_name("manifest.json")] + ([a.deploy / "bz_music.json"] if a.deploy else [])
    for p in targets:
        for root in (sn_data.parent, bz_data.parent):
            if is_inside(p, root) and not is_inside(p, root / "BepInEx" / "plugins"):
                die(f"refusing to write inside a game install: {p}")

    sn_scene, sn_loc = atm.find_scene_sn(sn_data)
    bz_scene, bz_loc = atm.find_scene_bz(bz_data, a.bz_catalog)
    sn_res, sn_aa, sn_info = atm.extract_game("sn", sn_data, sn_scene)
    bz_res, bz_aa, bz_info = atm.extract_game("bz", bz_data, bz_scene)
    mm = bz_res.get("musicManager")
    if not mm:
        die("no MusicManager in BZ's Main scene")

    playlists, problems = [], []
    for pl in mm["musicBiomePlaylists"]:
        if pl.get("resolved") is False:
            problems.append("unresolved playlist")
            continue
        tracks = []
        for t in pl["tracks"]:
            path = (t.get("track") or {}).get("path")
            if not path:
                problems.append(f"{pl['asset']}: track {t.get('asset')} without FMOD path")
                continue
            tracks.append({"asset": t["asset"], "path": path, "startLocked": t["startLocked"]})
        playlists.append({"asset": pl["asset"], "biomeId": pl["biomeId"], "playbackOrder": pl["playbackOrder"],
                          "fadeOutDuration": pl["fadeOutDuration"], "transitionDuration": pl["transitionDuration"],
                          "tracks": tracks})

    ambience = []
    for e in bz_res["ambienceEmitters"]:
        path = (e.get("emitterAsset") or {}).get("path")
        if not path:
            problems.append(f"ambience {e['gameObject']}: no emitter asset")
            continue
        ambience.append({"gameObject": e["gameObject"], "path": path, "onlyInBiome": e["onlyInBiome"],
                         "interiorState": INTERIOR[e["interiorState"]] if 0 <= e["interiorState"] < len(INTERIOR) else str(e["interiorState"]),
                         "alwaysActive": e["alwaysActive"],
                         "passAlienBaseDistance": e["passAlienBaseDistance"], "alienBasePosition": e["alienBasePosition"],
                         "passCaveEntranceDistance": e["passCaveEntranceDistance"],
                         "passMeteorIntensity": e["passMeteorIntensity"]})
    sn_emitters = [{"gameObject": e["gameObject"], "onlyInBiome": e["onlyInBiome"], "alwaysActive": e["alwaysActive"],
                    "interiorState": INTERIOR[e["interiorState"]] if 0 <= e["interiorState"] < len(INTERIOR) else str(e["interiorState"]),
                    "path": (e.get("emitterAsset") or {}).get("path")} for e in sn_res["ambienceEmitters"]]
    sn_prefixes = sorted({e["onlyInBiome"] for e in sn_emitters if e["onlyInBiome"]}, key=str.lower)

    paths = sorted({t["path"] for pl in playlists for t in pl["tracks"]} | {e["path"] for e in ambience})
    events, fmod_info = ({}, {"skipped": True})
    if not a.no_fmod:
        events, fmod_info = describe_events(sn_data, bz_data, paths)

    doc = {"format": FORMAT, "tool": "tools/extract_bz_music.py",
           "note": "Music: playlist by longest biomeId prefix of Player.GetBiomeString (OrdinalIgnoreCase). Ambience: "
                   "FMODGameParams rules (prefix onlyInBiome, interiorState, alwaysActive), alienBasePosition in BZ "
                   "coordinates. events: offline FMOD description from BZ's own banks.",
           "source": {"bz": {**bz_loc, **bz_info}, "sn": {**sn_loc, **sn_info}},
           "snapshotGamePaused": (mm.get("snapshotGamePaused") or {}).get("path"),
           "playlists": playlists, "ambience": ambience,
           "snAmbienceEmitters": sn_emitters, "snAmbiencePrefixes": sn_prefixes,
           "events": events, "fmod": fmod_info, "problems": problems}

    missing = [p for p, d in events.items() if not d.get("found")]
    print(f"BZ MusicManager '{mm['gameObject']}': {len(playlists)} playlists, "
          f"{sum(len(p['tracks']) for p in playlists)} track slots; {len(ambience)} BZ ambience emitters; "
          f"{len(sn_emitters)} SN emitters ({len(sn_prefixes)} prefixes); {len(paths)} distinct event paths")
    if events:
        three_d = [p for p, d in events.items() if d.get("is3D")]
        names = sorted({q["name"] for d in events.values() for q in d.get("params", [])})
        print(f"FMOD: banks {len(fmod_info['banksLoaded'])} loaded, failed {fmod_info['banksFailed']}; "
              f"3D events {len(three_d)} {three_d}; parameters used: {names}; not found {missing}")
    for p in problems:
        print("problem:", p)
    if a.dry_run:
        print("dry run: nothing written")
        return 0

    text = json.dumps(doc, indent=1, ensure_ascii=False)
    written = []
    for p in [a.out] + ([a.deploy / "bz_music.json"] if a.deploy else []):
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf-8")
        written.append({"path": str(p), "size": p.stat().st_size, "sha256": sha256_file(p)})
    inputs = []
    for aa in (sn_aa, bz_aa):
        for name in sorted(aa.opened):
            f = aa.folder / name
            inputs.append({"path": str(f), "size": f.stat().st_size})
    manifest = {"format": FORMAT + "/manifest", "tool": "tools/extract_bz_music.py",
                "generated": time.strftime("%Y-%m-%dT%H:%M:%S"), "seconds": round(time.time() - t0, 1),
                "inputs": inputs, "outputs": written,
                "counts": {"playlists": len(playlists), "ambience": len(ambience), "snEmitters": len(sn_emitters),
                           "paths": len(paths), "pathsNotFound": len(missing), "problems": len(problems)}}
    a.out.with_name("manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    print("wrote", ", ".join(w["path"] for w in written), f"in {time.time() - t0:.1f}s")
    return 0


if __name__ == "__main__":
    sys.exit(main())
