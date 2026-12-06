"""Minimal, read-only reader for Unity 2019.4 serialized files (format version 21, no type trees).

Standard library only. It covers just what the pipeline needs: the object table, externals, and fixed
layouts for GameObject, MonoScript, MonoBehaviour headers, Material and Texture2D as Unity 2019.4 writes
them. Layouts are hardcoded because shipped game files strip type trees. Every reader sanity-checks
what it decodes and raises FormatError instead of guessing.
"""
from __future__ import annotations

import struct
from dataclasses import dataclass, field
from pathlib import Path

CLASS_GAMEOBJECT = 1
CLASS_MATERIAL = 21
CLASS_TEXTURE2D = 28
CLASS_MONOBEHAVIOUR = 114
CLASS_MONOSCRIPT = 115


class FormatError(Exception):
    pass


@dataclass
class ObjectInfo:
    path_id: int
    offset: int  # absolute offset in file
    size: int
    class_id: int
    script_type_index: int


@dataclass
class PPtr:
    file_id: int
    path_id: int

    @property
    def is_null(self) -> bool:
        return self.file_id == 0 and self.path_id == 0


class Reader:
    def __init__(self, data: bytes, pos: int = 0, end: int | None = None):
        self.d, self.p, self.base = data, pos, pos
        self.end = len(data) if end is None else end

    def _take(self, fmt: str):
        n = struct.calcsize(fmt)
        if self.p + n > self.end:
            raise FormatError(f"read past object end at {self.p}")
        v = struct.unpack_from(fmt, self.d, self.p)
        self.p += n
        return v[0] if len(v) == 1 else v

    def i8(self): return self._take("<b")
    def u8(self): return self._take("<B")
    def boolean(self): return self.u8() != 0
    def i16(self): return self._take("<h")
    def i32(self): return self._take("<i")
    def u32(self): return self._take("<I")
    def i64(self): return self._take("<q")
    def f32(self): return self._take("<f")

    def align(self, n: int = 4):
        self.p = self.base + ((self.p - self.base + n - 1) // n) * n

    def bytes_(self, n: int) -> bytes:
        if n < 0 or self.p + n > self.end:
            raise FormatError(f"bad byte count {n} at {self.p}")
        b = self.d[self.p:self.p + n]
        self.p += n
        return b

    def string(self, limit: int = 1 << 16) -> str:
        n = self.i32()
        if n < 0 or n > limit:
            raise FormatError(f"implausible string length {n} at {self.p - 4}")
        s = self.bytes_(n).decode("utf-8", "replace")
        self.align()
        return s

    def pptr(self) -> PPtr:
        return PPtr(self.i32(), self.i64())

    def count(self, limit: int = 1 << 20) -> int:
        n = self.i32()
        if n < 0 or n > limit:
            raise FormatError(f"implausible array length {n} at {self.p - 4}")
        return n


def _cstr(d: bytes, p: int) -> tuple[str, int]:
    e = d.index(b"\0", p)
    return d[p:e].decode("utf-8", "replace"), e + 1


class SerializedFile:
    """One .assets file. Objects are read lazily; externals are resolved relative to the same folder."""

    def __init__(self, path: Path, data: bytes | None = None):
        """path: the file on disk, or (with data) a name for an in-memory file such as a bundle's CAB node."""
        self.path = Path(path)
        self.data = self.path.read_bytes() if data is None else data
        d = self.data
        _msize, _fsize, self.version, self.data_offset = struct.unpack_from(">IIII", d, 0)
        if self.version != 21:
            raise FormatError(f"{path.name}: serialized format {self.version}, reader supports 21 (Unity 2019.4)")
        if d[16] != 0:
            raise FormatError(f"{path.name}: big-endian files not supported")
        p = 20
        self.unity_version, p = _cstr(d, p)
        _platform, = struct.unpack_from("<i", d, p); p += 4
        type_tree = d[p]; p += 1
        if type_tree:
            raise FormatError(f"{path.name}: has type trees; this reader expects stripped files")
        ntypes, = struct.unpack_from("<i", d, p); p += 4
        self.types: list[tuple[int, int]] = []
        for _ in range(ntypes):
            cid, _stripped, sti = struct.unpack_from("<iBh", d, p); p += 7
            if cid == CLASS_MONOBEHAVIOUR:
                p += 16  # script id
            p += 16  # old type hash
            self.types.append((cid, sti))
        nobj, = struct.unpack_from("<i", d, p); p += 4
        self.objects: dict[int, ObjectInfo] = {}
        for _ in range(nobj):
            p = (p + 3) & ~3
            pid, start, size, tidx = struct.unpack_from("<qIIi", d, p); p += 20
            cid, sti = self.types[tidx]
            self.objects[pid] = ObjectInfo(pid, self.data_offset + start, size, cid, sti)
        nscript, = struct.unpack_from("<i", d, p); p += 4
        for _ in range(nscript):
            p += 4
            p = (p + 3) & ~3
            p += 8
        next_, = struct.unpack_from("<i", d, p); p += 4
        self.externals: list[str] = []
        for _ in range(next_):
            _, p = _cstr(d, p)
            p += 16 + 4
            name, p = _cstr(d, p)
            self.externals.append(name)

    def reader(self, obj: ObjectInfo) -> Reader:
        return Reader(self.data, obj.offset, obj.offset + obj.size)

    def of_class(self, class_id: int) -> list[ObjectInfo]:
        return [o for o in self.objects.values() if o.class_id == class_id]


class AssetDir:
    """A game's *_Data folder: opens serialized files on demand and resolves PPtrs across them."""

    def __init__(self, data_dir: Path):
        self.dir = Path(data_dir)
        self._files: dict[str, SerializedFile | None] = {}

    def open(self, name: str) -> SerializedFile | None:
        key = name.lower()
        if key not in self._files:
            p = self.dir / Path(name).name
            try:
                self._files[key] = SerializedFile(p) if p.is_file() else None
            except FormatError:
                self._files[key] = None
        return self._files[key]

    def resolve(self, owner: SerializedFile, ptr: PPtr) -> tuple[SerializedFile, ObjectInfo] | None:
        if ptr.is_null:
            return None
        f = owner if ptr.file_id == 0 else (
            self.open(owner.externals[ptr.file_id - 1]) if ptr.file_id - 1 < len(owner.externals) else None)
        if f is None or ptr.path_id not in f.objects:
            return None
        return f, f.objects[ptr.path_id]


# ---------- object layouts (Unity 2019.4) ----------

def read_name(f: SerializedFile, o: ObjectInfo) -> str:
    """m_Name for named objects (Material, Texture2D, MonoScript...): first field."""
    return f.reader(o).string()


def read_gameobject(f: SerializedFile, o: ObjectInfo) -> dict:
    r = f.reader(o)
    comps = [r.pptr() for _ in range(r.count(4096))]
    layer = r.u32()
    name = r.string()
    return {"components": comps, "layer": layer, "name": name}


def read_monoscript(f: SerializedFile, o: ObjectInfo) -> dict:
    r = f.reader(o)
    name = r.string()
    r.i32()          # m_ExecutionOrder
    r.bytes_(16)     # m_PropertiesHash
    cls = r.string()
    ns = r.string()
    asm = r.string()
    return {"name": name, "class": cls, "namespace": ns, "assembly": asm}


def read_monobehaviour_header(f: SerializedFile, o: ObjectInfo) -> tuple[dict, Reader]:
    """Returns the MonoBehaviour base fields and a reader positioned at the first script field."""
    r = f.reader(o)
    go = r.pptr()
    enabled = r.u8()
    r.align()
    script = r.pptr()
    name = r.string()
    return {"gameobject": go, "enabled": enabled, "script": script, "name": name}, r


def read_material(f: SerializedFile, o: ObjectInfo) -> dict:
    r = f.reader(o)
    m = {"name": r.string(), "shader": r.pptr(), "keywords": r.string()}
    r.u32()                      # m_LightmapFlags
    r.boolean(); r.boolean()     # m_EnableInstancingVariants, m_DoubleSidedGI
    r.align()
    m["render_queue"] = r.i32()
    m["tags"] = {r.string(): r.string() for _ in range(r.count(1024))}
    m["disabled_passes"] = [r.string() for _ in range(r.count(1024))]
    tex = {}
    for _ in range(r.count(1024)):
        k = r.string()
        tex[k] = {"texture": r.pptr(), "scale": (r.f32(), r.f32()), "offset": (r.f32(), r.f32())}
    m["textures"] = tex
    m["floats"] = {r.string(): r.f32() for _ in range(r.count(4096))}
    m["colors"] = {}
    for _ in range(r.count(4096)):
        k = r.string()
        m["colors"][k] = (r.f32(), r.f32(), r.f32(), r.f32())
    if r.p != r.end:
        raise FormatError(f"Material '{m['name']}': {r.end - r.p} unread bytes (layout mismatch)")
    return m


def read_texture2d(f: SerializedFile, o: ObjectInfo) -> dict:
    r = f.reader(o)
    t = {"name": r.string()}
    r.i32(); r.boolean()          # m_ForcedFallbackFormat, m_DownscaleFallback
    r.align()
    t["width"], t["height"] = r.i32(), r.i32()
    t["complete_size"] = r.i32()
    t["format"] = r.i32()
    t["mip_count"] = r.i32()
    t["readable"] = r.boolean()
    r.boolean()                   # m_IgnoreMasterTextureLimit (2019.3+)
    r.boolean()                   # m_StreamingMipmaps (2018.2+)
    r.align()
    r.i32()                       # m_StreamingMipmapsPriority
    t["image_count"] = r.i32()
    t["dimension"] = r.i32()
    t["filter"], t["aniso"], t["mip_bias"] = r.i32(), r.i32(), r.f32()
    t["wrap"] = (r.i32(), r.i32(), r.i32())
    t["lightmap_format"] = r.i32()
    t["color_space"] = r.i32()
    n = r.count(1 << 28)
    t["inline_data"] = r.bytes_(n) if n else b""
    r.align()
    t["stream_offset"], t["stream_size"] = r.u32(), r.u32()
    t["stream_path"] = r.string(4096)
    if not (0 < t["width"] <= 16384 and 0 < t["height"] <= 16384 and 0 < t["mip_count"] <= 15):
        raise FormatError(f"Texture2D '{t['name']}': implausible header {t['width']}x{t['height']} mips {t['mip_count']}")
    return t


def texture_bytes(adir: AssetDir, t: dict) -> bytes:
    if t["inline_data"]:
        return t["inline_data"]
    if not t["stream_path"] or not t["stream_size"]:
        raise FormatError(f"Texture2D '{t['name']}': no image data")
    p = adir.dir / Path(t["stream_path"]).name
    with open(p, "rb") as h:
        h.seek(t["stream_offset"])
        b = h.read(t["stream_size"])
    if len(b) != t["stream_size"]:
        raise FormatError(f"Texture2D '{t['name']}': short read from {p.name}")
    return b
