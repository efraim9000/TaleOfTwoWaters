using System;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Grows SN's eco-region grid along z so it covers the merged world.
    ///
    /// SN EcoRegionManager (decomp/sn/EcoRegionManager.cs, checked 2026-12-06): 256 x 128 x 256 regions of 16 m, private Bounds
    /// ecoRegionsBounds centred on (0, 100 - 1024, 0), so x/z only span -2048..2048. GetRegionXYZ returns false outside the
    /// bounds, so FindNearestTarget finds nothing and EcoTargets register nowhere in the BZ half (z 2112..6272): BZ creatures saw
    /// the player (GetCanSeeObject true) but AggressiveWhenSeeTarget never got a target (aggression stayed 0). Regions live in a
    /// Dictionary&lt;Int3, EcoRegion&gt;; the size appears only in ecoRegionsBounds, the private Int3 regionBoundsMax (clamp) and the
    /// private CheckBounds(Int3) (literal 256/128/256). This patch sets the z extent to the expanded grid and replaces the
    /// bounds check with the new limits. x/y and the SN half's indices are unchanged (min.z stays -2048).
    /// </summary>
    internal static class EcoRegionGrid
    {
        private const float RegionSize = 16f;
        private const float MinZ = -2048f;
        private static int _numZ = 256;
        internal static string Status = "EcoRegionGrid: off";

        internal static void Apply(Harmony harmony, ConfigFile cfg, float worldMaxZ)
        {
            if (!cfg.Bind("World", "EcoRegionGrid", true,
                    "Extend SN's eco-region grid (creature targets, food, aggression) over the expanded world's z range. " +
                    "Without it BZ-half creatures never find targets.").Value) return;
            try
            {
                _numZ = Mathf.CeilToInt((worldMaxZ - MinZ) / RegionSize);
                if (_numZ <= 256) { Status = "EcoRegionGrid: not needed"; return; }
                var ctor = AccessTools.Constructor(typeof(EcoRegionManager), Type.EmptyTypes);
                var check = AccessTools.Method(typeof(EcoRegionManager), "CheckBounds");
                if (ctor == null || check == null || AccessTools.Field(typeof(EcoRegionManager), "ecoRegionsBounds") == null ||
                    AccessTools.Field(typeof(EcoRegionManager), "regionBoundsMax") == null)
                {
                    Status = "EcoRegionGrid: EcoRegionManager members not found, off";
                    Plugin.Log.LogWarning(Status);
                    return;
                }
                harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(EcoRegionGrid), nameof(CtorPostfix)));
                harmony.Patch(check, prefix: new HarmonyMethod(typeof(EcoRegionGrid), nameof(CheckBoundsPrefix)));
                Status = $"EcoRegionGrid: z regions 256 -> {_numZ} (z {MinZ:F0}..{MinZ + _numZ * RegionSize:F0})";
                Plugin.Log.LogInfo(Status);
            }
            catch (Exception e)
            {
                Status = "EcoRegionGrid: failed, off (" + e.Message + ")";
                Plugin.Log.LogError(Status);
            }
        }

        private static void CtorPostfix(EcoRegionManager __instance)
        {
            try
            {
                var tr = Traverse.Create(__instance);
                var b = tr.Field("ecoRegionsBounds").GetValue<Bounds>();
                float half = _numZ * RegionSize * 0.5f;
                b.center = new Vector3(b.center.x, b.center.y, MinZ + half);
                b.extents = new Vector3(b.extents.x, b.extents.y, half);
                tr.Field("ecoRegionsBounds").SetValue(b);
                var max = tr.Field("regionBoundsMax").GetValue<Int3>();
                tr.Field("regionBoundsMax").SetValue(new Int3(max.x, max.y, _numZ - 1));
            }
            catch { /* leaves SN's grid; never throw from the singleton's constructor */ }
        }

        private static bool CheckBoundsPrefix(Int3 index, ref bool __result)
        {
            __result = index.x >= 0 && index.x < 256 && index.y >= 0 && index.y < 128 && index.z >= 0 && index.z < _numZ;
            return false;
        }
    }
}
