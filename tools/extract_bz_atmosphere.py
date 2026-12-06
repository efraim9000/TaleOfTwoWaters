#!/usr/bin/env python3
"""Extract per-biome water/atmosphere settings from both games' Main scene (offline, read-only).

Both games keep the per-biome water look and water temperature in the Main scene, on the
``WaterBiomeManager`` MonoBehaviour (GameObject "Waterscape"): ``List<BiomeSettings> biomeSettings``
where ``BiomeSettings = { string name; WaterscapeVolume.Settings settings; GameObject skyPrefab; }``.
The plugin adds BZ's entries to SN's list at runtime, so this tool writes them to JSON.

It also records, from the same scene bundle (scene file + its .sharedAssets), the other biome-keyed
data: ambience emitters (``FMODGameParams.onlyInBiome``, prefix match on the player's biome string),
``ParticlesInBiome.onlyInBiome`` and, in BZ, ``MusicManager.musicBiomePlaylists`` (``biomeId`` prefix,
longest match wins). Sky prefabs are resolved to name, bundle and (BZ) Addressables key.

Read-only on the installs. Python stdlib only. Writes only the --out files.

usage:
  python tools/extract_bz_atmosphere.py --sn "C:/.../Subnautica" --bz "C:/.../SubnauticaZero"
         [--out reports/bz_atmosphere/bz_water_biomes.json] [--sn-out ...] [--manifest ...]

Scene lookup: SN from its stock JSON catalog (``aa/catalog.json`` internal ids), BZ from the decoded
catalog (``reports/bz_catalog/bz_catalog.json``, see tools/decode_bz_catalog.py); when that file is
missing the tool falls back to the ``main.unity_<hash>.bundle`` file in BZ's aa folder and says so.

Serialized layouts (Unity 2019.4, type trees stripped; derived from the decompiled classes, which are
identical in both games for the parts read here):
  MonoBehaviour header: PPtr m_GameObject, u8 m_Enabled (aligned 4), PPtr m_Script, string m_Name
  WaterBiomeManager:    PPtr<Shader> blurShader, unwrapShader, lookupShader, debugShader,
                        atmosphereVolumeShader, resizeShader; PPtr<LargeWorld> world;
                        array<BiomeSettings> biomeSettings; int settingsTextureSize;
                        int settingsTextureUpsampledSize; float regionBounds; bool enableBlur;
                        bool debugBiomeMap; bool continuousRefresh
  BiomeSettings:        string name; Settings settings; PPtr<GameObject> skyPrefab
  Settings (72 bytes):  Vector3 absorption; float scattering; Color scatteringColor; float murkiness;
                        Color emissive; float emissiveScale; float startDistance; float sunlightScale;
                        float ambientScale; float temperature
  FMODGameParams:       PPtr loopingEmitter; bool alwaysActive; string onlyInBiome; int interiorState;
                        bool debug; bool isPlaying; (BZ only:) bool passAlienBaseDistance;
                        Vector3 alienBasePosition; bool passCaveEntranceDistance; bool passMeteorIntensity
  bool = 1 byte padded to 4, string = int32 length + bytes aligned to 4, array = int32 count,
  PPtr = int32 fileId + int64 pathId, Color = 4 floats, Vector3 = 3 floats.
Every parse must consume exactly the object's byte size, otherwise the tool stops with an error.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import struct
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from t2w_common import die, find_data_dir, is_inside  # noqa: E402
from unity_assets import (FormatError, PPtr, Reader, SerializedFile, read_gameobject,  # noqa: E402
                          read_monobehaviour_header, read_monoscript)
from unity_bundle import Bundle, _decompress  # noqa: E402

FORMAT = "t2w-water-biomes/1"
CLASS_NAMES = {1: "GameObject", 4: "Transform", 21: "Material", 28: "Texture2D", 48: "Shader",
               89: "Cubemap", 114: "MonoBehaviour", 115: "MonoScript", 224: "RectTransform"}
SCENE_RE = re.compile(r"(?:^|[\\/])main\.unity_[0-9a-f]{32}\.bundle$", re.I)
BZ_BIOMES_FALLBACK = ("eastarctic deepArctic sparseArctic arcticKelp arctic2 glacialBasin twistyBridges "
                      "twistyBridges_Shallow glacier lilyPads thermalSpires treeSpires rocketArea purpleVents "
                      "hoverZone3 startZone tundraVoid waterVoid arcticSpires worldEdge glacialBay "
                      "glacialBasin_Underwater westArctic").split()


def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with open(p, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 22), b""):
            h.update(chunk)
    return h.hexdigest()


# ---------------------------------------------------------------- bundles


class BundleFiles:
    """Serialized files of one bundle. Stored (uncompressed) bundles are read by seeking to each node;
    compressed ones go through unity_bundle.Bundle."""

    def __init__(self, path: Path):
        self.path = Path(path)
        self.size = self.path.stat().st_size
        hdr = Bundle(self.path, header_only=True)
        self.nodes = {n.path: n for n in hdr.nodes}
        self._full: Bundle | None = None
        self._data_start = None
        if all((f & 0x3F) == 0 for _, _, f in hdr.blocks) and not hdr.flags & 0x200:
            with open(self.path, "rb") as fh:
                d = fh.read(4096)
            q = d.index(b"\0") + 1 + 4
            q = d.index(b"\0", q) + 1
            q = d.index(b"\0", q) + 1
            _total, csize, _usize, flags = struct.unpack_from(">qIII", d, q)
            q = (q + 20 + 15) & ~15
            self._data_start = q if flags & 0x80 else q + csize
        self._sf: dict[str, SerializedFile] = {}

    def node_bytes(self, name: str) -> bytes:
        n = self.nodes[name]
        if self._data_start is not None:
            with open(self.path, "rb") as fh:
                fh.seek(self._data_start + n.offset)
                b = fh.read(n.size)
            if len(b) != n.size:
                raise FormatError(f"{self.path.name}: short read of {name}")
            return b
        if self._full is None:
            self._full = Bundle(self.path)
        return self._full.file(n)

    def serialized(self, name: str) -> SerializedFile:
        if name not in self._sf:
            self._sf[name] = SerializedFile(Path(name), self.node_bytes(name))
        return self._sf[name]


class AaFolder:
    """One game's StreamingAssets/aa/StandaloneWindows64: CAB name -> bundle, PPtr resolution."""

    def __init__(self, folder: Path):
        self.folder = folder
        self._cab: dict[str, str] | None = None
        self._bundles: dict[str, BundleFiles] = {}
        self.opened: set[str] = set()

    def bundle(self, file_name: str) -> BundleFiles:
        if file_name not in self._bundles:
            self._bundles[file_name] = BundleFiles(self.folder / file_name)
            self.opened.add(file_name)
        return self._bundles[file_name]

    def cab_index(self) -> dict[str, str]:
        if self._cab is None:
            cab = {}
            for e in os.scandir(self.folder):
                if not e.name.endswith(".bundle"):
                    continue
                try:
                    with open(e.path, "rb") as fh:
                        d = fh.read(8192)
                    q = d.index(b"\0") + 1 + 4
                    q = d.index(b"\0", q) + 1
                    q = d.index(b"\0", q) + 1
                    _t, csize, usize, flags = struct.unpack_from(">qIII", d, q)
                    q = (q + 20 + 15) & ~15
                    if flags & 0x80 or q + csize > len(d):
                        with open(e.path, "rb") as fh:
                            d = fh.read() if flags & 0x80 else fh.read(q + csize)
                    raw = d[len(d) - csize:] if flags & 0x80 else d[q:q + csize]
                    info = _decompress(raw, flags & 0x3F, usize)
                    p = 16
                    nb, = struct.unpack_from(">i", info, p)
                    p += 4 + 10 * nb
                    nn, = struct.unpack_from(">i", info, p)
                    p += 4
                    for _ in range(nn):
                        p += 20
                        z = info.index(b"\0", p)
                        cab[info[p:z].decode("utf-8", "replace")] = e.name
                        p = z + 1
                except (OSError, ValueError, IndexError, struct.error, FormatError, EOFError):  # unreadable: skip
                    continue
            self._cab = cab
        return self._cab

    def bundle_of(self, f: SerializedFile) -> str | None:
        for name, b in self._bundles.items():
            if f in b._sf.values():
                return name
        return None

    def open_external(self, ext: str) -> SerializedFile | None:
        """ext like 'archive:/CAB-x/CAB-x.sharedAssets'."""
        node = ext.rsplit("/", 1)[-1]
        bname = self.cab_index().get(node)
        if bname is None:
            return None
        try:
            return self.bundle(bname).serialized(node)
        except (FormatError, KeyError, OSError):
            return None

    def resolve(self, owner: SerializedFile, ptr: PPtr):
        if ptr.is_null:
            return None
        if ptr.file_id == 0:
            f = owner
        elif 0 < ptr.file_id <= len(owner.externals):
            f = self.open_external(owner.externals[ptr.file_id - 1])
        else:
            f = None
        if f is None or ptr.path_id not in f.objects:
            return None
        return f, f.objects[ptr.path_id]


def script_class(aa: AaFolder, f: SerializedFile, o) -> str | None:
    try:
        h, _ = read_monobehaviour_header(f, o)
        hit = aa.resolve(f, h["script"])
        if hit is None:
            return None
        ms = read_monoscript(*hit)
        return f"{ms['namespace']}.{ms['class']}" if ms["namespace"] else ms["class"]
    except FormatError:
        return None


def describe(aa: AaFolder, owner: SerializedFile, ptr: PPtr, depth: int = 1) -> dict | None:
    """PPtr -> {fileId, pathId, file, type, name, ...} as far as it resolves."""
    if ptr.is_null:
        return None
    out = {"fileId": ptr.file_id, "pathId": ptr.path_id}
    if ptr.file_id > 0 and ptr.file_id <= len(owner.externals):
        out["file"] = owner.externals[ptr.file_id - 1].rsplit("/", 1)[-1]
    hit = aa.resolve(owner, ptr)
    if hit is None:
        out["resolved"] = False
        return out
    f, o = hit
    out["resolved"] = True
    if f is not owner:
        out["bundle"] = aa.bundle_of(f)
    out["type"] = CLASS_NAMES.get(o.class_id, f"class{o.class_id}")
    try:
        if o.class_id == 1:
            go = read_gameobject(f, o)
            out["name"] = go["name"]
            if depth > 0:
                comps = []
                for c in go["components"]:
                    ch = aa.resolve(f, c)
                    if ch is None:
                        comps.append(None)
                        continue
                    cf, co = ch
                    comps.append(script_class(aa, cf, co) if co.class_id == 114
                                 else CLASS_NAMES.get(co.class_id, f"class{co.class_id}"))
                out["components"] = comps
        elif o.class_id == 114:
            h, _ = read_monobehaviour_header(f, o)
            out["name"] = h["name"]
            out["script"] = script_class(aa, f, o)
            g = aa.resolve(f, h["gameobject"])
            if g is not None:
                out["gameObject"] = read_gameobject(*g)["name"]
        else:
            r = f.reader(o)
            out["name"] = r.string()
    except FormatError as e:
        out["error"] = str(e)
    return out


# ---------------------------------------------------------------- layouts


def read_bool(r: Reader) -> bool:
    v = r.u8()
    r.align()
    return v != 0


def read_vec3(r: Reader) -> list[float]:
    return [r.f32(), r.f32(), r.f32()]


def read_color(r: Reader) -> list[float]:
    return [r.f32(), r.f32(), r.f32(), r.f32()]


def read_settings(r: Reader) -> dict:
    return {
        "absorption": read_vec3(r),
        "scattering": r.f32(),
        "scatteringColor": read_color(r),
        "murkiness": r.f32(),
        "emissive": read_color(r),
        "emissiveScale": r.f32(),
        "startDistance": r.f32(),
        "sunlightScale": r.f32(),
        "ambientScale": r.f32(),
        "temperature": r.f32(),
    }


def parse_water_biome_manager(aa: AaFolder, f: SerializedFile, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    shaders = {}
    for key in ("blurShader", "unwrapShader", "lookupShader", "debugShader", "atmosphereVolumeShader",
                "resizeShader"):
        shaders[key] = describe(aa, f, r.pptr(), depth=0)
    world = describe(aa, f, r.pptr(), depth=0)
    biomes = []
    for i in range(r.count(1024)):
        name = r.string()
        settings = read_settings(r)
        sky = r.pptr()
        biomes.append({"index": i, "name": name, "settings": settings, "skyPrefab": describe(aa, f, sky)})
    tail = {
        "settingsTextureSize": r.i32(),
        "settingsTextureUpsampledSize": r.i32(),
        "regionBounds": r.f32(),
        "enableBlur": read_bool(r),
        "debugBiomeMap": read_bool(r),
        "continuousRefresh": read_bool(r),
    }
    if r.p != r.end:
        raise FormatError(f"WaterBiomeManager: {r.end - r.p} unread bytes (layout mismatch)")
    go = aa.resolve(f, h["gameobject"])
    return {
        "pathId": o.path_id,
        "byteSize": o.size,
        "bytesConsumed": r.p - r.base,
        "gameObject": read_gameobject(*go)["name"] if go else None,
        "enabled": bool(h["enabled"]),
        "shaders": shaders,
        "world": world,
        **tail,
        "biomeSettings": biomes,
    }


def read_fmod_asset(aa: AaFolder, f: SerializedFile, ptr: PPtr) -> dict | None:
    """FMODAsset (ScriptableObject): m_Name, string path, string id."""
    hit = aa.resolve(f, ptr)
    if hit is None:
        return None if ptr.is_null else {"resolved": False, "fileId": ptr.file_id, "pathId": ptr.path_id}
    h, r = read_monobehaviour_header(*hit)
    d = {"name": h["name"], "path": r.string(), "id": r.string()}
    if r.p != r.end:
        raise FormatError(f"FMODAsset {h['name']}: {r.end - r.p} unread bytes")
    return d


def go_name(aa: AaFolder, f: SerializedFile, ptr: PPtr) -> str | None:
    g = aa.resolve(f, ptr)
    return read_gameobject(*g)["name"] if g else None


def parse_fmod_game_params(aa: AaFolder, f: SerializedFile, o, bz: bool) -> dict:
    h, r = read_monobehaviour_header(f, o)
    emitter = r.pptr()
    d = {"alwaysActive": read_bool(r), "onlyInBiome": r.string(), "interiorState": r.i32(),
         "debug": read_bool(r), "isPlaying": read_bool(r)}
    if bz:
        d["passAlienBaseDistance"] = read_bool(r)
        d["alienBasePosition"] = read_vec3(r)
        d["passCaveEntranceDistance"] = read_bool(r)
        d["passMeteorIntensity"] = read_bool(r)
    if r.p != r.end:
        raise FormatError(f"FMODGameParams {o.path_id}: {r.end - r.p} unread bytes")
    d = {"gameObject": go_name(aa, f, h["gameobject"]), **d}
    # FMOD_CustomLoopingEmitter: first script field is `FMODAsset asset` (FMOD_CustomEmitter)
    eh = aa.resolve(f, emitter)
    if eh is not None:
        _, er = read_monobehaviour_header(*eh)
        d["emitterAsset"] = read_fmod_asset(aa, eh[0], er.pptr())
    return d


def parse_particles_in_biome(aa: AaFolder, f: SerializedFile, o) -> dict:
    h, r = read_monobehaviour_header(f, o)
    d = {"gameObject": go_name(aa, f, h["gameobject"]), "onlyInBiome": r.string()}
    ps = r.pptr()
    if r.p != r.end:
        raise FormatError(f"ParticlesInBiome {o.path_id}: {r.end - r.p} unread bytes")
    d["particles"] = describe(aa, f, ps, depth=0)
    if d["particles"] and d["particles"].get("resolved"):
        pf, po = aa.resolve(f, ps)
        d["particles"]["gameObject"] = go_name(aa, pf, pf.reader(po).pptr())
    return d


def parse_music_manager(aa: AaFolder, f: SerializedFile, o) -> dict:
    """BZ MusicManager: bool debugOutput; PPtr musicEmitterPrefab, musicStingerData, snapshotGamePaused;
    PPtr<MusicBiomePlaylist>[] musicBiomePlaylists. Playlist: string biomeId; int playbackOrder;
    float fadeOutDuration, transitionDuration; PPtr<MusicTrackData>[] tracks.
    MusicTrackData: PPtr<FMODAsset> track; bool startLocked."""
    h, r = read_monobehaviour_header(f, o)
    read_bool(r)
    r.pptr(); r.pptr()
    paused = r.pptr()
    ptrs = [r.pptr() for _ in range(r.count(4096))]
    if r.p != r.end:
        raise FormatError(f"MusicManager: {r.end - r.p} unread bytes")
    playlists = []
    for ptr in ptrs:
        hit = aa.resolve(f, ptr)
        if hit is None:
            playlists.append({"resolved": False})
            continue
        pf, po = hit
        ph, pr = read_monobehaviour_header(pf, po)
        pl = {"asset": ph["name"], "biomeId": pr.string(),
              "playbackOrder": {0: "FirstThenRandom", 1: "Random"}.get(pr.i32(), "?"),
              "fadeOutDuration": pr.f32(), "transitionDuration": pr.f32()}
        tptrs = [pr.pptr() for _ in range(pr.count(4096))]
        if pr.p != pr.end:
            raise FormatError(f"MusicBiomePlaylist {ph['name']}: {pr.end - pr.p} unread bytes")
        tracks = []
        for tp in tptrs:
            th = aa.resolve(pf, tp)
            if th is None:
                tracks.append({"resolved": False})
                continue
            thh, tr = read_monobehaviour_header(*th)
            asset = tr.pptr()
            t = {"asset": thh["name"], "startLocked": read_bool(tr)}
            if tr.p != tr.end:
                raise FormatError(f"MusicTrackData {thh['name']}: {tr.end - tr.p} unread bytes")
            t["track"] = read_fmod_asset(aa, th[0], asset)
            tracks.append(t)
        pl["tracks"] = tracks
        playlists.append(pl)
    return {"gameObject": go_name(aa, f, h["gameobject"]), "snapshotGamePaused": read_fmod_asset(aa, f, paused),
            "musicBiomePlaylists": playlists}


# ---------------------------------------------------------------- per game


def find_scene_sn(data_dir: Path) -> tuple[str, dict]:
    cat = data_dir / "StreamingAssets" / "aa" / "catalog.json"
    ids = json.loads(cat.read_text(encoding="utf-8"))["m_InternalIds"]
    hits = sorted({i for i in ids if SCENE_RE.search(i)})
    if len(hits) != 1:
        die(f"SN catalog: expected one main.unity bundle, found {hits}")
    return re.split(r"[\\/]", hits[0])[-1], {"catalog": str(cat), "internalId": hits[0], "source": "catalog.json"}


def find_scene_bz(data_dir: Path, decoded: Path) -> tuple[str, dict]:
    if decoded.is_file():
        locs = json.loads(decoded.read_text(encoding="utf-8"))["locations"]
        hits = sorted({loc["id"] for loc in locs if SCENE_RE.search(loc["id"])})
        if len(hits) != 1:
            die(f"BZ decoded catalog: expected one main.unity bundle, found {hits}")
        return re.split(r"[\\/]", hits[0])[-1], {"catalog": str(decoded), "internalId": hits[0],
                                                 "source": "decoded catalog"}
    folder = data_dir / "StreamingAssets" / "aa" / "StandaloneWindows64"
    hits = sorted(p.name for p in folder.glob("main.unity_*.bundle"))
    if len(hits) != 1:
        die(f"BZ aa folder: expected one main.unity bundle, found {hits}")
    return hits[0], {"catalog": None, "source": "aa folder glob (decoded catalog missing; "
                                                "run tools/decode_bz_catalog.py)"}


def read_biomes_csv(p: Path) -> list[str]:
    if not p.is_file():
        return []
    lines = [ln.strip() for ln in p.read_text(encoding="utf-8-sig").splitlines() if ln.strip()]
    return [ln.split(",")[0] for ln in lines[1:]] if lines and lines[0].lower().startswith("name") else lines


def extract_game(game: str, data_dir: Path, scene_bundle: str) -> tuple[dict, AaFolder, dict]:
    aa = AaFolder(data_dir / "StreamingAssets" / "aa" / "StandaloneWindows64")
    b = aa.bundle(scene_bundle)
    scene_nodes = [n for n in b.nodes.values() if n.flags & 4 and not n.path.endswith("sharedAssets")]
    if len(scene_nodes) != 1:
        die(f"{game}: expected one scene file in {scene_bundle}, found {[n.path for n in scene_nodes]}")
    scene = b.serialized(scene_nodes[0].path)
    wbm, fmod, particles, music, classes = [], [], [], [], {}
    for n in b.nodes.values():            # the scene file and its .sharedAssets (prefabs the scene uses)
        if not n.flags & 4:
            continue
        sf = b.serialized(n.path)
        for o in sf.of_class(114):
            cls = script_class(aa, sf, o)
            if sf is scene:
                classes[cls or "<unresolved>"] = classes.get(cls or "<unresolved>", 0) + 1
            if cls == "WaterBiomeManager" and sf is scene:
                wbm.append(parse_water_biome_manager(aa, sf, o))
            elif cls == "FMODGameParams":
                fmod.append(parse_fmod_game_params(aa, sf, o, bz=(game == "bz")))
            elif cls == "ParticlesInBiome":
                particles.append(parse_particles_in_biome(aa, sf, o))
            elif cls == "MusicManager":
                music.append(parse_music_manager(aa, sf, o))
    if len(wbm) != 1:
        die(f"{game}: expected one WaterBiomeManager in the Main scene, found {len(wbm)}")
    info = {"sceneBundle": scene_bundle, "sceneFile": scene_nodes[0].path,
            "sceneObjects": len(scene.objects), "sceneMonoBehaviours": sum(classes.values()),
            "unresolvedScripts": classes.get("<unresolved>", 0)}
    interesting = ("WaterBiomeManager", "AtmosphereDirector", "uSkyManager", "SkyManager", "MarmoSkies",
                   "WeatherManager", "VFXWeatherManager", "MusicManager", "WaterTemperatureSimulation",
                   "FMODGameParams", "AtmosphereVolume", "WeatherTrigger")
    info["sceneManagers"] = {k: v for k, v in sorted(classes.items()) if k in interesting}
    res = {"waterBiomeManager": wbm[0], "ambienceEmitters": fmod, "particlesInBiome": particles}
    if music:
        res["musicManager"] = music[0]
    return res, aa, info


def summarize(biomes: list[dict]) -> list[str]:
    out = []
    for b in biomes:
        s = b["settings"]
        sky = (b["skyPrefab"] or {}).get("name", "-")
        out.append(f"  {b['index']:3d} {b['name']:<28} abs=({s['absorption'][0]:.2f},{s['absorption'][1]:.2f},"
                   f"{s['absorption'][2]:.2f}) scat={s['scattering']:.3f} murk={s['murkiness']:.2f} "
                   f"T={s['temperature']:.1f} sky={sky}")
    return out


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", required=True, type=Path, help="Subnautica install root (or its *_Data folder)")
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install root (or its *_Data folder)")
    ap.add_argument("--out", type=Path, default=Path("reports/bz_atmosphere/bz_water_biomes.json"))
    ap.add_argument("--sn-out", type=Path, default=None, help="default: sn_water_biomes.json next to --out")
    ap.add_argument("--manifest", type=Path, default=None, help="default: manifest.json next to --out")
    ap.add_argument("--bz-catalog", type=Path, default=Path("reports/bz_catalog/bz_catalog.json"),
                    help="decoded BZ catalog from tools/decode_bz_catalog.py")
    ap.add_argument("--no-hash", action="store_true", help="skip sha256 of the (large) scene bundles")
    ap.add_argument("--deploy", type=Path, default=None,
                    help="also write bz_water_biomes.json into this folder (<plugin>/data/bz_atmosphere)")
    a = ap.parse_args()

    t0 = time.time()
    sn_data, bz_data = find_data_dir(a.sn), find_data_dir(a.bz)
    sn_out = a.sn_out or a.out.with_name("sn_water_biomes.json")
    manifest_out = a.manifest or a.out.with_name("manifest.json")
    for p in (a.out, sn_out, manifest_out) + ((a.deploy / "bz_water_biomes.json",) if a.deploy else ()):
        for root in (sn_data.parent, bz_data.parent):
            if is_inside(p, root) and not is_inside(p, root / "BepInEx"):
                die(f"refusing to write inside a game install: {p}")

    sn_scene, sn_loc = find_scene_sn(sn_data)
    bz_scene, bz_loc = find_scene_bz(bz_data, a.bz_catalog)

    sn_res, sn_aa, sn_info = extract_game("sn", sn_data, sn_scene)
    bz_res, bz_aa, bz_info = extract_game("bz", bz_data, bz_scene)

    sn_csv_p = sn_data / "StreamingAssets" / "SNUnmanagedData" / "Build18" / "biomes.csv"
    bz_csv_p = bz_data / "StreamingAssets" / "SNUnmanagedData" / "Expansion" / "biomes.csv"
    sn_csv, bz_csv = read_biomes_csv(sn_csv_p), read_biomes_csv(bz_csv_p) or BZ_BIOMES_FALLBACK

    def coverage(entries: list[dict], csv_names: list[str]) -> dict:
        have = {b["name"].lower() for b in entries}
        return {"biomesCsv": csv_names,
                "csvNamesWithEntry": [n for n in csv_names if n.lower() in have],
                "csvNamesWithoutEntry": [n for n in csv_names if n.lower() not in have],
                "entriesNotInCsv": [b["name"] for b in entries if b["name"].lower() not in
                                    {n.lower() for n in csv_names}]}

    bz_entries = bz_res["waterBiomeManager"]["biomeSettings"]
    if bz_loc.get("catalog"):            # addressable keys of BZ's sky prefabs (for loading them from SN)
        by_base: dict[str, list[str]] = {}
        for k in json.loads(Path(bz_loc["catalog"]).read_text(encoding="utf-8"))["keys"]:
            if isinstance(k, str) and k.startswith("Assets/") and k.lower().endswith(".prefab"):
                by_base.setdefault(k.rsplit("/", 1)[-1][:-7].lower(), []).append(k)
        for b in bz_entries:
            sky = b["skyPrefab"]
            if sky and sky.get("name"):
                sky["addressKeys"] = by_base.get(sky["name"].lower(), [])
    sn_entries = sn_res["waterBiomeManager"]["biomeSettings"]
    sn_names = {b["name"].lower() for b in sn_entries}
    names_bz = [b["name"] for b in bz_entries]
    low = [n.lower() for n in names_bz]
    dup = sorted({n for n in names_bz if low.count(n.lower()) > 1})

    note = ("Lookup in game: WaterBiomeManager.Start builds biomeLookup (name -> list index, OrdinalIgnoreCase, "
            "first wins) and biomeSkies (parallel list, MarmoSkies.main.GetSky(skyPrefab)). The biome string "
            "comes from AtmosphereVolume.overrideBiome when inside one, else LargeWorld.GetBiome (biome map / "
            "biomes.csv names). No entry -> defaultSettings (WaterscapeVolume.Settings defaults). "
            "Index+1 is stored in a byte, so at most 254 entries.")
    bz_doc = {"format": FORMAT, "game": "bz", "tool": "tools/extract_bz_atmosphere.py", "note": note,
              "source": {**bz_loc, **bz_info},
              "coverage": coverage(bz_entries, bz_csv),
              "nameClashWithSn": [n for n in names_bz if n.lower() in sn_names],
              "duplicateNames": dup,
              **bz_res}
    sn_doc = {"format": FORMAT, "game": "sn", "tool": "tools/extract_bz_atmosphere.py", "note": note,
              "source": {**sn_loc, **sn_info},
              "coverage": coverage(sn_entries, sn_csv),
              **sn_res}

    targets = [(a.out, bz_doc), (sn_out, sn_doc)] + ([(a.deploy / "bz_water_biomes.json", bz_doc)] if a.deploy else [])
    for p, doc in targets:
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(json.dumps(doc, indent=1, ensure_ascii=False), encoding="utf-8")

    def finfo(p: Path, big: bool = False) -> dict:
        d = {"path": str(p), "size": p.stat().st_size}
        if not (big and a.no_hash):
            d["sha256"] = sha256_file(p)
        return d

    inputs = [finfo(sn_data / "StreamingAssets" / "aa" / "catalog.json")]
    if bz_loc.get("catalog"):
        inputs.append(finfo(Path(bz_loc["catalog"])))
    for p in (sn_csv_p, bz_csv_p):
        if p.is_file():
            inputs.append(finfo(p))
    for aa in (sn_aa, bz_aa):
        for name in sorted(aa.opened):
            inputs.append(finfo(aa.folder / name, big=True))
    outputs = [{"path": str(p), "size": p.stat().st_size, "sha256": sha256_file(p)} for p in (a.out, sn_out)]
    manifest = {"format": FORMAT + "/manifest", "tool": "tools/extract_bz_atmosphere.py",
                "generated": time.strftime("%Y-%m-%dT%H:%M:%S"), "seconds": round(time.time() - t0, 1),
                "inputs": inputs, "outputs": outputs,
                "counts": {"bz_biomeSettings": len(bz_entries), "sn_biomeSettings": len(sn_entries),
                           "bz_ambienceEmitters": len(bz_res["ambienceEmitters"]),
                           "sn_ambienceEmitters": len(sn_res["ambienceEmitters"]),
                           "bz_particlesInBiome": len(bz_res["particlesInBiome"]),
                           "sn_particlesInBiome": len(sn_res["particlesInBiome"]),
                           "bz_musicPlaylists": len(bz_res.get("musicManager", {}).get("musicBiomePlaylists", [])),
                           "bz_csv_without_entry": len(bz_doc["coverage"]["csvNamesWithoutEntry"]),
                           "sn_csv_without_entry": len(sn_doc["coverage"]["csvNamesWithoutEntry"]),
                           "bz_names_clashing_with_sn": len(bz_doc["nameClashWithSn"])}}
    manifest_out.write_text(json.dumps(manifest, indent=1), encoding="utf-8")

    for game, doc in (("BZ", bz_doc), ("SN", sn_doc)):
        w = doc["waterBiomeManager"]
        print(f"{game}: {doc['source']['sceneBundle']} WaterBiomeManager pathId {w['pathId']} "
              f"{w['byteSize']} bytes (consumed {w['bytesConsumed']}), {len(w['biomeSettings'])} biomes")
        print("\n".join(summarize(w["biomeSettings"])))
        print(f"  biomes.csv names without entry: {doc['coverage']['csvNamesWithoutEntry']}")
    print(f"BZ names also in SN list: {bz_doc['nameClashWithSn']}")
    print(f"wrote {a.out}, {sn_out}, {manifest_out} in {time.time() - t0:.1f}s")
    return 0


if __name__ == "__main__":
    sys.exit(main())
