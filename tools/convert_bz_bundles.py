#!/usr/bin/env python3
"""Convert Below Zero Addressables bundles that Subnautica refuses into bundles Subnautica can load.

Why: both games' bundles are built without type trees. Each MonoBehaviour type entry carries an old type hash of the
script's serialized layout, and Unity refuses the whole bundle ("references scripts that are not compatible with the
currently loaded ones") when any hash differs from the running game's class.

Per bundle (BZ aa/StandaloneWindows64/<name>.bundle):
  * MonoBehaviours of classes that exist in SN with another layout: parsed with BZ's layout, re-written with SN's
    layout (fields matched by name and [FormerlySerializedAs]; fields BZ lacks get the SN constructor constant or
    zero); the type entry gets SN's hash (from the script_hashes report, i.e. from SN's own files)
  * MonoBehaviours of classes that do not exist in SN: removed, with their GameObject m_Component entry, their type
    entry, their MonoScript (when unused) and their AssetBundle preload-table entries; PPtrs to removed objects in
    re-written MonoBehaviour data become null
  * written UNCOMPRESSED to <out>/bundles/<same name>, CAB names unchanged, then re-read and validated: every
    re-written object must parse with SN's layout to its exact size
  * <out>/converted.json lists converted bundles with per-bundle stats

Inputs (git-ignored scratch, see --help of each):
  reports/layouts/{sn,bz}.json         tools/LayoutDump (dotnet run --project tools/LayoutDump -- <Managed> <json>)
  reports/scripts_bz_to_sn/script_hashes.json   tools/script_hashes.py --direction bz-to-sn
  reports/bz_catalog/bz_catalog.json.gz         tools/decode_bz_catalog.py (dependencies of --bundle selections)

Modes:
  --oracle N        parse every MonoBehaviour in N sampled bundles of each game with that game's layout; report pass
                    rates per class (a pass = the parse consumes the object's bytes exactly). Writes
                    reports/bz_convert/oracle.json.
  --bundle NAME     convert this bundle and its refused/missing dependencies (repeatable)
  --creatures       the two first targets (arcticpeeper, brinewing) and their dependencies
  --all             every refused or missing bundle that SN must load from BZ (group load_from_source)

Writes only under --out (default <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_aa) and reports/bz_convert/.
Never writes into either game's files.
"""
from __future__ import annotations

import argparse
import gzip
import json
import os
import random
import struct
import sys
import time
import traceback
from collections import Counter, defaultdict
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from t2w_common import is_inside  # noqa: E402
from unity_bundle import Bundle, SFileRW, read_serialized_nodes, write_unityfs  # noqa: E402
from unity_layouts import Converter, LayoutError, Layouts, Ref, declared_type_changes, remap_refs, typed_refs  # noqa: E402

DEFAULT_SN = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Subnautica")
DEFAULT_BZ = Path(r"C:\Program Files (x86)\Steam\steamapps\common\SubnauticaZero")
CREATURES = ["arcticpeeper.prefab_bd8c88008a03ac401154048ba0a4aaba.bundle",
             "brinewing.prefab_dc268302bcb83d90811509e06ea01621.bundle"]
C_GAMEOBJECT, C_MONOBEHAVIOUR, C_MONOSCRIPT, C_ASSETBUNDLE = 1, 114, 115, 142


def aa_dir(game: Path, data_name: str) -> Path:
    return game / data_name / "StreamingAssets" / "aa" / "StandaloneWindows64"


# ---------------------------------------------------------------------- small readers for built-in classes

class R:
    def __init__(self, d: bytes):
        self.d, self.p = d, 0

    def i32(self):
        v, = struct.unpack_from("<i", self.d, self.p); self.p += 4; return v

    def u32(self):
        v, = struct.unpack_from("<I", self.d, self.p); self.p += 4; return v

    def u16(self):
        v, = struct.unpack_from("<H", self.d, self.p); self.p += 2; return v

    def u8(self):
        v = self.d[self.p]; self.p += 1; return v

    def align(self):
        self.p = (self.p + 3) & ~3

    def string(self):
        n = self.i32()
        if n < 0 or self.p + n > len(self.d):
            raise LayoutError(f"bad string length {n}")
        s = self.d[self.p:self.p + n].decode("utf-8", "surrogateescape"); self.p += n; self.align(); return s

    def raw(self, n):
        b = self.d[self.p:self.p + n]; self.p += n; return b

    def pptr(self):
        fid, pid = struct.unpack_from("<iq", self.d, self.p); self.p += 12; return Ref(fid, pid)


def wstr(s: str) -> bytes:
    b = s.encode("utf-8", "surrogateescape")
    return struct.pack("<i", len(b)) + b + b"\0" * (-len(b) % 4)


def wpptr(r: Ref) -> bytes:
    return struct.pack("<iq", r.fid, r.pid)


def read_monoscript(d: bytes) -> dict:
    r = R(d)
    out = {"name": r.string(), "order": r.i32(), "props_hash": r.raw(16).hex()}
    out["class"], out["ns"], out["asm"] = r.string(), r.string(), r.string()
    if r.p != len(d):
        raise LayoutError("MonoScript size mismatch")
    return out


def read_gameobject(d: bytes) -> dict:
    """Unity 2019.4 GameObject: m_Component (vector of ComponentPair = PPtr<Component>), m_Layer u32, m_Name,
    m_Tag u16, m_IsActive u8. No padding after m_IsActive (object sizes end there, e.g. 107 bytes)."""
    r = R(d)
    comps = [r.pptr() for _ in range(r.i32())]
    layer = r.u32()
    name = r.string()
    tag = r.u16()
    active = r.u8()
    if r.p != len(d):
        raise LayoutError(f"GameObject size mismatch {r.p} != {len(d)}")
    return {"components": comps, "layer": layer, "name": name, "tag": tag, "active": active}


def write_gameobject(g: dict) -> bytes:
    b = bytearray(struct.pack("<i", len(g["components"])))
    for c in g["components"]:
        b += wpptr(c)
    b += struct.pack("<I", g["layer"]) + wstr(g["name"]) + struct.pack("<HB", g["tag"], g["active"])
    return bytes(b)


def read_assetbundle(d: bytes) -> dict:
    """Unity 2019.4 AssetBundle object."""
    r = R(d)
    ab = {"name": r.string()}
    ab["preload"] = [r.pptr() for _ in range(r.i32())]

    def info():
        return [r.i32(), r.i32(), r.pptr()]
    ab["container"] = [(r.string(), info()) for _ in range(r.i32())]
    ab["main"] = info()
    ab["compat"] = r.u32()
    ab["bundle_name"] = r.string()
    ab["deps"] = [r.string() for _ in range(r.i32())]
    ab["streamed_scene"] = r.u8(); r.align()
    ab["explicit_layout"] = r.i32()
    ab["path_flags"] = r.i32()
    ab["scene_hashes"] = [(r.string(), r.string()) for _ in range(r.i32())]
    if r.p != len(d):
        raise LayoutError(f"AssetBundle size mismatch {r.p} != {len(d)}")
    return ab


def write_assetbundle(ab: dict) -> bytes:
    b = bytearray(wstr(ab["name"]))
    b += struct.pack("<i", len(ab["preload"]))
    for p in ab["preload"]:
        b += wpptr(p)

    def info(i):
        return struct.pack("<ii", i[0], i[1]) + wpptr(i[2])
    b += struct.pack("<i", len(ab["container"]))
    for k, i in ab["container"]:
        b += wstr(k) + info(i)
    b += info(ab["main"]) + struct.pack("<I", ab["compat"]) + wstr(ab["bundle_name"])
    b += struct.pack("<i", len(ab["deps"]))
    for s in ab["deps"]:
        b += wstr(s)
    b += struct.pack("<B", ab["streamed_scene"]); b += b"\0" * (-len(b) % 4)
    b += struct.pack("<ii", ab["explicit_layout"], ab["path_flags"])
    b += struct.pack("<i", len(ab["scene_hashes"]))
    for k, v in ab["scene_hashes"]:
        b += wstr(k) + wstr(v)
    return bytes(b)


def cab_of_external(path: str) -> str:
    return path.replace("\\", "/").rsplit("/", 1)[-1].lower()


def node_key(name: str) -> str:
    return name.replace("\\", "/").rsplit("/", 1)[-1].lower()


def local_monoscripts(s: SFileRW) -> dict[int, str]:
    ms = {}
    for o in s.objects:
        if s.types[o.type_index].class_id == C_MONOSCRIPT:
            try:
                m = read_monoscript(o.data)
            except (LayoutError, struct.error, UnicodeError):
                continue
            asm = m["asm"] if m["asm"].lower().endswith(".dll") else m["asm"] + ".dll"
            ms[o.path_id] = asm + "|" + (m["ns"] + "." if m["ns"] else "") + m["class"]
    return ms


def script_map(s: SFileRW, index: dict | None = None) -> dict[int, str]:
    """type index -> 'Asm.dll|Ns.Class' for MonoBehaviour type entries. MonoScripts may sit in this file or in
    another bundle's file (index: node key -> {path id: class key}, from build_index)."""
    ms = local_monoscripts(s)
    out = {}
    for i, t in enumerate(s.types):
        if t.class_id == C_MONOBEHAVIOUR and t.script_index >= 0:
            fi, pid = s.script_types[t.script_index]
            if fi == 0:
                out[i] = ms.get(pid, f"?|0:{pid}")
            else:
                ext = node_key(s.externals[fi - 1].path)
                k = (index or {}).get(ext, {}).get(str(pid))
                out[i] = k or f"?|{ext}:{pid}"
    return out


def _index_bundle(path):
    try:
        nodes, refs = {}, []
        for name, d in read_serialized_nodes(Path(path)):
            s = SFileRW(d, name)
            me = node_key(name)
            nodes[me] = {str(k): v for k, v in local_monoscripts(s).items()}
            for t in s.types:
                if t.class_id == C_MONOBEHAVIOUR and t.script_index >= 0:
                    fi, pid = s.script_types[t.script_index]
                    host = me if fi == 0 else node_key(s.externals[fi - 1].path)
                    refs.append((host, str(pid), t.script_id.hex(), t.old_hash.hex()))
        return Path(path).name, nodes, refs, None
    except Exception as ex:
        return Path(path).name, {}, [], f"{type(ex).__name__}: {ex}"


INDEX_VERSION = 2


def build_index(game: str, folder: Path, jobs=None) -> dict:
    """{'bundles': {bundle: [node keys]}, 'monoscripts': {node key: {path id: class key}},
    'script_ids': {class key: script id hex}, 'hashes': {class key: [old type hashes]}}, cached in
    reports/bz_convert/index_<game>.json (rebuilt when the bundle count changes)."""
    cache = Path("reports/bz_convert") / f"index_{game}.json"
    files = sorted(folder.glob("*.bundle"))
    if cache.is_file():
        idx = json.loads(cache.read_text(encoding="utf-8"))
        if idx.get("count") == len(files) and idx.get("version") == INDEX_VERSION:
            return idx
    print(f"indexing {len(files)} {game} bundles (MonoScripts, node names) ...", file=sys.stderr)
    idx = {"version": INDEX_VERSION, "count": len(files), "bundles": {}, "monoscripts": {}, "script_ids": {},
           "hashes": {}, "errors": {}}
    allrefs = []
    t0 = time.time()
    with ProcessPoolExecutor(jobs) as ex:
        for n, (name, nodes, refs, err) in enumerate(ex.map(_index_bundle, [str(f) for f in files], chunksize=16)):
            if err:
                idx["errors"][name] = err
            idx["bundles"][name] = sorted(nodes)
            allrefs += refs
            for k, v in nodes.items():
                if v:
                    idx["monoscripts"][k] = v
            if n % 2000 == 0:
                print(f"  {n}/{len(files)} {time.time() - t0:.0f}s", file=sys.stderr)
    hashes = defaultdict(set)
    for host, pid, sid, h in allrefs:
        k = idx["monoscripts"].get(host, {}).get(pid)
        if k:
            idx["script_ids"].setdefault(k, sid)
            hashes[k].add(h)
    idx["hashes"] = {k: sorted(v) for k, v in sorted(hashes.items())}
    cache.parent.mkdir(parents=True, exist_ok=True)
    cache.write_text(json.dumps(idx), encoding="utf-8")
    return idx


# ---------------------------------------------------------------------- oracle

_LAY: dict[str, Layouts] = {}


def _layouts(path: str) -> Layouts:
    if path not in _LAY:
        _LAY[path] = Layouts(Path(path))
    return _LAY[path]


_IDX: dict[str, dict] = {}


def _index_for(game: str) -> dict:
    if game not in _IDX:
        _IDX[game] = json.loads((Path("reports/bz_convert") / f"index_{game}.json").read_text(encoding="utf-8"))["monoscripts"]
    return _IDX[game]


def _oracle_bundle(args):
    game, path, layout_path = args
    lay = _layouts(layout_path)
    index = _index_for(game)
    res = defaultdict(lambda: [0, 0, None])     # class -> [pass, fail, first error]
    hashes = {}
    try:
        for name, d in read_serialized_nodes(Path(path)):
            s = SFileRW(d, name)
            smap = script_map(s, index)
            for i, k in smap.items():
                hashes[k] = s.types[i].old_hash.hex()
            for o in s.objects:
                k = smap.get(o.type_index)
                if k is None:
                    continue
                e = res[k]
                if not lay.has_class(k):
                    e[1] += 1
                    e[2] = e[2] or "class not in layouts"
                    continue
                try:
                    hdr, val = lay.parse(o.data, k)
                    if lay.write(hdr, val, k) != o.data:
                        raise LayoutError("re-write differs from original bytes")
                    e[0] += 1
                except (LayoutError, struct.error, KeyError, UnicodeError) as ex:
                    e[1] += 1
                    e[2] = e[2] or f"{Path(path).name}: {ex}"
    except Exception as ex:
        return game, path, {}, {}, f"{type(ex).__name__}: {ex}"
    return game, path, {k: list(v) for k, v in res.items()}, hashes, None


def _oracle_datafile(args):
    path, layout_path, ms_index = args
    lay = _layouts(layout_path)
    res = defaultdict(lambda: [0, 0, None])
    try:
        d = Path(path).read_bytes()
        s = SFileRW(d, Path(path).name)
        smap = script_map(s, ms_index)
        for o in s.objects:
            k = smap.get(o.type_index)
            if k is None or not lay.has_class(k):
                continue
            e = res[k]
            try:
                hdr, val = lay.parse(o.data, k)
                if lay.write(hdr, val, k) != o.data:
                    raise LayoutError("re-write differs")
                e[0] += 1
            except (LayoutError, struct.error, KeyError, UnicodeError) as ex:
                e[1] += 1
                e[2] = e[2] or f"{Path(path).name}: {ex}"
    except Exception as ex:
        return path, {}, f"{type(ex).__name__}: {ex}"
    return path, {k: list(v) for k, v in res.items()}, None


def oracle_sn_data(a):
    """SN's own serialized files outside Addressables (MonoScripts live in globalgamemanagers.assets)."""
    data = a.sn / "Subnautica_Data"
    files = [f for f in sorted(data.iterdir()) if f.is_file() and f.name.lower().startswith(
        ("globalgamemanagers", "level", "sharedassets", "resources.assets")) and not f.name.lower().endswith((".ress", ".resource"))]
    ms = {}
    for f in files:
        try:
            s = SFileRW(f.read_bytes(), f.name)
        except Exception:
            continue
        loc = {str(k): v for k, v in local_monoscripts(s).items()}
        if loc:
            ms[node_key(f.name)] = loc
    agg = defaultdict(lambda: [0, 0, None]); errors = []
    with ProcessPoolExecutor(a.jobs) as ex:
        for path, res, err in ex.map(_oracle_datafile, [(str(f), str(a.sn_layouts), ms) for f in files]):
            if err:
                errors.append((Path(path).name, err)); continue
            for k, (p_, f_, e) in res.items():
                g = agg[k]; g[0] += p_; g[1] += f_; g[2] = g[2] or e
    return {k: {"pass": v[0], "fail": v[1], "first_error": v[2]} for k, v in sorted(agg.items())}, errors


def run_oracle(a, report):
    out = {}
    jobs = []
    rnd = random.Random(a.seed)
    build_index("sn", aa_dir(a.sn, "Subnautica_Data"), a.jobs)
    build_index("bz", aa_dir(a.bz, "SubnauticaZero_Data"), a.jobs)
    for game, gdir, data, lp in (("sn", a.sn, "Subnautica_Data", a.sn_layouts), ("bz", a.bz, "SubnauticaZero_Data", a.bz_layouts)):
        files = sorted(aa_dir(gdir, data).glob("*.bundle"))
        files = [f for f in files if f.stat().st_size < 64 << 20]
        pick = rnd.sample(files, min(a.oracle, len(files)))
        if game == "bz":   # always include the conversion candidates' classes: add refused bundles
            refused = [aa_dir(gdir, data) / n for n, v in report["bundles"].items()
                       if v["verdict"] in ("refused", "missing") and v["group"] == "load_from_source"]
            pick += rnd.sample(refused, min(a.oracle, len(refused)))
            pick += [aa_dir(gdir, data) / n for n in CREATURES]
        if game == "sn":   # and SN bundles that hold the SN side of 'different' classes
            pick += rnd.sample(files, min(a.oracle, len(files)))
        jobs += [(game, str(f), str(lp)) for f in sorted(set(pick))]
    agg = {"sn": defaultdict(lambda: [0, 0, None]), "bz": defaultdict(lambda: [0, 0, None])}
    errors = []
    t0 = time.time()
    with ProcessPoolExecutor(a.jobs) as ex:
        for n, (game, path, res, _h, err) in enumerate(ex.map(_oracle_bundle, jobs, chunksize=4)):
            if err:
                errors.append((path, err)); continue
            for k, (p, f, e) in res.items():
                g = agg[game][k]
                g[0] += p; g[1] += f
                g[2] = g[2] or e
            if n % 200 == 0:
                print(f"  oracle {n}/{len(jobs)} {time.time() - t0:.0f}s", file=sys.stderr)
    summary = {}
    for game in ("sn", "bz"):
        cls = agg[game]
        objs_p = sum(v[0] for v in cls.values()); objs_f = sum(v[1] for v in cls.values())
        full = sum(1 for v in cls.values() if v[1] == 0)
        summary[game] = {"bundles": sum(1 for j in jobs if j[0] == game), "classes": len(cls), "classes_all_pass": full,
                         "objects_pass": objs_p, "objects_fail": objs_f,
                         "object_pass_rate": round(objs_p / max(1, objs_p + objs_f), 5)}
        out[game] = {k: {"pass": v[0], "fail": v[1], "first_error": v[2]} for k, v in sorted(cls.items())}
    sn_data, data_err = oracle_sn_data(a)
    out["sn_data_files"] = sn_data
    summary["sn_data_files"] = {"classes": len(sn_data), "classes_all_pass": sum(1 for v in sn_data.values() if not v["fail"]),
                                "objects_pass": sum(v["pass"] for v in sn_data.values()),
                                "objects_fail": sum(v["fail"] for v in sn_data.values())}
    errors += data_err
    rep = Path("reports/bz_convert"); rep.mkdir(parents=True, exist_ok=True)
    (rep / "oracle.json").write_text(json.dumps({"summary": summary, "errors": errors, "classes": out}, indent=1),
                                     encoding="utf-8")
    print(json.dumps(summary, indent=1))
    for game in ("sn", "bz", "sn_data_files"):
        bad = [(k, v) for k, v in out[game].items() if v["fail"]]
        print(f"{game}: {len(bad)} classes with failures")
        for k, v in sorted(bad, key=lambda x: -x[1]["fail"])[:40]:
            print(f"   {v['fail']:5} fail {v['pass']:5} pass  {k}  {v['first_error']}")
    if errors:
        print(f"{len(errors)} bundle errors, first: {errors[:3]}")


# ---------------------------------------------------------------------- conversion

def layout_signature(lay: Layouts, key: str, depth: int = 1, seen=None):
    """Structural signature of a layout: field names, kinds, PPtr/custom type names. Two classes with the same
    signature get the same old type hash (checked against the report's same/different status by --check-layouts)."""
    out = []
    for f in lay.fields(key):
        out.append((f.name, _node_sig(lay, f.node, depth)))
    return tuple(out)


def _node_sig(lay, node, depth):
    k = node[0]
    if k == "cls":
        if node[1].startswith("builtin:"):
            return node[1]
        if depth > 7:
            return ("cls", node[1].split("|")[-1])
        return ("cls", node[1].split("|")[-1], layout_signature(lay, node[1], depth + 1))
    if k == "arr":
        return ("arr", _node_sig(lay, node[1], depth))
    if k == "enum":
        return ("enum", node[2])
    if k == "pptr":
        return node[:2]
    return node


class Plan:
    """Shared, read-only data for the workers.

    Class actions (BZ class key -> what happens to its MonoBehaviours):
      keep     same layout in SN (same hash, or same structure for classes SN never serialized)
      convert  in SN with another layout: re-written with SN's layout, SN hash
      subst    not in SN, but a concrete ancestor is (e.g. ArcticPeeper -> Creature): re-written as that ancestor
               (fields matched by name), MonoScript re-pointed at it. Only when the MonoScript is in the same file;
               otherwise strip
      strip    not in SN: removed
      unknown  in SN, layout differs, SN hash unknown (SN never serialized it): stripped unless --keep-unknown
    """

    def __init__(self, a, report):
        self.sn_lay = Layouts(a.sn_layouts)
        self.bz_lay = Layouts(a.bz_layouts)
        self.report = report
        self.sn_hashes = report["sn_hashes"]
        idx_bz = json.loads((Path("reports/bz_convert") / "index_bz.json").read_text(encoding="utf-8"))
        idx_sn = json.loads((Path("reports/bz_convert") / "index_sn.json").read_text(encoding="utf-8"))
        self.index = idx_bz["monoscripts"]
        self.script_ids = dict(idx_bz["script_ids"]); self.script_ids.update(idx_sn["script_ids"])
        self.sn_known = {k: set(v) for k, v in idx_sn["hashes"].items()}
        for k, v in self.sn_hashes.items():
            self.sn_known.setdefault(k, set()).update(v)
        self.strip_unknown = not a.keep_unknown
        self.substitute = not a.no_substitute
        self.removed: set[tuple[str, int]] = set()
        self._status: dict[str, str] = {}
        self._subst: dict[str, str | None] = {}

    def sn_hash(self, key):
        h = self.sn_hashes.get(key) or sorted(self.sn_known.get(key, ()))
        return bytes.fromhex(h[0]) if h else None

    def subst_target(self, key):
        if key not in self._subst:
            tgt = None
            b = (self.bz_lay.raw_classes.get(key) or {}).get("base")
            while b:
                sc = self.sn_lay.raw_classes.get(b)
                if sc and not sc["abstract"] and self.sn_hash(b) and b in self.script_ids:
                    tgt = b
                    break
                b = (self.bz_lay.raw_classes.get(b) or {}).get("base")
            self._subst[key] = tgt
        return self._subst[key]

    def status(self, key: str) -> str:
        st = self._status.get(key)
        if st is not None:
            return st
        c = self.report["classes"].get(key)
        rs = c["status"] if c else None
        if key.startswith("?|") or not self.bz_lay.has_class(key):
            st = "keep"
        elif not self.sn_lay.has_class(key) or rs == "missing":
            st = "subst" if self.substitute and self.subst_target(key) else "strip"
        elif rs == "same":
            st = "keep"
        elif rs == "different":
            st = "convert" if self.sn_hash(key) else "unknown"
        else:
            same = layout_signature(self.bz_lay, key) == layout_signature(self.sn_lay, key)
            if same:
                st = "keep"
            elif self.sn_hash(key):
                st = "convert"
            else:
                st = "unknown"
        self._status[key] = st
        return st

    def action(self, s: SFileRW, smap: dict, ti: int) -> str:
        """Effective action for a type index of this file."""
        k = smap.get(ti)
        if not k:
            return "keep"
        st = self.status(k)
        if st == "subst" and s.script_types[s.types[ti].script_index][0] != 0:
            return "strip"
        if st == "unknown" and self.strip_unknown:
            return "strip"
        return st


# Unity native class ids -> (name, parent id); enough of the 2019.4 hierarchy to type-check PPtrs.
_NATIVE = {
    1: ("GameObject", None), 2: ("Component", None), 8: ("Behaviour", 2), 4: ("Transform", 2), 224: ("RectTransform", 4),
    114: ("MonoBehaviour", 8), 20: ("Camera", 8), 108: ("Light", 8), 180: ("AudioBehaviour", 8), 82: ("AudioSource", 180),
    81: ("AudioListener", 180), 95: ("Animator", 8), 111: ("Animation", 8), 223: ("Canvas", 8), 225: ("CanvasGroup", 8),
    195: ("NavMeshAgent", 8), 320: ("PlayableDirector", 8), 205: ("LODGroup", 2), 25: ("Renderer", 2),
    23: ("MeshRenderer", 25), 137: ("SkinnedMeshRenderer", 25), 199: ("ParticleSystemRenderer", 25),
    212: ("SpriteRenderer", 25), 120: ("LineRenderer", 25), 96: ("TrailRenderer", 25), 33: ("MeshFilter", 2),
    198: ("ParticleSystem", 2), 54: ("Rigidbody", 2), 56: ("Collider", 2), 65: ("BoxCollider", 56),
    135: ("SphereCollider", 56), 136: ("CapsuleCollider", 56), 64: ("MeshCollider", 56), 143: ("CharacterController", 56),
    154: ("TerrainCollider", 56), 222: ("CanvasRenderer", 2), 59: ("HingeJoint", 2), 153: ("ConfigurableJoint", 2),
    145: ("FixedJoint", 2), 21: ("Material", None), 48: ("Shader", None), 27: ("Texture", None), 28: ("Texture2D", 27),
    89: ("Cubemap", 27), 117: ("Texture3D", 27), 84: ("RenderTexture", 27), 187: ("Texture2DArray", 27), 43: ("Mesh", None),
    207: ("Motion", None), 74: ("AnimationClip", 207), 83: ("AudioClip", None), 93: ("RuntimeAnimatorController", None),
    91: ("AnimatorController", 93), 221: ("AnimatorOverrideController", 93), 213: ("Sprite", None), 128: ("Font", None),
    49: ("TextAsset", None), 90: ("Avatar", None), 134: ("PhysicMaterial", None), 115: ("MonoScript", None),
    142: ("AssetBundle", None), 156: ("TerrainData", None), 687078895: ("SpriteAtlas", None), 319: ("AvatarMask", None),
    72: ("ComputeShader", None), 123: ("LensFlare", 8), 75: ("ConstantForce", 8),
}
_NATIVE_NAMES = {"UnityEngine." + n for n, _ in _NATIVE.values()} | {"UnityEngine.Object"}


def native_names(cid):
    if cid not in _NATIVE:
        return None
    out = {"UnityEngine.Object"}
    while cid is not None:
        n, cid = _NATIVE[cid]
        out.add("UnityEngine." + n)
    return out


class RefTyper:
    """Type-checks PPtrs against the SN declared field type, using the referenced object's effective SN class
    (after stripping / substitution), in this file or in another BZ bundle's file. Unity does not type-check
    serialized references: an object of an unrelated class in a field crashes the game when it is used."""

    def __init__(self, plan):
        self.plan = plan
        self._ext: dict[str, dict | None] = {}
        self._chain: dict[str, set] = {}
        self._changed: dict[str, set] = {}
        self.cur_changed = [set()]
        self.cur_key = ""
        self.mismatches: dict[str, int] = {}
        self.unverified: dict[str, int] = {}
        idx_b = json.loads((Path("reports/bz_convert") / "index_bz.json").read_text(encoding="utf-8"))["bundles"]
        self.node_bundle = {nk: bn for bn, nks in idx_b.items() for nk in nks}
        self.bz_aa = None

    @staticmethod
    def file_info(s, plan):
        """path id -> (class id, effective SN class key or None)."""
        smap = script_map(s, plan.index)
        acts = {ti: plan.action(s, smap, ti) for ti in smap}
        out = {}
        for o in s.objects:
            cid = s.types[o.type_index].class_id
            key = None
            if cid == C_MONOBEHAVIOUR:
                k = smap.get(o.type_index)
                act = acts.get(o.type_index)
                if k and not k.startswith("?|") and act != "strip":
                    key = plan.subst_target(k) if act == "subst" else k
            out[o.path_id] = (cid, key)
        return out

    def ext(self, node):
        if node not in self._ext:
            info = None
            bn = self.node_bundle.get(node)
            if bn and self.bz_aa is not None:
                try:
                    for name, d in read_serialized_nodes(self.bz_aa / bn):
                        if node_key(name) == node:
                            info = self.file_info(SFileRW(d, name), self.plan)
                except Exception:
                    info = None
            self._ext[node] = info
        return self._ext[node]

    def chain(self, key):
        c = self._chain.get(key)
        if c is None:
            c = set()
            k = key
            while k:
                c.add(k.split("|", 1)[1])
                k = (self.plan.sn_lay.raw_classes.get(k) or {}).get("base")
            kind = (self.plan.sn_lay.raw_classes.get(key) or {}).get("kind")
            c |= {"UnityEngine.Object"}
            c |= {"UnityEngine.Component", "UnityEngine.Behaviour", "UnityEngine.MonoBehaviour"} if kind == "MonoBehaviour" \
                else {"UnityEngine.ScriptableObject"}
            self._chain[key] = c
        return c

    def checker(self, s, me, local, st):
        removed = self.plan.removed
        cur_changed = self.cur_changed

        def check(r, declared, path=""):
            if r.fid == 0 and r.pid == 0:
                return r
            if r.fid == 0:
                node, info = me, local
            elif 0 < r.fid <= len(s.externals):
                node = node_key(s.externals[r.fid - 1].path)
                info = self.ext(node)
            else:
                st["refs_nulled_bad_fileid"] += 1
                return Ref(0, 0)
            if (node, r.pid) in removed:
                st["refs_nulled"] += 1
                return Ref(0, 0)
            if info is None or r.pid not in info:
                # unresolvable target: drop it only where the declared type changed between the games
                if not declared.startswith("UnityEngine.") and path in cur_changed[0]:
                    st["refs_nulled_unresolved_type_changed"] += 1
                    return Ref(0, 0)
                st["refs_unverified"] += 1
                label = f"{self.cur_key}.{path}: {declared} -> {node}:{r.pid}"
                self.unverified[label] = self.unverified.get(label, 0) + 1
                return r
            if declared == "UnityEngine.Object":
                return r
            cid, key = info[r.pid]
            if cid == C_MONOBEHAVIOUR:
                ok = key is not None and declared in self.chain(key)
            else:
                names = native_names(cid)
                if names is None:
                    st["refs_unverified"] += 1
                    label = f"{self.cur_key}.{path}: {declared} -> native class {cid}"
                    self.unverified[label] = self.unverified.get(label, 0) + 1
                    return r
                ok = declared in names or (declared not in _NATIVE_NAMES and declared.startswith("UnityEngine.")
                                           and not declared.startswith("UnityEngine.UI."))
            if ok:
                return r
            st["refs_nulled_type_mismatch"] += 1
            what = key if cid == C_MONOBEHAVIOUR else ("UnityEngine." + _NATIVE[cid][0] if cid in _NATIVE else str(cid))
            label = f"{self.cur_key}.{path}: {declared} <- {what}"
            self.mismatches[label] = self.mismatches.get(label, 0) + 1
            return Ref(0, 0)
        return check

    def changed_paths(self, key):
        c = self._changed.get(key)
        if c is None:
            try:
                c = {p for p, a, b in declared_type_changes(self.plan.bz_lay, self.plan.sn_lay, key) if b.startswith("PPtr<")}
            except LayoutError:
                c = set()
            self._changed[key] = c
        return c

    def check_file(self, s, me, local, st):
        """Re-check every PPtr of every MonoBehaviour in the file against its SN layout's declared types."""
        smap = script_map(s, self.plan.index)
        check = self.checker(s, me, local, st)
        lay = self.plan.sn_lay
        for o in s.objects:
            if s.types[o.type_index].class_id != C_MONOBEHAVIOUR:
                continue
            k = smap.get(o.type_index)
            if not k or k.startswith("?|") or not lay.has_class(k):
                continue
            try:
                hdr, val = lay.parse(o.data, k)
            except (LayoutError, struct.error):
                st["objects_ref_check_skipped"] += 1
                continue
            self.cur_changed[0] = self.changed_paths(k)
            self.cur_key = k.split("|", 1)[1]
            before = sum(st[x] for x in ("refs_nulled", "refs_nulled_type_mismatch", "refs_nulled_bad_fileid",
                                         "refs_nulled_unresolved_type_changed"))
            new = typed_refs(lay, k, val, check)
            after = sum(st[x] for x in ("refs_nulled", "refs_nulled_type_mismatch", "refs_nulled_bad_fileid",
                                        "refs_nulled_unresolved_type_changed"))
            st["objects_ref_checked"] += 1
            if after != before:
                o.data = lay.write(hdr, new, k)
                st["objects_refs_patched"] += 1


_PLAN: Plan | None = None
_TYPER = None


def _init_worker(plan):
    global _PLAN
    _PLAN = plan


def _removals(path: str):
    """(node key, path id) of MonoBehaviours that will be removed, and of MonoScripts convert_file will remove.

    The MonoScript list mirrors convert_file (status strip/subst/unknown-stripped and not used by a remaining
    MonoBehaviour of the same file). Knowing all of them up front makes PPtrs from other bundles to those MonoScripts
    null in every bundle; before, each worker process only knew the MonoScripts of the bundles it had converted so
    far, so the output depended on scheduling."""
    out, scripts = [], []
    for name, d in read_serialized_nodes(Path(path)):
        s = SFileRW(d, name)
        smap = script_map(s, _PLAN.index)
        me = node_key(name)
        acts = {ti: _PLAN.action(s, smap, ti) for ti in smap}
        stripped = set()
        for o in s.objects:
            if acts.get(o.type_index) == "strip":
                out.append((me, o.path_id))
                stripped.add(o.path_id)
        remaining_types = {o.type_index for o in s.objects if o.path_id not in stripped}
        used_scripts = {s.script_types[s.types[i].script_index] for i in remaining_types
                        if s.types[i].class_id == C_MONOBEHAVIOUR and s.types[i].script_index >= 0}
        for pid, k in local_monoscripts(s).items():
            stt = _PLAN.status(k)
            strip = stt in ("strip", "subst") or (stt == "unknown" and _PLAN.strip_unknown)
            if strip and (0, pid) not in used_scripts:
                scripts.append((me, pid))
    return out, scripts


def _typer(src):
    global _TYPER
    if _TYPER is None or _TYPER.plan is not _PLAN:
        _TYPER = RefTyper(_PLAN)
        _TYPER.bz_aa = Path(src).parent
    return _TYPER


def write_monoscript(m: dict) -> bytes:
    return (wstr(m["name"]) + struct.pack("<i", m["order"]) + bytes.fromhex(m["props_hash"]) + wstr(m["class"])
            + wstr(m["ns"]) + wstr(m["asm"]))


def convert_file(s: SFileRW, me: str, plan: Plan, st: Counter, info: dict, typer: "RefTyper"):
    local_info = RefTyper.file_info(s, plan)
    smap = script_map(s, plan.index)
    acts = {ti: plan.action(s, smap, ti) for ti in smap}
    removed = plan.removed
    removed_scripts = getattr(plan, "removed_scripts", set())
    conv = Converter(plan.bz_lay, plan.sn_lay)

    def remap(r: Ref) -> Ref:
        if r.fid == 0 and r.pid == 0:
            return r
        tgt = me if r.fid == 0 else (node_key(s.externals[r.fid - 1].path) if 0 < r.fid <= len(s.externals) else None)
        if tgt is not None and ((tgt, r.pid) in removed or (tgt, r.pid) in removed_scripts):
            st["refs_nulled"] += 1
            return Ref(0, 0)
        return r

    local_removed = {o.path_id for o in s.objects if (me, o.path_id) in removed}
    for o in s.objects:
        if o.path_id in local_removed:
            k = smap.get(o.type_index, "?")
            info["stripped"].add(k)
            if plan.status(k) == "unknown":
                st["components_stripped_unknown_hash"] += 1
    ms_local = local_monoscripts(s)
    remaining_types = {o.type_index for o in s.objects if o.path_id not in local_removed}
    used_scripts = {s.script_types[s.types[i].script_index] for i in remaining_types
                    if s.types[i].class_id == C_MONOBEHAVIOUR and s.types[i].script_index >= 0}
    # local MonoScript path id -> substitution target (when a remaining MonoBehaviour here is substituted)
    ms_subst = {}
    for i in remaining_types:
        if acts.get(i) == "subst":
            fi, pid = s.script_types[s.types[i].script_index]
            ms_subst[pid] = plan.subst_target(smap[i])
    for pid, k in ms_local.items():
        stt = plan.status(k)
        if (stt in ("strip", "subst") or (stt == "unknown" and plan.strip_unknown)) \
                and (0, pid) not in used_scripts:
            local_removed.add(pid)
            removed.add((me, pid))
            st["monoscripts_removed"] += 1
    any_removed = bool(removed)
    keep = []
    for o in s.objects:
        if o.path_id in local_removed:
            if s.types[o.type_index].class_id == C_MONOBEHAVIOUR:
                st["components_stripped"] += 1
            continue
        t = s.types[o.type_index]
        if t.class_id == C_MONOBEHAVIOUR:
            k = smap.get(o.type_index)
            act = acts.get(o.type_index, "keep")
            if act in ("convert", "subst"):
                dk = k if act == "convert" else plan.subst_target(k)
                hdr, val = plan.bz_lay.parse(o.data, k)          # raises: bundle fails
                new = conv.convert_class(k, dk, val, remap)
                hdr = dict(hdr, m_GameObject=remap(hdr["m_GameObject"]))
                data = plan.sn_lay.write(hdr, new, dk)
                plan.sn_lay.parse(data, dk)                      # exact-size check with SN's layout
                o.data = data
                st["objects_converted" if act == "convert" else "objects_substituted"] += 1
                bucket = info["converted"] if act == "convert" else info["substituted"]
                label = k if act == "convert" else f"{k} -> {dk}"
                bucket[label] = bucket.get(label, 0) + 1
            elif act == "unknown":
                st["objects_unknown_hash_kept"] += 1
            elif any_removed and k and plan.bz_lay.has_class(k):
                try:
                    hdr, val = plan.bz_lay.parse(o.data, k)
                except (LayoutError, struct.error):
                    pass
                else:
                    before = st["refs_nulled"]
                    val = remap_refs(plan.bz_lay, k, val, remap)
                    if st["refs_nulled"] != before:
                        o.data = plan.bz_lay.write(hdr, val, k)
                        st["objects_refs_patched"] += 1
        elif t.class_id == C_GAMEOBJECT and local_removed:
            g = read_gameobject(o.data)
            n0 = len(g["components"])
            g["components"] = [c for c in g["components"] if not (c.fid == 0 and c.pid in local_removed)]
            if len(g["components"]) != n0:
                o.data = write_gameobject(g)
                st["gameobjects_edited"] += 1
        elif t.class_id == C_ASSETBUNDLE and any_removed:
            ab = read_assetbundle(o.data)
            n = 0
            for i, p in enumerate(ab["preload"]):
                q = remap(p)
                if q is not p and q.null:
                    ab["preload"][i] = q; n += 1
            if n:
                o.data = write_assetbundle(ab)
                st["preload_entries_nulled"] += n
        elif t.class_id == C_MONOSCRIPT:
            k = ms_local.get(o.path_id)
            m = None
            if o.path_id in ms_subst:
                tgt = ms_subst[o.path_id]
                m = read_monoscript(o.data)
                asm, full = tgt.split("|", 1)
                ns, _, cls = full.rpartition(".")
                m.update(name=cls, ns=ns, asm=asm, props_hash=plan.sn_hash(tgt).hex())
                m["class"] = cls
                st["monoscripts_retargeted"] += 1
            elif k and plan.status(k) == "convert":
                m = read_monoscript(o.data)
                m["props_hash"] = plan.sn_hash(k).hex()                # m_PropertiesHash = SN's layout hash
                st["monoscripts_rehashed"] += 1
            if m is not None:
                o.data = write_monoscript(m)
        keep.append(o)
    s.objects = keep
    # typed reference pass over every MonoBehaviour left in the file (SN declared types, effective SN classes)
    typer.check_file(s, me, local_info, st)
    # type table: drop unused entries; SN hash (and script id) for converted/substituted classes
    used = sorted({o.type_index for o in s.objects})
    tmap = {old: new for new, old in enumerate(used)}
    types = [s.types[i] for i in used]
    for o in s.objects:
        o.type_index = tmap[o.type_index]
    st["type_entries_removed"] += len(s.types) - len(types)
    for old, t in zip(used, types):
        if t.class_id == C_MONOBEHAVIOUR:
            act = acts.get(old)
            if act == "convert":
                t.old_hash = plan.sn_hash(smap[old])
            elif act == "subst":
                tgt = plan.subst_target(smap[old])
                t.old_hash = plan.sn_hash(tgt)
                t.script_id = bytes.fromhex(plan.script_ids[tgt])
    used_si = sorted({t.script_index for t in types if t.script_index >= 0})
    smap2 = {old: new for new, old in enumerate(used_si)}
    for t in types:
        if t.script_index >= 0:
            t.script_index = smap2[t.script_index]
    s.script_types = [s.script_types[i] for i in used_si]
    s.types = types


def validate_file(s: SFileRW, me: str, plan: Plan, st: Counter):
    """Every MonoBehaviour type entry must name a class SN has, with SN's hash where SN's hash is known (else the
    same structure as BZ's); every MonoBehaviour must parse with SN's layout to its exact size."""
    smap = script_map(s, plan.index)
    for i, t in enumerate(s.types):
        k = smap.get(i)
        if t.class_id != C_MONOBEHAVIOUR or not k or k.startswith("?|"):
            continue
        if not plan.sn_lay.has_class(k):
            raise LayoutError(f"class {k} is not in SN but still has a type entry")
        known = plan.sn_known.get(k)
        if known and t.old_hash.hex() not in known:
            if plan.status(k) == "unknown" and not plan.strip_unknown:
                st["types_unknown_hash"] += 1
            else:
                raise LayoutError(f"{k}: type hash {t.old_hash.hex()} is not SN's {sorted(known)}")
        if not known and plan.status(k) != "keep" and not (plan.status(k) == "unknown" and not plan.strip_unknown):
            raise LayoutError(f"{k}: SN hash unknown and layouts differ")
    for o in s.objects:
        k = smap.get(o.type_index)
        if (me, o.path_id) in plan.removed:
            raise LayoutError(f"removed object {o.path_id} still present")
        if k and not k.startswith("?|") and plan.sn_lay.has_class(k):
            try:
                plan.sn_lay.parse(o.data, k)
                st["validated_objects"] += 1
            except LayoutError:
                if plan.status(k) == "unknown" and not plan.strip_unknown:
                    continue
                raise


def _convert_bundle(args):
    name, src, dst = args
    plan = _PLAN
    st = Counter()
    info = {"stripped": set(), "converted": {}, "substituted": {}}
    _typer(src).mismatches = {}
    _typer(src).unverified = {}
    try:
        b = Bundle(Path(src))
        nodes = []
        for n in b.nodes:
            blob = b.file(n)
            if n.flags & 4 and not n.path.endswith((".resS", ".resource")):
                s = SFileRW(blob, n.path)
                convert_file(s, node_key(n.path), plan, st, info, _typer(src))
                blob = s.to_bytes()
            nodes.append((n.path, blob, n.flags))
        tmp = Path(str(dst) + ".tmp")
        write_unityfs(tmp, nodes, b.engine_version)
        # validation: re-read the written bundle
        b2 = Bundle(tmp)
        if [n.path for n in b2.nodes] != [n.path for n in b.nodes]:
            raise LayoutError("node list changed")
        for n2, (path, blob, _f) in zip(b2.nodes, nodes):
            if b2.file(n2) != blob:
                raise LayoutError(f"node {path} differs after re-read")
            if n2.flags & 4 and not path.endswith((".resS", ".resource")):
                validate_file(SFileRW(blob, path), node_key(path), plan, st)
        os.replace(tmp, dst)
        stats = {k: st[k] for k in sorted(st)}
        stats["classes_stripped"] = sorted(info["stripped"])
        stats["classes_converted"] = dict(sorted(info["converted"].items()))
        stats["classes_substituted"] = dict(sorted(info["substituted"].items()))
        if _typer(src).unverified:
            stats["refs_unverified_detail"] = dict(sorted(_typer(src).unverified.items()))
        if _typer(src).mismatches:
            stats["refs_nulled_type_mismatch_detail"] = dict(sorted(_typer(src).mismatches.items()))
        stats["size"] = Path(dst).stat().st_size
        return name, stats, None
    except Exception as ex:
        try:
            Path(str(dst) + ".tmp").unlink()
        except OSError:
            pass
        return name, None, f"{type(ex).__name__}: {ex} | " + traceback.format_exc(limit=3).replace("\n", " ")[-400:]


def catalog_deps(catalog: Path) -> dict[str, set[str]]:
    """bundle file name -> bundle file names it depends on (from asset locations' dependency lists)."""
    c = json.loads(gzip.open(catalog).read())
    locs = c["locations"]
    fname = [l["id"].replace("\\", "/").rsplit("/", 1)[-1] if l["id"].endswith(".bundle") else None for l in locs]
    deps = defaultdict(set)
    for l in locs:
        d = l.get("d")
        if not d:
            continue
        names = [fname[i] for i in d if fname[i]]
        own = [n for n in names]
        # an asset's dependency list contains its own bundle first, then the bundles that bundle needs
        if own:
            deps[own[0]].update(own[1:])
    return deps


def run_convert(a, report):
    sn_aa, bz_aa = aa_dir(a.sn, "Subnautica_Data"), aa_dir(a.bz, "SubnauticaZero_Data")
    out = a.out or (a.sn / "BepInEx" / "plugins" / "TaleOfTwoWaters" / "data" / "bz_aa")
    plugin = a.sn / "BepInEx" / "plugins" / "TaleOfTwoWaters"
    if not is_inside(out, plugin) and (is_inside(out, a.sn) or is_inside(out, a.bz)):
        sys.exit(f"refusing to write inside a game install outside the plugin folder: {out}")
    build_index("bz", bz_aa, a.jobs)
    build_index("sn", sn_aa, a.jobs)
    bundles = report["bundles"]
    candidates = {n for n, v in bundles.items()
                  if v["group"] == "load_from_source" and v["verdict"] in ("refused", "missing")}
    if a.all:
        sel = set(candidates)
    else:
        wanted = list(a.bundle) + (CREATURES if a.creatures else [])
        sel = set(wanted)
        if not a.no_deps:
            deps = catalog_deps(a.catalog)
            todo = list(wanted)
            while todo:
                n = todo.pop()
                for d in deps.get(n, ()):
                    if d in candidates and d not in sel:
                        sel.add(d); todo.append(d)
        for n in wanted:
            if n not in bundles:
                sys.exit(f"unknown bundle {n}")
            if n not in candidates:
                print(f"note: {n} is {bundles[n]['group']}/{bundles[n]['verdict']}; converting anyway", file=sys.stderr)
    plan = Plan(a, report)
    # MonoScripts of converted classes in other load_from_source bundles get SN's hash too: add those bundles
    idx_b = json.loads((Path("reports/bz_convert") / "index_bz.json").read_text(encoding="utf-8"))["bundles"]
    node_to_bundle = {nk: bn for bn, nks in idx_b.items() for nk in nks}
    extra = set()
    for bn, nks in idx_b.items():
        if bn in sel or bundles.get(bn, {}).get("group") != "load_from_source":
            continue
        for nk in nks:
            if any(plan.status(k) == "convert" for k in plan.index.get(nk, {}).values()):
                extra.add(bn)
    # only those referenced by the selection matter; cheap approximation: hosts that the selection depends on
    if not a.all:
        deps = catalog_deps(a.catalog)
        reach = set()
        for n in sel:
            reach |= deps.get(n, set())
        extra &= reach
    sel |= extra
    print(f"selected {len(sel)} bundles ({len(extra)} only for MonoScript hashes)", file=sys.stderr)
    order = sorted(sel)
    with ProcessPoolExecutor(a.jobs, initializer=_init_worker, initargs=(plan,)) as ex:
        plan.removed_scripts = set()
        for rem, scripts in ex.map(_removals, [str(bz_aa / n) for n in order], chunksize=8):
            plan.removed.update(rem)
            plan.removed_scripts.update(scripts)
    print(f"{len(plan.removed)} MonoBehaviours of classes missing in SN will be removed", file=sys.stderr)
    bdir = out / "bundles"
    bdir.mkdir(parents=True, exist_ok=True)
    conv_json = out / "converted.json"
    prev = json.loads(conv_json.read_text(encoding="utf-8")) if conv_json.is_file() else {}
    done = dict(prev.get("bundles", {}))
    failed = dict(prev.get("failed", {}))
    t0 = time.time()
    jobs = [(n, str(bz_aa / n), str(bdir / n)) for n in order]
    with ProcessPoolExecutor(a.jobs, initializer=_init_worker, initargs=(plan,)) as ex:
        for i, (name, stats, err) in enumerate(ex.map(_convert_bundle, jobs, chunksize=2)):
            if err:
                failed[name] = err
                done.pop(name, None)
                print("FAIL", name, err[:300], file=sys.stderr)
            else:
                done[name] = stats
                failed.pop(name, None)
            if i % 100 == 0:
                print(f"  {i}/{len(jobs)} {time.time() - t0:.0f}s", file=sys.stderr)
    tot = Counter()
    for v in done.values():
        for k, x in v.items():
            if isinstance(x, int) and k != "size":
                tot[k] += x
    meta = {"format": "t2w-bz-converted/1", "tool": "tools/convert_bz_bundles.py",
            "note": "bundles/<name> are uncompressed rewrites of BZ bundles; load them with CRC 0",
            "converted": sorted(done), "totals": dict(sorted(tot.items())),
            "failed": failed, "bundles": dict(sorted(done.items()))}
    conv_json.write_text(json.dumps(meta, indent=1), encoding="utf-8")
    print(json.dumps({"converted": len(done), "failed": len(failed), "totals": meta["totals"]}, indent=1))
    print("->", conv_json)


# ---------------------------------------------------------------------- main

def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", type=Path, default=DEFAULT_SN)
    ap.add_argument("--bz", type=Path, default=DEFAULT_BZ)
    ap.add_argument("--sn-layouts", type=Path, default=Path("reports/layouts/sn.json"))
    ap.add_argument("--bz-layouts", type=Path, default=Path("reports/layouts/bz.json"))
    ap.add_argument("--report", type=Path, default=Path("reports/scripts_bz_to_sn/script_hashes.json"))
    ap.add_argument("--catalog", type=Path, default=Path("reports/bz_catalog/bz_catalog.json.gz"))
    ap.add_argument("--out", type=Path, help="default <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_aa")
    ap.add_argument("--oracle", type=int, metavar="N", help="validate layouts on N sampled bundles per game")
    ap.add_argument("--seed", type=int, default=1)
    ap.add_argument("--bundle", action="append", default=[], help="convert this BZ bundle (+ dependencies)")
    ap.add_argument("--creatures", action="store_true", help="convert the creature test bundles (+ dependencies)")
    ap.add_argument("--all", action="store_true", help="convert every refused/missing load_from_source bundle")
    ap.add_argument("--no-deps", action="store_true", help="do not add refused dependencies of --bundle")
    ap.add_argument("--no-substitute", action="store_true",
                    help="strip classes missing in SN instead of re-pointing them at their nearest SN ancestor")
    ap.add_argument("--keep-unknown", action="store_true",
                    help="keep MonoBehaviours whose SN hash is unknown (the bundle then stays refused)")
    ap.add_argument("--jobs", type=int)
    a = ap.parse_args()
    report = json.loads(a.report.read_text(encoding="utf-8"))
    if a.oracle:
        run_oracle(a, report)
        return
    if not (a.bundle or a.creatures or a.all):
        ap.error("nothing to do: give --oracle N, --bundle NAME, --creatures or --all")
    run_convert(a, report)


if __name__ == "__main__":
    main()
