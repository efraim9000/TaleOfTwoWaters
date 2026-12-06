#!/usr/bin/env python3
"""Build Below Zero's storm particle systems (lightning, hail, meteor shower) into a small prefab bundle for BzWeather (offline).

Below Zero keeps these effects only in its Main scene (root GameObject "AtmosphereDirector" > "VFXWeatherManager"),
not as Addressables, so they cannot be loaded through the BZ catalog. Both games run Unity 2019.4.36f1, so the
native objects (GameObject, Transform, ParticleSystem, ParticleSystemRenderer, Light) can be copied byte for byte
into a new bundle that SN's Unity reads like any prefab bundle. Nothing is parsed inside ParticleSystem.

What is copied (subtrees of BZ's VFXWeatherManager GameObject; BZ scripts are left out):
  xLightningMain (+ xBranches, xGlow, xGlowClouds, xBranches2)   VFXWeatherManager.lightningMainPs / Branches / Glow*
  xFallingHailStone (+ xHailImpact, xUnderwaterHailStone, ...)   VFXHailController.fallingHailPs / impact / underwater
  glowLight (Light)                                              VFXWeatherManager.glowLight
  xMeteorShower (+ xSmkChild, xBackgroundMeteor)                 VFXMeteorController.foregroundPS / backgroundPS
under a new root "T2W_BzStormVfx". Components of other classes (VFXHailController, VFXMeteorController,
ParticleSystemQualitySettings, CapsuleCollider) are dropped from the GameObjects' component lists.

PPtrs are left untouched: the new file keeps the scene file's externals table in the same order and the copied
objects keep their path ids, so material/mesh references (other BZ bundles, by CAB name) and sub-emitter references
(same file) still resolve. The references that matter are found by a validated scan (12-byte (fileID, pathID) windows
whose target exists in the external file) and listed, with the BZ Addressables key that loads each target's bundle
(plus dependencies), in the manifest. BzWeather loads those keys through BzAddressables' BZ locator first, then this
bundle with AssetBundle.LoadFromFile.

Also written: the tuning of BZ's VFXWeatherManager lightning/meteor fields, VFXHailController and VFXMeteorController
(read from the scene MonoBehaviours with the decompiled field order) so BzWeather can drive the systems as BZ does;
the FMOD event paths of VFXWeatherManager's sounds (FMODAsset objects in a BZ bundle, and the four
FMOD_CustomLoopingEmitters on VFXWeatherManager/AudioAssets); and, from BZ's xMeteorCloseUp prefab bundle (the
VFXMeteorController.closeUpPrefab), the VFXMeteor tuning, its sound paths and the catalog keys of the prefab and
its impact prefab. VFXMeteor does not exist in SN, so BzWeather drives the loaded prefab itself.

Output (default reports/bz_storm_vfx; for the game point --out at <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_weather):
  bz_storm_vfx.bundle   uncompressed UnityFS, one serialized file (generated CAB name)
  bz_storm_vfx.json     manifest: asset path, systems, dependency keys, tuning

Python stdlib only. Reads the BZ install; writes only --out (refuses game folders other than BepInEx).

usage:
  python tools/extract_bz_storm_vfx.py --bz "<BZ>" [--out <dir>] [--catalog reports/bz_catalog/bz_catalog.json.gz]
         [--index reports/bz_convert/index_bz.json]
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import json
import struct
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from t2w_common import die, find_data_dir, is_inside  # noqa: E402
from unity_bundle import Bundle, SFile, SFileRW, TypeEntry, WObj, read_serialized_nodes, write_unityfs  # noqa: E402
from convert_bz_bundles import read_assetbundle, write_assetbundle, read_gameobject, write_gameobject  # noqa: E402
from unity_layouts import Ref  # noqa: E402

FORMAT = "t2w-bz-storm-vfx/1"
ROOT_NAME = "T2W_BzStormVfx"
ASSET_PATH = "assets/t2w/bz_storm_vfx.prefab"
BUNDLE_FILE = "bz_storm_vfx.bundle"
ROOTS = ("xLightningMain", "xFallingHailStone", "glowLight", "xMeteorShower")
EXPECTED = ("xLightningMain", "xBranches", "xBranches2", "xGlow", "xGlowClouds",
            "xFallingHailStone", "xHailImpact", "xUnderwaterHailStone", "glowLight",
            "xMeteorShower", "xBackgroundMeteor")
C_GO, C_TR, C_MB, C_LIGHT, C_PS, C_PSR, C_AB = 1, 4, 114, 108, 198, 199, 142
KEEP = {C_TR, C_LIGHT, C_PS, C_PSR}
ROOT_GO_ID, ROOT_TR_ID, AB_ID = 7_700_000_001, 7_700_000_002, 1


class Cur:
    def __init__(self, d: bytes, p: int = 0):
        self.d, self.p = d, p

    def take(self, fmt: str):
        v = struct.unpack_from(fmt, self.d, self.p)
        self.p += struct.calcsize(fmt)
        return v[0] if len(v) == 1 else v

    def f32(self): return self.take("<f")
    def i32(self): return self.take("<i")
    def u32(self): return self.take("<I")
    def pptr(self): return self.take("<iq")

    def boolean(self):
        v = self.d[self.p]
        self.p += 4
        return v != 0

    def string(self):
        n = self.i32()
        s = self.d[self.p:self.p + n].decode("utf-8", "replace")
        self.p += (n + 3) & ~3
        return s


def mb_body(d: bytes) -> Cur:
    """Skip the MonoBehaviour header: m_GameObject, m_Enabled (+align), m_Script, m_Name."""
    c = Cur(d)
    c.pptr(); c.boolean(); c.pptr(); c.string()
    return c


def transform(d: bytes) -> dict:
    c = Cur(d)
    go = c.pptr()
    rot = [c.f32() for _ in range(4)]
    pos = [c.f32() for _ in range(3)]
    scl = [c.f32() for _ in range(3)]
    children = [c.pptr() for _ in range(c.i32())]
    father = c.pptr()
    if c.p != len(d):
        die(f"Transform size mismatch {c.p} != {len(d)}")
    return {"go": go, "rot": rot, "pos": pos, "scale": scl, "children": children, "father": father}


def write_transform(t: dict) -> bytes:
    b = bytearray(struct.pack("<iq", *t["go"]))
    b += struct.pack("<4f", *t["rot"]) + struct.pack("<3f", *t["pos"]) + struct.pack("<3f", *t["scale"])
    b += struct.pack("<i", len(t["children"]))
    for ch in t["children"]:
        b += struct.pack("<iq", *ch)
    b += struct.pack("<iq", *t["father"])
    return bytes(b)


def load_catalog(path: Path) -> dict:
    raw = path.read_bytes()
    if raw[:2] == b"\x1f\x8b":
        raw = gzip.decompress(raw)
    return json.loads(raw.decode("utf-8"))


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install folder")
    ap.add_argument("--out", type=Path, default=Path("reports/bz_storm_vfx"))
    ap.add_argument("--catalog", type=Path, default=Path("reports/bz_catalog/bz_catalog.json.gz"),
                    help="decoded BZ catalog (tools/decode_bz_catalog.py)")
    ap.add_argument("--index", type=Path, default=Path("reports/bz_convert/index_bz.json"),
                    help="bundle -> CAB index (tools/convert_bz_bundles.py); scanned from bundle headers when missing")
    a = ap.parse_args()
    t0 = time.time()

    bz_data = find_data_dir(a.bz)
    if is_inside(a.out, bz_data.parent) and not is_inside(a.out, bz_data.parent / "BepInEx"):
        die(f"refusing to write inside a game install: {a.out}")
    aa = bz_data / "StreamingAssets" / "aa" / "StandaloneWindows64"
    mains = sorted(aa.glob("main.unity_*.bundle"))
    if len(mains) != 1:
        die(f"expected one main.unity bundle in {aa}, found {len(mains)}")
    nodes = dict(read_serialized_nodes(mains[0]))
    scene_name = next(n for n in nodes if not n.endswith(".sharedAssets"))
    shared_name = next(n for n in nodes if n.endswith(".sharedAssets"))
    sc = SFileRW(nodes[scene_name], scene_name)
    shared = SFile(nodes[shared_name], shared_name)
    by = sc.by_path_id()
    src_types = list(sc.types)
    cls = lambda pid: src_types[by[pid].type_index].class_id  # noqa: E731

    gos = {o.path_id: read_gameobject(o.data) for o in sc.objects if sc.types[o.type_index].class_id == C_GO}

    def comp_ids(g: dict, cid: int) -> list[int]:
        return [r.pid for r in g["components"] if r.fid == 0 and r.pid in by and cls(r.pid) == cid]

    def tr_of(go_id: int) -> int:
        return comp_ids(gos[go_id], C_TR)[0]

    trs = {o.path_id: transform(o.data) for o in sc.objects if sc.types[o.type_index].class_id == C_TR}
    director = [g for g, v in gos.items() if v["name"] == "AtmosphereDirector" and trs[tr_of(g)]["father"][1] == 0]
    if len(director) != 1:
        die(f"expected one root AtmosphereDirector, found {len(director)}")

    def child_gos(go_id: int) -> list[int]:
        return [trs[ch[1]]["go"][1] for ch in trs[tr_of(go_id)]["children"]]

    vfx = [g for g in child_gos(director[0]) if gos[g]["name"] == "VFXWeatherManager"]
    if len(vfx) != 1:
        die("AtmosphereDirector/VFXWeatherManager not found")
    roots = {gos[g]["name"]: g for g in child_gos(vfx[0]) if gos[g]["name"] in ROOTS}
    if set(roots) != set(ROOTS):
        die(f"missing under VFXWeatherManager: {sorted(set(ROOTS) - set(roots))}")

    # ---- collect subtrees
    export_go: list[int] = []
    dropped: dict[str, list[int]] = {}
    paths: dict[int, str] = {}

    def walk(g: int, path: str) -> None:
        export_go.append(g)
        paths[g] = path
        for ch in child_gos(g):
            walk(ch, path + "/" + gos[ch]["name"])
    for n in ROOTS:
        walk(roots[n], n)
    names = {gos[g]["name"] for g in export_go}
    miss = [n for n in EXPECTED if n not in names]
    if miss:
        die(f"expected objects missing: {miss}")

    # ---- the BZ scripts' references and tuning (field order from decomp/bz VFXWeatherManager / VFXHailController)
    def ps_name(ref) -> str:
        fid, pid = ref
        if fid != 0 or pid not in by or cls(pid) not in (C_PS, C_LIGHT):
            return ""
        g = Cur(by[pid].data).pptr()[1]
        return gos[g]["name"] if g in gos else ""

    vfx_tuning, roles, sfx_refs, meteor_ctrl_ref = None, {}, {}, None
    for mb in comp_ids(gos[vfx[0]], C_MB):
        try:
            c = mb_body(by[mb].data)
            c.pptr()                                    # mainCamera
            [c.f32() for _ in range(13)]                # parameters
            [c.boolean() for _ in range(6)]             # precipitation..isInSpace
            c.pptr(); c.pptr()                          # aerialFog, windZone
            c.f32()                                     # windForceMultiplier
            c.pptr()                                    # hailController
            hail_max = c.f32()
            meteor_ctrl = c.pptr()
            c.pptr()                                    # screenDropsPrefab
            main = c.pptr()
            branches = [c.pptr() for _ in range(c.i32())]
            glow, glow_cloud = c.pptr(), c.pptr()
            impact_land = c.pptr()
            f = [c.f32() for _ in range(7)]
            layers = c.u32()
            glow_light = c.pptr()
            glow_range, glow_dur = c.f32(), c.f32()
            met = [c.f32() for _ in range(4)]           # meteorCloseUpMinDelay, MaxDelay, Range, PosCorrection
            [c.f32() for _ in range(7)]                 # fog (6), auroraBorealisMultiplier
            c.pptr()                                    # particleFieldsRoot
            [c.pptr() for _ in range(c.i32())]          # snowFields
            c.pptr(); c.pptr()                          # rainField, smokinessField
            sfx = {"lightningCloseOSSound": c.pptr(), "lightningHitOSSound": c.pptr()}
            close_thr = c.f32()
            sfx["lightningOSSound"] = c.pptr()
            sfx["hailOSSound"] = c.pptr()
            hail_freq, hail_range = c.f32(), c.f32()
            for k in ("windSound", "hailSound", "meteorSound", "whiteOutSound"):
                sfx[k] = c.pptr()
        except (struct.error, UnicodeError):
            continue
        if ps_name(main) != "xLightningMain":
            continue
        sfx_refs, meteor_ctrl_ref = sfx, meteor_ctrl
        roles = {"lightningMainPs": ps_name(main), "lightningBranches": [ps_name(b) for b in branches],
                 "lightningGlowPs": ps_name(glow), "lightningGlowCloudPs": ps_name(glow_cloud),
                 "glowLight": ps_name(glow_light)}
        vfx_tuning = {"hailMaxRate": hail_max, "lightningStrikeDamages": f[0], "lightningStrikeDamagesRadius": f[1],
                      "closeLightningRatio": f[2], "closeLightningMaxDistance": f[3], "lightningMaxDistance": f[4],
                      "lightningMinDelay": f[5], "lightningMaxDelay": f[6], "raycastLayers": layers,
                      "glowLightRange": glow_range, "glowLightDuration": glow_dur,
                      "meteorCloseUpMinDelay": met[0], "meteorCloseUpMaxDelay": met[1], "meteorCloseUpRange": met[2],
                      "meteorPosCorrection": met[3], "lightningCloseDistanceThreshold": close_thr,
                      "hailOSSoundFrequency": hail_freq, "hailOSSoundrange": hail_range,
                      "lightningImpactLand": {"fileID": impact_land[0], "pathID": impact_land[1],
                                              "external": sc.externals[impact_land[0] - 1].path if impact_land[0] > 0 else ""}}
        break
    if vfx_tuning is None:
        die("VFXWeatherManager MonoBehaviour not recognised (field order changed?)")

    hail_tuning = None
    hail_go = roots["xFallingHailStone"]
    for mb in comp_ids(gos[hail_go], C_MB):
        try:
            c = mb_body(by[mb].data)
            rate = c.f32()
            falling, impact = c.pptr(), c.pptr()
            imin, imax, div = c.f32(), c.f32(), c.f32()
            under = c.pptr()
            umin, umax, off = c.f32(), c.f32(), c.f32()
        except (struct.error, UnicodeError):
            continue
        if c.p != len(by[mb].data) or ps_name(falling) != "xFallingHailStone":
            continue
        hail_tuning = {"rate": rate, "fallingHailPs": ps_name(falling), "impactHailPs": ps_name(impact),
                       "impactMinVelocity": imin, "impactMaxVelocity": imax, "directionDivergence": div,
                       "underwaterHailPs": ps_name(under), "underwaterMinVelocity": umin,
                       "underwaterMaxVelocity": umax, "positionOffset": off}
        break
    if hail_tuning is None:
        die("VFXHailController MonoBehaviour not recognised")

    # VFXMeteorController (decomp/bz): intensity, closeUpPrefab, backgroundPS, foregroundPS, minDelay, maxDelay, minSpeed,
    # maxSpeed, direction (Vector3), directionDivergence, min/maxStartDistance, min/maxTargetDistance,
    # optimizedDistanceThreshold, safeDistance
    if meteor_ctrl_ref is None or meteor_ctrl_ref[0] != 0 or meteor_ctrl_ref[1] not in by or cls(meteor_ctrl_ref[1]) != C_MB:
        die("VFXWeatherManager.meteorController is not a scene MonoBehaviour")
    mdata = by[meteor_ctrl_ref[1]].data
    c = mb_body(mdata)
    m_int, close_up_ref, m_bg, m_fg = c.f32(), c.pptr(), c.pptr(), c.pptr()
    mf = [c.f32() for _ in range(4)]
    m_dir = [c.f32() for _ in range(3)]
    mr = [c.f32() for _ in range(7)]
    if c.p != len(mdata) or ps_name(m_fg) != "xMeteorShower" or not ps_name(m_bg):
        die("VFXMeteorController MonoBehaviour not recognised")
    meteor_tuning = {"intensity": m_int, "foregroundPs": ps_name(m_fg), "backgroundPs": ps_name(m_bg),
                     "minDelay": mf[0], "maxDelay": mf[1], "minSpeed": mf[2], "maxSpeed": mf[3], "direction": m_dir,
                     "directionDivergence": mr[0], "minStartDistance": mr[1], "maxStartDistance": mr[2],
                     "minTargetDistance": mr[3], "maxTargetDistance": mr[4], "optimizedDistanceThreshold": mr[5],
                     "safeDistance": mr[6],
                     "closeUpPrefab": {"fileID": close_up_ref[0], "pathID": close_up_ref[1],
                                       "external": sc.externals[close_up_ref[0] - 1].path if close_up_ref[0] > 0 else ""}}

    # ---- objects to copy
    obj_ids: list[int] = []
    systems = []
    for g in export_go:
        v = gos[g]
        keep = [r for r in v["components"] if r.fid == 0 and r.pid in by and cls(r.pid) in KEEP]
        drop = [cls(r.pid) if r.fid == 0 and r.pid in by else -1 for r in v["components"] if r not in keep]
        if drop:
            dropped[paths[g]] = drop
        v["components"] = keep
        obj_ids.append(g)
        obj_ids += [r.pid for r in keep]
        if any(cls(r.pid) == C_PS for r in keep):
            systems.append({"name": v["name"], "path": paths[g], "active": bool(v["active"])})
    sys_names = {s_["name"] for s_ in systems}
    for n in (meteor_tuning["foregroundPs"], meteor_tuning["backgroundPs"]):
        if n not in sys_names:
            die(f"meteor particle system {n} not among the copied systems")
    if any(i in (ROOT_GO_ID, ROOT_TR_ID, AB_ID) for i in obj_ids):
        die("path id collision with the generated objects")

    # ---- validated reference scan (external targets must exist in their file)
    idx_path = a.index
    cab_to_bundle: dict[str, str] = {}
    if idx_path.is_file():
        for bn, cabs in json.loads(idx_path.read_text(encoding="utf-8"))["bundles"].items():
            for c in cabs:
                cab_to_bundle[c.lower()] = bn
    ext_objs: dict[int, tuple[str, str, dict]] = {}

    def ext_file(fi: int):
        if fi in ext_objs:
            return ext_objs[fi]
        path = sc.externals[fi - 1].path
        cab = path.replace("\\", "/").rsplit("/", 1)[-1].lower()
        res = ("", cab, {})
        if cab == shared_name.lower():
            res = ("(scene sharedAssets)", cab, {o.path_id: shared.types[o.type_index].class_id for o in shared.objects})
        elif path.startswith("archive:/"):
            bn = cab_to_bundle.get(cab)
            if bn is None and not cab_to_bundle:
                for p in aa.glob("*.bundle"):            # slow fallback: read every bundle directory
                    try:
                        for n in Bundle(p, header_only=True).nodes:
                            cab_to_bundle[n.path.lower()] = p.name
                    except Exception:
                        pass
                bn = cab_to_bundle.get(cab)
            if bn:
                for nm, data in read_serialized_nodes(aa / bn):
                    if nm.lower() == cab:
                        f = SFile(data, nm)
                        res = (bn, cab, {o.path_id: (f.types[o.type_index].class_id, o) for o in f.objects})
                        res[2]["__file__"] = f
        ext_objs[fi] = res
        return res

    refs = []      # (owner path id, offset, fileID, pathID, class, bundle)
    for pid in obj_ids:
        if cls(pid) not in (C_PS, C_PSR, C_LIGHT):
            continue
        d = by[pid].data
        for off in range(0, len(d) - 11, 4):
            fi, tp = struct.unpack_from("<iq", d, off)
            if fi < 2 or fi > len(sc.externals) or abs(tp) < (1 << 24):
                continue                                 # small ids in a scan are numbers, not references
            bn, cab, ids = ext_file(fi)
            if tp in ids:
                c = ids[tp][0] if isinstance(ids[tp], tuple) else ids[tp]
                refs.append((pid, off, fi, tp, c, bn))

    def obj_name(fi: int, tp: int) -> str:
        bn, cab, ids = ext_file(fi)
        f, ent = ids.get("__file__"), ids.get(tp)
        if f is None or not isinstance(ent, tuple):
            return ""
        d = f.obj_bytes(ent[1])
        try:
            n, = struct.unpack_from("<i", d, 0)
            return d[4:4 + n].decode("utf-8", "replace") if 0 < n < 256 else ""
        except struct.error:
            return ""

    # ---- catalog keys that load each referenced bundle (with its dependencies)
    cat = load_catalog(a.catalog)
    keys, locs = cat["keys"], cat["locations"]
    bundle_loc = {}
    for i, l in enumerate(locs):
        if l.get("p") == 0:
            bundle_loc[l["id"].replace("\\", "/").rsplit("/", 1)[-1]] = i
    type_names = [t["class"] for t in cat["resourceTypes"]]
    deps = {}
    for pid, off, fi, tp, c, bn in refs:
        e = deps.setdefault(bn, {"bundle": bn, "cab": ext_file(fi)[1], "objects": {}})
        e["objects"][str(tp)] = {"class": c, "name": obj_name(fi, tp)}
    for bn, e in deps.items():
        bi = bundle_loc.get(bn)
        names_wanted = {o["name"].lower() for o in e["objects"].values() if o["name"]}
        best = None
        for i, l in enumerate(locs):
            if l.get("p") != 2 or not l.get("d") or bi not in l["d"]:
                continue
            stem = l["id"].replace("\\", "/").rsplit("/", 1)[-1].rsplit(".", 1)[0].lower()
            score = (0 if l["d"][0] == bi else 1, 0 if stem in names_wanted else 1, len(l["d"]))
            if best is None or score < best[0]:
                best = (score, i)
        if best is None:
            e["key"] = None
            continue
        l = locs[best[1]]
        e["key"] = keys[l["pk"]]
        e["keyType"] = type_names[l["t"]] if 0 <= l["t"] < len(type_names) else ""
        e["keyIsOwnBundle"] = best[0][0] == 0
        e["keyDependencies"] = len(l["d"])

    impact = vfx_tuning["lightningImpactLand"]
    impact_key = None
    if impact["fileID"] > 0:
        bn, cab, ids = ext_file(impact["fileID"])
        for i, l in enumerate(locs):
            if l.get("p") == 2 and l.get("d") and bundle_loc.get(bn) == l["d"][0] and type_names[l["t"]].endswith("GameObject"):
                impact_key = keys[l["pk"]]
                break
        impact["bundle"] = bn
    vfx_tuning["lightningImpactLandKey"] = impact_key

    def prefab_key(bn: str):
        """Catalog key of the GameObject whose own bundle is bn (the prefab's main asset)."""
        bi = bundle_loc.get(bn)
        if bi is None:
            return None
        for l in locs:
            if l.get("p") == 2 and l.get("d") and l["d"][0] == bi and type_names[l["t"]].endswith("GameObject"):
                return keys[l["pk"]]
        return None

    def bundle_of_cab(cab: str):
        cab = cab.replace("\\", "/").rsplit("/", 1)[-1].lower()
        if not cab_to_bundle:
            for p in aa.glob("*.bundle"):
                try:
                    for n in Bundle(p, header_only=True).nodes:
                        cab_to_bundle[n.path.lower()] = p.name
                except Exception:
                    pass
        return cab_to_bundle.get(cab)

    # ---- sounds: FMODAsset {m_Name, path, id} objects (scene externals) and the scene's FMOD_CustomLoopingEmitters
    def fmod_asset_in(f, by_id: dict, pid: int) -> dict:
        o = by_id.get(pid)
        if o is None:
            die(f"FMODAsset {pid} missing")
        d = f.obj_bytes(o) if hasattr(f, "obj_bytes") else o.data
        c = mb_body(d)
        path, gid = c.string(), c.string()
        if c.p != len(d) or not path.startswith("event:/"):
            die(f"FMODAsset {pid} not recognised ({path!r})")
        return {"path": path, "id": gid}

    def fmod_asset(ref) -> dict | None:
        fi, tp = ref
        if fi == 0 and tp == 0:
            return None
        if fi == 0:
            return fmod_asset_in(sc, by, tp)
        bn, cab, ids = ext_file(fi)
        f = ids.get("__file__")
        if f is None or not isinstance(ids.get(tp), tuple):
            die(f"FMODAsset ({fi}, {tp}) not found in {cab}")
        return dict(fmod_asset_in(f, {tp: ids[tp][1]}, tp), bundle=bn)

    sounds = {"oneShots": {}, "loops": {},
              "parameters": {"lightningOSSound": ["depth"], "lightningHitOSSound": ["depth"], "windSound": ["wind", "surface"]},
              "lightningCloseDistanceThreshold": vfx_tuning["lightningCloseDistanceThreshold"],
              "hailOSSoundFrequency": vfx_tuning["hailOSSoundFrequency"], "hailOSSoundrange": vfx_tuning["hailOSSoundrange"]}
    for k in ("lightningCloseOSSound", "lightningHitOSSound", "lightningOSSound", "hailOSSound"):
        a_ = fmod_asset(sfx_refs[k])
        if a_ is None:
            die(f"VFXWeatherManager.{k} is empty")
        sounds["oneShots"][k] = a_
    for k in ("windSound", "hailSound", "meteorSound", "whiteOutSound"):
        fi, tp = sfx_refs[k]
        if fi != 0 or tp not in by or cls(tp) != C_MB:
            die(f"VFXWeatherManager.{k} is not a scene MonoBehaviour")
        d = by[tp].data
        c = mb_body(d)                                  # FMOD_CustomEmitter: asset, playOnAwake, followParent,
        asset = c.pptr()                                # restartOnPlay, debug; FMOD_CustomLoopingEmitter: assetStart,
        flags = [c.boolean() for _ in range(4)]         # assetStop, stopSoundInterval
        a_start, a_stop, interval = c.pptr(), c.pptr(), c.f32()
        if c.p != len(d):
            die(f"{k}: FMOD_CustomLoopingEmitter layout mismatch ({c.p} != {len(d)})")
        owner = gos.get(Cur(d).pptr()[1], {}).get("name", "?")
        sounds["loops"][k] = dict(fmod_asset(asset) or {}, gameObject=owner, playOnAwake=flags[0], followParent=flags[1],
                                  restartOnPlay=flags[2], assetStart=fmod_asset(a_start), assetStop=fmod_asset(a_stop),
                                  stopSoundInterval=interval)
        if not sounds["loops"][k].get("path"):
            die(f"{k}: emitter without an event")

    # ---- meteor close-up prefab (VFXMeteorController.closeUpPrefab): a BZ Addressables prefab with VFXMeteor
    meteor_close = None
    cu = meteor_tuning["closeUpPrefab"]
    if cu["fileID"] > 0:
        cu_bn = bundle_of_cab(cu["external"])
        if not cu_bn:
            die(f"close-up meteor bundle for {cu['external']} not found")
        cu_nodes = read_serialized_nodes(aa / cu_bn)
        cu_name = cu["external"].replace("\\", "/").rsplit("/", 1)[-1].lower()
        cu_data = next((dd for nm, dd in cu_nodes if nm.lower() == cu_name), None)
        if cu_data is None:
            die(f"{cu_name} not in {cu_bn}")
        cf = SFile(cu_data, cu_name)
        cby = {o.path_id: o for o in cf.objects}
        ccls = lambda pid: cf.types[cby[pid].type_index].class_id  # noqa: E731
        cdat = lambda pid: cf.obj_bytes(cby[pid])  # noqa: E731
        if cu["pathID"] not in cby or ccls(cu["pathID"]) != C_GO:
            die("close-up meteor prefab root missing")
        cgos = {pid: read_gameobject(cdat(pid)) for pid in cby if ccls(pid) == C_GO}
        croot = cgos[cu["pathID"]]

        def cname(ref) -> str:
            fi, tp = ref
            if fi != 0 or tp not in cby:
                return ""
            if ccls(tp) == C_GO:
                return cgos[tp]["name"]
            g = Cur(cdat(tp)).pptr()[1]
            return cgos[g]["name"] if g in cgos else ""

        # VFXMeteor (decomp/bz): ps, impactPrefab, waterImpactPrefab, speed, impactDamage, damageRadius,
        # cameraShakeIntensity, cameraShakeRadius, cameraShakeDuration, cameraShakeFrequency, cameraShakeMode (int),
        # meteorWhooshSound (FMOD_CustomEmitter), meteorCrashOSSound, meteorHitWaterSound (FMODAsset)
        for r in croot["components"]:
            if r.fid != 0 or r.pid not in cby or ccls(r.pid) != C_MB:
                continue
            d = cdat(r.pid)
            try:
                c = mb_body(d)
                ps_ref, imp_ref, wimp_ref = c.pptr(), c.pptr(), c.pptr()
                vf = [c.f32() for _ in range(7)]
                mode = c.i32()
                wh_ref, cr_ref, hw_ref = c.pptr(), c.pptr(), c.pptr()
            except (struct.error, UnicodeError):
                continue
            if c.p != len(d) or ps_ref[0] != 0 or ps_ref[1] not in cby or ccls(ps_ref[1]) != C_PS:
                continue
            if wh_ref[0] != 0 or wh_ref[1] not in cby:
                continue
            wd = cdat(wh_ref[1])
            wc = mb_body(wd)
            wh_asset = wc.pptr()
            wh_flags = [wc.boolean() for _ in range(4)]
            imp_bn = bundle_of_cab(cf.externals[imp_ref[0] - 1]) if imp_ref[0] > 0 else None
            meteor_close = {
                "key": prefab_key(cu_bn), "bundle": cu_bn, "rootName": croot["name"], "psName": cname(ps_ref),
                "speed": vf[0], "impactDamage": vf[1], "damageRadius": vf[2], "cameraShakeIntensity": vf[3],
                "cameraShakeRadius": vf[4], "cameraShakeDuration": vf[5], "cameraShakeFrequency": vf[6],
                "cameraShakeMode": mode,
                "impactPrefab": {"bundle": imp_bn, "key": prefab_key(imp_bn) if imp_bn else None},
                "waterImpactPrefab": {"name": cname(wimp_ref), "sameBundle": wimp_ref[0] == 0,
                                      "isRoot": wimp_ref[0] == 0 and wimp_ref[1] in cgos},
                "whoosh": dict(fmod_asset_in(cf, cby, wh_asset[1]), followParent=wh_flags[1]) if wh_asset[0] == 0 else None,
                "crash": fmod_asset_in(cf, cby, cr_ref[1]) if cr_ref[0] == 0 else None,
                "hitWater": fmod_asset_in(cf, cby, hw_ref[1]) if hw_ref[0] == 0 else None,
            }
            break
        if meteor_close is None:
            die("VFXMeteor MonoBehaviour not recognised on the close-up meteor prefab")
        if not meteor_close["key"] or not meteor_close["impactPrefab"]["key"]:
            die(f"no catalog key for the close-up meteor or its impact prefab: {meteor_close}")
    meteor_tuning["closeUp"] = meteor_close

    # ---- write the serialized file
    need = {C_GO, C_TR, C_PS, C_PSR, C_LIGHT}
    types: list[TypeEntry] = []
    tindex = {}
    for t in sc.types:
        if t.class_id in need and t.class_id not in tindex:
            tindex[t.class_id] = len(types)
            types.append(TypeEntry(t.class_id, t.stripped, -1, b"", t.old_hash))
    ab_type = next((t for t in shared.types if t.class_id == C_AB), None)
    if ab_type is None:
        die("no AssetBundle type entry in the scene's sharedAssets")
    tindex[C_AB] = len(types)
    types.append(TypeEntry(C_AB, ab_type.stripped, -1, b"", ab_type.old_hash))

    out_objs: list[WObj] = []
    root_children = []
    for pid in obj_ids:
        c = cls(pid)
        data = by[pid].data
        if c == C_GO:
            data = write_gameobject(gos[pid])
        elif c == C_TR:
            t = trs[pid]
            if gos[t["go"][1]]["name"] in ROOTS and paths.get(t["go"][1], "") in ROOTS:
                t = dict(t, father=(0, ROOT_TR_ID))
                root_children.append((0, pid))
                data = write_transform(t)
        out_objs.append(WObj(pid, tindex[c], data, len(out_objs)))
    root_go = {"components": [Ref(0, ROOT_TR_ID)], "layer": 0, "name": ROOT_NAME, "tag": 0, "active": 1}
    out_objs.append(WObj(ROOT_GO_ID, tindex[C_GO], write_gameobject(root_go), len(out_objs)))
    out_objs.append(WObj(ROOT_TR_ID, tindex[C_TR], write_transform(
        {"go": (0, ROOT_GO_ID), "rot": [0, 0, 0, 1], "pos": [0, 0, 0], "scale": [1, 1, 1],
         "children": root_children, "father": (0, 0)}), len(out_objs)))

    cab = "CAB-" + hashlib.md5(b"t2w-bz-storm-vfx/" + mains[0].name.encode()).hexdigest()
    local = sorted([ROOT_GO_ID, ROOT_TR_ID] + obj_ids)
    ext_pre = sorted({(fi, tp) for _, _, fi, tp, _, _ in refs})
    preload = [Ref(0, p) for p in local] + [Ref(fi, tp) for fi, tp in ext_pre]
    dep_cabs = sorted({ext_file(fi)[1] for fi, _ in ext_pre})
    ab = {"name": BUNDLE_FILE, "preload": preload,
          "container": [(ASSET_PATH, [0, len(preload), Ref(0, ROOT_GO_ID)])],
          "main": [0, 0, Ref(0, 0)], "compat": 1, "bundle_name": BUNDLE_FILE, "deps": dep_cabs,
          "streamed_scene": 0, "explicit_layout": 1, "path_flags": 0, "scene_hashes": []}
    out_objs.append(WObj(AB_ID, tindex[C_AB], write_assetbundle(ab), len(out_objs)))

    sc.types = types
    # Unity finds objects (the AssetBundle object at path id 1 first) by binary search: the object table must be
    # sorted by signed path id, as in every shipped file. An unsorted table makes SN refuse the bundle with
    # "not compatible with this newer version of the Unity runtime". Data order stays as appended (WObj.order).
    out_objs.sort(key=lambda o: o.path_id)
    sc.objects = out_objs
    sc.script_types = []
    blob = sc.to_bytes()
    # self-check: parses again, every object byte-identical, GameObjects/Transforms/AssetBundle parse exactly
    chk = SFileRW(blob, cab)
    cby = chk.by_path_id()
    for o in out_objs:
        if cby[o.path_id].data != o.data:
            die(f"round trip mismatch for {o.path_id}")
    read_assetbundle(cby[AB_ID].data)
    ids = [o.path_id for o in chk.objects]
    if ids != sorted(ids) or len(set(ids)) != len(ids):
        die("object table not sorted by path id / duplicate path ids")
    if chk.to_bytes() != blob:
        die("serialized file does not re-write byte-identical")

    a.out.mkdir(parents=True, exist_ok=True)
    write_unityfs(a.out / BUNDLE_FILE, [(cab, blob, 4)])
    # re-read the written bundle the way the converter does (UnityFS directory + serialized nodes)
    back = read_serialized_nodes(a.out / BUNDLE_FILE)
    if len(back) != 1 or back[0][0] != cab or back[0][1] != blob:
        die("written bundle does not read back")
    SFile(back[0][1], cab)
    manifest = {
        "format": FORMAT,
        "tool": "tools/extract_bz_storm_vfx.py",
        "generated": time.strftime("%Y-%m-%dT%H:%M:%S"),
        "source": {"bundle": mains[0].name, "scene": scene_name, "root": "AtmosphereDirector/VFXWeatherManager"},
        "bundle": BUNDLE_FILE, "cab": cab, "assetPath": ASSET_PATH, "rootName": ROOT_NAME,
        "systems": systems, "roles": roles,
        "objects": {"gameObjects": len(export_go) + 1, "copied": len(obj_ids), "droppedComponents": dropped},
        "references": [{"owner": p, "ownerClass": cls(p), "offset": off, "fileID": fi, "pathID": tp, "class": c,
                        "bundle": bn} for p, off, fi, tp, c, bn in refs],
        "dependencies": sorted(deps.values(), key=lambda e: e["bundle"]),
        "vfxWeatherManager": vfx_tuning,
        "hailController": hail_tuning,
        "meteorController": meteor_tuning,
        "sounds": sounds,
    }
    (a.out / "bz_storm_vfx.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    nokey = [e["bundle"] for e in deps.values() if not e.get("key")]
    print(f"wrote {a.out / BUNDLE_FILE} ({len(blob)} bytes, {len(out_objs)} objects, {len(systems)} particle systems), "
          f"{len(refs)} external references in {len(deps)} bundles; sounds: "
          + ", ".join(v["path"].rsplit("/", 1)[-1] for v in list(sounds["oneShots"].values()) + list(sounds["loops"].values()))
          + (f"; close-up meteor {meteor_close['key']}" if meteor_close else "")
          + (f"; NO KEY for {nokey}" if nokey else "") + f"; {time.time() - t0:.1f} s")


if __name__ == "__main__":
    main()
