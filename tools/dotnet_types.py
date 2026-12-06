#!/usr/bin/env python3
"""List the type definitions (namespace.name) of a .NET assembly, or one enum's values, with the standard library.

Reads the PE file's CLI header, the metadata root, and the #~ / #Strings / #Blob streams, then walks the TypeDef table.
Nested types are listed under their own name only (metadata gives them no namespace). Compiler-generated types are
included. Used to check whether a script class exists in a game's Managed assemblies at all.

--enum NAME prints the literal fields of a top-level enum (name = value) from the Field and Constant tables, so tools
can map enum values between the two games by name without a decompile.
Read-only.

usage: python tools/dotnet_types.py "<game>/Subnautica_Data/Managed/Assembly-CSharp.dll" [--grep NAME | --enum NAME]
"""
from __future__ import annotations

import argparse
import struct
from pathlib import Path

# Row sizes need the row counts of every table, so the tables up to Constant (0x0B) are sized here.
_CODED = {  # coded index -> tables it can point at
    "ResolutionScope": (0, 26, 35, 1),
    "TypeDefOrRef": (2, 1, 27),
    "MemberRefParent": (2, 1, 26, 6, 27),
    "HasConstant": (4, 8, 23),
}
_ELEMENT_INT = {0x02: "<?", 0x04: "<b", 0x05: "<B", 0x06: "<h", 0x07: "<H", 0x08: "<i", 0x09: "<I",
                0x0A: "<q", 0x0B: "<Q"}  # ELEMENT_TYPE_* of enum constants


class MetadataError(Exception):
    pass


def _rva_to_off(sections, rva: int) -> int:
    for va, vsize, raw, rsize in sections:
        if va <= rva < va + max(vsize, rsize):
            return rva - va + raw
    raise MetadataError(f"RVA {rva:#x} not in any section")


class _Metadata:
    """The ECMA-335 tables this tool needs: TypeDef, Field, Constant."""

    def __init__(self, dll: Path):
        d = self.d = Path(dll).read_bytes()
        if d[:2] != b"MZ":
            raise MetadataError(f"{dll}: not a PE file")
        pe, = struct.unpack_from("<I", d, 0x3C)
        if d[pe:pe + 4] != b"PE\0\0":
            raise MetadataError(f"{dll}: bad PE signature")
        nsec, = struct.unpack_from("<H", d, pe + 6)
        opt_size, = struct.unpack_from("<H", d, pe + 20)
        opt = pe + 24
        magic, = struct.unpack_from("<H", d, opt)
        dirs = opt + (96 if magic == 0x10B else 112)
        cli_rva, _ = struct.unpack_from("<II", d, dirs + 14 * 8)
        sec = opt + opt_size
        sections = []
        for i in range(nsec):
            vsize, va, rsize, raw = struct.unpack_from("<IIII", d, sec + i * 40 + 8)
            sections.append((va, vsize, raw, rsize))
        cli = _rva_to_off(sections, cli_rva)
        md_rva, _ = struct.unpack_from("<II", d, cli + 8)
        md = _rva_to_off(sections, md_rva)
        if d[md:md + 4] != b"BSJB":
            raise MetadataError(f"{dll}: no metadata root")
        vlen, = struct.unpack_from("<I", d, md + 12)
        p = md + 16 + vlen + 2
        nstreams, = struct.unpack_from("<H", d, p); p += 2
        streams = {}
        for _ in range(nstreams):
            off, size = struct.unpack_from("<II", d, p); p += 8
            e = d.index(b"\0", p)
            name = d[p:e].decode("ascii")
            p = (e + 4) & ~3
            streams[name] = (md + off, size)
        tbl_off, _ = streams.get("#~") or streams["#-"]
        self.str_off, _ = streams["#Strings"]
        self.blob_off = streams["#Blob"][0] if "#Blob" in streams else None
        heap_sizes = d[tbl_off + 6]
        valid, = struct.unpack_from("<Q", d, tbl_off + 8)
        p = tbl_off + 24
        rows = self.rows = [0] * 64
        for t in range(64):
            if valid >> t & 1:
                rows[t], = struct.unpack_from("<I", d, p); p += 4
        si = self.si = 4 if heap_sizes & 1 else 2
        gi = 4 if heap_sizes & 2 else 2
        bi = self.bi = 4 if heap_sizes & 4 else 2

        def coded(name):
            tabs = _CODED[name]
            bits = (len(tabs) - 1).bit_length()
            return 2 if max(rows[t] for t in tabs) < (1 << (16 - bits)) else 4

        def idx(t):
            return 2 if rows[t] < 0x10000 else 4

        self.idx = idx
        sizes = {
            0: 2 + si + gi * 3,                                        # Module
            1: coded("ResolutionScope") + si * 2,                      # TypeRef
            2: 4 + si * 2 + coded("TypeDefOrRef") + idx(4) + idx(6),   # TypeDef
            3: idx(4),                                                 # FieldPtr
            4: 2 + si + bi,                                            # Field
            5: idx(6),                                                 # MethodPtr
            6: 4 + 2 + 2 + si + bi + idx(8),                           # MethodDef
            7: idx(8),                                                 # ParamPtr
            8: 2 + 2 + si,                                             # Param
            9: idx(2) + coded("TypeDefOrRef"),                         # InterfaceImpl
            10: coded("MemberRefParent") + si + bi,                    # MemberRef
            11: 1 + 1 + coded("HasConstant") + bi,                     # Constant
        }
        self.row_size = sizes
        self.table = {}
        for t in range(12):
            self.table[t] = p
            p += rows[t] * sizes[t]
        self.has_constant = coded("HasConstant")
        if rows[3] or rows[5] or rows[7]:
            raise MetadataError(f"{dll}: uncompressed (#-) pointer tables are not supported")

    def rd(self, q: int, n: int) -> int:
        return struct.unpack_from("<H" if n == 2 else "<I", self.d, q)[0]

    def s(self, o: int) -> str:
        d = self.d
        e = d.index(b"\0", self.str_off + o)
        return d[self.str_off + o:e].decode("utf-8", "replace")

    def blob(self, o: int) -> bytes:
        d, p = self.d, self.blob_off + o
        b = d[p]
        if b & 0x80 == 0:
            n, p = b, p + 1
        elif b & 0xC0 == 0x80:
            n, p = ((b & 0x3F) << 8) | d[p + 1], p + 2
        else:
            n, p = ((b & 0x1F) << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3], p + 4
        return d[p:p + n]

    def typedefs(self):
        """Yields (row index from 1, namespace, name, first field row)."""
        si, size, base = self.si, self.row_size[2], self.table[2]
        for i in range(self.rows[2]):
            q = base + i * size + 4
            name = self.s(self.rd(q, si)); ns = self.s(self.rd(q + si, si))
            q += 2 * si
            # extends (TypeDefOrRef coded index) precedes FieldList; its width = row size - fixed parts
            ext = size - 4 - 2 * si - self.idx(4) - self.idx(6)
            field_list = self.rd(q + ext, self.idx(4))
            yield i + 1, ns, name, field_list


def type_names(dll: Path) -> set[str]:
    m = _Metadata(dll)
    return {f"{ns}.{name}" if ns else name for _, ns, name, _ in m.typedefs()}


def enum_values(dll: Path, type_name: str) -> dict[str, int]:
    """name -> value of the literal fields of a top-level enum (namespace.name or name). Order kept."""
    m = _Metadata(dll)
    tds = list(m.typedefs())
    hit = None
    for k, (row, ns, name, first) in enumerate(tds):
        if (f"{ns}.{name}" if ns else name) == type_name:
            end = tds[k + 1][3] if k + 1 < len(tds) else m.rows[4] + 1
            hit = (first, end)
            break
    if hit is None:
        raise MetadataError(f"{dll}: type {type_name} not found")
    first, end = hit
    # Constant rows by parent field row
    consts = {}
    hc, bi = m.has_constant, m.bi
    for i in range(m.rows[11]):
        q = m.table[11] + i * m.row_size[11]
        etype = m.d[q]
        parent = m.rd(q + 2, hc)
        if parent & 3 != 0:  # tag 0 = Field
            continue
        consts[parent >> 2] = (etype, m.rd(q + 2 + hc, bi))
    out: dict[str, int] = {}
    fsize = m.row_size[4]
    for f in range(first, end):
        q = m.table[4] + (f - 1) * fsize
        flags = m.rd(q, 2)
        name = m.s(m.rd(q + 2, m.si))
        if not flags & 0x40 or f not in consts:  # fdLiteral
            continue
        etype, boff = consts[f]
        fmt = _ELEMENT_INT.get(etype)
        if fmt is None:
            raise MetadataError(f"{type_name}.{name}: constant element type {etype:#x} is not an integer")
        out[name] = struct.unpack(fmt, m.blob(boff)[:struct.calcsize(fmt)])[0]
    if not out:
        raise MetadataError(f"{dll}: {type_name} has no literal fields (not an enum?)")
    return out


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("dll", type=Path)
    ap.add_argument("--grep")
    ap.add_argument("--enum", help="print this enum's name = value pairs")
    a = ap.parse_args()
    if a.enum:
        vals = enum_values(a.dll, a.enum)
        for n, v in vals.items():
            print(f"{n} = {v}")
        print(f"{len(vals)} values")
        return
    names = sorted(type_names(a.dll))
    for n in names:
        if not a.grep or a.grep.lower() in n.lower():
            print(n)
    print(f"{len(names)} types")


if __name__ == "__main__":
    main()
