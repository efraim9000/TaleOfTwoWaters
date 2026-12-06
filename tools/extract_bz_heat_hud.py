#!/usr/bin/env python3
"""Read Below Zero's body-heat meter (HUD) from the user's BZ install for BzTemperatureHud (offline).

BZ's survival HUD lives in the Addressables prefab "uGUI.prefab" (bundle allprefabs_asset_ugui.prefab_*). That bundle
has the same CAB name as SN's own uGUI bundle (BzAddressables maps it to SN's copy) and holds BZ-only scripts, so its
objects cannot be loaded at runtime. This tool reads what the runtime needs to rebuild the meter on SN's HUD:

  * BarsPanel/TemperatureBar (uGUI_BodyHeatMeter): tuning (damp speed, overlay speeds/alphas, colours, pulse curves,
    coin-rotation spring), its Bar (uGUI_CircularBar: size, width, border, overlay tiling/shift), the icon sprite
  * the legacy clip "IconMaximize" on the meter's Animation (the small <-> big state used when BZ swaps the meter with
    the oxygen bar on land): end values of every curve
  * BarsPanel layout: anchored positions of the five bars and the BackgroundQuad (BZ's background has a fifth socket)
  * images: the bar texture, the frost overlay texture, the icon atlas texture and the background texture, written as
    raw Texture2D data (exactly as stored, all mips) with format/size in the manifest; sprites as rect/pivot/border

Output (default reports/bz_heat_hud; for the game point --out at <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_heat_hud):
  bz_heat_hud.json   manifest (format t2w-bz-heat-hud/1)
  *.tex              raw texture data (Texture2D.LoadRawTextureData input)

Inputs: reports/layouts/bz.json (tools/LayoutDump), reports/bz_convert/index_bz.json (tools/convert_bz_bundles.py).
Python stdlib only. Reads the BZ install; writes only --out (refuses game folders other than BepInEx).

usage: python tools/extract_bz_heat_hud.py --bz "<BZ>" [--out <dir>]
"""
from __future__ import annotations

import argparse
import hashlib
import json
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from t2w_common import die, find_data_dir, is_inside  # noqa: E402
from unity_bundle import Bundle, SFileRW  # noqa: E402
from unity_layouts import Layouts, Ref  # noqa: E402
from convert_bz_bundles import read_gameobject, script_map, node_key  # noqa: E402

FORMAT = "t2w-bz-heat-hud/1"
C_GO, C_RT, C_TEX, C_ANIM, C_CLIP, C_MB, C_SPRITE = 1, 224, 28, 111, 74, 114, 213
K_METER = "Assembly-CSharp.dll|uGUI_BodyHeatMeter"
K_BAR = "Assembly-CSharp.dll|uGUI_CircularBar"
K_IMAGE = "UnityEngine.UI.dll|UnityEngine.UI.Image"
BARS = ("OxygenBar", "HealthBar", "FoodBar", "WaterBar", "TemperatureBar")


class Cur:
    def __init__(self, d: bytes, p: int = 0):
        self.d, self.p = d, p

    def take(self, fmt):
        v = struct.unpack_from("<" + fmt, self.d, self.p)
        self.p += struct.calcsize("<" + fmt)
        return v[0] if len(v) == 1 else v

    def i32(self): return self.take("i")
    def u32(self): return self.take("I")
    def f32(self): return self.take("f")
    def fs(self, n):
        v = list(struct.unpack_from(f"<{n}f", self.d, self.p))
        self.p += 4 * n
        return v
    def pptr(self): return self.take("iq")

    def align(self):
        self.p = (self.p + 3) & ~3

    def bool4(self):
        v = self.d[self.p] != 0
        self.p += 1
        self.align()
        return v

    def string(self):
        n = self.i32()
        if not 0 <= n <= 1 << 16:
            raise ValueError(f"bad string length {n} at {self.p}")
        s = self.d[self.p:self.p + n].decode("utf-8", "replace")
        self.p += n
        self.align()
        return s

    def skip(self, n):
        self.p += n

    def count(self, lim=1 << 20):
        n = self.i32()
        if not 0 <= n <= lim:
            raise ValueError(f"bad count {n} at {self.p}")
        return n


def rect_transform(d: bytes) -> dict:
    c = Cur(d)
    go = c.pptr()
    rot, pos, scale = c.fs(4), c.fs(3), c.fs(3)
    children = [c.pptr() for _ in range(c.count())]
    father = c.pptr()
    amin, amax, apos, size, pivot = c.fs(2), c.fs(2), c.fs(2), c.fs(2), c.fs(2)
    if c.p != len(d):
        raise ValueError("RectTransform size mismatch")
    return {"go": go, "rot": rot, "scale": scale, "children": children, "father": father,
            "anchorMin": amin, "anchorMax": amax, "anchoredPosition": apos, "sizeDelta": size, "pivot": pivot}


def texture2d(d: bytes) -> dict:
    c = Cur(d)
    t = {"name": c.string()}
    c.i32(); c.bool4()                                  # m_ForcedFallbackFormat, m_DownscaleFallback
    t["width"], t["height"], t["completeSize"], t["format"], t["mipCount"] = c.i32(), c.i32(), c.i32(), c.i32(), c.i32()
    c.p += 3; c.align()                                 # m_IsReadable, m_IgnoreMasterTextureLimit, m_StreamingMipmaps
    c.i32()                                             # m_StreamingMipmapsPriority
    t["imageCount"], t["dimension"] = c.i32(), c.i32()
    t["filterMode"], t["aniso"], t["mipBias"] = c.i32(), c.i32(), c.f32()
    t["wrapU"], t["wrapV"], t["wrapW"] = c.i32(), c.i32(), c.i32()
    c.i32()                                             # m_LightmapFormat
    t["colorSpace"] = c.i32()
    n = c.count(1 << 28)
    inline = d[c.p:c.p + n]
    c.p += n
    c.align()
    off, size = c.u32(), c.u32()
    path = c.string()
    if c.p != len(d):
        raise ValueError(f"Texture2D '{t['name']}' size mismatch")
    if not (0 < t["width"] <= 8192 and 0 < t["height"] <= 8192 and 0 < t["mipCount"] <= 14):
        raise ValueError(f"Texture2D '{t['name']}': implausible header")
    return t | {"_inline": inline, "_off": off, "_size": size, "_path": path}


def sprite(d: bytes) -> dict:
    """Unity 2019.4 Sprite; parsed to the end so a layout mismatch is caught."""
    c = Cur(d)
    s = {"name": c.string(), "rect": c.fs(4), "offset": c.fs(2), "border": c.fs(4), "pixelsPerUnit": c.f32(),
         "pivot": c.fs(2)}
    c.u32(); c.bool4()                                  # m_Extrude, m_IsPolygon
    c.p += 16 + 8                                       # m_RenderDataKey (GUID, i64)
    for _ in range(c.count()):
        c.string()                                      # m_AtlasTags
    s["spriteAtlas"] = c.pptr()
    s["texture"] = c.pptr()
    c.pptr()                                            # alphaTexture
    for _ in range(c.count()):
        c.pptr(); c.string()                            # secondaryTextures
    c.skip(48 * c.count())                               # m_SubMeshes
    c.skip(c.count(1 << 24)); c.align()                  # m_IndexBuffer
    c.u32()                                             # m_VertexCount
    c.skip(4 * c.count())                                # m_Channels
    c.skip(c.count(1 << 24)); c.align()                  # m_DataSize
    c.skip(64 * c.count())                               # m_Bindpose
    s["textureRect"], s["textureRectOffset"], s["atlasRectOffset"] = c.fs(4), c.fs(2), c.fs(2)
    s["settingsRaw"] = c.u32()
    c.fs(4); c.f32()                                    # uvTransform, downscaleMultiplier
    for _ in range(c.count()):
        c.skip(8 * c.count())                            # m_PhysicsShape
    for _ in range(c.count()):                          # m_Bones
        c.string(); c.p += 12 + 16 + 4 + 4
    if c.p != len(d):
        raise ValueError(f"Sprite '{s['name']}' size mismatch {c.p} != {len(d)}")
    return s


def legacy_clip(d: bytes) -> dict:
    """Name and curve end points of a legacy AnimationClip (rotation, euler, position, scale and float curves)."""
    c = Cur(d)
    out = {"name": c.string(), "curves": []}
    c.p += 3; c.align()                                 # m_Legacy, m_Compressed, m_UseHighQualityCurve

    def curve(dim):
        keys = []
        for _ in range(c.count(100000)):
            t = c.f32(); v = c.fs(dim)
            c.fs(dim); c.fs(dim); c.i32(); c.fs(dim); c.fs(dim)
            keys.append((t, v))
        c.i32(); c.i32(); c.i32()                       # pre/post infinity, rotation order
        return keys

    for kind, dim in (("rotation", 4),):
        for _ in range(c.count()):
            k = curve(dim)
            out["curves"].append({"kind": kind, "path": c.string(), "first": k[0], "last": k[-1], "keys": len(k)})
    if c.count() != 0:
        raise ValueError("compressed rotation curves not supported")
    for kind in ("euler", "position", "scale"):
        for _ in range(c.count()):
            k = curve(3)
            out["curves"].append({"kind": kind, "path": c.string(), "first": k[0], "last": k[-1], "keys": len(k)})
    for _ in range(c.count()):
        k = curve(1)
        attr, path, cls = c.string(), c.string(), c.i32()
        c.pptr()
        out["curves"].append({"kind": "float", "path": path, "attribute": attr, "classId": cls,
                              "first": [k[0][0], k[0][1][0]], "last": [k[-1][0], k[-1][1][0]], "keys": len(k)})
    return out


def jsonable(v):
    if isinstance(v, Ref):
        return [v.fid, v.pid]
    if isinstance(v, dict):
        return {k: jsonable(x) for k, x in v.items()}
    if isinstance(v, (list, tuple)):
        return [jsonable(x) for x in v]
    if isinstance(v, float) and v in (float("inf"), float("-inf")):
        return "inf" if v > 0 else "-inf"
    return v


class Source:
    """One BZ bundle: its serialized file and .resS data."""

    def __init__(self, path: Path):
        self.bundle = Bundle(path)
        self.nodes = {n.path: n for n in self.bundle.nodes}
        names = [n for n in self.nodes if not n.endswith((".resS", ".resource"))]
        if len(names) != 1:
            raise ValueError(f"{path.name}: expected one serialized file, found {names}")
        self.sf = SFileRW(self.bundle.file(self.nodes[names[0]]), names[0])
        self.by = self.sf.by_path_id()

    def cls(self, pid):
        return self.sf.types[self.by[pid].type_index].class_id

    def stream(self, path: str, off: int, size: int) -> bytes:
        key = path.rsplit("/", 1)[-1]
        node = next((n for p, n in self.nodes.items() if p.rsplit("/", 1)[-1] == key), None)
        if node is None:
            raise ValueError(f"stream {path} not in {self.bundle.path.name}")
        b = self.bundle.file(node)[off:off + size]
        if len(b) != size:
            raise ValueError("short texture stream")
        return b


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install folder")
    ap.add_argument("--out", type=Path, default=Path("reports/bz_heat_hud"))
    ap.add_argument("--layouts", type=Path, default=Path("reports/layouts/bz.json"))
    ap.add_argument("--index", type=Path, default=Path("reports/bz_convert/index_bz.json"))
    a = ap.parse_args()

    bz_data = find_data_dir(a.bz)
    if is_inside(a.out, bz_data.parent):
        die(f"refusing to write inside the BZ install: {a.out}")
    parts = [p.lower() for p in a.out.resolve().parts]
    if any(p.endswith("_data") for p in parts) and "bepinex" not in parts:
        die(f"refusing to write inside a game data folder: {a.out}")
    aa = bz_data / "StreamingAssets" / "aa" / "StandaloneWindows64"
    hits = sorted(aa.glob("allprefabs_asset_ugui.prefab_*.bundle"))
    if len(hits) != 1:
        die(f"expected one allprefabs_asset_ugui.prefab bundle in {aa}, found {len(hits)}")
    if not a.layouts.is_file() or not a.index.is_file():
        die("needs reports/layouts/bz.json (tools/LayoutDump) and reports/bz_convert/index_bz.json "
            "(tools/convert_bz_bundles.py)")
    lay = Layouts(a.layouts)
    index = json.loads(a.index.read_text(encoding="utf-8"))
    cab_to_bundle = {n.lower(): b for b, ns in index["bundles"].items() for n in ns}

    ui = Source(hits[0])
    sf, by = ui.sf, ui.by
    smap = script_map(sf, index["monoscripts"])
    gos = {o.path_id: read_gameobject(o.data) for o in sf.objects if sf.types[o.type_index].class_id == C_GO}

    def comps(go_pid, cid=None, key=None):
        out = []
        for r in gos[go_pid]["components"]:
            if r.fid != 0 or r.pid not in by:
                continue
            o = by[r.pid]
            if cid is not None and sf.types[o.type_index].class_id != cid:
                continue
            if key is not None and smap.get(o.type_index) != key:
                continue
            out.append(o)
        return out

    def rt_of(go_pid):
        r = comps(go_pid, C_RT)
        if len(r) != 1:
            raise ValueError(f"{gos[go_pid]['name']}: no RectTransform")
        return rect_transform(r[0].data)

    def child(go_pid, name):
        for ch in rt_of(go_pid)["children"]:
            cgo = rect_transform(by[ch[1]].data)["go"][1]
            if gos[cgo]["name"] == name:
                return cgo
        raise ValueError(f"{gos[go_pid]['name']}/{name} not found")

    def mb(o, key):
        hdr, val = lay.parse(o.data, key)
        return val

    meters = [o for o in sf.objects if sf.types[o.type_index].class_id == C_MB and smap.get(o.type_index) == K_METER]
    if len(meters) != 1:
        die(f"expected one uGUI_BodyHeatMeter in {hits[0].name}, found {len(meters)}")
    meter_hdr, meter = lay.parse(meters[0].data, K_METER)
    meter_go = meter_hdr["m_GameObject"].pid
    meter_rt = rt_of(meter_go)
    panel_go = rect_transform(by[meter_rt["father"][1]].data)["go"][1]
    if gos[panel_go]["name"] != "BarsPanel":
        die(f"meter parent is {gos[panel_go]['name']}, expected BarsPanel")

    bar = mb(by[meter["bar"].pid], K_BAR)
    icon_root = rect_transform(by[meter["icon"].pid].data)["go"][1]
    icon_img_go = child(icon_root, "Icon")
    icon_img = mb(comps(icon_img_go, C_MB, K_IMAGE)[0], K_IMAGE)

    # ---- layout of the five bars and the background
    layout = {}
    for n in BARS + ("BackgroundQuad", "BackgroundDouble"):
        g = child(panel_go, n)
        r = rt_of(g)
        layout[n] = {"anchoredPosition": r["anchoredPosition"], "sizeDelta": r["sizeDelta"], "active": gos[g]["active"]}
    bg_go = child(panel_go, "BackgroundQuad")
    bg_img = mb(comps(bg_go, C_MB, K_IMAGE)[0], K_IMAGE)

    # ---- animation clips on the meter
    clips = {}
    anims = comps(meter_go, C_ANIM)
    if anims:
        c = Cur(anims[0].data)
        c.pptr(); c.bool4(); c.pptr()
        for _ in range(c.count()):
            fid, pid = c.pptr()
            if fid == 0 and pid in by and ui.cls(pid) == C_CLIP:
                clip = legacy_clip(by[pid].data)
                clips[clip["name"]] = clip

    # ---- textures and sprites
    a.out.mkdir(parents=True, exist_ok=True)
    sources = {"": ui}
    textures, sprites = {}, {}

    def source_for(owner: Source, fid: int) -> Source:
        if fid == 0:
            return owner
        cab = node_key(owner.sf.externals[fid - 1].path)
        b = cab_to_bundle.get(cab)
        if b is None:
            raise ValueError(f"no bundle for {cab}")
        if b not in sources:
            sources[b] = Source(aa / b)
        return sources[b]

    def export_texture(owner: Source, ref, label: str) -> str:
        fid, pid = (ref.fid, ref.pid) if isinstance(ref, Ref) else ref
        src = source_for(owner, fid)
        if src.cls(pid) != C_TEX:
            raise ValueError(f"{label}: not a Texture2D")
        t = texture2d(src.by[pid].data)
        data = t["_inline"] or src.stream(t["_path"], t["_off"], t["_size"])
        if len(data) != t["completeSize"] * max(1, t["imageCount"]):
            raise ValueError(f"{label}: data size {len(data)} != {t['completeSize']}")
        fn = label + ".tex"
        (a.out / fn).write_bytes(data)
        textures[label] = {k: v for k, v in t.items() if not k.startswith("_")} | {
            "file": fn, "bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        return label

    def export_sprite(owner: Source, ref: Ref, label: str):
        src = source_for(owner, ref.fid)
        if src.cls(ref.pid) != C_SPRITE:
            raise ValueError(f"{label}: not a Sprite")
        s = sprite(src.by[ref.pid].data)
        s["textureLabel"] = export_texture(src, s.pop("texture"), label + "_tex")
        s.pop("spriteAtlas")
        sprites[label] = s

    export_texture(ui, bar["_texture"], "bar")
    if not bar["_overlay"].null:
        export_texture(ui, bar["_overlay"], "overlay")
    export_sprite(ui, icon_img["m_Sprite"], "icon")
    export_sprite(ui, bg_img["m_Sprite"], "background")

    man = {
        "format": FORMAT,
        "source": {"bundle": hits[0].name, "meterGameObject": gos[meter_go]["name"]},
        "meter": jsonable({k: v for k, v in meter.items() if not isinstance(v, Ref)}),
        "bar": jsonable({k: v for k, v in bar.items() if k.startswith("_") and not isinstance(v, Ref)}),
        "iconImage": {"color": jsonable(icon_img["m_Color"])},
        "layout": layout,
        "clips": clips,
        "textures": textures,
        "sprites": sprites,
    }
    (a.out / "bz_heat_hud.json").write_text(json.dumps(man, indent=1), encoding="utf-8")
    print(f"wrote {a.out / 'bz_heat_hud.json'}: textures {sorted(textures)}, sprites {sorted(sprites)}, clips {sorted(clips)}")


if __name__ == "__main__":
    main()
