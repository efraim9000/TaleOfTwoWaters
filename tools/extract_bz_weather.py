#!/usr/bin/env python3
"""Extract Below Zero's weather and sky data for the BzWeather module (offline, read-only).

What it reads (all from the user's own installs, nothing is copied verbatim into the repo):

  BZ resources.assets   WeatherEventData (weatherId, parameters, variance), WeatherEventDataSet
                        (dangerLevel, events), WeatherProfile (setTunings: set, min/max seconds,
                        relativeChance). WeatherManager.LoadAllDatas loads them with
                        Resources.LoadAll("Data/WeatherEvents" / "Data/WeatherProfiles").
  BZ main.unity bundle  WeatherManager (defaultWeatherProfile, blend durations, story weatherTriggers),
                        VFXWeatherManager (fog/aurora/lightning/hail tuning), AerialPerspective,
                        uSkyManager and uSkyLight (the sky look).
  BZ icecliffs bundle   scene WeatherTrigger volumes (BoxCollider + Transform).
  BZ weather trigger    *WeatherTrigger*.prefab bundles: WeatherTriggerInfo + BoxCollider; their placed
  prefabs + cells       instances come from BZ CellsCache / BatchObjectsCache (classId from prefabs.db),
                        giving each trigger volume's world box (BZ coordinates; the plugin adds zShift).
  SN main.unity bundle  uSkyManager, uSkyLight, VFXWeatherManager (x_Skydome) and the old SN
                        WeatherManager, for comparison only (the plugin blends from SN's live values).

Output: <out>/bz_weather.json (+ manifest.json). Default --out is reports/bz_weather; for the game, point it
at <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_weather.

Serialized layouts (Unity 2019.4, type trees stripped; from the decompiled classes):
  WeatherParameters  13 floats: temperature, windSpeed (mph), windDir, cloudCoverage, fogDensity, fogHeight,
                     smokinessIntensity, snowIntensity, rainIntensity, hailIntensity, lightningIntensity,
                     meteorIntensity, auroraBorealisIntensity
  WeatherEventData   string weatherId; PPtr weatherSfx; WeatherParameters parameters, variance
  WeatherEventDataSet int dangerLevel; PPtr[] weatherEventData
  WeatherProfile     WeatherSetTuning[] {PPtr weatherSet; float minTimeForEvent, maxTimeForEvent; int relativeChance}
  WeatherTriggerInfo int priority; bool crossfade; string storyGoalTrigger, invalidateOnStoryGoal;
                     PPtr weatherData, weatherProfile
  Gradient           8 x ColorRGBA, 8 x u16 ctime, 8 x u16 atime, int mode, u8 numColorKeys, u8 numAlphaKeys
Every MonoBehaviour parse must consume exactly the object's byte size, otherwise the tool stops.

Python stdlib only. Writes only the --out folder (refuses game folders other than BepInEx).

usage:
  python tools/extract_bz_weather.py --sn "<SN>" --bz "<BZ>" [--out <dir>] [--z-shift 4160]
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import struct
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from t2w_common import BATCH_FILE_RE, die, find_data_dir, is_inside  # noqa: E402
from unity_assets import (AssetDir, FormatError, PPtr, Reader, SerializedFile, read_gameobject,  # noqa: E402
                          read_monobehaviour_header, read_monoscript)
from extract_bz_atmosphere import AaFolder, script_class  # noqa: E402
import shift_world_entities as swe  # noqa: E402

FORMAT = "t2w-bz-weather/1"
PARAM_NAMES = ("temperature", "windSpeed", "windDir", "cloudCoverage", "fogDensity", "fogHeight",
               "smokinessIntensity", "snowIntensity", "rainIntensity", "hailIntensity", "lightningIntensity",
               "meteorIntensity", "auroraBorealisIntensity")
DANGER = ("None", "Mild", "Dangerous", "Extreme")
CLASS_TRANSFORM, CLASS_BOXCOLLIDER, CLASS_SPHERECOLLIDER = 4, 65, 135


# ---------------------------------------------------------------- primitive readers

def rbool(r: Reader) -> bool:
    v = r.u8()
    r.align()
    return v != 0


def v3(r: Reader) -> list[float]:
    return [r.f32(), r.f32(), r.f32()]


def v4(r: Reader) -> list[float]:
    return [r.f32(), r.f32(), r.f32(), r.f32()]


def gradient(r: Reader) -> dict:
    keys = [v4(r) for _ in range(8)]
    ctime = [r._take("<H") for _ in range(8)]
    atime = [r._take("<H") for _ in range(8)]
    mode = r.i32()
    nc, na = r.u8(), r.u8()
    r.align()
    if not (0 <= nc <= 8 and 0 <= na <= 8):
        raise FormatError(f"gradient with {nc} colour / {na} alpha keys")
    return {"mode": mode,
            "colorKeys": [{"t": round(ctime[i] / 65535, 5), "c": [round(x, 5) for x in keys[i][:3]]} for i in range(nc)],
            "alphaKeys": [{"t": round(atime[i] / 65535, 5), "a": round(keys[i][3], 5)} for i in range(na)]}


def params(r: Reader) -> dict:
    return {k: r.f32() for k in PARAM_NAMES}


def ptr_name(aa, f, ptr: PPtr):
    """Name of a MonoBehaviour/ScriptableObject or named object a PPtr points at (None if null/unresolved)."""
    if ptr.is_null:
        return None
    hit = aa.resolve(f, ptr)
    if hit is None:
        return {"unresolved": [ptr.file_id, ptr.path_id]}
    hf, ho = hit
    if ho.class_id == 114:
        return read_monobehaviour_header(hf, ho)[0]["name"]
    if ho.class_id == 1:
        return read_gameobject(hf, ho)["name"]
    try:
        return hf.reader(ho).string()
    except FormatError:
        return f"class{ho.class_id}"


def done(r: Reader, what: str):
    if r.p != r.end:
        raise FormatError(f"{what}: {r.end - r.p} unread bytes (layout mismatch)")


class ResolverAD:
    """AssetDir wrapper with the AaFolder-like resolve signature."""

    def __init__(self, ad: AssetDir):
        self.ad = ad

    def resolve(self, f, ptr):
        return self.ad.resolve(f, ptr)


# ---------------------------------------------------------------- weather assets

def parse_event_data(aa, f, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    d = {"name": h["name"], "weatherId": r.string()}
    sfx = r.pptr()
    d["parameters"] = params(r)
    d["variance"] = params(r)
    done(r, f"WeatherEventData {h['name']}")
    d["weatherSfx"] = None if sfx.is_null else [sfx.file_id, sfx.path_id]
    return d


def parse_event_set(aa, f, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    lvl = r.i32()
    evs = [r.pptr() for _ in range(r.count(256))]
    done(r, f"WeatherEventDataSet {h['name']}")
    return {"name": h["name"], "dangerLevel": DANGER[lvl] if 0 <= lvl < 4 else lvl,
            "events": [ptr_name(aa, f, p) for p in evs]}


def parse_profile(aa, f, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    tunings = []
    for _ in range(r.count(256)):
        s = r.pptr()
        tunings.append({"set": ptr_name(aa, f, s), "minTime": r.f32(), "maxTime": r.f32(), "relativeChance": r.i32()})
    done(r, f"WeatherProfile {h['name']}")
    return {"name": h["name"], "setTunings": tunings}


def parse_trigger_info(aa, f, r: Reader) -> dict:
    d = {"priority": r.i32(), "crossfade": rbool(r), "storyGoalTrigger": r.string(), "invalidateOnStoryGoal": r.string()}
    d["weatherData"] = ptr_name(aa, f, r.pptr())
    d["weatherProfile"] = ptr_name(aa, f, r.pptr())
    return d


def extract_resources(bz_data: Path) -> dict:
    ad = AssetDir(bz_data)
    res = ad.open("resources.assets")
    if res is None:
        die("BZ resources.assets not readable")
    aa = ResolverAD(ad)
    out = {"events": [], "sets": [], "profiles": []}
    for o in res.of_class(114):
        h, _ = read_monobehaviour_header(res, o)
        s = ad.resolve(res, h["script"])
        if not s:
            continue
        cls = read_monoscript(*s)["class"]
        if cls == "WeatherEventData":
            out["events"].append(parse_event_data(aa, res, o))
        elif cls == "WeatherEventDataSet":
            out["sets"].append(parse_event_set(aa, res, o))
        elif cls == "WeatherProfile":
            out["profiles"].append(parse_profile(aa, res, o))
    for k in out:
        out[k].sort(key=lambda d: d["name"])
    return out


# ---------------------------------------------------------------- scene components

def parse_weather_manager(aa, f, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    d = {"defaultWeatherProfile": ptr_name(aa, f, r.pptr())}
    # weatherTimeline: [Serializable] class whose fields are all private -> nothing serialized
    d["weatherTriggers"] = [parse_trigger_info(aa, f, r) for _ in range(r.count(256))]
    d["allWeatherEventDatas"] = [ptr_name(aa, f, r.pptr()) for _ in range(r.count(256))]
    d["allWeatherProfiles"] = [ptr_name(aa, f, r.pptr()) for _ in range(r.count(256))]
    d["blendDuration"] = r.f32()
    d["weatherFreeBlendDuration"] = r.f32()
    for k in ("snowIntensity", "rainIntensity", "hailIntensity"):
        d[k + "Variable"] = ptr_name(aa, f, r.pptr())
    d["debugWindEnabled"] = rbool(r)
    d["debugAccelWeatherRate"] = r.f32()
    d["debugWeatherSpeed"] = r.f32()
    d["debugWeatherID"] = r.i32()
    r.pptr()  # weatherManagerDebugGUI
    # debugTextEnabled carries UWE's [DoNotSerialize] (a protobuf attribute), so Unity still serializes it. The
    # stale 'WeatherManager' prefab in the scene's sharedAssets predates one field and is 4 bytes shorter.
    if r.end - r.p == 4:
        d["debugTextEnabled"] = rbool(r)
    else:
        d["layoutNote"] = "4 bytes short of the current class layout (stale serialization)"
    done(r, "WeatherManager")
    return d


def parse_vfx_weather_manager_bz(aa, f, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    d = {}
    r.pptr()  # mainCamera
    d["parameters"] = params(r)
    for k in ("precipitationEnabled", "cloudsEnabled", "aerialFogEnabled", "lightningsEnabled", "meteorEnabled", "isInSpace"):
        d[k] = rbool(r)
    r.pptr(); r.pptr()  # aerialFog, windZone
    d["windForceMultiplier"] = r.f32()
    r.pptr()  # hailController
    d["hailMaxRate"] = r.f32()
    r.pptr(); r.pptr(); r.pptr()  # meteorController, screenDropsPrefab, lightningMainPs
    d["lightningBranches"] = len([r.pptr() for _ in range(r.count(64))])
    r.pptr(); r.pptr(); r.pptr()  # glow ps, glow cloud ps, impact
    for k in ("lightningStrikeDamages", "lightningStrikeDamagesRadius", "closeLightningRatio", "closeLightningMaxDistance",
              "lightningMaxDistance", "lightningMinDelay", "lightningMaxDelay"):
        d[k] = r.f32()
    d["raycastLayers"] = r.u32()
    r.pptr()  # glowLight
    for k in ("glowLightRange", "glowLightDuration", "meteorCloseUpMinDelay", "meteorCloseUpMaxDelay", "meteorCloseUpRange",
              "meteorPosCorrection", "maxFogDensity", "minFogDensity", "maxFogHeight", "minFogHeight", "minAmbientLight",
              "maxAmbientLight", "auroraBorealisMultiplier"):
        d[k] = r.f32()
    r.pptr()  # particleFieldsRoot
    d["snowFields"] = [ptr_name(aa, f, r.pptr()) for _ in range(r.count(64))]
    d["rainField"] = ptr_name(aa, f, r.pptr())
    d["smokinessField"] = ptr_name(aa, f, r.pptr())
    r.pptr(); r.pptr()
    d["lightningCloseDistanceThreshold"] = r.f32()
    r.pptr(); r.pptr()
    d["hailOSSoundFrequency"] = r.f32()
    d["hailOSSoundrange"] = r.f32()
    for _ in range(4):
        r.pptr()  # wind, hail, meteor, whiteout sounds
    d["clipCameraDistance"] = r.f32()
    d["clipCameraSize"] = r.f32()
    d["clipTextureSize"] = r.i32()
    d["clipCameraCullingMask"] = r.u32()
    d["debug"] = rbool(r)
    done(r, "VFXWeatherManager (BZ)")
    return d


def parse_aerial_perspective(aa, f, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    d = {"useRadialDistance": rbool(r)}
    for k in ("density", "colorDecay", "scattering", "fogHeightFallof", "horizonOffset", "startDistance"):
        d[k] = r.f32()
    done(r, "AerialPerspective")
    return d


def parse_usky_manager(aa, f, o, bz: bool) -> dict:
    h, r = read_monobehaviour_header(f, o)
    d = {"SkyUpdate": rbool(r), "Timeline": r.f32(), "UseTimeOfDay": rbool(r)}
    for k in ("SunDirection", "sunMaxAngle", "NorthPoleOffset", "Exposure", "RayleighScattering", "MieScattering",
              "SunAnisotropyFactor", "SunSize"):
        d[k] = r.f32()
    d["sunBurstTexture"] = ptr_name(aa, f, r.pptr())
    d["Wavelengths"] = v3(r)
    d["SkyTint"] = v4(r)
    d["m_GroundColor"] = v4(r)
    r.pptr()  # SunLight
    d["skyFogDensity"] = r.f32()
    d["skyFogColor"] = gradient(r)
    d["planetRadius"] = r.f32()
    d["planetTexture"] = ptr_name(aa, f, r.pptr())
    d["planetNormalMap"] = ptr_name(aa, f, r.pptr())
    for k in ("planetZenith", "planetDistance"):
        d[k] = r.f32()
    d["planetRimColor"] = v4(r)
    d["planetAmbientLight"] = v4(r)
    d["planetOrbitSpeed"] = r.f32()
    d["planetLightWrap"] = r.f32()
    d["planetInnerCorona"] = v4(r)
    d["planetOuterCorona"] = v4(r)
    if bz:
        d["enableAurora"] = rbool(r)
        d["auroraColorGradient"] = ptr_name(aa, f, r.pptr())
        d["auroraTexture"] = ptr_name(aa, f, r.pptr())
        d["auroraIntensity"] = r.f32()
        d["auroraAlphaSaturation"] = r.f32()
        d["auroraTextureScale"] = v4(r)
        d["auroraScrollSpeed"] = v4(r)
        d["auroraDeformTexture"] = ptr_name(aa, f, r.pptr())
        d["auroraDeformIntensity"] = r.f32()
        d["enableClouds"] = rbool(r)
    d["cloudsTexture"] = ptr_name(aa, f, r.pptr())
    for k in ("cloudsRotateSpeed", "cloudNightBrightness", "cloudsAttenuation", "cloudsAlphaSaturation", "sunColorMultiplier",
              "skyColorMultiplier", "cloudsScatteringMultiplier", "cloudsScatteringExponent"):
        d[k] = r.f32()
    d["meanSkyColor"] = gradient(r)
    d["secondaryLightDir"] = v3(r)
    d["secondaryLightColor"] = v4(r)
    d["secondaryLightPow"] = r.f32()
    if bz:
        d["spaceCubemap"] = ptr_name(aa, f, r.pptr())
    d["NightSky"] = r.i32()
    d["NightZenithColor"] = gradient(r)
    d["NightHorizonColor"] = v4(r)
    d["StarIntensity"] = r.f32()
    d["MoonInnerCorona"] = v4(r)
    d["MoonOuterCorona"] = v4(r)
    d["MoonSize"] = r.f32()
    d["MoonTexture"] = ptr_name(aa, f, r.pptr())
    d["MoonPositionOffset"] = r.f32()
    r.pptr()  # MoonLight
    d["SkyboxMaterial"] = ptr_name(aa, f, r.pptr())
    d["AutoApplySkybox"] = rbool(r)
    d["LinearSpace"] = rbool(r)
    d["SkyboxHDR"] = rbool(r)
    d["directLightFraction"] = r.f32()
    d["indirectLightFraction"] = r.f32()
    for _ in range(5):
        r.pptr()  # lens flare transform/comp, rocket/sun/planet helpers
    for k in ("spaceTransition", "endSequenceLightIntensity", "endSequenceSunSizeMultiplier", "endSequencePlanetRadius"):
        d[k] = r.f32()
    d["endSequenceLightColor"] = v4(r)
    d["endSequenceSunBurstColor"] = v4(r)
    d["endSequenceDaytimeTransition"] = r.f32()
    if not bz:
        r.pptr()  # _starsMesh ([SerializeField] in SN only)
    done(r, f"uSkyManager ({'BZ' if bz else 'SN'})")
    return d


def parse_usky_light(aa, f, o, bz: bool) -> dict:
    h, r = read_monobehaviour_header(f, o)
    d = {"SunIntensity": r.f32(), "LightColor": gradient(r)}
    if bz:
        d["FoggyLightColor"] = gradient(r)
    d["MoonIntensity"] = r.f32()
    d["Ambient"] = {"SkyColor": gradient(r), "EquatorColor": gradient(r), "GroundColor": gradient(r)}
    d["ambientLight"] = r.f32()
    if bz:
        d["lightningColor"] = v4(r)
    done(r, f"uSkyLight ({'BZ' if bz else 'SN'})")
    return d


def parse_vfx_weather_manager_sn(aa, f, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    d = {k: r.f32() for k in ("cloudScalar", "sunScalar", "horizonFogScalar", "rainScalar", "snowScalar", "hailScalar",
                              "lightningsScalar", "windScalar")}
    d["sunColor"], d["cloudsColor"], d["horizonColor"] = v4(r), v4(r), v4(r)
    for k in ("rainPrefab", "snowPrefab", "hailPrefab", "screenDropsPrefab"):
        d[k] = ptr_name(aa, f, r.pptr())
    d["lightningPrefabs"] = [ptr_name(aa, f, r.pptr()) for _ in range(r.count(64))]
    d["glowSpritePrefab"] = ptr_name(aa, f, r.pptr())
    done(r, "VFXWeatherManager (SN)")
    return d


def parse_weather_manager_sn(aa, f, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    r.pptr(); r.pptr()  # soundScape, vfxWeatherManager
    d = {"windParam": r.string(), "rainParam": r.string()}
    for k in ("timeScalar", "rainScalar", "windScalar", "minRainScalar", "minWindScalar", "minRainPlusWindLightingScalar",
              "_outputRainScalar", "_outputWindScalar", "_outputLightningScalar"):
        d[k] = r.f32()
    done(r, "WeatherManager (SN)")
    return d


def scene_components(aa: AaFolder, bundle: str, wanted: dict) -> dict:
    """Parse every MonoBehaviour of the wanted classes in the bundle's scene file and .sharedAssets."""
    b = aa.bundle(bundle)
    out: dict[str, list] = {}
    for n in b.nodes.values():
        if not n.flags & 4:
            continue
        sf = b.serialized(n.path)
        where = "sharedAssets" if n.path.endswith("sharedAssets") else "scene"
        for o in sf.of_class(114):
            cls = script_class(aa, sf, o)
            fn = wanted.get(cls)
            if fn is None:
                continue
            h, _ = read_monobehaviour_header(sf, o)
            go = aa.resolve(sf, h["gameobject"])
            rec = {"file": where, "pathId": o.path_id, "byteSize": o.size,
                   "gameObject": read_gameobject(*go)["name"] if go else None, "enabled": bool(h["enabled"])}
            rec.update(fn(aa, sf, o))
            out.setdefault(cls, []).append(rec)
    return out


# ---------------------------------------------------------------- trigger volumes

def read_transform(f: SerializedFile, o) -> dict:
    r = f.reader(o)
    r.pptr()
    rot, pos, scl = v4(r), v3(r), v3(r)
    children = [r.pptr() for _ in range(r.count(65536))]
    father = r.pptr()
    done(r, "Transform")
    return {"rot": rot, "pos": pos, "scale": scl, "father": father, "children": len(children)}


def read_box_collider(f: SerializedFile, o) -> dict:
    r = f.reader(o)
    r.pptr(); r.pptr()
    trig, en = r.u8(), r.u8()
    r.align()
    size, center = v3(r), v3(r)
    done(r, "BoxCollider")
    return {"isTrigger": bool(trig), "enabled": bool(en), "size": size, "center": center}


def go_parts(aa, f, go_ptr: PPtr) -> dict:
    """Transform, BoxCollider and WeatherTrigger of one GameObject."""
    hit = aa.resolve(f, go_ptr)
    if hit is None:
        return {}
    gf, go = hit
    g = read_gameobject(gf, go)
    out = {"name": g["name"]}
    for c in g["components"]:
        ch = aa.resolve(gf, c)
        if ch is None:
            continue
        cf, co = ch
        if co.class_id == CLASS_TRANSFORM:
            out["transform"] = read_transform(cf, co)
            out["_tf"] = (cf, co)
        elif co.class_id == CLASS_BOXCOLLIDER:
            out["box"] = read_box_collider(cf, co)
        elif co.class_id == CLASS_SPHERECOLLIDER:
            out["sphere"] = True
        elif co.class_id == 114 and script_class(aa, cf, co) == "WeatherTrigger":
            h, r = read_monobehaviour_header(cf, co)
            out["info"] = parse_trigger_info(aa, cf, r)
            done(r, "WeatherTrigger")
    return out


def quat_mul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return [aw * bx + ax * bw + ay * bz - az * by, aw * by - ax * bz + ay * bw + az * bx,
            aw * bz + ax * by - ay * bx + az * bw, aw * bw - ax * bx - ay * by - az * bz]


def quat_rot(q, v):
    x, y, z, w = q
    u = (x, y, z)
    uv = (u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0])
    uuv = (u[1] * uv[2] - u[2] * uv[1], u[2] * uv[0] - u[0] * uv[2], u[0] * uv[1] - u[1] * uv[0])
    return [v[i] + 2 * (w * uv[i] + uuv[i]) for i in range(3)]


def compose(parent, local):
    """(pos, rot, scale) world of local under parent (non-uniform scale applied per axis, no shear)."""
    pp, pr, ps = parent
    lp_, lr, ls = local
    sp = [lp_[i] * ps[i] for i in range(3)]
    wp = quat_rot(pr, sp)
    return ([pp[i] + wp[i] for i in range(3)], quat_mul(pr, lr), [ps[i] * ls[i] for i in range(3)])


def world_of_scene_transform(aa, f, tf: dict):
    trs = (tf["pos"], tf["rot"], tf["scale"])
    father = tf["father"]
    guard = 0
    while not father.is_null and guard < 64:
        hit = aa.resolve(f, father)
        if hit is None:
            break
        pt = read_transform(*hit)
        trs = compose((pt["pos"], pt["rot"], pt["scale"]), trs)
        father = pt["father"]
        guard += 1
    return trs


def box_record(name, info, trs, box, source) -> dict:
    pos, rot, scl = trs
    return {"name": name, "source": source, "priority": info.get("priority"), "crossfade": info.get("crossfade"),
            "weatherProfile": info.get("weatherProfile"), "weatherData": info.get("weatherData"),
            "storyGoalTrigger": info.get("storyGoalTrigger"), "invalidateOnStoryGoal": info.get("invalidateOnStoryGoal"),
            "position": [round(x, 3) for x in pos], "rotation": [round(x, 6) for x in rot],
            "scale": [round(x, 4) for x in scl], "center": box["center"], "size": box["size"],
            "isTrigger": box["isTrigger"]}


def read_prefabs_db(p: Path) -> dict[str, str]:
    d = p.read_bytes()
    out = {}
    i = 4

    def rs(i):
        n = s = 0
        while True:
            b = d[i]
            i += 1
            n |= (b & 0x7F) << s
            s += 7
            if b < 0x80:
                break
        return d[i:i + n].decode("utf-8"), i + n
    for _ in range(struct.unpack_from("<i", d, 0)[0]):
        k, i = rs(i)
        v, i = rs(i)
        out[k] = v
    return out


def tree_objects(b: bytes, i: int, end: int):
    """Objects of one ProtobufSerializer tree: dicts with id, parent, classId, local TRS."""
    m, _, i = swe.lp(b, i, end)
    count = swe.ints(m).get(1, 0)
    objs = []
    for _ in range(count):
        god, _, i = swe.lp(b, i, end)
        gd = {f: v for f, w, v, _ in swe.fields(god)}
        m, _, i = swe.lp(b, i, end)
        trs = None
        for _ in range(swe.ints(m).get(1, 0)):
            ch, _, i = swe.lp(b, i, end)
            name = next((v for f, w, v, _ in swe.fields(ch) if f == 1 and w == 2), b"")
            body, _, i = swe.lp(b, i, end)
            if name == swe.TRANSFORM:
                vals = {1: [0.0, 0.0, 0.0], 2: [0.0, 0.0, 0.0, 1.0], 3: [1.0, 1.0, 1.0]}
                for f, w, v, _ in swe.fields(body):
                    if f in vals and w == 2:
                        vec = list(vals[f])
                        for vf, vw, vv, _ in swe.fields(v):
                            if vw == 5 and 1 <= vf <= len(vec):
                                vec[vf - 1] = struct.unpack("<f", vv)[0]
                        vals[f] = vec
                trs = (vals[1], vals[2], vals[3])
        objs.append({"id": gd.get(6, b"").decode("ascii", "replace"), "parent": gd.get(8, b"").decode("ascii", "replace"),
                     "classId": gd.get(7, b"").decode("ascii", "replace"), "trs": trs})
    return objs, i


def trees_in(b: bytes, start: int, end: int, header: bool, many: bool):
    i = start
    if header:
        _, _, i = swe.lp(b, i, end)
    while i < end:
        objs, i = tree_objects(b, i, end)
        yield objs
        if not many:
            break


def scan_world_instances(world_dir: Path, class_ids: set[str]) -> list[dict]:
    """World TRS of every placed instance of the given classIds in BZ CellsCache and BatchObjectsCache."""
    found = []

    def handle(objs, src):
        byid = {o["id"]: o for o in objs if o["id"]}
        for o in objs:
            if o["classId"] not in class_ids or o["trs"] is None:
                continue
            trs, p, guard = o["trs"], o["parent"], 0
            while p and p in byid and guard < 64:
                par = byid[p]
                if par["trs"] is not None:
                    trs = compose(par["trs"], trs)
                p, guard = par["parent"], guard + 1
            found.append({"classId": o["classId"], "trs": trs, "file": src})

    cells = world_dir / "CellsCache"
    for p in sorted(cells.glob("*.bin")):
        if not BATCH_FILE_RE.match(p.name):
            continue
        b = p.read_bytes()
        end = len(b)
        h, _, i = swe.lp(b, 0, end)
        for _ in range(swe.ints(h).get(2, 0)):
            ch, _, i = swe.lp(b, i, end)
            lens = [0, 0, 0]
            for f, w, v, _ in swe.fields(ch):
                if f in (3, 4, 5):
                    lens[f - 3] = v
            for kind, ln in zip(("serial", "legacy", "waiter"), lens):
                if ln:
                    for objs in trees_in(b, i, i + ln, header=kind != "waiter", many=kind == "waiter"):
                        handle(objs, p.name)
                i += ln
    objsdir = world_dir / "BatchObjectsCache"
    for p in sorted(objsdir.glob("*.bin")):
        b = p.read_bytes()
        for objs in trees_in(b, 0, len(b), header=True, many=False):
            handle(objs, p.name)
    return found


def extract_triggers(aa: AaFolder, bz_data: Path, icecliffs: str | None) -> tuple[list[dict], dict]:
    vols, notes = [], {}
    # 1) scene triggers (IceCliffs additive scene)
    if icecliffs:
        b = aa.bundle(icecliffs)
        for n in b.nodes.values():
            if not n.flags & 4 or n.path.endswith("sharedAssets"):
                continue
            sf = b.serialized(n.path)
            for o in sf.of_class(114):
                if script_class(aa, sf, o) != "WeatherTrigger":
                    continue
                h, _ = read_monobehaviour_header(sf, o)
                parts = go_parts(aa, sf, h["gameobject"])
                if "box" not in parts or "transform" not in parts:
                    notes.setdefault("sceneTriggersWithoutBox", []).append(parts.get("name"))
                    continue
                trs = world_of_scene_transform(aa, sf, parts["transform"])
                vols.append(box_record(parts["name"], parts.get("info", {}), trs, parts["box"], "scene:IceCliffs"))
    # 2) world-entity triggers (prefabs placed by BZ cell data)
    db = read_prefabs_db(bz_data / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db")
    trig_ids = {k: v for k, v in db.items() if "weathertrigger" in v.lower()}
    proto = {}
    for cid, path in trig_ids.items():
        stem = path.rsplit("/", 1)[-1].lower()
        hits = sorted(aa.folder.glob(stem + "_*.bundle"))
        if len(hits) != 1:
            notes.setdefault("prefabBundleNotFound", []).append(path)
            continue
        bf = aa.bundle(hits[0].name)
        for n in bf.nodes.values():
            if n.path.endswith(".resS"):
                continue
            sf = bf.serialized(n.path)
            for o in sf.of_class(114):
                if script_class(aa, sf, o) == "WeatherTrigger":
                    h, _ = read_monobehaviour_header(sf, o)
                    parts = go_parts(aa, sf, h["gameobject"])
                    parts.pop("_tf", None)
                    proto[cid] = {"path": path, "bundle": hits[0].name, **parts}
    world_dir = bz_data / "StreamingAssets" / "SNUnmanagedData" / "Expansion"
    inst = scan_world_instances(world_dir, set(proto))
    counts = {}
    for it in inst:
        p = proto[it["classId"]]
        if "box" not in p:
            continue
        counts[p["name"]] = counts.get(p["name"], 0) + 1
        vols.append(box_record(p["name"], p.get("info", {}), it["trs"], p["box"], "cells:" + it["file"]))
    notes["triggerPrefabs"] = {cid: {k: v for k, v in p.items() if k != "transform"} | {"prefabRootTransform": p.get("transform")}
                               for cid, p in proto.items()}
    for p in notes["triggerPrefabs"].values():
        t = p.get("prefabRootTransform")
        if t and "father" in t:
            t.pop("father")
    notes["placedInstances"] = counts
    return vols, notes


# ---------------------------------------------------------------- main

def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with open(p, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 22), b""):
            h.update(chunk)
    return h.hexdigest()


def one(lst, what):
    if not lst:
        return None
    if len(lst) > 1:
        print(f"note: {len(lst)} {what} found; using the scene one", file=sys.stderr)
        for x in lst:
            if x["file"] == "scene":
                return x
    return lst[0]


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install root (or its *_Data folder)")
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install root (or its *_Data folder)")
    ap.add_argument("--out", type=Path, default=Path("reports/bz_weather"), help="output folder")
    ap.add_argument("--z-shift", type=float, default=4160.0, help="metres BZ is moved north (world z = BZ z + shift)")
    ap.add_argument("--dry-run", action="store_true", help="parse and print, write nothing")
    a = ap.parse_args()

    t0 = time.time()
    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    out_dir = a.out
    for root in (sn_data.parent, bz_data.parent):
        if is_inside(out_dir, root) and not is_inside(out_dir, root / "BepInEx"):
            die(f"refusing to write inside a game install: {out_dir}")

    res = extract_resources(bz_data)

    bz_aa = AaFolder(bz_data / "StreamingAssets" / "aa" / "StandaloneWindows64")
    sn_aa = AaFolder(sn_data / "StreamingAssets" / "aa" / "StandaloneWindows64")

    def scene_bundle(aa, prefix):
        hits = sorted(p.name for p in aa.folder.glob(prefix + ".unity_*.bundle"))
        return hits[0] if len(hits) == 1 else None

    bz_main, sn_main = scene_bundle(bz_aa, "main"), scene_bundle(sn_aa, "main")
    if not bz_main or not sn_main:
        die("main.unity bundle not found in one of the aa folders")
    bz_scene = scene_components(bz_aa, bz_main, {
        "WeatherManager": parse_weather_manager,
        "VFXWeatherManager": parse_vfx_weather_manager_bz,
        "AerialPerspective": parse_aerial_perspective,
        "uSkyManager": lambda aa, f, o: parse_usky_manager(aa, f, o, True),
        "uSky.uSkyLight": lambda aa, f, o: parse_usky_light(aa, f, o, True),
    })
    sn_scene = scene_components(sn_aa, sn_main, {
        "WeatherManager": parse_weather_manager_sn,
        "VFXWeatherManager": parse_vfx_weather_manager_sn,
        "uSkyManager": lambda aa, f, o: parse_usky_manager(aa, f, o, False),
        "uSky.uSkyLight": lambda aa, f, o: parse_usky_light(aa, f, o, False),
    })
    vols, trig_notes = extract_triggers(bz_aa, bz_data, scene_bundle(bz_aa, "icecliffs"))

    wm_all = bz_scene.get("WeatherManager", [])
    wm = one(wm_all, "BZ WeatherManagers")
    doc = {
        "format": FORMAT,
        "tool": "tools/extract_bz_weather.py",
        "generated": time.strftime("%Y-%m-%dT%H:%M:%S"),
        "zShift": a.z_shift,
        "note": ("BZ coordinates. The plugin adds zShift to z. Trigger volumes: BoxCollider (center, size) in the "
                 "object's local space, world = position + rotation * (scale * local). Higher priority wins; none -> "
                 "weatherManager.defaultWeatherProfile. windSpeed is in mph (WeatherManager converts with 0.44704)."),
        "weatherManager": wm,
        "weatherManagersAll": wm_all,
        "vfxWeatherManager": one(bz_scene.get("VFXWeatherManager", []), "BZ VFXWeatherManagers"),
        "aerialPerspective": one(bz_scene.get("AerialPerspective", []), "AerialPerspectives"),
        "uSkyManager": one(bz_scene.get("uSkyManager", []), "BZ uSkyManagers"),
        "uSkyLight": one(bz_scene.get("uSky.uSkyLight", []), "BZ uSkyLights"),
        "profiles": res["profiles"],
        "sets": res["sets"],
        "events": res["events"],
        "triggerVolumes": vols,
        "triggerNotes": trig_notes,
        "sn": {
            "uSkyManager": one(sn_scene.get("uSkyManager", []), "SN uSkyManagers"),
            "uSkyLight": one(sn_scene.get("uSky.uSkyLight", []), "SN uSkyLights"),
            "vfxWeatherManager": one(sn_scene.get("VFXWeatherManager", []), "SN VFXWeatherManagers"),
            "weatherManager": one(sn_scene.get("WeatherManager", []), "SN WeatherManagers"),
        },
    }

    print(f"BZ: {len(res['events'])} events, {len(res['sets'])} sets, {len(res['profiles'])} profiles; "
          f"WeatherManagers {len(wm_all)} (default profile {wm and wm['defaultWeatherProfile']}, "
          f"blend {wm and wm['blendDuration']} s)")
    for p in res["profiles"]:
        print(f"  {p['name']}: " + ", ".join(f"{t['set']} {t['minTime']:.0f}-{t['maxTime']:.0f}s x{t['relativeChance']}"
                                              for t in p["setTunings"]))
    print(f"trigger volumes: {len(vols)}")
    for v in vols:
        print(f"  {v['name']:<34} prio {v['priority']} profile {v['weatherProfile']} data {v['weatherData']} "
              f"pos ({v['position'][0]:.0f},{v['position'][1]:.0f},{v['position'][2]:.0f}) size "
              f"({v['size'][0] * v['scale'][0]:.0f},{v['size'][1] * v['scale'][1]:.0f},{v['size'][2] * v['scale'][2]:.0f}) [{v['source']}]")
    u_bz, u_sn = doc["uSkyManager"], doc["sn"]["uSkyManager"]
    if u_bz and u_sn:
        for k in ("Exposure", "RayleighScattering", "MieScattering", "SunAnisotropyFactor", "SunSize", "SkyTint",
                  "m_GroundColor", "skyFogDensity", "cloudsAttenuation", "cloudsAlphaSaturation", "sunColorMultiplier",
                  "skyColorMultiplier", "StarIntensity"):
            print(f"  uSky {k:<22} SN {u_sn.get(k)}  BZ {u_bz.get(k)}")
    if a.dry_run:
        print("dry run: nothing written")
        return 0
    out_dir.mkdir(parents=True, exist_ok=True)
    out = out_dir / "bz_weather.json"
    out.write_text(json.dumps(doc, indent=1), encoding="utf-8")
    inputs = []
    for p in (bz_data / "resources.assets", bz_data / "StreamingAssets" / "SNUnmanagedData" / "prefabs.db"):
        inputs.append({"path": str(p), "size": p.stat().st_size, "sha256": sha256_file(p)})
    for aa in (bz_aa, sn_aa):
        for name in sorted(aa.opened):
            p = aa.folder / name
            inputs.append({"path": str(p), "size": p.stat().st_size})
    manifest = {"format": FORMAT + "/manifest", "tool": "tools/extract_bz_weather.py", "generated": doc["generated"],
                "seconds": round(time.time() - t0, 1), "parameters": {"zShift": a.z_shift}, "inputs": inputs,
                "outputs": [{"path": str(out), "size": out.stat().st_size, "sha256": sha256_file(out)}],
                "counts": {"events": len(res["events"]), "sets": len(res["sets"]), "profiles": len(res["profiles"]),
                           "triggerVolumes": len(vols)}}
    (out_dir / "manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    print(f"wrote {out} ({out.stat().st_size} bytes) in {time.time() - t0:.1f}s")
    return 0


if __name__ == "__main__":
    sys.exit(main())
