using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UWE;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Extra Below Zero grass layers. SN's VoxelandBlockType holds one grass; BZ block types hold up to five
    /// (BzPalette keeps the densest as the primary). This postfix on VoxelandGrassBuilder.CreateMeshData builds a
    /// grass mesh for each remaining BZ entry (<see cref="BzPalette.ExtraGrass"/>) and appends it to the builder's
    /// private builtMeshes/types lists, which CreateUnityMeshes later turns into one ChunkGrass renderer per entry
    /// (material = types[i].grassMaterial).
    ///
    /// Only chunks meshed with the published BZ palette are touched: WorldStreaming.MeshBuilder is the chunk and its
    /// IVoxeland.types returns the blockTypes passed to MeshBuilder.Reset, i.e. the array RegionPalette swaps in.
    ///
    /// Runs on meshing worker threads: never throws, never logs, no Unity object APIs (only math structs, the game's
    /// pool/buffer types and EnumerateGrass, exactly what CreateMeshData itself uses).
    /// </summary>
    internal static class BzGrassLayers
    {
        internal static ConfigEntry<bool> Enabled;

        private static AccessTools.FieldRef<VoxelandGrassBuilder, List<MeshBuffer>> _builtMeshes;
        private static AccessTools.FieldRef<VoxelandGrassBuilder, List<VoxelandBlockType>> _types;
        private static AccessTools.FieldRef<VoxelandGrassBuilder, MeshBufferPools> _pools;
        private static AccessTools.FieldRef<NativeLinearArrayHeap<TerrainGrassVertex>, int> _grassHeapOffset;
        private static AccessTools.FieldRef<NativeLinearArrayHeap<ushort>, int> _indexHeapOffset;
        private static volatile bool _active;

        private static long _chunks, _meshes, _verts, _budgetSkips, _budgetTrims, _poolSkips, _errors;

        public static long ExtraMeshes => Interlocked.Read(ref _meshes);

        public static string Status =>
            !_active ? "grass layers: off" :
            $"grass layers: {Interlocked.Read(ref _meshes)} extra meshes ({Interlocked.Read(ref _verts)} verts) in " +
            $"{Interlocked.Read(ref _chunks)} chunks; budget: {Interlocked.Read(ref _budgetSkips)} skipped, " +
            $"{Interlocked.Read(ref _budgetTrims)} thinned; pool full {Interlocked.Read(ref _poolSkips)}; errors {Interlocked.Read(ref _errors)}";

        public static void Apply(Harmony harmony, ConfigFile config)
        {
            Enabled = config.Bind("World", "BzGrassLayers", true,
                "Draw all of Below Zero's grass layers on BZ terrain (SN block types hold one grass; the extra BZ entries " +
                "get their own ChunkGrass meshes, within the game's per-chunk grass budget). Needs BzPalette = BelowZero.");
            if (!Enabled.Value) return;
            try
            {
                _builtMeshes = AccessTools.FieldRefAccess<VoxelandGrassBuilder, List<MeshBuffer>>("builtMeshes");
                _types = AccessTools.FieldRefAccess<VoxelandGrassBuilder, List<VoxelandBlockType>>("types");
                _pools = AccessTools.FieldRefAccess<VoxelandGrassBuilder, MeshBufferPools>("pools");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BzGrassLayers: VoxelandGrassBuilder fields not found; disabled. " + e.Message);
                return;
            }
            // Optional: lets the postfix see the pool's free space instead of relying on its exception.
            try
            {
                _grassHeapOffset = AccessTools.FieldRefAccess<NativeLinearArrayHeap<TerrainGrassVertex>, int>("offset");
                _indexHeapOffset = AccessTools.FieldRefAccess<NativeLinearArrayHeap<ushort>, int>("offset");
            }
            catch { _grassHeapOffset = null; _indexHeapOffset = null; }

            var target = AccessTools.Method(typeof(VoxelandGrassBuilder), nameof(VoxelandGrassBuilder.CreateMeshData),
                new[] { typeof(IVoxelandChunk), typeof(VoxelandGrassBuilder.Settings) });
            if (target == null) { Plugin.Log.LogWarning("BzGrassLayers: VoxelandGrassBuilder.CreateMeshData not found; disabled."); return; }
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(BzGrassLayers), nameof(CreateMeshDataPostfix)));
            _active = true;
            Plugin.Log.LogInfo("BzGrassLayers: VoxelandGrassBuilder.CreateMeshData postfix applied" +
                               (_grassHeapOffset == null ? " (no pool offset field: relying on exceptions)" : ""));
        }

        private static void CreateMeshDataPostfix(VoxelandGrassBuilder __instance, IVoxelandChunk chunk, VoxelandGrassBuilder.Settings settings)
        {
            try
            {
                if (!_active || __instance == null || chunk == null || settings == null) return;
                var palette = RegionPalette.Current; // volatile read first: publishes BzPalette's statics
                if (palette == null) return;
                var land = chunk.land;
                if (land == null || !ReferenceEquals(land.types, palette)) return;
                var extras = BzPalette.ExtraGrass;
                if (extras == null || !ReferenceEquals(BzPalette.ExtraGrassPalette, palette)) return;

                var built = _builtMeshes(__instance);
                var types = _types(__instance);
                var pools = _pools(__instance);
                if (built == null || types == null || pools == null || built.Count != types.Count) return;
                var used = chunk.usedTypes;
                if (used == null) return;

                int usedVerts = 0, usedIdx = 0;
                for (int i = 0; i < built.Count; i++)
                    if (built[i] != null) { usedVerts += built[i].numVerts; usedIdx += built[i].numTris; }

                int first = built.Count;
                int count = used.Count;
                for (int i = 0; i < count; i++)
                {
                    byte num = used[i].num;
                    var layers = num < extras.Length ? extras[num] : null;
                    if (layers == null) continue;
                    for (int k = 0; k < layers.Length; k++)
                    {
                        var layer = layers[k];
                        if (layer == null) continue;
                        BuildLayer(chunk, settings, pools, built, types, layer, num, k + 1, ref usedVerts, ref usedIdx);
                    }
                }

                if (built.Count > first)
                {
                    for (int i = first; i < built.Count; i++) built[i]?.RecalculateBoundsThreaded();
                    Interlocked.Increment(ref _chunks);
                }
            }
            catch { Interlocked.Increment(ref _errors); }
        }

        /// <summary>One grass entry for one type: budget, placement count, buffer, vertices. Same rules as the
        /// game's per-type step, with a per-layer seed so layers don't sit exactly on each other.</summary>
        private static void BuildLayer(IVoxelandChunk chunk, VoxelandGrassBuilder.Settings settings, MeshBufferPools pools,
            List<MeshBuffer> built, List<VoxelandBlockType> types, VoxelandBlockType layer, byte num, int layerIndex,
            ref int usedVerts, ref int usedIdx)
        {
            var gv = layer.grassVerts;
            var gn = layer.grassNormals;
            var gtan = layer.grassTangents;
            var guv = layer.grassUVs;
            var gtri = layer.grassTris;
            if (!layer.hasGrassAbove || gv == null || gn == null || gtan == null || guv == null || gtri == null) return;
            if (gv.Length == 0 || gtri.Length == 0 || gn.Length < gv.Length || gtan.Length < gv.Length || guv.Length < gv.Length) return;

            int vertRoom = System.Math.Min(settings.maxVerts - usedVerts, 65535);
            int idxRoom = settings.maxTris * 3 - usedIdx;
            int cap = System.Math.Min(vertRoom / gv.Length, idxRoom / gtri.Length);
            cap = (int)(cap * 0.8f);
            if (cap <= 0) { Interlocked.Increment(ref _budgetSkips); return; }

            int seed = num + 97 * layerIndex;
            float reduction = settings.reduction;
            int n = chunk.EnumerateGrass(layer, num, seed, reduction).Count();
            if (n == 0) return;
            if (n > cap)
            {
                float t = 1f - (float)cap / n;
                reduction = reduction + (1f - reduction) * (t < 0f ? 0f : t > 1f ? 1f : t);
                n = cap;
                Interlocked.Increment(ref _budgetTrims);
            }
            int nv = gv.Length * n;
            int ni = gtri.Length * n;
            if (nv <= 0 || ni <= 0) return;

            if (_grassHeapOffset != null && _indexHeapOffset != null)
            {
                var gh = pools.terrainGrassVertices;
                var ih = pools.indices;
                if (gh == null || ih == null) return;
                if (gh.MaxSize - _grassHeapOffset(gh) < nv || ih.MaxSize - _indexHeapOffset(ih) < ni)
                {
                    Interlocked.Increment(ref _poolSkips);
                    return;
                }
            }

            var mb = new MeshBuffer();
            bool added = false;
            try
            {
                mb.Acquire(pools, nv, ni, MeshBuffer.MeshBufferType.Grass);
                var verts = mb.grassVertices;
                var tris = mb.triangles;
                if (verts == null || tris == null) { Release(mb, pools); return; }

                var rng = new Rng((uint)(chunk.offsetX * 9999 + chunk.offsetY * 999 + chunk.offsetZ * 99) ^ (uint)(layerIndex * 0x9E3779B1u) ^ num);
                int v = 0, ti = 0, placed = 0;
                foreach (var gp in chunk.EnumerateGrass(layer, num, seed, reduction))
                {
                    if (placed >= n) break;
                    if (!Place(gp, layer, ref rng, out var quat, out var origin, out var scale, out var faceNormal)) continue;
                    int baseVert = v;
                    for (int j = 0; j < gv.Length; j++)
                    {
                        var vtx = new TerrainGrassVertex
                        {
                            position = origin + quat * (scale * gv[j]),
                            normal = quat * gn[j],
                            tangent = quat * (Vector3)gtan[j], // w = 0, as the game's own builder writes it
                            uv = guv[j],
                        };
                        float h = Vector3.Dot(vtx.position - origin, faceNormal) / 5f;
                        vtx.color = new Color(rng.NextByte() / 255f, rng.NextByte() / 255f, rng.NextByte() / 255f, h < 0f ? 0f : h > 1f ? 1f : h);
                        verts[v++] = vtx;
                    }
                    for (int k = 0; k < gtri.Length; k++) tris[ti++] = (ushort)(baseVert + gtri[k]);
                    placed++;
                }
                if (placed == 0) { Release(mb, pools); return; }
                mb.Clamp(v, ti);
                built.Add(mb);
                types.Add(layer);
                added = true;
                usedVerts += nv;
                usedIdx += ni;
                Interlocked.Increment(ref _meshes);
                Interlocked.Add(ref _verts, v);
            }
            catch
            {
                if (!added) Release(mb, pools);
                Interlocked.Increment(ref _errors);
            }
        }

        /// <summary>Hands a buffer that won't be used back to the pools. MeshBuffer.Return frees the index block
        /// unconditionally, so a half-acquired buffer frees its vertex block by hand.</summary>
        private static void Release(MeshBuffer mb, MeshBufferPools pools)
        {
            try
            {
                if (mb.grassVertices != null && mb.triangles != null) mb.Return();
                else if (mb.grassVertices != null) pools.terrainGrassVertices.Free(mb.grassVertices);
                else if (mb.triangles != null) pools.indices.Free(mb.triangles);
            }
            catch { }
        }

        /// <summary>Orientation, origin and scale of one grass instance on a face quad: aligned to the face normal,
        /// optional random spin around it, optional Z-up flip, jitter inside the quad, scale between min and max.</summary>
        private static bool Place(VoxelandChunk.GrassPos gp, VoxelandTypeBase s, ref Rng rng,
            out Quaternion quat, out Vector3 origin, out float scale, out Vector3 faceNormal)
        {
            quat = Quaternion.identity; origin = default; scale = 1f; faceNormal = Vector3.up;
            var verts = gp.face?.verts;
            if (verts == null || verts.Length < 9) return false;
            Vector3 a = gp.GetVert(0), b = gp.GetVert(1), c = gp.GetVert(2), d = gp.GetVert(3);
            Vector3 center = (a + b + c + d) * 0.25f;
            faceNormal = gp.skipHiRes
                ? (verts[0].normal + verts[2].normal + verts[4].normal + verts[6].normal).normalized
                : verts[8].normal;
            quat = Quaternion.FromToRotation(Vector3.up, faceNormal);
            if (s.grassRandomSpin) quat *= Quaternion.AngleAxis(rng.NextFloat() * 360f, Vector3.up);
            if (s.grassZUp) quat *= Quaternion.AngleAxis(-90f, Vector3.right);
            float jitter = System.Math.Min(0.5f, s.grassJitter);
            Vector3 e1 = (b - a).normalized, e2 = (c - a).normalized;
            Vector3 offset = e1 * (jitter * (rng.NextFloat() - 0.5f)) + e2 * (jitter * (rng.NextFloat() - 0.5f));
            float u = rng.NextFloat();
            scale = s.grassMinScale + (s.grassMaxScale - s.grassMinScale) * u;
            origin = center + offset;
            return true;
        }

        /// <summary>xorshift32: allocation-free, deterministic per chunk and layer.</summary>
        private struct Rng
        {
            private uint _s;
            public Rng(uint seed) { _s = seed == 0 ? 0x6D2B79F5u : seed; Next(); }
            private uint Next() { uint x = _s; x ^= x << 13; x ^= x >> 17; x ^= x << 5; _s = x; return x; }
            public float NextFloat() => (Next() >> 8) * (1f / 16777216f);
            public byte NextByte() => (byte)(Next() >> 24);
        }
    }
}
