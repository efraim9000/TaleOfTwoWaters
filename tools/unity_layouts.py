"""Read, write and convert MonoBehaviour / ScriptableObject data of Unity 2019.4 bundles without type trees.

Layouts come from tools/LayoutDump (one JSON per game, derived from the game's Managed assemblies). This module turns
them into field lists and interprets them:

  parse(data, key)        script data bytes -> (header, value tree); raises LayoutError unless the parse consumes the
                          object's bytes exactly (the oracle used to validate a layout)
  write(header, value, key) -> bytes
  Converter(src, dst).convert_value(...)  maps a value tree from one game's layout to the other's by field name
                          ([FormerlySerializedAs] names on either side count as matches)

Binary rules (Unity 2019.4, checked by the oracle in tools/convert_bz_bundles.py --oracle):
  * script fields follow each other with no padding, except: after a field smaller than 4 bytes (bool, byte, short,
    char, small enum if not widened) the stream is aligned to 4; strings and arrays are aligned to 4 after their data
  * string = int32 byte length + UTF-8 bytes; array/List<T> = int32 count + elements (small primitive elements packed)
  * PPtr = int32 fileID + int64 pathID; enums are stored as their underlying type (a byte enum array is packed)
  * custom [Serializable] classes and structs are written inline, field by field, never null
  * MonoBehaviour header: m_GameObject PPtr, m_Enabled uint8 (aligned), m_Script PPtr, m_Name string
Built-in Unity types have the fixed layouts in BUILTINS.
"""
from __future__ import annotations

import json
import struct
from pathlib import Path


class LayoutError(Exception):
    pass


ENUM_AS_I32 = False   # enums use their underlying type (byte enums in arrays are packed u8)
MAX_DEPTH = 7          # nesting of custom classes Unity serializes (deeper class fields are skipped)

PRIM = {  # code -> (struct fmt, size)
    "bool": ("B", 1), "i8": ("b", 1), "u8": ("B", 1), "i16": ("h", 2), "u16": ("H", 2), "char": ("H", 2),
    "i32": ("i", 4), "u32": ("I", 4), "i64": ("q", 8), "u64": ("Q", 8), "f32": ("f", 4), "f64": ("d", 8),
}
INT_CODES = {"bool", "i8", "u8", "i16", "u16", "char", "i32", "u32", "i64", "u64"}


class Ref:
    """PPtr value."""
    __slots__ = ("fid", "pid")

    def __init__(self, fid: int, pid: int):
        self.fid, self.pid = fid, pid

    def __repr__(self):
        return f"PPtr({self.fid},{self.pid})"

    @property
    def null(self) -> bool:
        return self.fid == 0 and self.pid == 0


class Field:
    __slots__ = ("name", "node", "align", "fsa", "default")

    def __init__(self, name, node, align, fsa=(), default=None):
        self.name, self.node, self.align, self.fsa, self.default = name, node, align, tuple(fsa), default


# node kinds: ("prim", code) ("str",) ("pptr",) ("arr", elem) ("cls", key) ("enum", key, code) ("mref",)
def _f(name, node, align=False):
    return Field(name, node, align)


P = lambda c: ("prim", c)  # noqa: E731
F32, I32, U32, U16, U8 = P("f32"), P("i32"), P("u32"), P("u16"), P("u8")
_COLOR = ("cls", "builtin:Color")
_V2, _V3, _V3I = ("cls", "builtin:Vector2"), ("cls", "builtin:Vector3"), ("cls", "builtin:Vector3Int")
_RO = ("cls", "builtin:RectOffset")

BUILTINS: dict[str, list[Field]] = {
    "Vector2": [_f(n, F32) for n in "xy"],
    "Vector3": [_f(n, F32) for n in "xyz"],
    "Vector4": [_f(n, F32) for n in "xyzw"],
    "Quaternion": [_f(n, F32) for n in "xyzw"],
    "Vector2Int": [_f("m_X", I32), _f("m_Y", I32)],
    "Vector3Int": [_f("m_X", I32), _f("m_Y", I32), _f("m_Z", I32)],
    "Color": [_f(n, F32) for n in "rgba"],
    "Color32": [_f("rgba", U32)],
    "Rect": [_f(n, F32) for n in ("x", "y", "width", "height")],
    "RectInt": [_f(n, I32) for n in ("x", "y", "width", "height")],
    "Bounds": [_f("m_Center", _V3), _f("m_Extent", _V3)],
    "BoundsInt": [_f("m_Position", _V3I), _f("m_Size", _V3I)],
    "Matrix4x4": [_f(f"e{i}{j}", F32) for j in range(4) for i in range(4)],
    "LayerMask": [_f("m_Bits", U32)],
    "Keyframe": [_f("time", F32), _f("value", F32), _f("inSlope", F32), _f("outSlope", F32),
                 _f("weightedMode", I32), _f("inWeight", F32), _f("outWeight", F32)],
    "AnimationCurve": [_f("m_Curve", ("arr", ("cls", "builtin:Keyframe"))), _f("m_PreInfinity", I32),
                       _f("m_PostInfinity", I32), _f("m_RotationOrder", I32)],
    "Gradient": [_f(f"key{i}", _COLOR) for i in range(8)] + [_f(f"ctime{i}", U16) for i in range(8)]
                + [_f(f"atime{i}", U16) for i in range(8)]
                + [_f("m_Mode", I32), _f("m_NumColorKeys", U8), _f("m_NumAlphaKeys", U8, True)],
    "RectOffset": [_f(n, I32) for n in ("m_Left", "m_Right", "m_Top", "m_Bottom")],
    # player data: no m_ScaledBackgrounds (checked on LargeWorldStreamerGUI / Player in both games' main.unity)
    "GUIStyleState": [_f("m_Background", ("pptr",)), _f("m_TextColor", _COLOR)],
    "GUIStyle": [_f("m_Name", ("str",))]
                + [_f(n, ("cls", "builtin:GUIStyleState")) for n in (
                    "m_Normal", "m_Hover", "m_Active", "m_Focused", "m_OnNormal", "m_OnHover", "m_OnActive",
                    "m_OnFocused")]
                + [_f(n, _RO) for n in ("m_Border", "m_Margin", "m_Padding", "m_Overflow")]
                + [_f("m_Font", ("pptr",)), _f("m_FontSize", I32), _f("m_FontStyle", I32), _f("m_Alignment", I32),
                   _f("m_WordWrap", P("bool")), _f("m_RichText", P("bool"), True), _f("m_TextClipping", I32),
                   _f("m_ImagePosition", I32), _f("m_ContentOffset", _V2), _f("m_FixedWidth", F32),
                   _f("m_FixedHeight", F32), _f("m_StretchWidth", P("bool")), _f("m_StretchHeight", P("bool"), True)],
    "Hash128": [_f(f"bytes[{i}]", U8) for i in range(16)],
    "PropertyName": [_f("id", ("str",))],
    "ExposedReference": [_f("exposedName", ("str",)), _f("defaultValue", ("pptr",))],
    "SphericalHarmonicsL2": [_f(f"sh[{i:2d}]", F32) for i in range(27)],
}
BUILTIN_DEFAULTS = {
    "AnimationCurve": {"m_Curve": [], "m_PreInfinity": 2, "m_PostInfinity": 2, "m_RotationOrder": 4},
    "Gradient": {**{f"key{i}": {"r": 1.0, "g": 1.0, "b": 1.0, "a": 1.0} for i in range(8)},
                 **{f"ctime{i}": 0 for i in range(8)}, **{f"atime{i}": 0 for i in range(8)},
                 "ctime1": 65535, "atime1": 65535, "m_Mode": 0, "m_NumColorKeys": 2, "m_NumAlphaKeys": 2},
    "Quaternion": {"x": 0.0, "y": 0.0, "z": 0.0, "w": 0.0},
}


def _small(node) -> bool:
    if node[0] == "prim":
        return PRIM[node[1]][1] < 4
    if node[0] == "enum":
        return not ENUM_AS_I32 and PRIM[node[2]][1] < 4
    return False


class Layouts:
    """One game's layouts (LayoutDump JSON)."""

    def __init__(self, path: Path):
        j = json.loads(Path(path).read_text(encoding="utf-8"))
        self.path = Path(path)
        self.raw_classes = j["classes"]
        self.raw_types = j["types"]
        self.enums = j["enums"]
        self._fields: dict[str, list[Field]] = {}
        self.by_name: dict[str, list[str]] = {}
        for k in self.raw_classes:
            self.by_name.setdefault(k.split("|", 1)[1], []).append(k)

    def has_class(self, key: str) -> bool:
        return key in self.raw_classes

    def node(self, t) -> tuple:
        if isinstance(t, str):
            return ("str",) if t == "string" else ("prim", t)
        k = t["k"]
        if k == "pptr":   # (kind, short class name as in Unity's type tree, declared full name)
            return ("pptr", t["t"].rsplit(".", 1)[-1].split("`")[0], t["t"])
        if k == "array":
            return ("arr", self.node(t["e"]))
        if k == "class":
            return ("cls", t["t"])
        if k == "builtin":
            return ("cls", "builtin:" + t["t"])
        if k == "enum":
            return ("enum", t["t"], t["u"])
        if k == "managedref":
            return ("mref",)
        raise LayoutError(f"unknown descriptor {t}")

    def fields(self, key: str) -> list[Field]:
        """Field list of a script class key ('Asm.dll|Ns.Class'), a custom type key or 'builtin:Name'."""
        fl = self._fields.get(key)
        if fl is not None:
            return fl
        if key.startswith("builtin:"):
            fl = BUILTINS.get(key[8:])
            if fl is None:
                raise LayoutError(f"no layout for built-in type {key[8:]}")
        else:
            raw = self.raw_classes.get(key) or self.raw_types.get(key)
            if raw is None:
                raise LayoutError(f"no layout for {key}")
            fl = []
            for f in raw["fields"]:
                n = self.node(f["t"])
                fl.append(Field(f["n"], n, _small(n), f.get("fsa", ()), f.get("def")))
        self._fields[key] = fl
        return fl

    # ------------------------------------------------------------------ parsing

    def parse(self, data: bytes, key: str):
        r = _Reader(data)
        hdr = {"m_GameObject": r.pptr(), "m_Enabled": r.u8()}
        r.align()
        hdr["m_Script"] = r.pptr()
        hdr["m_Name"] = r.string()
        val = self._read_fields(r, key, 1)
        if r.p != len(data):
            raise LayoutError(f"{key}: parse consumed {r.p} of {len(data)} bytes")
        return hdr, val

    def _read_fields(self, r, key, depth):
        out = {}
        for f in self.fields(key):
            out[f.name] = self._read(r, f.node, depth)
            if f.align:
                r.align()
        return out

    def _read(self, r, node, depth):
        k = node[0]
        if k == "prim":
            return r.prim(node[1])
        if k == "str":
            return r.string()
        if k == "pptr":
            return r.pptr()
        if k == "enum":
            return r.prim("i32" if ENUM_AS_I32 else node[2])
        if k == "cls":
            if depth > MAX_DEPTH and not node[1].startswith("builtin:"):
                return {}
            return self._read_fields(r, node[1], depth + 1)
        if k == "arr":
            n = r.count()
            e = node[1]
            if e[0] == "prim" or (e[0] == "enum"):
                code = e[1] if e[0] == "prim" else ("i32" if ENUM_AS_I32 else e[2])
                v = r.prims(code, n)
            else:
                v = [self._read(r, e, depth) for _ in range(n)]
            r.align()
            return v
        raise LayoutError(f"cannot read {node}")

    # ------------------------------------------------------------------ writing

    def write(self, hdr, val, key) -> bytes:
        w = bytearray()
        _wpptr(w, hdr["m_GameObject"])
        w += struct.pack("<B", hdr["m_Enabled"])
        _walign(w)
        _wpptr(w, hdr["m_Script"])
        _wstr(w, hdr["m_Name"])
        self._write_fields(w, key, val, 1)
        return bytes(w)

    def _write_fields(self, w, key, val, depth):
        for f in self.fields(key):
            self._write(w, f.node, val[f.name], depth)
            if f.align:
                _walign(w)

    def _write(self, w, node, v, depth):
        k = node[0]
        if k == "prim":
            w += struct.pack("<" + PRIM[node[1]][0], v)
        elif k == "str":
            _wstr(w, v)
        elif k == "pptr":
            _wpptr(w, v)
        elif k == "enum":
            w += struct.pack("<" + PRIM["i32" if ENUM_AS_I32 else node[2]][0], v)
        elif k == "cls":
            if depth > MAX_DEPTH and not node[1].startswith("builtin:"):
                return
            self._write_fields(w, node[1], v, depth + 1)
        elif k == "arr":
            w += struct.pack("<i", len(v))
            e = node[1]
            if e[0] in ("prim", "enum"):
                code = e[1] if e[0] == "prim" else ("i32" if ENUM_AS_I32 else e[2])
                w += struct.pack(f"<{len(v)}{PRIM[code][0]}", *v)
            else:
                for x in v:
                    self._write(w, e, x, depth)
            _walign(w)
        else:
            raise LayoutError(f"cannot write {node}")

    # ------------------------------------------------------------------ defaults

    def default(self, node, fdef=None, depth=1):
        k = node[0]
        if k == "prim":
            if fdef is None:
                return False if node[1] == "bool" else (0.0 if node[1] in ("f32", "f64") else 0)
            if node[1] == "bool":
                return bool(fdef)
            return float(fdef) if node[1] in ("f32", "f64") else int(fdef)
        if k == "enum":
            return int(fdef) if isinstance(fdef, (int, float)) else 0
        if k == "str":
            return fdef if isinstance(fdef, str) else ""
        if k == "pptr":
            return Ref(0, 0)
        if k == "arr":
            return []
        if k == "cls":
            key = node[1]
            if depth > MAX_DEPTH and not key.startswith("builtin:"):
                return {}
            out = {f.name: self.default(f.node, f.default, depth + 1) for f in self.fields(key)}
            if key.startswith("builtin:"):
                out.update(BUILTIN_DEFAULTS.get(key[8:], {}))
                if isinstance(fdef, list):
                    names = [f.name for f in self.fields(key)]
                    for n, x in zip(names, fdef):
                        out[n] = float(x)
            return out
        raise LayoutError(f"no default for {node}")


class _Reader:
    __slots__ = ("d", "p", "n")

    def __init__(self, d: bytes):
        self.d, self.p, self.n = d, 0, len(d)

    def _need(self, k):
        if self.p + k > self.n:
            raise LayoutError(f"read past end ({self.p}+{k} > {self.n})")

    def prim(self, code):
        fmt, size = PRIM[code]
        self._need(size)
        v, = struct.unpack_from("<" + fmt, self.d, self.p)
        self.p += size
        return v

    def prims(self, code, n):
        fmt, size = PRIM[code]
        self._need(size * n)
        v = list(struct.unpack_from(f"<{n}{fmt}", self.d, self.p))
        self.p += size * n
        return v

    def u8(self):
        return self.prim("u8")

    def align(self):
        self.p = (self.p + 3) & ~3
        if self.p > self.n:
            raise LayoutError("align past end")

    def count(self):
        n = self.prim("i32")
        if n < 0 or n > self.n - self.p:
            raise LayoutError(f"implausible count {n} at {self.p - 4}")
        return n

    def string(self):
        n = self.count()
        s = self.d[self.p:self.p + n]
        self.p += n
        self.align()
        return s.decode("utf-8", "surrogateescape")

    def pptr(self):
        self._need(12)
        fid, pid = struct.unpack_from("<iq", self.d, self.p)
        self.p += 12
        return Ref(fid, pid)


def _walign(w):
    w += b"\0" * (-len(w) % 4)


def _wstr(w, s):
    b = s.encode("utf-8", "surrogateescape")
    w += struct.pack("<i", len(b)) + b
    _walign(w)


def _wpptr(w, r):
    w += struct.pack("<iq", r.fid, r.pid)


# ---------------------------------------------------------------------- conversion

class Converter:
    """Maps value trees from src layouts to dst layouts. remap(Ref) -> Ref lets the caller null removed objects."""

    def __init__(self, src: Layouts, dst: Layouts):
        self.src, self.dst = src, dst
        self._enum_maps: dict[str, dict[int, int] | None] = {}
        self.stats = {"fields_defaulted": 0, "fields_type_changed": 0}

    def _enum_map(self, key):
        if key not in self._enum_maps:
            a, b = self.src.enums.get(key), self.dst.enums.get(key)
            m = None
            if a and b and not a.get("flags"):
                inv = {}
                for name, v in a["v"].items():
                    inv.setdefault(v, name)
                m = {v: b["v"][n] for v, n in inv.items() if n in b["v"] and b["v"][n] != v}
            self._enum_maps[key] = m or None
        return self._enum_maps[key]

    def convert_class(self, skey, dkey, val, remap, depth=1):
        sfields = self.src.fields(skey)
        by = {f.name: f for f in sfields}
        for f in sfields:
            for n in f.fsa:
                by.setdefault(n, f)
        out = {}
        for f in self.dst.fields(dkey):
            sf = by.get(f.name)
            if sf is None:
                for n in f.fsa:
                    sf = by.get(n)
                    if sf is not None:
                        break
            if sf is None or sf.name not in val:
                out[f.name] = self.dst.default(f.node, f.default, depth + 1)
                self.stats["fields_defaulted"] += 1
                continue
            out[f.name] = self.convert(sf.node, f.node, val[sf.name], remap, depth + 1, f.default)
        return out

    def convert(self, sn, dn, v, remap, depth, fdef=None):
        sk, dk = sn[0], dn[0]
        num = ("prim", "enum")
        if sk in num and dk in num:
            if sk == "enum" and dk == "enum" and sn[1] == dn[1]:
                m = self._enum_map(sn[1])
                if m:
                    v = m.get(v, v)
            if dk == "prim" and dn[1] in ("f32", "f64"):
                return float(v)
            if dk == "prim" and dn[1] == "bool":
                return bool(v)
            v = int(v)
            code = dn[1] if dk == "prim" else ("i32" if ENUM_AS_I32 else dn[2])
            if sk != dk or sn[-1] != dn[-1]:
                self.stats["fields_type_changed"] += 1
                bits = PRIM[code][1] * 8
                if code in ("u8", "u16", "u32", "u64", "char"):
                    v &= (1 << bits) - 1
                else:
                    v = (v + (1 << (bits - 1))) % (1 << bits) - (1 << (bits - 1))
            return v
        if sk == dk == "str":
            return v
        if sk == dk == "pptr":
            return remap(v)
        if sk == dk == "arr":
            return [self.convert(sn[1], dn[1], x, remap, depth, None) for x in v]
        if sk == dk == "cls":
            if depth > MAX_DEPTH and not dn[1].startswith("builtin:"):
                return {}
            if sn[1].startswith("builtin:") or dn[1].startswith("builtin:"):
                if sn[1] == dn[1]:
                    return _remap_tree(v, remap)
            else:
                return self.convert_class(sn[1], dn[1], v, remap, depth)
        self.stats["fields_type_changed"] += 1
        return self.dst.default(dn, fdef, depth)


def _remap_tree(v, remap):
    if isinstance(v, Ref):
        return remap(v)
    if isinstance(v, dict):
        return {k: _remap_tree(x, remap) for k, x in v.items()}
    if isinstance(v, list):
        return [_remap_tree(x, remap) for x in v]
    return v


def remap_refs(layouts: Layouts, key: str, val, remap):
    """Same-layout value tree with every PPtr passed through remap (for nulling references to removed objects)."""
    return _remap_tree(val, remap)


def typed_refs(lay: Layouts, key: str, val, check, depth=1, path=""):
    """Walk a value tree with its layout; every PPtr is replaced by check(ref, declared full type name, field path)."""
    out = {}
    for f in lay.fields(key):
        p = f"{path}.{f.name}" if path else f.name
        out[f.name] = _typed(lay, f.node, val[f.name], check, depth, p)
    return out


def _typed(lay, node, v, check, depth, path):
    k = node[0]
    if k == "pptr":
        return check(v, node[2] if len(node) > 2 else "UnityEngine.Object", path)
    if k == "arr":
        if node[1][0] in ("prim", "enum", "str"):
            return v
        return [_typed(lay, node[1], x, check, depth, path + "[]") for x in v]
    if k == "cls":
        if depth > MAX_DEPTH and not node[1].startswith("builtin:"):
            return v
        return typed_refs(lay, node[1], v, check, depth + 1, path)
    return v


def declared_type_changes(src: Layouts, dst: Layouts, key: str, depth=1, path=""):
    """[(field path, src type, dst type)] for same-named fields whose declared type differs (PPtr targets, custom
    types, primitives, enums), recursing into same-named custom fields."""
    out = []
    sf = {f.name: f for f in src.fields(key)} if key.startswith("builtin:") or src.has_class(key) or key in src.raw_types else {}
    for f in dst.fields(key) if (key.startswith("builtin:") or dst.has_class(key) or key in dst.raw_types) else []:
        g = sf.get(f.name)
        if g is None:
            continue
        p = f"{path}.{f.name}" if path else f.name
        out += _decl_diff(src, dst, g.node, f.node, depth, p)
    return out


def _desc(n):
    k = n[0]
    if k == "pptr":
        return "PPtr<" + (n[2] if len(n) > 2 else "Object") + ">"
    if k == "arr":
        return _desc(n[1]) + "[]"
    if k in ("cls", "enum"):
        return n[1].split("|")[-1]
    if k == "prim":
        return n[1]
    return k


def _decl_diff(src, dst, a, b, depth, p):
    if a[0] == "arr" and b[0] == "arr":
        return _decl_diff(src, dst, a[1], b[1], depth, p + "[]")
    if a[0] == "cls" and b[0] == "cls" and a[1] == b[1] and not a[1].startswith("builtin:") and depth <= MAX_DEPTH:
        if a[1] in src.raw_types and a[1] in dst.raw_types:
            return declared_type_changes(src, dst, a[1], depth + 1, p)
        return []
    if _desc(a) != _desc(b):
        return [(p, _desc(a), _desc(b))]
    return []
