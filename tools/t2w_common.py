"""Shared helpers for the Tale of Two Waters offline tools.

These tools only ever READ from the user's game installs. They never modify
game files and never copy game data into the repository.
"""
from __future__ import annotations

import re
import sys
from pathlib import Path

# e.g. compiled-batch-12-18-7.optoctrees  /  baked-batch-cells-3-0-11.bin
BATCH_FILE_RE = re.compile(
    r"^(?P<prefix>.+?)-(?P<x>-?\d+)-(?P<y>-?\d+)-(?P<z>-?\d+)\.(?P<ext>[A-Za-z0-9]+)$"
)
UNITY_VERSION_RE = re.compile(rb"20\d\d\.\d+\.\d+[abfp]\d+")
OCTREE_DIR_NAME = "CompiledOctreesCache"


def die(msg: str, code: int = 1) -> "None":
    print(f"error: {msg}", file=sys.stderr)
    sys.exit(code)


def find_data_dir(root: Path) -> Path:
    """Return the Unity *_Data dir (the one holding StreamingAssets) for an install.

    Accepts the install root, the *_Data dir itself, or a macOS .app bundle.
    """
    root = root.expanduser().resolve()
    if not root.exists():
        die(f"path does not exist: {root}")
    if (root / "StreamingAssets").is_dir():
        return root
    candidates = [p for p in root.glob("*_Data") if (p / "StreamingAssets").is_dir()]
    candidates += [p for p in root.glob("*.app/Contents/Resources/Data") if (p / "StreamingAssets").is_dir()]
    if len(candidates) == 1:
        return candidates[0]
    if not candidates:
        die(f"no Unity *_Data folder with StreamingAssets found under {root}")
    die(f"several data folders found under {root}: {[str(c) for c in candidates]}; pass one directly")
    raise AssertionError  # unreachable


def find_octree_dir(data_dir: Path) -> Path:
    hits = [p for p in (data_dir / "StreamingAssets").rglob(OCTREE_DIR_NAME) if p.is_dir()]
    if len(hits) != 1:
        die(f"expected exactly one {OCTREE_DIR_NAME} under {data_dir}, found {len(hits)}: {[str(h) for h in hits]}")
    return hits[0]


def unity_version(data_dir: Path) -> str | None:
    for name in ("globalgamemanagers", "data.unity3d", "mainData"):
        f = data_dir / name
        if f.is_file():
            with f.open("rb") as fh:
                m = UNITY_VERSION_RE.search(fh.read(1 << 16))
            if m:
                return m.group(0).decode()
    return None


def parse_triplet(text: str) -> tuple[int, int, int]:
    parts = [p.strip() for p in text.replace(" ", ",").split(",") if p.strip()]
    if len(parts) != 3:
        raise ValueError(f"expected x,y,z but got {text!r}")
    return int(parts[0]), int(parts[1]), int(parts[2])


def is_inside(child: Path, parent: Path) -> bool:
    try:
        child.resolve().relative_to(parent.resolve())
        return True
    except ValueError:
        return False
