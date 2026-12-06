#!/usr/bin/env python3
"""Extract Below Zero's terrain palette (and terrain surface table) for use inside Subnautica.

Read-only on the BZ install. Python stdlib only.

BZ loads its palette through Addressables: LargeWorld.CheckWorld reads the label from the world's meta.txt
(line 2, "BlockPrefabs"), and Voxeland.LoadPaletteStatic(label, TaskResult) (BZ firstpass) calls
AddressablesUtility.LoadAllAsync<GameObject>(label), takes each GameObject's VoxelandBlockTypePrefab and puts
prefab.blockType into slot prefab.globalId (0 and 255 are skipped, duplicates abort, slot 0 becomes "Empty",
blockType.name = prefab name).

This tool decodes BZ's binary catalog in-process (tools/decode_bz_catalog.py), finds every location of the
label, opens the prefab bundle and its dependency bundles, reads each VoxelandBlockTypePrefab, its material
(shader name, keywords, floats, colors, texture slots) and every referenced Texture2D (image data from the
bundle's .resS node), and writes them in the same contract as tools/extract_sn_palette.py:

  palette.json        types + materials (+ grass entries, shader property lists); "grassMeshes" (mesh ref ->
                      file, counts, bounds, channels) and "grassMaterials" (material ref -> the same material
                      record terrain materials use: shader, keywords, renderQueue, tags, textures, floats, colors)
  textures/*.t2wtex   'T2WT' | u32 version=1 | i32 width,height,format,mipCount,colorSpace | u32 len | bytes
                      (terrain and grass material textures)
  grass/*.t2wmesh     decoded grass meshes, all little-endian:
                      'T2WM' | u32 version=1 | u32 vertexCount n | u32 indexCount | u32 flags (1 normals,
                      2 tangents, 4 uv0 present in the source; absent channels are written as zeros) |
                      f32[6] bounds (min xyz, max xyz) | f32[3n] positions | f32[3n] normals | f32[4n] tangents |
                      f32[2n] uv0 | i32[indexCount] triangle list (all submeshes merged, baseVertex applied)
                      Meshes are decoded from m_VertexData streams (see read_mesh); compressed meshes are refused.
  manifest.json       inputs, counts, problems, coverage of the BZ terrain's used type ids
  BlockTypeClassifications.csv   BZ's terrain surface table (TextAsset "Balance/BlockTypeClassifications"
                      in resources.assets), as is. MaterialDatabase reads it (blockType,minInclination,
                      maxInclination,material); MaterialDatabase.IsLava = material equals "lava" (ignore case).
                      BZ's LavaDatabase ScriptableObject has no BZ users and no instance in loose files.

Serialized layout (BZ firstpass; the game's MonoBehaviour fields after the standard header, bools padded to 4):
  VoxelandBlockTypePrefab: blockType (VoxelandBlockType, inline), globalId u8
  VoxelandBlockType:       layer i32, filled bool, material PPtr<Material>, grasses VoxelandBlockGrassType[]
                           (name, topLayerShader, opaqueShader, opaqueMaterial, alphaTestMat are not serialized)
  VoxelandBlockGrassType:  VoxelandGrassTypeBase fields (grassDensity f, grassZUp b, grassJitter f,
                           grassMinScale f, grassMaxScale f, grassMinTilt i, grassMaxTilt i, grassRandomSpin b,
                           perlinGrass b, perlinPeriod f), then grassMesh PPtr<Mesh>, grassMaterial PPtr<Material>

usage:
  python tools/extract_bz_palette.py --bz "<SubnauticaZero dir>" --out "<SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_palette" [--dry-run]
      [--label BlockPrefabs]  (default: read from the world's meta.txt)
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import shutil
import struct
import sys
from array import array
from collections import Counter, OrderedDict
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from decode_bz_catalog import build as build_catalog, decode as decode_catalog  # noqa: E402
from t2w_common import die, find_data_dir, find_octree_dir, is_inside  # noqa: E402
from unity_assets import (CLASS_GAMEOBJECT, CLASS_MONOBEHAVIOUR, AssetDir, FormatError, PPtr,  # noqa: E402
                          Reader, SerializedFile, read_gameobject, read_material, read_monobehaviour_header,
                          read_monoscript, read_name, read_texture2d)
from unity_bundle import Bundle, BundleError  # noqa: E402

TOOL_VERSION = "0.2.0"
PREFAB_CLASS = "VoxelandBlockTypePrefab"
PLUGIN_REL = Path("BepInEx/plugins/TaleOfTwoWaters")
CLASS_SHADER = 48
CLASS_TEXTASSET = 49
CLASS_MESH = 43
RUNTIME_PATH = "{UnityEngine.AddressableAssets.Addressables.RuntimePath}"
CSV_NAME = "BlockTypeClassifications"

BLOCK_BYTES = {10: 8, 12: 16, 24: 16, 25: 16, 26: 8, 27: 16}       # DXT1, DXT5, BC6H, BC7, BC4, BC5
PIXEL_BYTES = {1: 1, 3: 3, 4: 4, 5: 4, 14: 4, 63: 1, 62: 2, 7: 2, 13: 2, 17: 8, 20: 16}
FORMAT_NAMES = {1: "Alpha8", 3: "RGB24", 4: "RGBA32", 5: "ARGB32", 10: "DXT1", 12: "DXT5", 14: "BGRA32",
                24: "BC6H", 25: "BC7", 26: "BC4", 27: "BC5", 63: "R8", 62: "RG16", 17: "RGBAHalf", 20: "RGBAFloat"}


def expected_size(fmt: int, w: int, h: int, mips: int) -> int | None:
    total = 0
    for _ in range(mips):
        if fmt in BLOCK_BYTES:
            total += max(1, (w + 3) // 4) * max(1, (h + 3) // 4) * BLOCK_BYTES[fmt]
        elif fmt in PIXEL_BYTES:
            total += w * h * PIXEL_BYTES[fmt]
        else:
            return None
        w, h = max(1, w // 2), max(1, h // 2)
    return total


def safe(name: str) -> str:
    return "".join(c if c.isalnum() or c in "-_." else "_" for c in name)[:60]


# ---------------------------------------------------------------- bundles

class BundleSet:
    """CAB name -> bundle file index over a set of bundles, with lazily parsed serialized files and an LRU of
    fully loaded bundles (for .resS reads)."""

    def __init__(self, paths: list[Path], lru: int = 6):
        self.cab_to_bundle: dict[str, Path] = {}
        for p in paths:
            for n in Bundle(p, header_only=True).nodes:
                self.cab_to_bundle.setdefault(n.path, p)
        self._sfiles: dict[str, SerializedFile | None] = {}
        self._bundles: OrderedDict[Path, Bundle] = OrderedDict()
        self._lru = lru

    def bundle(self, p: Path) -> Bundle:
        b = self._bundles.get(p)
        if b is None:
            b = Bundle(p)
            self._bundles[p] = b
            while len(self._bundles) > self._lru:
                self._bundles.popitem(last=False)
        else:
            self._bundles.move_to_end(p)
        return b

    def node_bytes(self, name: str) -> bytes | None:
        p = self.cab_to_bundle.get(name)
        if p is None:
            return None
        b = self.bundle(p)
        for n in b.nodes:
            if n.path == name:
                return b.file(n)
        return None

    def sfile(self, cab: str) -> SerializedFile | None:
        if cab not in self._sfiles:
            data = self.node_bytes(cab)
            self._sfiles[cab] = SerializedFile(Path(cab), data) if data is not None else None
        return self._sfiles[cab]

    def resolve(self, owner: SerializedFile, ptr: PPtr):
        if ptr.is_null:
            return None
        if ptr.file_id == 0:
            f = owner
        else:
            if ptr.file_id - 1 >= len(owner.externals):
                return None
            f = self.sfile(owner.externals[ptr.file_id - 1].rsplit("/", 1)[-1])
        if f is None or ptr.path_id not in f.objects:
            return None
        return f, f.objects[ptr.path_id]


def ref(f: SerializedFile, o) -> str:
    return f"{f.path.name}:{o.path_id}"


# ---------------------------------------------------------------- object readers

def read_prefab_fields(r: Reader) -> dict:
    out = {"layer": r.i32(), "filled": r.u32() != 0, "material": r.pptr(), "grasses": []}
    for _ in range(r.count(256)):
        g = {"grassDensity": r.f32(), "grassZUp": r.u32() != 0, "grassJitter": r.f32(),
             "grassMinScale": r.f32(), "grassMaxScale": r.f32(), "grassMinTilt": r.i32(),
             "grassMaxTilt": r.i32(), "grassRandomSpin": r.u32() != 0, "perlinGrass": r.u32() != 0,
             "perlinPeriod": r.f32(), "grassMesh": r.pptr(), "grassMaterial": r.pptr()}
        out["grasses"].append(g)
    out["globalId"] = r.u8()
    r.align()
    if r.p != r.end:
        raise FormatError(f"{r.end - r.p} unread bytes after globalId (layout mismatch)")
    return out


def read_shader_info(f: SerializedFile, o) -> dict:
    """Shader (Unity 2019.4): m_Name (empty in builds), then m_ParsedForm (SerializedShader): m_PropInfo, m_SubShaders,
    m_Name, m_CustomEditorName, m_FallbackName, m_Dependencies, m_DisableNoSubshadersMessage; then the Shader's
    platforms (vector<uint>) and offsets (vector<vector<uint>>). The property list is parsed exactly. The sub-shader
    block is large and version-specific, so the name is located after it by pattern: str name, str editor,
    str fallback, int n + n x (str from, str to), bool (0/1), int k (1..32) + k small uints, int k. First match."""
    r = f.reader(o)
    r.string()
    props = []
    for _ in range(r.count(4096)):
        name = r.string(); r.string()                  # m_Name, m_Description
        for _ in range(r.count(256)):
            r.string()                                 # m_Attributes
        ptype = r.i32(); r.u32()                       # m_Type, m_Flags
        defv = [r.f32() for _ in range(4)]
        r.string(); dim = r.i32()                      # m_DefTexture
        props.append({"name": name, "type": ["Color", "Vector", "Float", "Range", "Texture"][ptype]
                      if 0 <= ptype <= 4 else ptype, "default": defv if ptype != 4 else dim})
    d, start, end = f.data, r.p, o.offset + o.size
    printable = re.compile(rb"[ -~]+\Z")

    def s_at(p: int, allow_empty: bool) -> tuple[str, int] | None:
        if p + 4 > end:
            return None
        n, = struct.unpack_from("<i", d, p)
        if n < 0 or n > 512 or (n == 0 and not allow_empty) or p + 4 + n > end:
            return None
        b = d[p + 4:p + 4 + n]
        if n and not printable.match(b):
            return None
        return b.decode(), p + 4 + ((n + 3) & ~3)

    name = None
    for p in range(start, end - 16, 4):
        a = s_at(p, False)
        if not a:
            continue
        e = s_at(a[1], True)
        fb = e and s_at(e[1], True)
        if not fb or fb[1] + 8 > end:
            continue
        q = fb[1]
        n, = struct.unpack_from("<i", d, q); q += 4
        if not 0 <= n <= 64:
            continue
        ok = True
        for _ in range(2 * n):
            s = s_at(q, True)
            if not s:
                ok = False
                break
            q = s[1]
        # m_DisableNoSubshadersMessage (bool, aligned), then Shader.platforms (int k + k uint) and
        # offsets (2019.3+: vector<vector<uint>>, outer count k again).
        if not ok or q + 12 > end or struct.unpack_from("<I", d, q)[0] not in (0, 1):
            continue
        k, = struct.unpack_from("<i", d, q + 4)
        if not 1 <= k <= 32 or q + 12 + 4 * k > end:
            continue
        plats = struct.unpack_from(f"<{k}I", d, q + 8)
        if all(v < 64 for v in plats) and struct.unpack_from("<i", d, q + 8 + 4 * k)[0] == k:
            name = a[0]
            break
    if name is None:
        raise FormatError(f"Shader {o.path_id}: name not found")
    return {"name": name, "properties": props}


# ---------------------------------------------------------------- meshes

VERTEX_FORMAT = {0: ("f", 4), 1: ("e", 2), 2: ("B", 1), 3: ("b", 1), 4: ("H", 2), 5: ("h", 2),
                 6: ("B", 1), 7: ("b", 1), 8: ("H", 2), 9: ("h", 2), 10: ("I", 4), 11: ("i", 4)}
VERTEX_NORM = {2: 255.0, 3: 127.0, 4: 65535.0, 5: 32767.0}        # UNorm8, SNorm8, UNorm16, SNorm16
CH_POS, CH_NORMAL, CH_TANGENT, CH_UV0 = 0, 1, 2, 4               # 2019.4: 14 channels, TexCoord0 = 4
MESH_FLAG_NORMALS, MESH_FLAG_TANGENTS, MESH_FLAG_UV0 = 1, 2, 4


def _skip_bytes_vec(r: Reader, item: int, limit: int = 1 << 28) -> int:
    n = r.count(limit)
    r.bytes_(n * item)
    return n


def _packed(r: Reader, floats: bool) -> int:
    n = r.u32()
    if floats:
        r.f32(); r.f32()                                # m_Range, m_Start
    r.bytes_(r.count(1 << 28)); r.align()               # m_Data
    r.u8(); r.align()                                   # m_BitSize
    return n


def read_mesh(f: SerializedFile, o, node_bytes) -> dict:
    """Unity 2019.4 Mesh (stripped, no type tree). Fields in order:
    m_Name; m_SubMeshes [firstByte u32, indexCount u32, topology i32, baseVertex u32, firstVertex u32,
    vertexCount u32, localAABB 6f]; m_Shapes (vertices 40 B, shapes 12 B, channels [str, u32, i32, i32],
    fullWeights f[]); m_BindPose 64 B[]; m_BoneNameHashes u32[]; m_RootBoneNameHash u32; m_BonesAABB 24 B[];
    m_VariableBoneCountWeights u32[]; m_MeshCompression u8, m_IsReadable, m_KeepVertices, m_KeepIndices (bools),
    align; m_IndexFormat i32 (0 = u16, 1 = u32); m_IndexBuffer u8[] align; m_VertexData (m_VertexCount u32,
    m_Channels [stream u8, offset u8, format u8, dimension u8 (low 4 bits)], m_DataSize u8[] align);
    m_CompressedMesh (PackedFloat vertices/UV/normals/tangents, PackedInt weights/normalSigns/tangentSigns,
    PackedFloat floatColors, PackedInt boneIndices/triangles, m_UVInfo u32); m_LocalAABB 6f; m_MeshUsageFlags i32;
    m_BakedConvex/TriangleCollisionMesh u8[] align; m_MeshMetrics 2f; m_StreamData (offset u32, size u32, path).
    Vertex streams: channels grouped by stream, stride = sum of channel sizes, streams packed in order with each
    start aligned to 16 bytes. Returns positions/normals/tangents/uv0 (lists of tuples) and triangle indices
    (all triangle submeshes merged, baseVertex applied)."""
    r = f.reader(o)
    name = r.string()
    subs = []
    for _ in range(r.count(4096)):
        subs.append({"firstByte": r.u32(), "indexCount": r.u32(), "topology": r.i32(), "baseVertex": r.u32(),
                     "firstVertex": r.u32(), "vertexCount": r.u32()})
        r.bytes_(24)
    _skip_bytes_vec(r, 40); _skip_bytes_vec(r, 12)
    for _ in range(r.count(1 << 16)):
        r.string(); r.u32(); r.i32(); r.i32()
    _skip_bytes_vec(r, 4)
    _skip_bytes_vec(r, 64); _skip_bytes_vec(r, 4); r.u32(); _skip_bytes_vec(r, 24); _skip_bytes_vec(r, 4)
    compression = r.u8(); readable = r.u8() != 0; r.u8(); r.u8(); r.align()
    index_format = r.i32()
    ib = r.bytes_(r.count(1 << 28)); r.align()
    vcount = r.u32()
    channels = [(r.u8(), r.u8(), r.u8(), r.u8() & 0xF) for _ in range(r.count(64))]
    vdata = r.bytes_(r.count(1 << 28)); r.align()
    cm = {k: _packed(r, fl) for k, fl in (("vertices", True), ("uv", True), ("normals", True), ("tangents", True),
                                          ("weights", False), ("normalSigns", False), ("tangentSigns", False),
                                          ("floatColors", True), ("boneIndices", False), ("triangles", False))}
    r.u32()                                             # m_UVInfo
    aabb = [r.f32() for _ in range(6)]
    r.i32()                                             # m_MeshUsageFlags
    r.bytes_(r.count(1 << 28)); r.align()
    r.bytes_(r.count(1 << 28)); r.align()
    r.f32(); r.f32()                                    # m_MeshMetrics
    s_off, s_size, s_path = r.u32(), r.u32(), r.string(4096)
    if r.p != r.end:
        raise FormatError(f"Mesh '{name}': {r.end - r.p} unread bytes (layout mismatch)")
    if compression or any(cm.values()):
        raise FormatError(f"Mesh '{name}': compressed mesh (m_MeshCompression {compression}) not supported")
    if s_size:
        node = s_path.rsplit("/", 1)[-1]
        blob = node_bytes(node)
        if blob is None:
            raise FormatError(f"Mesh '{name}': stream node {node} not found")
        vdata = blob[s_off:s_off + s_size]
        if len(vdata) != s_size:
            raise FormatError(f"Mesh '{name}': short stream read")

    # Stream layout.
    nstreams = max((c[0] for c in channels if c[3]), default=-1) + 1
    strides = [0] * nstreams
    for s, _off, fmt, dim in channels:
        if dim:
            if fmt not in VERTEX_FORMAT:
                raise FormatError(f"Mesh '{name}': vertex format {fmt}")
            strides[s] += VERTEX_FORMAT[fmt][1] * dim
    starts, pos = [], 0
    for s in range(nstreams):
        starts.append(pos)
        pos += vcount * strides[s]
        pos = (pos + 15) & ~15
    need = starts[-1] + vcount * strides[-1] if nstreams else 0
    if need > len(vdata):
        raise FormatError(f"Mesh '{name}': vertex data {len(vdata)} bytes, streams need {need}")

    def channel(ci: int, want: int):
        if ci >= len(channels) or not channels[ci][3]:
            return None
        s, off, fmt, dim = channels[ci]
        code, size = VERTEX_FORMAT[fmt]
        norm = VERTEX_NORM.get(fmt)
        out = []
        for v in range(vcount):
            p = starts[s] + v * strides[s] + off
            vals = struct.unpack_from(f"<{dim}{code}", vdata, p)
            if norm:
                vals = tuple(max(-1.0, x / norm) for x in vals)
            vals = tuple(float(x) for x in vals[:want]) + (0.0,) * (want - min(want, dim))
            out.append(vals)
        return out

    positions = channel(CH_POS, 3)
    if positions is None:
        raise FormatError(f"Mesh '{name}': no position channel")
    isize = 4 if index_format == 1 else 2
    all_idx = struct.unpack_from(f"<{len(ib) // isize}{'I' if isize == 4 else 'H'}", ib, 0)
    tris = []
    for sm in subs:
        if sm["topology"] != 0:
            raise FormatError(f"Mesh '{name}': submesh topology {sm['topology']} (only triangles supported)")
        first = sm["firstByte"] // isize
        tris.extend(i + sm["baseVertex"] for i in all_idx[first:first + sm["indexCount"]])
    return {"name": name, "readable": readable, "vertexCount": vcount, "positions": positions,
            "normals": channel(CH_NORMAL, 3), "tangents": channel(CH_TANGENT, 4), "uv0": channel(CH_UV0, 2),
            "triangles": tris, "submeshes": len(subs), "indexFormat": index_format, "aabb": aabb,
            "channels": [i for i, c in enumerate(channels) if c[3]], "streamed": bool(s_size)}


def validate_mesh(m: dict) -> list[str]:
    """Sanity checks: index range, triangle count, finite bounds within reason, unit normals, tangent w = +-1."""
    probs, n = [], m["vertexCount"]
    if not m["triangles"] or len(m["triangles"]) % 3:
        probs.append(f"{len(m['triangles'])} indices (not a positive multiple of 3)")
    if m["triangles"] and (min(m["triangles"]) < 0 or max(m["triangles"]) >= n):
        probs.append(f"index out of range (max {max(m['triangles'])}, {n} vertices)")
    xs = [c for p in m["positions"] for c in p]
    if any(x != x or abs(x) > 1000 for x in xs):
        probs.append("position NaN or beyond 1000 m")
    if m["normals"]:
        bad = sum(1 for v in m["normals"] if abs((v[0] ** 2 + v[1] ** 2 + v[2] ** 2) ** 0.5 - 1) > 0.02)
        if bad:
            probs.append(f"{bad}/{n} normals not unit length")
    if m["tangents"]:
        bad = sum(1 for v in m["tangents"] if abs(abs(v[3]) - 1) > 0.01)
        if bad:
            probs.append(f"{bad}/{n} tangents with |w| != 1")
    if not probs:
        c, e = m["aabb"][:3], m["aabb"][3:]
        b = mesh_bounds(m)
        tol = 1e-3 + 1e-3 * max(abs(v) for v in m["aabb"])
        if any(abs(b[i] - (c[i] - e[i])) > tol or abs(b[i + 3] - (c[i] + e[i])) > tol for i in range(3)):
            probs.append(f"decoded bounds {b} differ from m_LocalAABB center {c} extent {e}")
    for k in ("normals", "tangents", "uv0"):
        if m[k] is None:
            probs.append(f"no {k}")
    return probs


def mesh_bounds(m: dict) -> list[float]:
    ps = m["positions"]
    return [min(p[i] for p in ps) for i in range(3)] + [max(p[i] for p in ps) for i in range(3)]


def t2wmesh_bytes(m: dict) -> bytes:
    """'T2WM' | u32 version=1 | u32 vertexCount | u32 indexCount | u32 flags (1 normals, 2 tangents, 4 uv0 present
    in the source; missing channels are written as zeros) | f32[6] bounds min xyz, max xyz |
    f32[3n] positions | f32[3n] normals | f32[4n] tangents | f32[2n] uv0 | i32[indexCount] triangle indices."""
    n = m["vertexCount"]
    flags = ((MESH_FLAG_NORMALS if m["normals"] else 0) | (MESH_FLAG_TANGENTS if m["tangents"] else 0)
             | (MESH_FLAG_UV0 if m["uv0"] else 0))
    out = bytearray(b"T2WM" + struct.pack("<4I", 1, n, len(m["triangles"]), flags)
                    + struct.pack("<6f", *mesh_bounds(m)))
    for key, dim in (("positions", 3), ("normals", 3), ("tangents", 4), ("uv0", 2)):
        vals = m[key] or [(0.0,) * dim] * n
        a = array("f", (c for v in vals for c in v))
        out += a.tobytes()
    out += array("i", m["triangles"]).tobytes()
    return bytes(out)


# ---------------------------------------------------------------- octree usage

def octree_used_types(octree_dir: Path) -> tuple[Counter, int, list[str]]:
    """Leaf type bytes over all compiled-batch files (int32 version, then per tree u16 nodeCount + nodeCount x
    [type u8][density u8][firstChild u16]; firstChild 0 = leaf)."""
    leaves: Counter = Counter()
    problems, nfiles = [], 0
    for fp in sorted(octree_dir.glob("compiled-batch-*.optoctrees")):
        d = fp.read_bytes()
        nfiles += 1
        if len(d) < 4 or struct.unpack_from("<i", d, 0)[0] < 4:
            problems.append(f"{fp.name}: bad header")
            continue
        p, local = 4, Counter()
        while p < len(d):
            if p + 2 > len(d):
                problems.append(f"{fp.name}: truncated at {p}")
                break
            n, = struct.unpack_from("<H", d, p); p += 2
            if p + 4 * n > len(d):
                problems.append(f"{fp.name}: tree past end at {p}")
                break
            a = array("I"); a.frombytes(d[p:p + 4 * n]); p += 4 * n
            local.update(v & 0xFF for v in a if v < 0x10000)
        leaves.update(local)
    return leaves, nfiles, problems


# ---------------------------------------------------------------- main

def check_out(out: Path) -> None:
    out = out.resolve()
    for anc in [out, *out.parents]:
        if any((anc / n).is_dir() for n in ("Subnautica_Data", "SubnauticaZero_Data")):
            if not is_inside(out, anc / PLUGIN_REL):
                die(f"refusing to write into a game install outside {PLUGIN_REL}: {out}")


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--bz", required=True, type=Path, help="Below Zero install root (or its *_Data folder)")
    ap.add_argument("--out", required=True, type=Path)
    ap.add_argument("--label", help="Addressables palette label (default: line 2 of the world's meta.txt)")
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()

    bz_data = find_data_dir(a.bz)
    check_out(a.out)
    aa = bz_data / "StreamingAssets" / "aa"
    world = bz_data / "StreamingAssets" / "SNUnmanagedData" / "Expansion"
    label = a.label
    if not label:
        meta = (world / "meta.txt").read_text(encoding="utf-8").split()
        label = meta[1] if len(meta) > 1 else die(f"cannot read the palette label from {world / 'meta.txt'}")
    errors: list[str] = []

    # Catalog -> locations of the label -> prefab bundle + dependency bundles.
    raw = (aa / "catalog.json").read_bytes()
    cat, _ = build_catalog(decode_catalog(raw))
    try:
        ki = cat["keys"].index(label)
    except ValueError:
        die(f"label {label!r} not in BZ's catalog")
    L = cat["locations"]

    def bundle_path(j: int) -> Path:
        iid = L[j]["id"]
        if not iid.startswith(RUNTIME_PATH):
            raise FormatError(f"unexpected bundle id {iid}")
        return aa / iid[len(RUNTIME_PATH):].lstrip("\\/").replace("\\", "/")

    prefab_locs = [j for j in cat["keyLocations"][ki] if L[j].get("d")]
    dep_bundles = sorted({bundle_path(d) for j in prefab_locs for d in L[j]["d"]})
    print(f"label {label!r}: {len(prefab_locs)} prefab locations, {len(dep_bundles)} bundles "
          f"({sum(p.stat().st_size for p in dep_bundles) / 2**20:.0f} MiB)")
    bs = BundleSet(dep_bundles)

    types, textures, shaders, seen_mb = [], {}, {}, set()
    raw_types = []
    for j in prefab_locs:
        main_bundle = bundle_path(L[j]["d"][0])
        b = Bundle(main_bundle, header_only=True)
        for n in b.nodes:
            if n.path.endswith((".resS", ".resource")):
                continue
            f = bs.sfile(n.path)
            for o in f.of_class(CLASS_MONOBEHAVIOUR):
                if (n.path, o.path_id) in seen_mb:
                    continue
                seen_mb.add((n.path, o.path_id))
                try:
                    head, r = read_monobehaviour_header(f, o)
                    script = bs.resolve(f, head["script"])
                    if not script or read_monoscript(*script)["class"] != PREFAB_CLASS:
                        continue
                    fields = read_prefab_fields(r)
                    go = bs.resolve(f, head["gameobject"])
                    name = read_gameobject(*go)["name"] if go else f"type{fields['globalId']}"
                except FormatError as e:
                    errors.append(f"{main_bundle.name} MonoBehaviour {o.path_id}: {e}")
                    continue
                raw_types.append((L[j]["id"], f, name, fields))

    grass_mats: dict[str, dict] = {}
    grass_meshes: dict[str, dict | None] = {}

    def export_material(mres, what: str) -> dict:
        """Material -> JSON (shader name, keywords, queue, tags, texture slots, floats, colors). Referenced
        textures are queued for the t2wtex export."""
        mat = read_material(*mres)
        tex_slots = {}
        for prop, slot in mat["textures"].items():
            tres = bs.resolve(mres[0], slot["texture"])
            key = None
            if tres:
                key = ref(*tres)
                textures.setdefault(key, tres)
            elif not slot["texture"].is_null:
                errors.append(f"{what}: texture {prop} unresolved")
            tex_slots[prop] = {"texture": key, "scale": list(slot["scale"]), "offset": list(slot["offset"])}
        sres = bs.resolve(mres[0], mat["shader"])
        shader_name, skey = None, None
        if sres:
            skey = ref(*sres)
            if skey not in shaders:
                shaders[skey] = read_shader_info(*sres)
            shader_name = shaders[skey]["name"]
        else:
            errors.append(f"{what}: shader unresolved")
        return {"name": mat["name"], "shader": shader_name, "shaderRef": skey,
                "keywords": mat["keywords"], "renderQueue": mat["render_queue"], "tags": mat["tags"],
                "textures": tex_slots, "floats": mat["floats"],
                "colors": {k: list(v) for k, v in mat["colors"].items()}}

    for addr, f, name, fields in raw_types:
        gid = fields["globalId"]
        if gid in (0, 255):
            errors.append(f"{name}: globalId {gid} (skipped, as the game does)")
            continue
        entry = {"id": gid, "name": name, "layer": fields["layer"], "filled": fields["filled"],
                 "hasGrassAbove": bool(fields["grasses"]), "address": addr, "material": None, "grasses": []}
        mres = bs.resolve(f, fields["material"])
        if mres is None and not fields["material"].is_null:
            errors.append(f"type {gid} '{name}': material reference unresolved")
        if mres:
            try:
                entry["material"] = export_material(mres, f"type {gid} '{name}'")
            except FormatError as e:
                errors.append(f"type {gid} '{name}' material: {e}")
        for g in fields["grasses"]:
            ge = {k: v for k, v in g.items() if k not in ("grassMesh", "grassMaterial")}
            for k, cls in (("grassMesh", "mesh"), ("grassMaterial", "material")):
                res = bs.resolve(f, g[k])
                ge[k] = None
                if res:
                    try:
                        key = ref(*res)
                        ge[k] = {"name": read_name(*res), "ref": key}
                        if cls == "material":
                            if key not in grass_mats:
                                grass_mats[key] = export_material(res, f"grass material {key}")
                            ge[k]["shader"] = grass_mats[key]["shader"]
                        elif key not in grass_meshes:
                            grass_meshes[key] = None
                            m = read_mesh(*res, bs.node_bytes)
                            mprobs = validate_mesh(m)
                            for p in mprobs:
                                errors.append(f"grass mesh '{m['name']}' ({key}): {p}")
                            grass_meshes[key] = m
                            m["problems"] = mprobs
                    except (FormatError, BundleError, struct.error) as e:
                        errors.append(f"type {gid} '{name}' grass {k}: {e}")
                elif not g[k].is_null:
                    errors.append(f"type {gid} '{name}' grass {k}: unresolved")
            entry["grasses"].append(ge)
        types.append(entry)

    if not types:
        die("no VoxelandBlockTypePrefab found")
    ids = Counter(t["id"] for t in types)
    dupes = sorted(i for i, c in ids.items() if c > 1)
    if dupes:
        errors.append(f"duplicate globalIds (the game would abort the palette): {dupes}")
    types.sort(key=lambda t: t["id"])

    # Textures: read grouped by the bundle that holds their image data.
    infos = []
    for key, (tf, to) in textures.items():
        try:
            infos.append((key, tf, to, read_texture2d(tf, to)))
        except FormatError as e:
            errors.append(f"texture {key}: {e}")
    infos.sort(key=lambda x: str(bs.cab_to_bundle.get(x[3]["stream_path"].rsplit("/", 1)[-1], "")))
    tex_out, tex_bytes_total, size_mismatch = {}, 0, 0
    for key, tf, to, t in infos:
        try:
            if t["inline_data"]:
                blob = t["inline_data"]
            else:
                node = t["stream_path"].rsplit("/", 1)[-1]
                data = bs.node_bytes(node)
                if data is None:
                    raise FormatError(f"resource node {node} not found in the dependency bundles")
                blob = data[t["stream_offset"]:t["stream_offset"] + t["stream_size"]]
                if len(blob) != t["stream_size"] or not t["stream_size"]:
                    raise FormatError(f"short read from {node}")
        except (FormatError, BundleError, OSError) as e:
            errors.append(f"texture {key} '{t['name']}': {e}")
            continue
        exp = expected_size(t["format"], t["width"], t["height"], t["mip_count"])
        if exp != len(blob):
            size_mismatch += 1
            errors.append(f"texture {key} '{t['name']}': {len(blob)} bytes, expected {exp} for format {t['format']}")
        fname = f"{safe(tf.path.name[4:12])}_{to.path_id & 0xFFFFFFFFFFFFFFFF:x}_{safe(t['name'])}.t2wtex"
        tex_out[key] = {"file": fname, "name": t["name"], "width": t["width"], "height": t["height"],
                        "format": t["format"], "mipCount": t["mip_count"], "colorSpace": t["color_space"],
                        "wrap": t["wrap"][0], "filter": t["filter"], "aniso": t["aniso"], "bytes": len(blob),
                        "_blob": blob}
        tex_bytes_total += len(blob)

    # Grass meshes -> grass/<name>.t2wmesh (name made unique on collision).
    mesh_out, used_names = {}, set()
    for key, m in sorted(grass_meshes.items(), key=lambda kv: (kv[1] or {}).get("name", "")):
        if m is None:
            continue
        base = safe(m["name"]) or "mesh"
        fname = base
        if fname.lower() in used_names:
            fname = f"{base}_{int(key.rsplit(':', 1)[1]) & 0xFFFFFFFF:08x}"
        used_names.add(fname.lower())
        blob = t2wmesh_bytes(m)
        mesh_out[key] = {"file": f"{fname}.t2wmesh", "name": m["name"], "vertexCount": m["vertexCount"],
                         "triangleCount": len(m["triangles"]) // 3, "submeshes": m["submeshes"],
                         "indexFormat": m["indexFormat"], "readable": m["readable"], "streamed": m["streamed"],
                         "channels": m["channels"], "bounds": [round(v, 5) for v in mesh_bounds(m)],
                         "hasNormals": m["normals"] is not None, "hasTangents": m["tangents"] is not None,
                         "hasUV0": m["uv0"] is not None, "problems": m["problems"], "_blob": blob}
    grass_entries = [g for t in types for g in t["grasses"]]
    grass_ok = sum(1 for g in grass_entries if g["grassMesh"] and g["grassMesh"]["ref"] in mesh_out
                   and g["grassMaterial"] and g["grassMaterial"]["ref"] in grass_mats)

    # Terrain surface table (resources.assets TextAsset).
    csv_bytes = None
    res = AssetDir(bz_data).open("resources.assets")
    if res is None:
        errors.append("cannot read resources.assets (BlockTypeClassifications not extracted)")
    else:
        for o in res.of_class(CLASS_TEXTASSET):
            r = res.reader(o)
            if r.string() == CSV_NAME:
                csv_bytes = r.bytes_(r.count(1 << 26))
                break
        if csv_bytes is None:
            errors.append(f"TextAsset {CSV_NAME} not found in resources.assets")
    csv_info = None
    if csv_bytes is not None:
        rows = [ln.split(",") for ln in csv_bytes.decode("utf-8").splitlines()[1:] if ln.strip()]
        mats = Counter(rw[3].strip() for rw in rows if len(rw) >= 4)
        csv_ids = {int(rw[0]) for rw in rows if rw and rw[0].strip().isdigit()}
        csv_info = {"file": f"{CSV_NAME}.csv", "rows": len(rows), "materials": dict(mats),
                    "lava_rows": sum(c for m, c in mats.items() if m.lower() == "lava"),
                    "block_ids_without_palette_type": sorted(csv_ids - set(ids)),
                    "sha1": hashlib.sha1(csv_bytes).hexdigest()}

    # Coverage of BZ terrain's used leaf types.
    leaves, nfiles, oct_problems = octree_used_types(find_octree_dir(bz_data))
    used = sorted(t for t in leaves if t != 0)
    missing = [t for t in used if t not in ids]
    no_mat = [t["id"] for t in types if t["id"] in leaves and not t["material"]]
    coverage = {"octree_files": nfiles, "used_leaf_types": len(used), "type0_leaves": leaves.get(0, 0),
                "missing_from_palette": missing, "used_without_material": no_mat,
                "palette_types_unused_by_terrain": sorted(set(ids) - set(leaves)), "problems": oct_problems[:20]}

    # Report.
    fmts = Counter(FORMAT_NAMES.get(v["format"], v["format"]) for v in tex_out.values())
    sizes = Counter(f"{v['width']}x{v['height']}" for v in tex_out.values())
    shader_names = Counter((t["material"] or {}).get("shader") for t in types)
    print(f"BZ palette: {len(types)} types (max id {max(ids)}), {sum(1 for t in types if t['material'])} with material, "
          f"{sum(1 for t in types if t['grasses'])} with grass, {len(tex_out)} textures "
          f"({tex_bytes_total / 2**20:.1f} MiB), {len(errors)} problems")
    print(f"  shaders (terrain): {dict(shader_names)}")
    print(f"  shaders (all seen): {sorted({s['name'] for s in shaders.values()})}")
    print(f"  texture formats: {dict(fmts)}; sizes: {dict(sizes)}; mip-chain size mismatches: {size_mismatch}")
    print(f"  terrain: {nfiles} octree files, {len(used)} used leaf types (+type 0), missing from palette: {missing}, "
          f"used without material: {no_mat}")
    gshaders = Counter(grass_mats[g["grassMaterial"]["ref"]]["shader"] for g in grass_entries
                       if g["grassMaterial"] and g["grassMaterial"]["ref"] in grass_mats)
    print(f"  grass: {sum(1 for t in types if t['grasses'])} types, {len(grass_entries)} entries "
          f"({grass_ok} with mesh + material), {len(mesh_out)}/{len(grass_meshes)} meshes decoded, "
          f"{len(grass_mats)} materials; entry shaders {dict(gshaders)}")
    if mesh_out:
        vc = [v["vertexCount"] for v in mesh_out.values()]
        tc = [v["triangleCount"] for v in mesh_out.values()]
        ext = [max(v["bounds"][i + 3] - v["bounds"][i] for i in range(3)) for v in mesh_out.values()]
        print(f"    mesh verts {min(vc)}..{max(vc)}, tris {min(tc)}..{max(tc)}, largest extent "
              f"{min(ext):.2f}..{max(ext):.2f} m, streamed {sum(v['streamed'] for v in mesh_out.values())}, "
              f"readable {sum(v['readable'] for v in mesh_out.values())}, index formats "
              f"{dict(Counter(v['indexFormat'] for v in mesh_out.values()))}, channel sets "
              f"{dict(Counter(tuple(v['channels']) for v in mesh_out.values()))}, "
              f"with problems {sum(1 for v in mesh_out.values() if v['problems'])}")
    if csv_info:
        print(f"  {CSV_NAME}:{csv_info['rows']} rows, materials {csv_info['materials']}, lava rows {csv_info['lava_rows']}")
    for e in errors[:30]:
        print("  !", e)

    if a.dry_run:
        print(f"dry run: would write {a.out}")
        return

    out = a.out
    if out.exists():
        mf = out / "manifest.json"
        if any(out.iterdir()) and not (mf.is_file() and "extract_bz_palette.py" in mf.read_text(encoding="utf-8")):
            die(f"{out} exists and was not written by this tool; remove it yourself")
        shutil.rmtree(out)
    (out / "textures").mkdir(parents=True)
    for info in tex_out.values():
        blob = info.pop("_blob")
        with open(out / "textures" / info["file"], "wb") as h:
            h.write(b"T2WT" + struct.pack("<I5iI", 1, info["width"], info["height"], info["format"],
                                          info["mipCount"], info["colorSpace"], len(blob)) + blob)
    (out / "grass").mkdir()
    for info in mesh_out.values():
        (out / "grass" / info["file"]).write_bytes(info.pop("_blob"))
    if csv_bytes is not None:
        (out / f"{CSV_NAME}.csv").write_bytes(csv_bytes)
    palette = {"format": 1, "source": "BelowZero", "label": label, "types": types, "textures": tex_out,
               "grassMeshes": mesh_out, "grassMaterials": grass_mats,
               "shaders": {k: v for k, v in sorted(shaders.items())}}
    (out / "palette.json").write_text(json.dumps(palette, indent=1), encoding="utf-8")
    manifest = {
        "tool": "extract_bz_palette.py", "version": TOOL_VERSION, "utc": datetime.now(timezone.utc).isoformat(),
        "inputs": {"bz_data": str(bz_data), "catalog_sha1": hashlib.sha1(raw).hexdigest(), "label": label,
                   "prefab_locations": len(prefab_locs), "bundles": len(dep_bundles)},
        "counts": {"types": len(types), "textures": len(tex_out), "texture_bytes": tex_bytes_total,
                   "texture_formats": dict(fmts), "grass_types": sum(1 for t in types if t["grasses"]),
                   "grass_entries": len(grass_entries), "grass_entries_complete": grass_ok,
                   "grass_meshes": len(mesh_out), "grass_materials": len(grass_mats),
                   "grass_shaders": dict(gshaders), "problems": len(errors)},
        "blockTypeClassifications": csv_info, "terrain_coverage": coverage, "problems": errors,
    }
    (out / "manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    print(f"wrote {out}")


if __name__ == "__main__":
    main()
