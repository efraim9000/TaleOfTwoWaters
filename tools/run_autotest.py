#!/usr/bin/env python3
"""Run one unattended in-game test of Subnautica with the plugin, then collect the results.

Drops BepInEx/plugins/TaleOfTwoWaters/autotest.request (the plugin deletes it at startup and runs AutoTest:
new game -> skip intro -> visit each --point -> screenshots + report -> quit), optionally sets plugin config
keys, starts the game in a window, waits for it to exit (killing it after --timeout), and copies autotest/*,
LogOutput.log and the probe into reports/autotest/<timestamp>-<label>/.
Writes only the request file in the plugin folder, the plugin's config file in BepInEx/config, and reports/.

Game instances share the install's log, config and save folders, so only one test runs at a time.

--game bz runs the same request in Below Zero as a reference capture (the plugin's probe-only mode runs AutoTest
when the request exists). Points stay in SN-world coordinates: the runner adds shift=0,0,-4160 (BZ local = world
- (0,0,4160)), and screenshots keep the same names, so SN and BZ runs pair up. --pair DIR_SN DIR_BZ writes an HTML
page showing both runs side by side per point and view.

usage:
  python tools/run_autotest.py --sn "<Subnautica dir>" --label grid \\
      --set World.ExpandedWorld=true --point "bz:0,-50,4000" --point "sn:0,-20,0"
  python tools/run_autotest.py --game bz --label grid --point "bz:0,-50,4000"
  python tools/run_autotest.py --pair reports/autotest/<ts>-grid reports/autotest/<ts>-grid-bz
"""
from __future__ import annotations

import argparse
import html
import os
import re
import shutil
import subprocess
import sys
import time
from datetime import datetime
from pathlib import Path

PLUGIN_REL = Path("BepInEx/plugins/TaleOfTwoWaters")
CFG_REL = Path("BepInEx/config/taleoftwowaters.core.cfg")
STEAM_COMMON = Path(r"C:\Program Files (x86)\Steam\steamapps\common")
GAMES = {
    # game: (default install, exe, Steam AppID, request shift added to SN-world points)
    "sn": (STEAM_COMMON / "Subnautica", "Subnautica.exe", "264710", None),
    "bz": (STEAM_COMMON / "SubnauticaZero", "SubnauticaZero.exe", "848450", "0,0,-4160"),
}
EXE = GAMES["sn"][1]
VIEWS = ["n", "e", "s", "w", "down"]  # AutoTest.Views order


def game_running(exe: str | None = None) -> bool:
    """True if the given exe (default: either game) is running."""
    out = subprocess.run(["tasklist"], capture_output=True, text=True).stdout.lower()
    names = [exe] if exe else [g[1] for g in GAMES.values()]
    return any(n.lower() in out for n in names)


def set_config(cfg: Path, assignments: list[str]) -> None:
    """Edit 'Section.Key=value' in place (BepInEx rewrites the file; duplicates would be overridden)."""
    text = cfg.read_text(encoding="utf-8") if cfg.is_file() else ""
    for a in assignments:
        sk, value = a.split("=", 1)
        section, key = sk.split(".", 1)
        sec_re = re.compile(rf"^\[{re.escape(section)}\]\s*$", re.M)
        m = sec_re.search(text)
        if not m:
            text = text.rstrip("\n") + f"\n\n[{section}]\n{key} = {value}\n"
            continue
        nxt = re.compile(r"^\[", re.M).search(text, m.end())
        end = nxt.start() if nxt else len(text)
        body = text[m.end():end]
        key_re = re.compile(rf"^{re.escape(key)}\s*=.*$", re.M)
        body = key_re.sub(f"{key} = {value}", body, 1) if key_re.search(body) else body.rstrip("\n") + f"\n{key} = {value}\n\n"
        text = text[:m.end()] + body + text[end:]
    cfg.write_text(text, encoding="utf-8")


def point_sections(report: Path) -> dict[str, str]:
    """report.txt lines per point: from '--- point NAME' up to the next point or the final status lines."""
    out: dict[str, list[str]] = {}
    if not report.is_file():
        return {}
    cur = None
    for line in report.read_text(encoding="utf-8", errors="replace").splitlines():
        m = re.search(r"--- point (\S+)", line)
        if m:
            cur = m.group(1)
            out[cur] = []
        elif re.search(r"\] (redirects |reference capture|statuses:|unity errors)", line):
            cur = None
        if cur is not None:
            out[cur].append(re.sub(r"^\[\s*[\d.]+s\] ", "", line))
    return {k: "\n".join(v) for k, v in out.items()}


def write_pair(dir_sn: Path, dir_bz: Path, out: Path | None) -> int:
    """HTML page with SN | BZ screenshots side by side per point and view, plus each point's report lines."""
    if not dir_sn.is_dir() or not dir_bz.is_dir():
        print(f"missing {dir_sn} or {dir_bz}", file=sys.stderr)
        return 2
    out = out or Path("reports") / f"pair-{dir_sn.name}-vs-{dir_bz.name}.html"
    out.parent.mkdir(parents=True, exist_ok=True)
    shots = {f.stem for d in (dir_sn, dir_bz) for f in d.glob("*.png")}
    points: list[str] = []
    for s in sorted(shots):
        base = s.rsplit("_", 1)[0] if s.rsplit("_", 1)[-1] in VIEWS else s
        if base not in points:
            points.append(base)
    # keep the order points were visited in (report order), then the rest
    order = list(point_sections(dir_sn / "report.txt")) + list(point_sections(dir_bz / "report.txt"))
    points.sort(key=lambda p: order.index(p) if p in order else len(order))
    rep_sn, rep_bz = point_sections(dir_sn / "report.txt"), point_sections(dir_bz / "report.txt")

    def img(d: Path, name: str) -> str:
        f = d / f"{name}.png"
        if not f.is_file():
            return '<div class="missing">missing</div>'
        rel = html.escape(Path(os.path.relpath(f.resolve(), out.parent.resolve())).as_posix())
        return f'<a href="{rel}"><img src="{rel}" loading="lazy"></a>'

    rows = []
    for p in points:
        views = [v for v in VIEWS if any((d / f"{p}_{v}.png").is_file() for d in (dir_sn, dir_bz))] or [None]
        rows.append(f'<h2 id="{html.escape(p)}">{html.escape(p)}</h2>')
        rows.append('<div class="rep"><pre>' + html.escape(rep_sn.get(p, "(no report lines)")) + "</pre><pre>"
                    + html.escape(rep_bz.get(p, "(no report lines)")) + "</pre></div>")
        for v in views:
            name = p if v is None else f"{p}_{v}"
            rows.append(f'<div class="pair"><div class="lbl">{html.escape(v or "")}</div>{img(dir_sn, name)}{img(dir_bz, name)}</div>')
    toc = " · ".join(f'<a href="#{html.escape(p)}">{html.escape(p)}</a>' for p in points)
    page = f"""<!DOCTYPE html>
<html><head><meta charset="utf-8"><title>SN | BZ {html.escape(dir_sn.name)} vs {html.escape(dir_bz.name)}</title>
<style>
body {{ font: 14px system-ui, sans-serif; margin: 16px; background: #111; color: #ddd; }}
a {{ color: #8cf; }}
.head, .pair, .rep {{ display: grid; grid-template-columns: 48px 1fr 1fr; gap: 8px; align-items: start; }}
.rep {{ grid-template-columns: 1fr 1fr; margin-left: 56px; }}
.pair {{ margin-bottom: 8px; }}
img {{ width: 100%; display: block; }}
pre {{ white-space: pre-wrap; font-size: 11px; background: #1b1b1b; padding: 6px; margin: 0; max-height: 220px; overflow: auto; }}
.missing {{ aspect-ratio: 16/9; display: flex; align-items: center; justify-content: center; background: #222; color: #777; }}
.lbl {{ font-weight: 600; padding-top: 4px; }}
h2 {{ margin: 24px 0 8px; }}
</style></head><body>
<h1>SN (left) | BZ reference (right)</h1>
<div class="head"><div></div><div>{html.escape(str(dir_sn))}</div><div>{html.escape(str(dir_bz))}</div></div>
<p>{toc}</p>
{chr(10).join(rows)}
</body></html>
"""
    out.write_text(page, encoding="utf-8")
    print(f"wrote {out} ({len(points)} points)")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--game", choices=sorted(GAMES), default="sn", help="sn (default) or bz (reference capture)")
    ap.add_argument("--sn", type=Path, default=GAMES["sn"][0], help="Subnautica install (for --game sn)")
    ap.add_argument("--bz", type=Path, default=GAMES["bz"][0], help="Below Zero install (for --game bz)")
    ap.add_argument("--pair", nargs=2, type=Path, metavar=("DIR_SN", "DIR_BZ"),
                    help="no game run: write an HTML page with SN | BZ screenshots side by side")
    ap.add_argument("--pair-out", type=Path, help="HTML path for --pair (default reports/pair-<sn>-vs-<bz>.html)")
    ap.add_argument("--mode", default="Creative", help="GameMode: Survival, Freedom, Hardcore, Creative")
    ap.add_argument("--prefab", action="append", default=[], help="classId to load through PrefabDatabase (repeatable, SN only)")
    ap.add_argument("--point", action="append", default=[], help="name:x,y,z in SN-world coordinates (repeatable). Use --point=... for negatives")
    ap.add_argument("--shift", help="override the request shift x,y,z (default: none for sn, 0,0,-4160 for bz)")
    ap.add_argument("--set", action="append", default=[], help="Section.Key=value in the plugin config (repeatable)")
    ap.add_argument("--no-shots", action="store_true")
    ap.add_argument("--snowfox", action="store_true",
                    help="request snowfox=1: at the first land* point spawn a Snowfox, ride it forward 5 s, report (SN only)")
    ap.add_argument("--raw", action="append", default=[],
                    help="extra 'key=value' line passed to autotest.request as is (repeatable)")
    ap.add_argument("--settle", type=float, default=90)
    ap.add_argument("--timeout", type=int, default=900)
    ap.add_argument("--label", default="run")
    ap.add_argument("--width", type=int, default=1280)
    ap.add_argument("--height", type=int, default=720)
    ap.add_argument("--out", type=Path, default=Path("reports/autotest"))
    ap.add_argument("--steam", type=Path, default=Path(r"C:\Program Files (x86)\Steam\steam.exe"))
    a = ap.parse_args()

    if a.pair:
        return write_pair(a.pair[0], a.pair[1], a.pair_out)

    _, exe_name, app_id, default_shift = GAMES[a.game]
    root = a.sn if a.game == "sn" else a.bz
    exe = root / exe_name
    plugin = root / PLUGIN_REL
    if not exe.is_file() or not plugin.is_dir():
        print(f"missing {exe} or {plugin}", file=sys.stderr)
        return 2
    if game_running():
        print("A Subnautica game is already running; not starting a test.", file=sys.stderr)
        return 3

    if a.set:
        set_config(root / CFG_REL, a.set)
    shutil.rmtree(plugin / "autotest", ignore_errors=True)
    shift = a.shift or default_shift
    req = [f"mode={a.mode}", f"settle={a.settle}"] + ([f"shift={shift}"] if shift else [])
    req += [f"point={p}" for p in a.point] + [f"prefab={c}" for c in a.prefab] + (["shots=0"] if a.no_shots else [])
    req += (["snowfox=1"] if a.snowfox else []) + [r for r in a.raw if "=" in r]
    (plugin / "autotest.request").write_text("\n".join(req) + "\n", encoding="utf-8")
    started = time.time()
    # Start through Steam: launched directly, the game shuts itself down when Steam's API is not
    # initialized (no steam_appid.txt, and we never write into the install).
    # No extra arguments: Steam asks for confirmation of custom launch arguments, which blocks an
    # unattended run. The game uses its saved window settings.
    subprocess.Popen([str(a.steam), "-applaunch", app_id])
    print(f"launched {a.game} via Steam, waiting up to {a.timeout}s", flush=True)
    deadline = time.time() + 90
    while time.time() < deadline and not game_running(exe_name):
        time.sleep(1)
    status = "never started" if not game_running(exe_name) else ""
    deadline = started + a.timeout
    while game_running(exe_name) and time.time() < deadline:
        time.sleep(3)
    if game_running(exe_name):
        subprocess.run(["taskkill", "/F", "/IM", exe_name], capture_output=True)
        status = "KILLED after timeout"
    status = status or "exited"
    (plugin / "autotest.request").unlink(missing_ok=True)

    dest = a.out / f"{datetime.now():%Y%m%d-%H%M%S}-{a.label}{'-bz' if a.game == 'bz' else ''}"
    dest.mkdir(parents=True, exist_ok=True)
    if (plugin / "autotest").is_dir():
        for f in (plugin / "autotest").iterdir():
            shutil.copy2(f, dest / f.name)
    for f in [root / "BepInEx/LogOutput.log", plugin / "io_trace.txt", *plugin.glob("probe_*.txt")]:
        if f.is_file():
            shutil.copy2(f, dest / f.name)
    (dest / "runner.txt").write_text(f"{status}, {time.time() - started:.0f}s, game={a.game}, mode={a.mode}, shift={shift}, "
                                     f"set={a.set}, points={a.point}\n", encoding="utf-8")
    print(f"game {status} after {time.time() - started:.0f}s -> {dest}")
    rep = dest / "report.txt"
    print(rep.read_text(encoding="utf-8") if rep.is_file() else "(no report.txt: test did not finish)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
