#!/usr/bin/env python3
"""Export the Below Zero creature tuning that tools/convert_bz_bundles.py cannot keep, for the plugin's BzCreatures module.

Why: converted BZ creature bundles keep only classes Subnautica has. BZ-only behaviour classes are stripped
(SwimWalkCreatureController, LandCreatureGravity, the *SfxManager classes, CreatureSwimSound, MoveOnNavMesh, ...)
and BZ creature subclasses become plain SN `Creature` (SnowStalker, Penguin, ... lose their own fields). BzCreatures
re-creates the missing parts at run time from the values written here.

For every converted bundle whose original holds a `Creature`-derived MonoBehaviour (BZ class chain, from
reports/layouts/bz.json), one entry keyed by the prefab's classId:

  name, bzClass, bundle
  refs: a component of the prefab is written as {"path": transform path below the prefab root ("" = root),
        "type": its class in the CONVERTED bundle (SN class after substitution, or the Unity class name for built-in
        components), "index": its position among the surviving components of that type on that GameObject};
        a component the converter removed becomes {"stripped": "<BZ class>"}
  creature      fields of the BZ Creature subclass that SN's Creature lacks (scalars and refs)
  swimWalk      SwimWalkCreatureController: walk/swim behaviour and collider lists, depths, velocities, refs
  landGravity   LandCreatureGravity scalars + body sphere (radius, center) of its bodyCollider
  melee/attack  extra fields of MeleeAttack / AttackLastTarget subclasses (e.g. SnowStalkerMeleeAttack.attackDamage)
  wander        stripped MoveOnNavMesh actions (velocity, intervals, radii, priority, enabled, which list)
  playAnimations stripped CreaturePlayAnimation actions (animator parameters, interval, duration, sounds, list)
  sounds        field name -> FMOD event path, from every stripped or substituted component's fields that point
                at an emitter (FMODUnity.StudioEventEmitter.Event, FMOD_CustomEmitter.asset.path), an FMODAsset, or
                a stripped component holding one (one level, e.g. CreatureCallSound)
  soundTuning   scalar fields of those sound components (minStepSoundSpeed, minCallDistance, ...), by class
  stripped      BZ classes removed from the prefab (for information)
  techType      the creature's BZ TechType value (reports/bz_loot/bz_loot.json worldEntityInfos, when present)
  actions       every other stripped CreatureAction (GoToDivePoint, AvoidEdges, AvoidObstaclesOnLand,
                GoToPlayerHoldingFish, PenguinGroupDefense, PenguinHuddleDuringBlizzard, LoopTheLoop, ...):
                {"class", "list" (walk/swim/null), "enabled", "fields"}; fields are encoded generically: scalars and
                strings as is, Vector3/Quaternion as lists, AnimationCurve as {"curve": [[time, value, inSlope,
                outSlope], ...]} (infinite slopes = +-1e38), refs as above (a ref to a stripped component of the same
                prefab is {"stripped": class, "pid"}), lists element-wise
  components    stripped or substituted non-action components (CreatureSurfaceNavigation, PlayRandomAnimations,
                CreatureTool, ...): {"class", "pid", "path", "enabled", "substitutedBy", "fields"} ("pid" and the
                actions' "pid" match the "pid" of a {"stripped"} ref, so stripped components can find each other)

Top level besides "creatures":
  divePoints    per classId of every prefab holding a CreatureDivePoint (stripped in conversion; placed in BZ batch
                cells): dive in/out targets and triggers (refs), allowedTechTypes, cinematics (per creatureType: the
                animator and animatedTransform refs, interpolationDuration, dive in/out animations as
                [{"animation", "chance"}] from the CreatureSimple/RandomDiveAnimation assets, position/euler offsets)
                and the GameObjects that forwarded the end-of-animation events
  creatureData  BZ CreatureData tables (TechType name -> BehaviourType name, TechType -> creature type) with BZ
                TechType values, read from decomp/bz/CreatureData.cs and TechType.cs when --bz-decomp exists

Inputs: the original BZ bundles (read-only), the converted bundles (--converted, default the deployed
<SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_aa), reports/layouts/bz.json, reports/bz_convert/index_bz.json.
Output (game-derived, never tracked): --out (default <SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_creatures/
bz_creatures.json) and a copy in reports/bz_creatures/.

usage:
  python tools/extract_bz_creatures.py [--sn DIR] [--bz DIR] [--converted DIR] [--out FILE] [--only NAME ...]
"""
from __future__ import annotations

import argparse
import json
import re
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from convert_bz_bundles import (_NATIVE, C_GAMEOBJECT, C_MONOBEHAVIOUR, DEFAULT_BZ, DEFAULT_SN, aa_dir,  # noqa: E402
                                node_key, read_gameobject, script_map)
from t2w_common import is_inside  # noqa: E402
from unity_bundle import SFileRW, read_serialized_nodes  # noqa: E402
from unity_layouts import LayoutError, Layouts, Ref  # noqa: E402

C_TRANSFORM, C_SPHERE = 4, 135
CREATURE = "Assembly-CSharp.dll|Creature"
EMITTERS = {"FMODUnity.dll|FMODUnity.StudioEventEmitter", "Assembly-CSharp.dll|FMOD_CustomEmitter",
            "Assembly-CSharp.dll|FMOD_CustomLoopingEmitter", "Assembly-CSharp.dll|FMOD_CustomLoopingEmitterWithCallback",
            "Assembly-CSharp-firstpass.dll|FMOD_StudioEventEmitter"}
FMODASSET = "Assembly-CSharp-firstpass.dll|FMODAsset"
PLUGIN_REL = Path("BepInEx/plugins/TaleOfTwoWaters")


def chain(lay: Layouts, key: str) -> list[str]:
    out = []
    while key:
        out.append(key)
        key = (lay.raw_classes.get(key) or {}).get("base")
    return out


def short(key: str) -> str:
    return key.split("|", 1)[1] if "|" in key else key


def scalar(v):
    return isinstance(v, (int, float, str)) and not isinstance(v, bool) or isinstance(v, bool)


def read_transform(d: bytes):
    """Unity 2019.4 Transform: m_GameObject, m_LocalRotation, m_LocalPosition, m_LocalScale, m_Children, m_Father."""
    p = 12 + 16 + 12 + 12
    n, = struct.unpack_from("<i", d, p); p += 4
    kids = [struct.unpack_from("<iq", d, p + 12 * i) for i in range(n)]
    p += 12 * n
    father = struct.unpack_from("<iq", d, p)
    go = struct.unpack_from("<iq", d, 0)
    return go, kids, father


def read_sphere(d: bytes):
    """SphereCollider: m_GameObject, m_Material, m_IsTrigger u8, m_Enabled u8, align, m_Radius, m_Center."""
    r, = struct.unpack_from("<f", d, 28)
    c = struct.unpack_from("<3f", d, 32)
    return r, list(c)


class FileView:
    """One serialized file of a bundle: objects, script map, GameObjects, transform paths."""

    def __init__(self, s: SFileRW, index: dict):
        self.s = s
        self.objs = {o.path_id: o for o in s.objects}
        self.smap = script_map(s, index)
        self.go = {}        # go pid -> dict
        self.go_of = {}     # component pid -> go pid
        self.path = {}      # go pid -> path below root
        tr_go, tr_father, tr_name = {}, {}, {}
        for o in s.objects:
            cid = s.types[o.type_index].class_id
            if cid == C_GAMEOBJECT:
                g = read_gameobject(o.data)
                self.go[o.path_id] = g
                for c in g["components"]:
                    if c.fid == 0:
                        self.go_of[c.pid] = o.path_id
        for o in s.objects:
            if s.types[o.type_index].class_id == C_TRANSFORM:
                (gfid, gpid), _k, (ffid, fpid) = read_transform(o.data)
                tr_go[o.path_id] = gpid
                tr_father[o.path_id] = fpid if ffid == 0 else 0
        go_tr = {g: t for t, g in tr_go.items()}

        def build(t):
            parts = []
            seen = 0
            while t and t in tr_go and seen < 64:
                f = tr_father.get(t, 0)
                if not f:
                    break                        # root: not part of the path
                parts.append(self.go[tr_go[t]]["name"])
                t = f
                seen += 1
            return "/".join(reversed(parts))
        for g in self.go:
            self.path[g] = build(go_tr.get(g, 0))
        self.roots = [tr_go[t] for t in tr_go if not tr_father.get(t)]

    def cid(self, pid):
        o = self.objs.get(pid)
        return None if o is None else self.s.types[o.type_index].class_id

    def cls(self, pid):
        o = self.objs.get(pid)
        if o is None:
            return None
        cid = self.s.types[o.type_index].class_id
        if cid == C_MONOBEHAVIOUR:
            return self.smap.get(o.type_index)
        return "builtin:" + (_NATIVE[cid][0] if cid in _NATIVE else str(cid))


def runtime_type(key: str) -> str:
    """Name the plugin compares with Type.FullName (built-ins: UnityEngine.<Name>)."""
    if key.startswith("builtin:"):
        return "UnityEngine." + key[8:]
    return short(key)


class Extractor:
    def __init__(self, a):
        self.a = a
        self.bz_aa = aa_dir(a.bz, "SubnauticaZero_Data")
        self.lay = Layouts(a.bz_layouts)
        idx = json.loads((Path("reports/bz_convert") / "index_bz.json").read_text(encoding="utf-8"))
        self.index = idx["monoscripts"]
        self.node_bundle = {nk: bn for bn, nks in idx["bundles"].items() for nk in nks}
        self._ext: dict[str, FileView | None] = {}
        self.sn_creature_fields = {f.name for f in Layouts(a.sn_layouts).fields(CREATURE)}
        self.sn_lay = Layouts(a.sn_layouts)
        self.tech_types = {}     # classId -> BZ TechType value (from tools/extract_bz_loot.py output, optional)
        loot = Path("reports/bz_loot/bz_loot.json")
        if loot.is_file():
            try:
                for w in json.loads(loot.read_text(encoding="utf-8")).get("worldEntityInfos", []):
                    if w.get("classId") and w.get("techTypeValue"):
                        self.tech_types[w["classId"]] = int(w["techTypeValue"])
            except (ValueError, OSError):
                pass

    # ------------------------------------------------------------------ helpers
    def ext_view(self, node: str):
        if node not in self._ext:
            v = None
            bn = self.node_bundle.get(node)
            if bn:
                try:
                    for name, d in read_serialized_nodes(self.bz_aa / bn):
                        if node_key(name) == node:
                            v = FileView(SFileRW(d, name), self.index)
                except Exception:
                    v = None
            self._ext[node] = v
        return self._ext[node]

    def parse(self, view: FileView, pid: int):
        k = view.cls(pid)
        if not k or k.startswith("builtin:") or not self.lay.has_class(k):
            return k, None
        try:
            return k, self.lay.parse(view.objs[pid].data, k)[1]
        except (LayoutError, struct.error):
            return k, None

    def target(self, view: FileView, r: Ref):
        """(view, pid) of a PPtr, following externals into other BZ bundles."""
        if r is None or r.null:
            return None, None
        if r.fid == 0:
            return view, r.pid
        if 0 < r.fid <= len(view.s.externals):
            v = self.ext_view(node_key(view.s.externals[r.fid - 1].path))
            return (v, r.pid) if v and r.pid in v.objs else (None, None)
        return None, None

    def sound_of(self, view, r: Ref, depth=0):
        """FMOD event path (and emitter kind) behind a PPtr, or None."""
        v, pid = self.target(view, r)
        if v is None:
            return None
        k, val = self.parse(v, pid)
        if val is None:
            return None
        if k == "FMODUnity.dll|FMODUnity.StudioEventEmitter":
            return {"event": val.get("Event") or None, "emitter": "studio"} if val.get("Event") else None
        if k == FMODASSET:
            return {"event": val.get("path"), "emitter": "asset"} if val.get("path") else None
        if k in EMITTERS:
            a = self.sound_of(v, val.get("asset"), depth + 1) if isinstance(val.get("asset"), Ref) else None
            if a is None and isinstance(val.get("path"), str) and val["path"]:
                a = {"event": val["path"]}
            if a:
                return {"event": a["event"], "emitter": "looping" if "Looping" in k else "custom"}
            return None
        if depth == 0 and "sound" in short(k).lower():   # a sound component (e.g. CreatureCallSound): first sound field
            for f, x in val.items():
                if isinstance(x, Ref) and not x.null:
                    s = self.sound_of(v, x, 1)
                    if s:
                        return s
        return None

    # ------------------------------------------------------------------ generic field encoding
    def enc(self, orig: FileView, conv: FileView, x, depth=0):
        """JSON form of a parsed field value (see module doc: actions/components fields)."""
        if isinstance(x, Ref):
            if x.null:
                return None
            r = self.ref(orig, conv, x)
            if r and "stripped" in r and x.fid == 0:
                r["pid"] = str(x.pid)
            return r
        if isinstance(x, float):
            return x if abs(x) < 1e38 else (1e38 if x > 0 else -1e38)
        if isinstance(x, (bool, int, str)) or x is None:
            return x
        if isinstance(x, dict):
            if "m_Curve" in x:
                keys = []
                for k in x.get("m_Curve") or []:
                    keys.append([self.enc(orig, conv, float(k.get(f, 0.0))) for f in ("time", "value", "inSlope", "outSlope")])
                return {"curve": keys, "pre": x.get("m_PreInfinity", 2), "post": x.get("m_PostInfinity", 2)}
            if set(x) in ({"x", "y", "z"}, {"x", "y", "z", "w"}, {"x", "y"}):
                return [self.enc(orig, conv, x[k]) for k in ("x", "y", "z", "w") if k in x]
            if depth > 4:
                return None
            return {k: self.enc(orig, conv, v, depth + 1) for k, v in x.items()}
        if isinstance(x, (list, tuple)):
            if depth > 4:
                return None
            return [self.enc(orig, conv, v, depth + 1) for v in x[:256]]
        return None

    def enc_fields(self, orig, conv, val: dict, skip=()):
        return {f: self.enc(orig, conv, x) for f, x in val.items() if f not in skip and f != "creature" and f != "swimBehaviour"}

    # ------------------------------------------------------------------ dive points
    def anim_list(self, view, r):
        """CreatureSimpleDiveAnimation / CreatureRandomDiveAnimation asset -> [{"animation", "chance"}]."""
        v, pid = self.target(view, r)
        if v is None:
            return []
        k, val = self.parse(v, pid)
        if not val:
            return []
        if isinstance(val.get("animation"), str):
            return [{"animation": val["animation"], "chance": 1.0}]
        out = []
        for a in val.get("animations") or []:
            if isinstance(a, dict) and isinstance(a.get("animation"), str):
                out.append({"animation": a["animation"], "chance": float(a.get("chance", 1.0))})
        return out

    def dive_point(self, bundle, orig: FileView, conv: FileView, pid: int):
        _, val = self.parse(orig, pid)
        if not val:
            return None
        root = orig.go_of.get(pid)
        e = {"name": orig.go[root]["name"] if root in orig.go else "?", "bundle": bundle}
        for c in orig.go.get(root, {}).get("components", []):
            kk, v = self.parse(orig, c.pid) if c.fid == 0 else (None, None)
            if kk and kk.endswith("|PrefabIdentifier") and v:
                e["classId"] = v.get("classId")
        for f in ("diveInTarget", "diveOutTarget", "diveInTrigger", "diveOutTrigger"):
            e[f] = self.ref(orig, conv, val.get(f))
        e["allowedTechTypes"] = [int(t) for t in val.get("allowedTechTypes") or []]
        cins = []
        for r in val.get("cinematicControllers") or []:
            if not isinstance(r, Ref) or r.null or r.fid != 0:
                continue
            _, cv = self.parse(orig, r.pid)
            if not cv:
                continue
            cins.append({
                "creatureType": int(cv.get("creatureType", 0)),
                "animator": self.ref(orig, conv, cv.get("animator")),
                "animatedTransform": self.ref(orig, conv, cv.get("animatedTransform")),
                "interpolationDuration": float(cv.get("interpolationDuration", 0.5)),
                "diveIn": self.anim_list(orig, cv.get("diveInAnimation")),
                "diveOut": self.anim_list(orig, cv.get("diveOutAnimation")),
                "diveInPositionOffset": self.enc(orig, conv, cv.get("diveInPositionOffset")),
                "diveInEulerOffset": self.enc(orig, conv, cv.get("diveInEulerOffset")),
                "diveOutPositionOffset": self.enc(orig, conv, cv.get("diveOutPositionOffset")),
                "diveOutEulerOffset": self.enc(orig, conv, cv.get("diveOutEulerOffset")),
            })
        e["cinematics"] = cins
        fw = []
        for p2 in orig.objs:
            if orig.cid(p2) == C_MONOBEHAVIOUR and (orig.cls(p2) or "").endswith("|CreatureDiveEventForward"):
                g = orig.go_of.get(p2)
                if g is not None:
                    fw.append(orig.path.get(g, ""))
        e["eventReceivers"] = sorted(fw)
        return e

    # ------------------------------------------------------------------ per prefab
    def ref(self, orig: FileView, conv: FileView, r):
        if not isinstance(r, Ref) or r.null or r.fid != 0:
            return None
        pid = r.pid
        if pid not in conv.objs:
            k = orig.cls(pid)
            return {"stripped": short(k) if k else "?"}
        go = conv.go_of.get(pid)
        if go is None:
            return None
        k = conv.cls(pid)
        t = runtime_type(k) if k else "?"
        idx = 0
        for c in conv.go[go]["components"]:
            if c.fid != 0 or c.pid not in conv.objs:
                continue
            if c.pid == pid:
                break
            kk = conv.cls(c.pid)
            if kk and runtime_type(kk) == t:
                idx += 1
        return {"path": conv.path.get(go, ""), "type": t, "index": idx}

    def extras(self, orig, conv, val: dict, base_fields: set):
        out = {}
        for f, x in val.items():
            if f in base_fields:
                continue
            if isinstance(x, Ref):
                rr = self.ref(orig, conv, x)
                if rr:
                    out[f] = rr
            elif isinstance(x, (bool, int, float, str)):
                out[f] = x
        return out

    def prefab(self, bundle: str, orig: FileView, conv: FileView, creature_pid: int):
        k, cval = self.parse(orig, creature_pid)
        root = orig.go_of.get(creature_pid)
        e = {"name": orig.go[root]["name"] if root in orig.go else "?", "bzClass": short(k), "bundle": bundle}
        # classId: PrefabIdentifier on the root GameObject
        for c in orig.go.get(root, {}).get("components", []):
            kk, v = self.parse(orig, c.pid) if c.fid == 0 else (None, None)
            if kk and kk.endswith("|PrefabIdentifier") and v:
                e["classId"] = v.get("classId")
        if k != CREATURE and cval:
            e["creature"] = self.extras(orig, conv, cval, self.sn_creature_fields)
        stripped, sounds, tuning, melee, attack, wander, anims = set(), {}, {}, [], [], [], []
        actions, components = [], []
        walk_ids, swim_ids = set(), set()
        comps = [(pid, orig.cls(pid)) for pid in orig.objs if orig.cid(pid) == C_MONOBEHAVIOUR]
        for pid, kk in comps:
            if not kk or kk.startswith("?|"):
                continue
            kept = pid in conv.objs
            if not kept:
                stripped.add(short(kk))
            ch = chain(self.lay, kk)
            _, val = self.parse(orig, pid)
            if val is None:
                continue
            if kk.endswith("|SwimWalkCreatureController"):
                walk_ids |= {x.pid for x in val.get("walkBehaviours", []) if isinstance(x, Ref)}
                swim_ids |= {x.pid for x in val.get("swimBehaviours", []) if isinstance(x, Ref)}
                sw = {f: x for f, x in val.items() if isinstance(x, (bool, int, float)) and f != "creatureType"}
                for f in ("walkBehaviours", "swimBehaviours", "walkColliders", "swimColliders"):
                    sw[f] = [y for y in (self.ref(orig, conv, x) for x in val.get(f, [])) if y]
                for f in ("animateByVelocity", "onSurfaceTracker", "walkBehaviour", "locomotion", "useRigidbody", "animator"):
                    rr = self.ref(orig, conv, val.get(f))
                    if rr:
                        sw[f] = rr
                e["swimWalk"] = sw
            elif kk.endswith("|LandCreatureGravity"):
                lg = {f: x for f, x in val.items() if isinstance(x, (bool, int, float))}
                bc = val.get("bodyCollider")
                if isinstance(bc, Ref) and bc.fid == 0 and orig.cid(bc.pid) == C_SPHERE:
                    lg["bodyRadius"], lg["bodyCenter"] = read_sphere(orig.objs[bc.pid].data)
                e["landGravity"] = lg
            elif kk.endswith("|MoveOnNavMesh") and not kept:
                w = {f: x for f, x in val.items() if isinstance(x, (bool, int, float))}
                w["enabled"] = bool(orig.objs[pid].data[12])
                w["pid"] = pid
                wander.append(w)
            elif kk.endswith("|CreaturePlayAnimation") and not kept:
                w = {f: x for f, x in val.items() if isinstance(x, (bool, int, float, str))}
                w["animationParams"] = [p for p in val.get("animationParams", []) if isinstance(p, str)]
                w["sounds"] = [s["event"] for s in (self.sound_of(orig, x) for x in val.get("sounds", [])
                                                    if isinstance(x, Ref)) if s]
                w["enabled"] = bool(orig.objs[pid].data[12])
                w["pid"] = pid
                anims.append(w)
            elif not kept and "Assembly-CSharp.dll|CreatureAction" in ch[1:]:
                w = {"class": short(kk), "enabled": bool(orig.objs[pid].data[12]), "pid": pid,
                     "fields": self.enc_fields(orig, conv, val)}
                actions.append(w)
            elif (not kept or orig.cls(pid) != conv.cls(pid)) and "sfx" not in short(kk).lower() \
                    and not any(x.endswith(("|SwimWalkCreatureController", "|LandCreatureGravity", "|MeleeAttack",
                                            "|AttackLastTarget")) or x == CREATURE for x in ch):
                g = orig.go_of.get(pid)
                components.append({"class": short(kk), "pid": str(pid), "path": orig.path.get(g, "") if g is not None else "",
                                   "enabled": bool(orig.objs[pid].data[12]),
                                   "substitutedBy": short(conv.cls(pid)) if kept and conv.cls(pid) else None,
                                   "fields": self.enc_fields(orig, conv, val)})
            if "Assembly-CSharp.dll|MeleeAttack" in ch[1:] or "Assembly-CSharp.dll|AttackLastTarget" in ch[1:]:
                base = "Assembly-CSharp.dll|MeleeAttack" if "Assembly-CSharp.dll|MeleeAttack" in ch else "Assembly-CSharp.dll|AttackLastTarget"
                bf = {f.name for f in self.sn_lay.fields(base)} | {"creature", "swimBehaviour"}
                (melee if base.endswith("MeleeAttack") else attack).append(
                    {"bzClass": short(kk), "ref": self.ref(orig, conv, Ref(0, pid)), "extra": self.extras(orig, conv, val, bf)})
            # sounds: stripped or substituted components (their sound fields are gone in SN)
            if not kept or orig.cls(pid) != conv.cls(pid):
                own = {}
                for f, x in val.items():
                    if isinstance(x, Ref) and not x.null:
                        s = self.sound_of(orig, x)
                        if s:
                            own[f] = s
                if own:
                    sfx_mgr = "sfx" in short(kk).lower()
                    for f, s in own.items():
                        if sfx_mgr or f not in sounds:
                            sounds[f] = dict(s, source=short(kk))
                    tuning[short(kk)] = {f: x for f, x in val.items() if isinstance(x, (bool, int, float))}
        for w in wander + anims + actions:
            w["list"] = "walk" if w["pid"] in walk_ids else ("swim" if w["pid"] in swim_ids else None)
            w["pid"] = str(w["pid"])
        for w in wander + anims:
            del w["pid"]
        if actions:
            e["actions"] = actions
        if components:
            e["components"] = components
        if e.get("classId") in self.tech_types:
            e["techType"] = self.tech_types[e["classId"]]
        if anims:
            e["playAnimations"] = anims
        if melee:
            e["melee"] = melee
        if attack:
            e["attack"] = attack
        if wander:
            e["wander"] = wander
        if sounds:
            e["sounds"] = dict(sorted(sounds.items()))
            e["soundTuning"] = tuning
        e["stripped"] = sorted(stripped)
        return e

    def bundle(self, name: str, conv_dir: Path, dive_out: list | None = None):
        out = []
        cpath = conv_dir / "bundles" / name
        if not cpath.is_file():
            return out, "converted bundle missing"
        conv_nodes = {node_key(n): d for n, d in read_serialized_nodes(cpath)}
        for n, d in read_serialized_nodes(self.bz_aa / name):
            if n.endswith((".resS", ".resource")):
                continue
            orig = FileView(SFileRW(d, n), self.index)
            creatures = [pid for pid, o in orig.objs.items() if orig.cid(pid) == C_MONOBEHAVIOUR
                         and orig.cls(pid) and CREATURE in chain(self.lay, orig.cls(pid))]
            dives = [pid for pid in orig.objs if orig.cid(pid) == C_MONOBEHAVIOUR
                     and (orig.cls(pid) or "").endswith("|CreatureDivePoint")]
            if not creatures and not dives:
                continue
            cd = conv_nodes.get(node_key(n))
            if cd is None:
                return out, f"node {n} missing in converted bundle"
            conv = FileView(SFileRW(cd, n), self.index)
            for pid in creatures:
                out.append(self.prefab(name, orig, conv, pid))
            if dive_out is not None:
                for pid in dives:
                    dp = self.dive_point(name, orig, conv, pid)
                    if dp:
                        dive_out.append(dp)
        return out, None


def creature_data(decomp: Path) -> dict:
    """BZ CreatureData's behaviourTypeList / creatureTypeList (names) and the BZ TechType values of the names used.
    Facts read from the user's own decompile (git-ignored); only names and numbers are written."""
    cd, tt = decomp / "CreatureData.cs", decomp / "TechType.cs"
    if not cd.is_file() or not tt.is_file():
        return {}
    src = cd.read_text(encoding="utf-8", errors="replace")
    values = {m.group(1): int(m.group(2)) for m in re.finditer(r"^\s*(\w+)\s*=\s*(-?\d+)\s*,?\s*$",
                                                              tt.read_text(encoding="utf-8", errors="replace"), re.M)}
    i = src.find("creatureTypeList")
    beh_src, cre_src = (src[:i], src[i:]) if i >= 0 else (src, "")
    beh = {m.group(1): m.group(2) for m in re.finditer(r"TechType\.(\w+)\s*,\s*BehaviourType\.(\w+)", beh_src)}
    cre = {m.group(1): m.group(2) for m in re.finditer(r"TechType\.(\w+)\s*,\s*TechType\.(\w+)", cre_src)}
    used = set(beh) | set(cre) | set(cre.values())
    return {"behaviourTypes": beh, "creatureTypes": cre,
            "techTypeValues": {n: values[n] for n in sorted(used) if n in values}}


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sn", type=Path, default=DEFAULT_SN)
    ap.add_argument("--bz", type=Path, default=DEFAULT_BZ)
    ap.add_argument("--sn-layouts", type=Path, default=Path("reports/layouts/sn.json"))
    ap.add_argument("--bz-layouts", type=Path, default=Path("reports/layouts/bz.json"))
    ap.add_argument("--converted", type=Path, help="convert_bz_bundles.py output folder (default <SN>/" + str(PLUGIN_REL / "data/bz_aa") + ")")
    ap.add_argument("--out", type=Path, help="default <SN>/" + str(PLUGIN_REL / "data/bz_creatures/bz_creatures.json"))
    ap.add_argument("--only", nargs="*", help="bundle name prefixes (e.g. snowstalker penguin)")
    ap.add_argument("--bz-decomp", type=Path, default=Path("decomp/bz"),
                    help="BZ decompile (CreatureData.cs, TechType.cs) for the creatureData tables; skipped when missing")
    a = ap.parse_args()
    conv_dir = a.converted or (a.sn / PLUGIN_REL / "data" / "bz_aa")
    out = a.out or (a.sn / PLUGIN_REL / "data" / "bz_creatures" / "bz_creatures.json")
    plugin = a.sn / PLUGIN_REL
    if (is_inside(out, a.sn) and not is_inside(out, plugin)) or is_inside(out, a.bz):
        sys.exit(f"refusing to write inside a game install outside the plugin folder: {out}")
    conv = json.loads((conv_dir / "converted.json").read_text(encoding="utf-8"))
    names = sorted(conv.get("bundles", {}))
    if a.only:
        names = [n for n in names if any(n.startswith(p) for p in a.only)]
    ex = Extractor(a)
    entries, errors, dives = [], {}, []
    for n in names:
        if ".prefab_" not in n:
            continue
        st = conv["bundles"][n]
        if not st.get("classes_substituted") and not st.get("classes_stripped"):
            continue
        try:
            es, err = ex.bundle(n, conv_dir, dives)
        except Exception as e:   # one bad bundle must not stop the export
            es, err = [], f"{type(e).__name__}: {e}"
        if err:
            errors[n] = err
        entries += es
    by_id = {}
    for e in entries:
        key = e.get("classId") or ("name:" + e["name"])
        by_id[key] = e
    meta = {"format": "t2w-bz-creatures/1", "tool": "tools/extract_bz_creatures.py",
            "note": "BZ creature tuning lost in conversion; refs are {path below root, type in the converted bundle, index}",
            "count": len(by_id), "errors": errors, "creatures": by_id,
            "divePoints": {d.get("classId") or ("name:" + d["name"]): d for d in dives},
            "creatureData": creature_data(a.bz_decomp)}
    for p in (out, Path("reports/bz_creatures/bz_creatures.json")):
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(json.dumps(meta, indent=1), encoding="utf-8")
    summary = {e["name"]: {"swimWalk": "swimWalk" in e, "landGravity": "landGravity" in e, "sounds": len(e.get("sounds", {})),
                            "wander": len(e.get("wander", [])), "melee": [m["bzClass"] for m in e.get("melee", [])]}
               for e in by_id.values()}
    print(json.dumps(summary, indent=1))
    print(f"{len(by_id)} creatures, {len(dives)} dive points, "
          f"{len(meta['creatureData'].get('behaviourTypes', {}))} BZ behaviour types, {len(errors)} errors -> {out}")
    for n, err in list(errors.items())[:10]:
        print("  error", n, err)


if __name__ == "__main__":
    main()
