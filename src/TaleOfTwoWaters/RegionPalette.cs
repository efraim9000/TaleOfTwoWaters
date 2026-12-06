using System;
using System.Threading;
using HarmonyLib;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Per-region terrain palette. Terrain chunks whose block range starts at or beyond <see cref="BoundaryZ"/>
    /// (the Below Zero half of the expanded grid) resolve octree type bytes against a second 256-slot
    /// VoxelandBlockType[] instead of Subnautica's own palette.
    ///
    /// Hook (verified in the SN decompile): WorldStreaming.MeshBuilder.Reset(int levelId, Int3 cellId, int cellSize,
    /// ClipMapManager.LevelSettings, VoxelandBlockType[] blockTypes). ClipmapCell.BeginBuildMesh passes
    /// WorldStreamer.blockTypes here; it is the only reader of that array, and every later meshing step (layer sort,
    /// gloss, grass, BuildLayerObjects materials) reads MeshBuilder's own field. Runs on meshing worker threads:
    /// integer math and a volatile read only, never throws, never logs, never calls Unity.
    ///
    /// 4096 is a multiple of every clipmap cell size (16 &lt;&lt; level, levels 0..4), so no cell straddles the regions.
    /// SN terrain is empty at block z >= 4000 and BZ starts at 4160, so neither side reads the other's bytes.
    /// </summary>
    internal static class RegionPalette
    {
        public const int BoundaryZ = 4096;
        private static VoxelandBlockType[] _alt;
        private static long _swaps;

        public static long Swaps => Interlocked.Read(ref _swaps);
        public static bool HasPalette => Volatile.Read(ref _alt) != null;
        /// <summary>The published BZ-half palette (the exact array swapped into MeshBuilder.Reset), or null.</summary>
        public static VoxelandBlockType[] Current => Volatile.Read(ref _alt);

        /// <summary>Publish a fully initialised palette (main thread). Never mutate it afterwards.</summary>
        public static void Publish(VoxelandBlockType[] palette)
        {
            if (palette == null || palette.Length != 256) throw new ArgumentException("palette must have 256 slots");
            for (int i = 1; i < 256; i++)
                if (palette[i] == null) throw new ArgumentException($"palette slot {i} is null");
            Volatile.Write(ref _alt, palette);
        }

        /// <summary>Called by the WorldStreamer.Start prefix (main thread) with SN's live palette.</summary>
        public static Action<VoxelandBlockType[]> OnHostPalette;

        public static void Apply(Harmony harmony)
        {
            var start = AccessTools.Method(typeof(WorldStreaming.WorldStreamer), nameof(WorldStreaming.WorldStreamer.Start),
                new[] { typeof(VoxelandBlockType[]), typeof(WorldStreaming.WorldStreamer.Settings) });
            if (start != null) harmony.Patch(start, prefix: new HarmonyMethod(typeof(RegionPalette), nameof(StartPrefix)));
            else Plugin.Log.LogWarning("RegionPalette: WorldStreamer.Start(VoxelandBlockType[], Settings) not found.");

            var target = AccessTools.Method(typeof(WorldStreaming.MeshBuilder), nameof(WorldStreaming.MeshBuilder.Reset));
            if (target == null) { Plugin.Log.LogWarning("RegionPalette: MeshBuilder.Reset not found; disabled."); return; }
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(RegionPalette), nameof(ResetPrefix)));
            Plugin.Log.LogInfo("RegionPalette: MeshBuilder.Reset hooked (boundary block z " + BoundaryZ + ")");
        }

        // LargeWorld.MountWorldAsync calls this on the main thread with land.types, after LoadPalette ran
        // RuntimeInit on every slot and before any terrain cell is meshed.
        private static void StartPrefix(VoxelandBlockType[] blockTypes)
        {
            try { OnHostPalette?.Invoke(blockTypes); }
            catch (Exception e) { Plugin.Log.LogError("RegionPalette: building the region palette failed: " + e); }
        }

        /// <summary>
        /// Stopgap: SN's own types, every empty slot filled with the first valid type, padded to 256. BZ terrain then
        /// meshes (shape and collision are right, materials are SN's) instead of hitting null slots on worker threads.
        /// </summary>
        public static VoxelandBlockType[] BuildFallback(VoxelandBlockType[] host)
        {
            VoxelandBlockType fill = null;
            for (int i = 1; i < host.Length && fill == null; i++) if (host[i] != null && host[i].material != null) fill = host[i];
            var res = new VoxelandBlockType[256];
            for (int i = 0; i < 256; i++)
            {
                var t = i < host.Length ? host[i] : null;
                res[i] = (t != null && (i == 0 || t.material != null)) ? t : fill;
            }
            if (res[0] == null) res[0] = fill;
            return res;
        }

        private static void ResetPrefix(Int3 cellId, int cellSize, ref VoxelandBlockType[] blockTypes)
        {
            try
            {
                var alt = Volatile.Read(ref _alt);
                if (alt != null && cellId.z * cellSize >= BoundaryZ)
                {
                    blockTypes = alt;
                    Interlocked.Increment(ref _swaps);
                }
            }
            catch { }
        }
    }
}
