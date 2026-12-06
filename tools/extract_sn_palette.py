#!/usr/bin/env python3
"""Extract Subnautica's terrain palette offline (no game start needed).

Written for the BZ-base prototype (palette.json + textures for use inside Below Zero); on the SN base the pipeline
uses --tsv: the id -> name table tools/build_transition_zone.py checks its band block types against (same columns as
the palette_Subnautica.tsv dump the BZ-base plugin wrote on its first SN start).

Reads (never writes) Subnautica_Data/resources.assets + .resS and finds every VoxelandBlockTypePrefab
(SN loads its palette with Resources.LoadAll<VoxelandBlockTypePrefab>(paletteResourceDir), see
Voxeland.LoadPaletteStatic in the firstpass decompile). For each prefab it records globalId, name,
layer, filled and the full material (shader reference, keywords, floats, colors, texture slots), and
writes every referenced texture as a raw GPU blob the plugin can upload with LoadRawTextureData.

Output with --tsv PATH: PATH = id, name, filled, layer, material, shader, mainTexture for ids 0..254 (no textures).
  "shader" is the terrain shader family (UWE/Terrain/Triplanar with Capping when the material has _Cap*/_Side*
  slots, else UWE/Terrain/Triplanar); "mainTexture" the _MainTex texture name. Unknown ids are "<null>".
Output with --out DIR (or --bz: <BZ>/BepInEx/plugins/TaleOfTwoWaters/data/sn_palette):
  palette.json        types + materials, the contract the plugin reads
  textures/*.t2wtex   'T2WT' | u32 version=1 | i32 width,height,format,mipCount,colorSpace | u32 len | bytes
  manifest.json       inputs, counts, hashes

Prefab serialized layout (VoxelandBlockTypePrefab, SN firstpass; base class fields first, each bool
padded to 4 bytes):
  VoxelandTypeBase: grassDensity f, grassZUp b, grassJitter f, grassMinScale f, grassMaxScale f,
                    grassMinTilt i, grassMaxTilt i, grassRandomSpin b, perlinGrass b, perlinPeriod f
  VoxelandBlockType: layer i, filled b, material PPtr, decoOverride PPtr, hasGrassAbove b,
                     grassMesh PPtr, grassMaterial PPtr
  globalId u8

usage:
  python tools/extract_sn_palette.py --sn "<Subnautica dir>" --tsv reports/sn_palette/palette_Subnautica.tsv
  python tools/extract_sn_palette.py --sn "<Subnautica dir>" --bz "<SubnauticaZero dir>" [--dry-run]
      [--check <palette_Subnautica.tsv>]   (default: SN plugin folder; compares ids/names with the live dump)
"""
from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import struct
import sys
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # embedded Python (._pth) does not add the script folder
from t2w_common import die, find_data_dir, is_inside
from unity_assets import (CLASS_GAMEOBJECT, CLASS_MONOBEHAVIOUR, AssetDir, FormatError, read_gameobject,  # noqa: E402
                          read_material, read_monobehaviour_header, read_monoscript, read_name, read_texture2d,
                          texture_bytes)

TOOL_VERSION = "0.1.0"
PREFAB_CLASS = "VoxelandBlockTypePrefab"
PLUGIN_REL = Path("BepInEx/plugins/TaleOfTwoWaters")

# Bytes per 4x4 block (compressed) or per pixel (uncompressed), keyed by UnityEngine.TextureFormat.
BLOCK_BYTES = {10: 8, 12: 16, 24: 16, 25: 16, 26: 8, 27: 16}       # DXT1, DXT5, BC6H, BC7, BC4, BC5
PIXEL_BYTES = {1: 1, 3: 3, 4: 4, 5: 4, 14: 4, 63: 1, 62: 2, 7: 2, 13: 2}


def expected_size(fmt: int, w: int, h: int, mips: int) -> int | None:
    total = 0
    for _ in range(mips):
        if fmt in BLOCK_BYTES:
            total += max(1, (w + 3) // 4) * max(1, (h + 3) // 4) * BLOCK_BYTES[fmt]
        elif fmt in PIXEL_BYTES:
            total += w * h * PIXEL_BYTES[fmt]
        else:
            return None
        w, h = max(1, w // 2), max(1, h // 2)
    return total


def read_prefab_fields(r) -> dict:
    r.f32(); r.u32(); r.f32(); r.f32(); r.f32(); r.i32(); r.i32(); r.u32(); r.u32(); r.f32()
    out = {"layer": r.i32(), "filled": r.u32() != 0, "material": r.pptr()}
    r.pptr()                               # decoOverride
    out["hasGrassAbove"] = r.u32() != 0
    out["grassMesh"], out["grassMaterial"] = r.pptr(), r.pptr()
    out["globalId"] = r.u8()
    r.align()
    if r.p != r.end:
        raise FormatError(f"{r.end - r.p} unread bytes after globalId (layout mismatch)")
    # "layer" is the voxel blend order (VoxelandChunk compares layers), not a Unity layer: any int is valid.
    return out


def safe(name: str) -> str:
    return "".join(c if c.isalnum() or c in "-_." else "_" for c in name)[:60]


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path)
    ap.add_argument("--bz", type=Path, help="Below Zero dir (sets the default --out)")
    ap.add_argument("--out", type=Path, help="folder for palette.json + textures (BZ-base prototype format)")
    ap.add_argument("--tsv", type=Path, help="write only the id/name table (palette_Subnautica.tsv columns) here")
    ap.add_argument("--check", type=Path)
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()

    sn_data = find_data_dir(a.sn)
    out = a.out or (a.bz / PLUGIN_REL / "data" / "sn_palette" if a.bz else None)
    if out is None and a.tsv is None:
        die("give --tsv, --out or --bz")
    for p in filter(None, (out, a.tsv)):
        for root in filter(None, (a.sn, a.bz)):
            if is_inside(p, root) and not is_inside(p, root / PLUGIN_REL):
                die(f"refusing to write into a game install outside {PLUGIN_REL}: {p}")

    ad = AssetDir(sn_data)
    res = ad.open("resources.assets")
    if res is None:
        die(f"cannot read {sn_data / 'resources.assets'}")

    types, textures, errors = [], {}, []
    tsv_extra = {}                          # id -> (shader family, _MainTex name) for --tsv
    for o in res.of_class(CLASS_MONOBEHAVIOUR):
        try:
            head, r = read_monobehaviour_header(res, o)
            script = ad.resolve(res, head["script"])
            if not script or read_monoscript(*script)["class"] != PREFAB_CLASS:
                continue
            fields = read_prefab_fields(r)
            go = ad.resolve(res, head["gameobject"])
            name = read_gameobject(*go)["name"] if go else f"type{fields['globalId']}"
        except FormatError as e:
            errors.append(f"MonoBehaviour {o.path_id}: {e}")
            continue

        if fields["globalId"] in (0, 255):
            continue  # the game skips these too (VoxelandBlockTypePrefab.HasValidId)
        entry = {"id": fields["globalId"], "name": name, "layer": fields["layer"], "filled": fields["filled"],
                 "hasGrassAbove": fields["hasGrassAbove"], "material": None}
        mres = ad.resolve(res, fields["material"])
        if mres:
            try:
                mat = read_material(*mres)
                tex_slots = {}
                for prop, slot in mat["textures"].items():
                    tres = ad.resolve(mres[0], slot["texture"])
                    key = None
                    if tres:
                        tf, to = tres
                        key = f"{tf.path.name}:{to.path_id}"
                        if key not in textures:
                            textures[key] = (tf, to)
                    tex_slots[prop] = {"texture": key, "scale": slot["scale"], "offset": slot["offset"]}
                main = mat["textures"].get("_MainTex")
                mres_t = ad.resolve(mres[0], main["texture"]) if main else None
                capping = any(k.startswith(("_Cap", "_Side")) for k in mat["textures"])
                tsv_extra[entry["id"]] = ("UWE/Terrain/Triplanar with Capping" if capping else "UWE/Terrain/Triplanar",
                                          read_name(*mres_t) if mres_t else "")
                entry["material"] = {
                    "name": mat["name"],
                    "shader": f"{(mres[0].externals[mat['shader'].file_id - 1] if mat['shader'].file_id else mres[0].path.name)}:{mat['shader'].path_id}",
                    "keywords": mat["keywords"], "renderQueue": mat["render_queue"], "tags": mat["tags"],
                    "textures": tex_slots, "floats": mat["floats"],
                    "colors": {k: list(v) for k, v in mat["colors"].items()},
                }
            except FormatError as e:
                errors.append(f"type {entry['id']} '{name}' material: {e}")
        types.append(entry)

    if not types:
        die("no VoxelandBlockTypePrefab found; check the SN install")
    ids = [t["id"] for t in types]
    dupes = sorted({i for i in ids if ids.count(i) > 1})
    if dupes:
        errors.append(f"duplicate globalIds: {dupes}")
    types.sort(key=lambda t: t["id"])

    # Cross-check against the live dump from the plugin (ground truth for id -> name).
    check = a.check or (a.sn / PLUGIN_REL / "palette_Subnautica.tsv")
    check_result = None
    if check.is_file():
        live = {}
        for line in check.read_text(encoding="utf-8").splitlines()[1:]:
            c = line.split("\t")
            if c[0].isdigit() and len(c) > 1 and c[1] not in ("<null>", "Empty"):
                live[int(c[0])] = (c[1], c[4] if len(c) > 4 else "")
        ours = {t["id"]: (t["name"], (t["material"] or {}).get("name", "")) for t in types}
        mism = [f"{i}: live={live.get(i)} extracted={ours.get(i)}" for i in sorted(set(live) | set(ours))
                if live.get(i) != ours.get(i)]
        check_result = {"file": str(check), "live_types": len(live), "extracted_types": len(ours), "mismatches": mism}

    if a.tsv and not a.dry_run:
        by_id = {t["id"]: t for t in types}
        rows = ["id\tname\tfilled\tlayer\tmaterial\tshader\tmainTexture", "0\tEmpty\tFalse\t0\t\t\t"]
        for i in range(1, 255):                   # 255 is never a valid id (HasValidId)
            t = by_id.get(i)
            if t is None:
                rows.append(f"{i}\t<null>\t\t\t\t\t")
                continue
            shader, main = tsv_extra.get(i, ("", ""))
            rows.append(f"{i}\t{t['name']}\t{t['filled']}\t{t['layer']}\t{(t['material'] or {}).get('name', '')}"
                        f"\t{shader}\t{main}")
        a.tsv.parent.mkdir(parents=True, exist_ok=True)
        a.tsv.write_text("\n".join(rows) + "\n", encoding="utf-8")
        print(f"wrote {a.tsv} ({len(types)} types)")
    if out is None:
        return

    # Textures.
    tex_out, tex_bytes_total = {}, 0
    for key, (tf, to) in sorted(textures.items()):
        try:
            t = read_texture2d(tf, to)
            blob = texture_bytes(ad, t)
        except (FormatError, OSError) as e:
            errors.append(f"texture {key}: {e}")
            continue
        exp = expected_size(t["format"], t["width"], t["height"], t["mip_count"])
        if exp is not None and exp != len(blob):
            errors.append(f"texture {key} '{t['name']}': {len(blob)} bytes, expected {exp} for format {t['format']}")
        fname = f"{to.path_id}_{safe(t['name'])}.t2wtex"
        tex_out[key] = {"file": fname, "name": t["name"], "width": t["width"], "height": t["height"],
                        "format": t["format"], "mipCount": t["mip_count"], "colorSpace": t["color_space"],
                        "wrap": t["wrap"][0], "filter": t["filter"], "aniso": t["aniso"], "bytes": len(blob),
                        "_blob": blob}
        tex_bytes_total += len(blob)

    print(f"SN palette: {len(types)} types, {sum(1 for t in types if t['material'])} with material, "
          f"{len(tex_out)} textures ({tex_bytes_total / 2**20:.1f} MiB), {len(errors)} problems")
    for e in errors[:20]:
        print("  !", e)
    if check_result:
        print(f"cross-check vs live dump: {check_result['live_types']} live, {check_result['extracted_types']} extracted, "
              f"{len(check_result['mismatches'])} mismatches")
        for m in check_result["mismatches"][:15]:
            print("  ~", m)
    else:
        print("cross-check skipped (no palette_Subnautica.tsv)")

    if a.dry_run:
        print(f"dry run: would write {out}")
        return

    if out.exists():
        shutil.rmtree(out)
    (out / "textures").mkdir(parents=True)
    for info in tex_out.values():
        blob = info.pop("_blob")
        with open(out / "textures" / info["file"], "wb") as h:
            h.write(b"T2WT" + struct.pack("<I5iI", 1, info["width"], info["height"], info["format"],
                                          info["mipCount"], info["colorSpace"], len(blob)) + blob)
    palette = {"format": 1, "source": "Subnautica", "types": types, "textures": tex_out}
    (out / "palette.json").write_text(json.dumps(palette, indent=1), encoding="utf-8")
    manifest = {
        "tool": "extract_sn_palette.py", "version": TOOL_VERSION, "utc": datetime.now(timezone.utc).isoformat(),
        "inputs": {"sn_data": str(sn_data), "unity": res.unity_version,
                   "resources.assets_sha1": hashlib.sha1(res.data).hexdigest()},
        "counts": {"types": len(types), "textures": len(tex_out), "texture_bytes": tex_bytes_total,
                   "problems": len(errors)},
        "problems": errors, "cross_check": check_result,
    }
    (out / "manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    print(f"wrote {out}")


if __name__ == "__main__":
    main()
