using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
#if HAS_NAUTILUS
using Nautilus.Handlers;
#endif

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Registers BZ-only TechType names at their Below Zero values, so converted BZ prefabs (which keep the raw BZ value)
    /// resolve to a name: TechTypeExtensions.AsString → "HeatingGel" instead of "4524", console "item HeatingGel" works,
    /// and other mods see a named TechType.
    ///
    /// Nautilus 1.0 (decomp/nautilus, checked 2026-12-06) has no API for a chosen value: EnumBuilder.TryAddEnum takes the
    /// value from EnumCacheManager.RequestCacheForTypeName, which first looks in the cache read from
    /// BepInEx/config/Nautilus/TechTypeCache/TechTypeCache.txt (private DoubleKeyDictionary entriesFromFile, filled by
    /// internal LoadCache()), else GetNextAvailableIndex() (above SN's largest vanilla value, 10004). This class seeds
    /// entriesFromFile with (BZ value, name) by reflection, then calls EnumHandler.AddEntry&lt;TechType&gt;(name), which
    /// takes the seeded value and runs Nautilus' OnTechTypeRegistered (TechTypeExtensions dictionaries) and its Enum
    /// patches (ToString/Parse/IsDefined/GetValues). Nautilus saves the pair to its cache file on game save, like any
    /// registration. Safe ranges: every BZ-only value used here is below SN's largest value (extract_bz_items.py drops
    /// DataChip/Anomaly/BaseMoonpoolExpansion, 10005-10007, which collide with Nautilus' range), so no mod is ever handed
    /// these values. Names another mod registered (case-insensitive, e.g. SeatruckPort's Seatruck*) are skipped, and so
    /// are values already in the cache under another name. Fails soft: any missing member → nothing registered.
    /// </summary>
    internal static class BzItemsNames
    {
        public static string Status { get; private set; } = "not registered";

        internal static void Register(Dictionary<string, int> names)
        {
            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Snowfox.NautilusGuid)) { Status = "not registered (Nautilus not installed)"; return; }
            try { Status = RegisterWithNautilus(names); }
            catch (Exception e) { Status = "registration failed: " + e.Message; Plugin.Log.LogError("BzItems: name " + Status + "\n" + e); return; }
            Plugin.Log.LogInfo("BzItems: names " + Status);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string RegisterWithNautilus(Dictionary<string, int> names)
        {
#if HAS_NAUTILUS
            // EnumBuilder<TechType>.CacheManager (internal static property) -> EnumCacheManager<TechType>
            var builderType = typeof(EnumBuilder<TechType>);
            var manager = AccessTools.Property(builderType, "CacheManager")?.GetValue(null);
            if (manager == null) return "not registered (EnumBuilder<TechType>.CacheManager not found)";
            var mt = manager.GetType();
            var loadCache = AccessTools.Method(mt, "LoadCache");
            var fromFile = AccessTools.Field(mt, "entriesFromFile")?.GetValue(manager);
            if (loadCache == null || fromFile == null) return "not registered (EnumCacheManager.LoadCache / entriesFromFile not found)";
            loadCache.Invoke(manager, null); // read the cache file first, so seeding never clashes with its lines
            var dt = fromFile.GetType();
            var tryName = AccessTools.Method(dt, "TryGetValue", new[] { typeof(string), typeof(int).MakeByRefType() });
            var isKnownInt = AccessTools.Method(dt, "IsKnownKey", new[] { typeof(int) });
            var add = AccessTools.Method(dt, "Add", new[] { typeof(int), typeof(string) });
            if (tryName == null || isKnownInt == null || add == null) return "not registered (DoubleKeyDictionary members not found)";

            int ok = 0, taken = 0, clash = 0, failed = 0;
            var own = typeof(BzItemsNames).Assembly;
            foreach (var kv in names)
            {
                if (EnumHandler.ModdedEnumExists<TechType>(kv.Key)) { taken++; continue; }
                var args = new object[] { kv.Key, 0 };
                bool inFile = (bool)tryName.Invoke(fromFile, args);
                if (inFile && (int)args[1] != kv.Value) { clash++; continue; }
                if (!inFile)
                {
                    if ((bool)isKnownInt.Invoke(fromFile, new object[] { kv.Value })) { clash++; continue; }
                    add.Invoke(fromFile, new object[] { kv.Value, kv.Key });
                }
                var b = EnumHandler.AddEntry<TechType>(kv.Key, own);
                if (b != null && (int)b.Value == kv.Value) ok++;
                else failed++;
            }
            return $"{ok} registered at BZ values, {taken} already registered by another mod, {clash} cache clashes, {failed} failed";
#else
            return "not registered (built without Nautilus.dll)";
#endif
        }
    }
}
