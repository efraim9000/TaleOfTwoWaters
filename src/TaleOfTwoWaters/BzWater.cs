using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Adds Below Zero's per-biome water settings (absorption, scattering, murkiness, temperature, ...) to
    /// Subnautica's WaterBiomeManager, from data/bz_atmosphere/bz_water_biomes.json (tools/extract_bz_atmosphere.py).
    ///
    /// Hook (verified in decomp/sn): prefix on WaterBiomeManager.Start (private, main thread, Main scene load). Start
    /// builds biomeLookup and biomeSkies from the public biomeSettings list, Update builds the settings textures, so
    /// appending before Start needs no cache rebuild. Names SN already has are skipped (SN wins). The list holds at
    /// most 254 entries (biome index + 1 is stored in a byte).
    ///
    /// BZ biome names without an entry in BZ (tundraVoid, waterVoid, rocketArea, ...) get default settings with BZ's
    /// fallback water temperature of 6 °C, as BZ itself would use.
    ///
    /// Skies: BZ sky prefabs are not loadable in SN yet. Each entry uses SN's sky of the same name if SN has one,
    /// otherwise SN's first sky. Proper BZ skies are open work.
    /// </summary>
    internal static class BzWater
    {
        private const int MaxEntries = 254;
        private static string _file;
        private static IEnumerable<string> _bzBiomeNames;
        private static IEnumerable<string> _extraFiles;
        public static string Status = "BzWater: not applied";

        public static void Apply(Harmony harmony, string file, IEnumerable<string> bzBiomeNames, IEnumerable<string> extraFiles = null)
        {
            _file = file;
            _bzBiomeNames = bzBiomeNames;
            _extraFiles = extraFiles;
            if (!File.Exists(file)) { Status = "BzWater: " + file + " missing; disabled"; Plugin.Log.LogError(Status); return; }
            var start = AccessTools.Method(typeof(WaterBiomeManager), "Start");
            if (start == null) { Plugin.Log.LogWarning("BzWater: WaterBiomeManager.Start not found; disabled."); return; }
            harmony.Patch(start, prefix: new HarmonyMethod(typeof(BzWater), nameof(StartPrefix)));
        }

        private static void StartPrefix(WaterBiomeManager __instance)
        {
            try { Inject(__instance); }
            catch (Exception e) { Plugin.Log.LogError("BzWater failed, SN water settings unchanged: " + e); }
        }

        private static void Inject(WaterBiomeManager wbm)
        {
            var list = wbm.biomeSettings;
            var have = new HashSet<string>(list.Select(b => b.name), StringComparer.OrdinalIgnoreCase);
            var skiesByName = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in list) if (b.skyPrefab != null && !skiesByName.ContainsKey(b.skyPrefab.name)) skiesByName[b.skyPrefab.name] = b.skyPrefab;
            var defaultSky = list.Count > 0 ? list[0].skyPrefab : null;

            var entries = new List<JObject>();
            foreach (JObject e in JObject.Parse(File.ReadAllText(_file))["waterBiomeManager"]["biomeSettings"]) entries.Add(e);
            // Extra files in the same format (e.g. data/transition/transition_water.json); a bad file only skips itself.
            foreach (var extra in _extraFiles ?? Enumerable.Empty<string>())
            {
                try { foreach (JObject e in JObject.Parse(File.ReadAllText(extra))["waterBiomeManager"]["biomeSettings"]) entries.Add(e); }
                catch (Exception ex) { Plugin.Log.LogWarning("BzWater: extra water file skipped: " + extra + ": " + ex.Message); }
            }
            int added = 0, skipped = 0, matchedSky = 0, synthetic = 0;
            foreach (var e in entries)
            {
                var name = (string)e["name"];
                if (string.IsNullOrEmpty(name) || have.Contains(name)) { skipped++; continue; }
                if (list.Count >= MaxEntries) { Plugin.Log.LogWarning($"BzWater: {MaxEntries} entries reached; {name} and later skipped"); break; }
                var s = (JObject)e["settings"];
                var skyName = (string)e["skyPrefab"]?["name"];
                GameObject sky = defaultSky;
                if (skyName != null && skiesByName.TryGetValue(skyName, out var snSky)) { sky = snSky; matchedSky++; }
                list.Add(new WaterBiomeManager.BiomeSettings
                {
                    name = name,
                    settings = new WaterscapeVolume.Settings
                    {
                        absorption = V3(s["absorption"]),
                        scattering = (float)s["scattering"],
                        scatteringColor = Col(s["scatteringColor"]),
                        murkiness = (float)s["murkiness"],
                        emissive = Col(s["emissive"]),
                        emissiveScale = (float)s["emissiveScale"],
                        startDistance = (float)s["startDistance"],
                        sunlightScale = (float)s["sunlightScale"],
                        ambientScale = (float)s["ambientScale"],
                        temperature = (float)s["temperature"],
                    },
                    skyPrefab = sky,
                });
                have.Add(name);
                added++;
            }
            foreach (var name in _bzBiomeNames ?? Enumerable.Empty<string>())
            {
                if (have.Contains(name) || list.Count >= MaxEntries) continue;
                list.Add(new WaterBiomeManager.BiomeSettings
                {
                    name = name,
                    settings = new WaterscapeVolume.Settings { temperature = 6f },
                    skyPrefab = defaultSky,
                });
                have.Add(name);
                synthetic++;
            }
            Status = $"BzWater: {added} BZ water biomes added ({skipped} skipped, SN has them), {synthetic} synthetic, " +
                     $"{matchedSky} with a same-named SN sky; list now {list.Count}/{MaxEntries}";
            Plugin.Log.LogInfo(Status);
        }

        private static Vector3 V3(JToken t) { var a = (JArray)t; return new Vector3((float)a[0], (float)a[1], (float)a[2]); }
        private static Color Col(JToken t) { var a = (JArray)t; return new Color((float)a[0], (float)a[1], (float)a[2], a.Count > 3 ? (float)a[3] : 1f); }
    }
}
