"""Read-only access to Unity 2019.4 AssetBundles (UnityFS) with the standard library.

UnityFS layout (big-endian header): signature, format version, player version, engine version, total size,
compressed/uncompressed block-info sizes, flags. Block info (optionally LZMA/LZ4 compressed, optionally at the end of
the file) lists storage blocks and directory nodes. Blocks are LZ4/LZ4HC (2/3), LZMA (1) or stored (0).

Also: a SerializedFile parser for format 21 that keeps the type table (class id, script type index, script id hash,
old type hash, and the type tree when present), objects, script types and externals.
"""
from __future__ import annotations

import lzma
import struct
from dataclasses import dataclass, field
from pathlib import Path


class BundleError(Exception):
    pass


def lz4_block_decompress(src: bytes, out_size: int) -> bytes:
    dst = bytearray()
    i, n = 0, len(src)
    while i < n:
        token = src[i]; i += 1
        lit = token >> 4
        if lit == 15:
            while True:
                b = src[i]; i += 1
                lit += b
                if b != 255:
                    break
        dst += src[i:i + lit]; i += lit
        if i >= n:
            break
        off = src[i] | (src[i + 1] << 8); i += 2
        ml = token & 15
        if ml == 15:
            while True:
                b = src[i]; i += 1
                ml += b
                if b != 255:
                    break
        ml += 4
        start = len(dst) - off
        if off >= ml:
            dst += dst[start:start + ml]
        else:
            for k in range(ml):
                dst.append(dst[start + k])
    if len(dst) != out_size:
        raise BundleError(f"lz4: got {len(dst)} bytes, expected {out_size}")
    return bytes(dst)


def _decompress(data: bytes, kind: int, out_size: int) -> bytes:
    if kind == 0:
        return data
    if kind in (2, 3):
        return lz4_block_decompress(data, out_size)
    if kind == 1:
        props, dict_size = data[0], struct.unpack_from("<I", data, 1)[0]
        lc, rem = props % 9, props // 9
        lp, pb = rem % 5, rem // 5
        dec = lzma.LZMADecompressor(lzma.FORMAT_RAW, filters=[
            {"id": lzma.FILTER_LZMA1, "dict_size": dict_size, "lc": lc, "lp": lp, "pb": pb}])
        return dec.decompress(data[5:], out_size)
    raise BundleError(f"unknown compression {kind}")


def _cstr(d: bytes, p: int) -> tuple[str, int]:
    e = d.index(b"\0", p)
    return d[p:e].decode("utf-8", "replace"), e + 1


@dataclass
class Node:
    path: str
    offset: int
    size: int
    flags: int


class Bundle:
    def __init__(self, path: Path, header_only: bool = False):
        """header_only: read just the header and directory (nodes, blocks); no data is decompressed."""
        self.path = Path(path)
        if header_only:
            with open(self.path, "rb") as fh:
                d = fh.read(1 << 16)
            try:
                self._parse(d, header_only=True)
                return
            except (struct.error, BundleError, IndexError, ValueError, lzma.LZMAError):
                pass                      # directory larger than the prefix (or at the end): read it all
        d = self.path.read_bytes()
        self._parse(d, header_only)

    def _parse(self, d: bytes, header_only: bool) -> None:
        path = self.path
        sig, p = _cstr(d, 0)
        if sig != "UnityFS":
            raise BundleError(f"{path}: not UnityFS ({sig!r})")
        self.format, = struct.unpack_from(">I", d, p); p += 4
        self.player_version, p = _cstr(d, p)
        self.engine_version, p = _cstr(d, p)
        self.total_size, csize, usize, self.flags = struct.unpack_from(">qIII", d, p); p += 20
        if self.format >= 7:
            p = (p + 15) & ~15
        if (self.flags & 0x80 and len(d) < self.total_size) or (not self.flags & 0x80 and p + csize > len(d)):
            raise BundleError(f"{path}: truncated read")
        if self.flags & 0x80:
            info_raw = d[len(d) - csize:]
        else:
            info_raw = d[p:p + csize]; p += csize
        info = _decompress(info_raw, self.flags & 0x3F, usize)
        q = 16
        nblocks, = struct.unpack_from(">i", info, q); q += 4
        blocks = []
        for _ in range(nblocks):
            u, c, f = struct.unpack_from(">IIH", info, q); q += 10
            blocks.append((u, c, f))
        nnodes, = struct.unpack_from(">i", info, q); q += 4
        self.nodes: list[Node] = []
        for _ in range(nnodes):
            off, size, f = struct.unpack_from(">qqI", info, q); q += 20
            name, q = _cstr(info, q)
            self.nodes.append(Node(name, off, size, f))
        self.blocks = blocks
        self.data_start = ((p + 15) & ~15) if self.flags & 0x200 else p
        if header_only:
            self.data = b""
            return
        if self.flags & 0x200:  # block info needs padding (2019.4+ when set)
            p = (p + 15) & ~15
        raw = bytearray()
        for u, c, f in blocks:
            raw += _decompress(d[p:p + c], f & 0x3F, u)
            p += c
        self.data = bytes(raw)
        self.blocks = blocks

    def file(self, node: Node) -> bytes:
        return self.data[node.offset:node.offset + node.size]

    def serialized_files(self) -> list[tuple[str, bytes]]:
        return [(n.path, self.file(n)) for n in self.nodes if not n.path.endswith((".resS", ".resource"))]


@dataclass
class TypeEntry:
    class_id: int
    stripped: int
    script_index: int
    script_id: bytes
    old_hash: bytes
    tree: list | None = None          # [(level, type, name, size, flags)]
    deps: list = field(default_factory=list)


@dataclass
class Obj:
    path_id: int
    offset: int
    size: int
    type_index: int


class SFile:
    """SerializedFile format 21 (little-endian payload)."""

    def __init__(self, d: bytes, name: str = ""):
        self.name, self.d = name, d
        msize, fsize, self.version, self.data_offset = struct.unpack_from(">IIII", d, 0)
        if self.version != 21:
            raise BundleError(f"{name}: serialized format {self.version}")
        p = 20
        self.unity_version, p = _cstr(d, p)
        self.platform, = struct.unpack_from("<i", d, p); p += 4
        self.has_tree = d[p] != 0; p += 1
        ntypes, = struct.unpack_from("<i", d, p); p += 4
        self.types: list[TypeEntry] = []
        for _ in range(ntypes):
            cid, stripped, sti = struct.unpack_from("<iBh", d, p); p += 7
            sid = b""
            if cid == 114:
                sid = d[p:p + 16]; p += 16
            oh = d[p:p + 16]; p += 16
            t = TypeEntry(cid, stripped, sti, sid, oh)
            if self.has_tree:
                t.tree, p = self._read_tree(d, p)
                nd, = struct.unpack_from("<i", d, p); p += 4
                t.deps = list(struct.unpack_from(f"<{nd}i", d, p)); p += 4 * nd
            self.types.append(t)
        nobj, = struct.unpack_from("<i", d, p); p += 4
        self.objects: list[Obj] = []
        for _ in range(nobj):
            p = (p + 3) & ~3
            pid, start, size, tidx = struct.unpack_from("<qIIi", d, p); p += 20
            self.objects.append(Obj(pid, self.data_offset + start, size, tidx))
        nscript, = struct.unpack_from("<i", d, p); p += 4
        self.script_types = []
        for _ in range(nscript):
            fi, = struct.unpack_from("<i", d, p); p += 4
            p = (p + 3) & ~3
            pid, = struct.unpack_from("<q", d, p); p += 8
            self.script_types.append((fi, pid))
        next_, = struct.unpack_from("<i", d, p); p += 4
        self.externals: list[str] = []
        for _ in range(next_):
            _, p = _cstr(d, p)
            p += 16 + 4
            ext, p = _cstr(d, p)
            self.externals.append(ext)

    @staticmethod
    def _read_tree(d: bytes, p: int):
        nn, sb = struct.unpack_from("<ii", d, p); p += 8
        raw = []
        for _ in range(nn):
            ver, lvl, tf, to, no, bs, idx, mf, rh = struct.unpack_from("<HBBIIiiiQ", d, p); p += 32
            raw.append((lvl, to, no, bs, mf))
        strs = d[p:p + sb]; p += sb

        def s(o):
            if o & 0x80000000:
                return f"<common:{o & 0x7FFFFFFF}>"
            e = strs.index(b"\0", o)
            return strs[o:e].decode()
        return [(lvl, s(to), s(no), bs, mf) for lvl, to, no, bs, mf in raw], p

    def obj_bytes(self, o: Obj) -> bytes:
        return self.d[o.offset:o.offset + o.size]


# ---------------------------------------------------------------- writing (converter support)

def _align(n: int, a: int) -> int:
    return (n + a - 1) // a * a


@dataclass
class External:
    temp: str
    guid: bytes
    kind: int
    path: str


@dataclass
class WObj:
    path_id: int
    type_index: int
    data: bytes
    order: int = 1 << 62      # original data offset; data is written in this order (new objects last)


class SFileRW:
    """SerializedFile format 21 without type trees, parsed completely so it can be modified and written back.

    Layout (as written by Unity 2019.4 in Addressables bundles, checked by byte-identical round trips):
    20-byte big-endian header (metadata size counted from byte 20, file size, version 21, data offset, endianness
    byte 0 + 3 reserved), unity version, platform, has-type-tree byte, types, objects (each entry 4-aligned),
    script types, externals, ref types (count, must be 0 here), user information string. The data starts at
    max(4096, metadata end aligned to 16); objects are stored in their own order (not the table order), each
    8-aligned relative to the data offset, zero padded.
    """

    def __init__(self, d: bytes, name: str = ""):
        self.name = name
        msize, fsize, ver, doff = struct.unpack_from(">IIII", d, 0)
        if ver != 21 or d[16] != 0:
            raise BundleError(f"{name}: serialized format {ver} / big-endian not supported")
        if fsize != len(d):
            raise BundleError(f"{name}: file size field {fsize} != {len(d)}")
        p = 20
        self.unity_version, p = _cstr(d, p)
        self.platform, = struct.unpack_from("<i", d, p); p += 4
        if d[p]:
            raise BundleError(f"{name}: has type trees")
        p += 1
        nt, = struct.unpack_from("<i", d, p); p += 4
        self.types: list[TypeEntry] = []
        for _ in range(nt):
            cid, stripped, sti = struct.unpack_from("<iBh", d, p); p += 7
            sid = b""
            if cid == 114:
                sid = d[p:p + 16]; p += 16
            oh = d[p:p + 16]; p += 16
            self.types.append(TypeEntry(cid, stripped, sti, sid, oh))
        no, = struct.unpack_from("<i", d, p); p += 4
        self.objects: list[WObj] = []
        for _ in range(no):
            p = (p + 3) & ~3
            pid, start, size, tidx = struct.unpack_from("<qIIi", d, p); p += 20
            self.objects.append(WObj(pid, tidx, d[doff + start:doff + start + size], start))
        ns, = struct.unpack_from("<i", d, p); p += 4
        self.script_types: list[tuple[int, int]] = []
        for _ in range(ns):
            fi, = struct.unpack_from("<i", d, p); p += 4
            p = (p + 3) & ~3
            pid, = struct.unpack_from("<q", d, p); p += 8
            self.script_types.append((fi, pid))
        ne, = struct.unpack_from("<i", d, p); p += 4
        self.externals: list[External] = []
        for _ in range(ne):
            tmp, p = _cstr(d, p)
            g = d[p:p + 16]; p += 16
            k, = struct.unpack_from("<i", d, p); p += 4
            path, p = _cstr(d, p)
            self.externals.append(External(tmp, g, k, path))
        nr, = struct.unpack_from("<i", d, p); p += 4
        if nr:
            raise BundleError(f"{name}: {nr} ref types (SerializeReference) not supported")
        self.user_info, p = _cstr(d, p)
        if p != 20 + msize:
            raise BundleError(f"{name}: metadata ends at {p}, header says {20 + msize}")

    def by_path_id(self) -> dict[int, WObj]:
        return {o.path_id: o for o in self.objects}

    def to_bytes(self) -> bytes:
        m = bytearray()
        m += self.unity_version.encode() + b"\0"
        m += struct.pack("<iB", self.platform, 0)
        m += struct.pack("<i", len(self.types))
        for t in self.types:
            m += struct.pack("<iBh", t.class_id, t.stripped, t.script_index)
            if t.class_id == 114:
                m += t.script_id
            m += t.old_hash
        m += struct.pack("<i", len(self.objects))
        pos, at = 0, {}
        for i in sorted(range(len(self.objects)), key=lambda i: (self.objects[i].order, i)):
            pos = _align(pos, 8)
            at[i] = pos
            pos += len(self.objects[i].data)
        offs = [at[i] for i in range(len(self.objects))]
        base = 20
        for o, off in zip(self.objects, offs):
            while (base + len(m)) % 4:
                m += b"\0"
            m += struct.pack("<qIIi", o.path_id, off, len(o.data), o.type_index)
        m += struct.pack("<i", len(self.script_types))
        for fi, pid in self.script_types:
            m += struct.pack("<i", fi)
            while (base + len(m)) % 4:
                m += b"\0"
            m += struct.pack("<q", pid)
        m += struct.pack("<i", len(self.externals))
        for e in self.externals:
            m += e.temp.encode() + b"\0" + e.guid + struct.pack("<i", e.kind) + e.path.encode() + b"\0"
        m += struct.pack("<i", 0)
        m += self.user_info.encode() + b"\0"
        doff = max(4096, _align(20 + len(m), 16))
        out = bytearray(doff)
        out[20:20 + len(m)] = m
        for o, off in sorted(zip(self.objects, offs), key=lambda x: x[1]):
            need = doff + off
            if len(out) < need:
                out += b"\0" * (need - len(out))
            out += o.data
        struct.pack_into(">IIII", out, 0, len(m), len(out), 21, doff)
        return bytes(out)


def write_unityfs(path: Path, nodes: list[tuple[str, bytes, int]], engine: str = "2019.4.36f1") -> None:
    """Write an uncompressed UnityFS (format 7) bundle: one stored data block, nodes 16-aligned inside it,
    directory info uncompressed right after the header (flags 0x40), as Unity lays out the shipped bundles."""
    data = bytearray()
    entries = []
    for name, blob, flags in nodes:
        off = _align(len(data), 16)
        data += b"\0" * (off - len(data))
        entries.append((off, len(blob), flags, name))
        data += blob
    info = bytearray(16)
    info += struct.pack(">i", 1) + struct.pack(">IIH", len(data), len(data), 0x40)
    info += struct.pack(">i", len(entries))
    for off, size, flags, name in entries:
        info += struct.pack(">qqI", off, size, flags) + name.encode() + b"\0"
    head = bytearray(b"UnityFS\0" + struct.pack(">I", 7) + b"5.x.x\0" + engine.encode() + b"\0")
    hlen = len(head) + 20
    start = _align(hlen, 16)
    total = start + len(info) + len(data)
    head += struct.pack(">qIII", total, len(info), len(info), 0x40)
    head += b"\0" * (start - hlen)
    with open(path, "wb") as fh:
        fh.write(head); fh.write(info); fh.write(data)


def read_serialized_nodes(path: Path) -> list[tuple[str, bytes]]:
    """Serialized-file nodes of a bundle without reading .resS/.resource data when the data blocks are stored
    (uncompressed, as in both games' shipped bundles); falls back to a full read otherwise."""
    b = Bundle(path, header_only=True)
    if b.flags & 0x80 or any(f & 0x3F for _, _, f in b.blocks):
        b = Bundle(path)
        return b.serialized_files()
    out = []
    with open(path, "rb") as fh:
        for n in b.nodes:
            if n.path.endswith((".resS", ".resource")):
                continue
            fh.seek(b.data_start + n.offset)
            out.append((n.path, fh.read(n.size)))
    return out
