#!/usr/bin/env python3
"""Export what the plugin's BzVoice module needs to show Below Zero's voice-line subtitles the way BZ does.

BZ shows PDA/voice-log subtitles per FMOD sound: Subtitles.Awake builds a table from its SubtitlesData asset
(entries {key = FMOD sound name, actor, subtitle = Language key, line}), SoundQueue subscribes to the event's
SOUND_PLAYED callback (FMODSoundCallback) and Subtitles.OnPlaySound shows Language.GetLineText(subtitle, line),
prefixed with the actor name ("ActorFormat"), for as long as the sound plays. Subnautica has no SubtitlesData and
shows the whole Language text of the log key with estimated timing instead. Checked in decomp/bz (Subtitles,
SubtitlesData, SoundQueue.PlayImpl) and BZ's FMODUnity.dll (FMODSoundCallback), 2026-12-06.

Sources (read-only):
  * SubtitlesData "Subtitles" (1,256 entries) in BZ's uGUI prefab bundle (allprefabs_asset_ugui.prefab_*.bundle),
    referenced by the Subtitles component. Parsed with reports/layouts/bz.json (tools/LayoutDump).
  * Story.StoryGoalManager.alanNameGoal in BZ's main.unity scene bundle (BZ shows AL-AN's lines as "Voice" until
    that goal is complete: StoryGoalManager.GetAlanActor).
  * Actor enum names from BZ's Assembly-CSharp-firstpass.dll (index = value; the name is the Language key).

Output (never tracked, game text): <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_voice/bz_subtitles.json and a
manifest in reports/bz_voice/. Python stdlib only.

usage:
  python tools/extract_bz_subtitles.py --sn "<Subnautica dir>" --bz "<SubnauticaZero dir>" [--dry-run]
"""
from __future__ import annotations

import argparse
import json
import sys
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from dotnet_types import enum_values  # noqa: E402
from extract_bz_items import BundleObjects  # noqa: E402
from t2w_common import die, find_data_dir, is_inside  # noqa: E402
from unity_bundle import SFileRW, read_serialized_nodes  # noqa: E402
from unity_layouts import Layouts  # noqa: E402

PLUGIN_REL = Path("BepInEx/plugins/TaleOfTwoWaters")
DEFAULT_ALAN_NAME_GOAL = "Call_AlAn_Meet"


def find_objects(bo: BundleObjects, bundle: Path, class_suffix: str) -> list[dict]:
    out = []
    for name, d in read_serialized_nodes(bundle):
        s = SFileRW(d, name)
        node = name.lower()
        bo.files[node] = s
        for o in s.objects:
            k = bo.script_of(s, node, o.type_index)
            if k and k.endswith(class_suffix):
                hdr, val = bo.lay.parse(o.data, k)
                out.append({"name": hdr.get("m_Name"), "value": val})
    return out


def one(aa: Path, pattern: str) -> Path:
    hits = sorted(aa.glob(pattern))
    if len(hits) != 1:
        die(f"expected one {pattern} in {aa}, found {len(hits)}")
    return hits[0]


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path)
    ap.add_argument("--bz", required=True, type=Path)
    ap.add_argument("--out", type=Path, help="output folder; default <SN>/" + str(PLUGIN_REL / "data/bz_voice"))
    ap.add_argument("--report", type=Path, default=Path("reports/bz_voice"))
    ap.add_argument("--layouts", type=Path, default=Path("reports/layouts/bz.json"))
    ap.add_argument("--index", type=Path, default=Path("reports/bz_convert/index_bz.json"))
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()

    find_data_dir(a.sn)
    bz_data = find_data_dir(a.bz)
    out = a.out or (a.sn / PLUGIN_REL / "data" / "bz_voice")
    for p in (out, a.report):
        for root in (a.sn, a.bz):
            if is_inside(p, root) and not is_inside(p, a.sn / PLUGIN_REL):
                die(f"refusing to write into a game install outside {a.sn / PLUGIN_REL}: {p}")
    for f in (a.layouts, a.index):
        if not f.is_file():
            die(f"{f} missing (tools/LayoutDump and tools/convert_bz_bundles.py build it)")

    lay = Layouts(a.layouts)
    index = json.loads(a.index.read_text(encoding="utf-8"))
    aa = bz_data / "StreamingAssets" / "aa" / "StandaloneWindows64"
    bo = BundleObjects(aa, lay, index)

    subs = find_objects(bo, one(aa, "allprefabs_asset_ugui.prefab_*.bundle"), "|SubtitlesData")
    if len(subs) != 1:
        die(f"expected one SubtitlesData in the uGUI bundle, found {len(subs)}")
    st = Counter()
    entries = []
    for e in subs[0]["value"]["entries"]:
        st["entries"] += 1
        if not e["key"] or not e["subtitle"] or e["line"] < 0:
            st["skipped (empty sound key/subtitle or line < 0)"] += 1
            continue
        entries.append({"key": e["key"], "actor": e["actor"], "subtitle": e["subtitle"], "line": e["line"]})
    st["kept"] = len(entries)
    st["distinct sound names"] = len({e["key"].lower() for e in entries})
    st["distinct subtitle keys"] = len({e["subtitle"] for e in entries})

    alan = sorted({m["value"].get("alanNameGoal") for m in
                   find_objects(bo, one(aa, "main.unity_*.bundle"), "Story.StoryGoalManager")} - {None, ""})
    if len(alan) != 1:
        print(f"warning: alanNameGoal values {alan}; using {DEFAULT_ALAN_NAME_GOAL}")
        alan = [DEFAULT_ALAN_NAME_GOAL]

    actor_enum = enum_values(bz_data / "Managed" / "Assembly-CSharp-firstpass.dll", "Actor")
    actors = [""] * (max(actor_enum.values()) + 1)
    for n, v in actor_enum.items():
        if 0 <= v < len(actors) and not actors[v]:
            actors[v] = n

    doc = {"format": 1, "source": "BZ SubtitlesData 'Subtitles' (uGUI prefab bundle); Actor enum (firstpass)",
           "alanNameGoal": alan[0], "actors": actors, "entries": entries}
    manifest = {"stats": dict(st), "alanNameGoal": alan[0], "actors": len(actors)}
    if not a.dry_run:
        for d in (out, a.report):
            d.mkdir(parents=True, exist_ok=True)
        (out / "bz_subtitles.json").write_text(json.dumps(doc, indent=0), encoding="utf-8")
        (a.report / "manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    for k, v in sorted(st.items()):
        print(f"  {k}: {v}")
    print(f"  alanNameGoal: {alan[0]}; actors: {len(actors)}")
    print("dry run, nothing written" if a.dry_run else f"wrote {out / 'bz_subtitles.json'} and {a.report}")


if __name__ == "__main__":
    main()
