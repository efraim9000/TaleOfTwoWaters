#!/usr/bin/env python3
"""Build and publish a Tale of Two Waters release for the launcher.

Builds the mod (without deploying into the games) and the launcher, packages the release assets the launcher
expects, checks that no game file slipped in, and creates a GitHub release with `gh`:

  TaleOfTwoWaters-<tag>.zip     plugin/TaleOfTwoWaters.dll        -> BepInEx/plugins/TaleOfTwoWaters/
                                tools/*.py, tools/pipeline.json   -> the launcher's workspace (data build)
                                tools/bin/**  (prebuilt helper exes listed in pipeline.json, if any)
  TaleOfTwoWatersLauncher.exe   the launcher (self-contained, single file)

The tag is v<version> from Plugin.Version (src/TaleOfTwoWaters/Plugin.cs). The launcher's <Version> in its csproj
should match, so its self-update triggers. Releases are created as drafts unless --publish is given: review the
draft on GitHub, then press "Publish release".

usage:
  python tools/make_release.py [--notes notes.md] [--prerelease] [--publish] [--dry-run]
"""
from __future__ import annotations

import argparse
import json
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
OUT = REPO / "dist"
# Nothing from either game may ship. Only these file types are allowed in the zip.
ALLOWED_EXT = {".dll", ".py", ".json", ".md", ".txt", ".exe", ".config"}
FORBIDDEN_PARTS = ("decomp", "reports", "overlay", "__pycache__")


def run(cmd: list[str], **kw) -> None:
    print("> " + " ".join(cmd))
    subprocess.run(cmd, check=True, **kw)


def version_of(path: Path, pattern: str) -> str:
    m = re.search(pattern, path.read_text(encoding="utf-8"))
    if not m:
        sys.exit(f"version not found in {path}")
    return m.group(1)


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--notes", type=Path, help="release notes (markdown) shown in the launcher's update prompt")
    ap.add_argument("--prerelease", action="store_true", help="mark as a test version (launcher option 'Include test versions')")
    ap.add_argument("--publish", action="store_true", help="publish immediately instead of creating a draft")
    ap.add_argument("--dry-run", action="store_true", help="build and package, but do not create the GitHub release")
    a = ap.parse_args()

    mod_ver = version_of(REPO / "src/TaleOfTwoWaters/Plugin.cs", r'Version\s*=\s*"([^"]+)"')
    launcher_ver = version_of(REPO / "src/Launcher/TaleOfTwoWaters.Launcher.csproj", r"<Version>([^<]+)</Version>")
    if mod_ver != launcher_ver:
        print(f"warning: mod {mod_ver} and launcher {launcher_ver} differ; the launcher self-updates only when the tag is newer than its own version")
    tag = "v" + mod_ver

    pipeline = REPO / "tools/pipeline.json"
    if not pipeline.exists():
        sys.exit("tools/pipeline.json is missing: the launcher could not build the mod data")
    steps = json.loads(pipeline.read_text(encoding="utf-8"))

    # prebuilt helper exes the pipeline runs (our own code; self-contained so players need no .NET install)
    if any(s.get("type") == "exe" for s in steps.get("steps", [])):
        run(["dotnet", "publish", str(REPO / "tools/LayoutDump/LayoutDump.csproj"), "-c", "Release", "-r", "win-x64",
             "--self-contained", "true", "-p:PublishSingleFile=true", "--nologo", "-v", "q", "-o", str(REPO / "tools/bin")])

    for s in steps.get("steps", []):
        target = s.get("script") or s.get("exe")
        if target and not (REPO / target).exists():
            sys.exit(f"pipeline step {s.get('id')}: {target} not found")
    if OUT.exists():
        shutil.rmtree(OUT)
    OUT.mkdir()

    # 1. builds (the mod build needs GamePaths.props for the game references; SkipDeploy keeps the games untouched)
    run(["dotnet", "build", str(REPO / "src/TaleOfTwoWaters"), "-c", "Release", "-p:SkipDeploy=true", "--nologo", "-v", "q"])
    dlls = list((REPO / "src/TaleOfTwoWaters/bin/Release").rglob("TaleOfTwoWaters.dll"))
    if not dlls:
        sys.exit("mod build produced no TaleOfTwoWaters.dll")
    mod_dll = max(dlls, key=lambda p: p.stat().st_mtime)
    run(["dotnet", "publish", str(REPO / "src/Launcher"), "-c", "Release", "--nologo", "-v", "q", "-o", str(OUT / "launcher")])
    launcher_exe = OUT / "launcher" / "TaleOfTwoWatersLauncher.exe"
    shutil.copy2(launcher_exe, OUT / "TaleOfTwoWatersLauncher.exe")

    # 2. the mod zip
    zip_path = OUT / f"TaleOfTwoWaters-{tag}.zip"
    files: list[tuple[Path, str]] = [(mod_dll, "plugin/TaleOfTwoWaters.dll")]
    for p in sorted((REPO / "tools").glob("*.py")):
        if p.name != Path(__file__).name:
            files.append((p, f"tools/{p.name}"))
    files.append((pipeline, "tools/pipeline.json"))
    bin_dir = REPO / "tools/bin"
    if bin_dir.exists():
        for p in sorted(bin_dir.rglob("*")):
            if p.is_file() and p.suffix.lower() != ".pdb":  # debug symbols stay out of releases
                files.append((p, "tools/bin/" + p.relative_to(bin_dir).as_posix()))
    for src, arc in files:
        if src.suffix.lower() not in ALLOWED_EXT or any(part in FORBIDDEN_PARTS for part in Path(arc).parts):
            sys.exit(f"refusing to package {arc}: not an allowed file type/location (game files must never ship)")
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
        for src, arc in files:
            z.write(src, arc)
        z.writestr("release.json", json.dumps({"tag": tag, "mod": mod_ver, "launcher": launcher_ver,
                                               "pipelineVersion": steps.get("pipelineVersion")}, indent=2))
    print(f"packaged {zip_path.name}: {len(files)} files, {zip_path.stat().st_size / 1e6:.1f} MB; "
          f"launcher {launcher_exe.stat().st_size / 1e6:.1f} MB")

    if a.dry_run:
        print("dry run: no GitHub release created; assets are in", OUT)
        return
    cmd = ["gh", "release", "create", tag, str(zip_path), str(OUT / "TaleOfTwoWatersLauncher.exe"),
           "--title", f"Tale of Two Waters {tag}"]
    cmd += ["--notes-file", str(a.notes)] if a.notes else ["--generate-notes"]
    if a.prerelease:
        cmd.append("--prerelease")
    if not a.publish:
        cmd.append("--draft")
    run(cmd, cwd=REPO)
    print("draft created: review it on GitHub and press 'Publish release'" if not a.publish else "release published")


if __name__ == "__main__":
    main()
