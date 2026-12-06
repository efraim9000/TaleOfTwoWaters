using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UWE;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Adds Below Zero's entity loot distribution and world entity infos to Subnautica, so the EntitySlotsPlaceholder
    /// slots in the shifted BZ cells spawn BZ fish, plants and resources. Data: data/bz_loot/bz_loot.json from
    /// tools/extract_bz_loot.py. Mirror of the BZ-base prototype's SnLoot, reversed.
    ///
    /// Hooks (verified in decomp/sn, see docs/FACTS.md "BZ loot in SN"):
    /// * Postfix on LootDistributionData.Load(string). CSVEntitySpawner.ResetSpawner calls it with
    ///   "Balance/EntityDistributions" (via CellManager.ResetEntityDistributions, main thread). The postfix builds a
    ///   merged Dictionary&lt;string, SrcData&gt; and calls Initialize again, which rebuilds dstDistribution.
    /// * Postfix on the UWE.WorldEntityDatabase constructor (created lazily by WorldEntityDatabase.main on the main
    ///   thread): adds BZ WorldEntityInfo entries to the private infos dictionary for classIds SN lacks.
    ///
    /// SN wins on conflict: a biome that SN's own table already lists keeps only SN's entries; a classId SN's table has
    /// keeps SN's SrcData and gets BZ's entries for other biomes appended; a classId SN has a WorldEntityInfo for keeps it.
    ///
    /// BiomeType: resolved by name against SN's enum. BZ-only names use BZ's raw value, which is what
    /// EntitySlotData.biomeType holds after deserialization (read as a raw int); SN defines none of those values.
    /// TechType: resolved by name; names SN lacks become TechType.None (not a fragment, no scanner entry).
    /// </summary>
    internal static class BzLoot
    {
        private const string LootPath = "Balance/EntityDistributions";

        private struct Entry { public string Biome; public int BiomeValue; public int Count; public float Probability; }
        private sealed class Prefab { public string ClassId; public string PrefabPath; public List<Entry> Dist; }
        private struct Info { public string ClassId; public string TechType; public int SlotType; public int CellLevel; public bool ZUp; public Vector3 Scale; public int TechTypeValue; }

        private static List<Prefab> _loot;
        private static List<Info> _infos;
        private static string _lootStatus = "loot not merged yet";
        private static string _infoStatus = "infos not merged yet";
        private static bool _infosMerged;

        public static string Status { get; private set; } = "BzLoot: off";

        public static void Apply(Harmony harmony, string file, IEnumerable<string> extraFiles = null)
        {
            if (!File.Exists(file))
            {
                Status = "BzLoot: " + file + " missing (run tools/extract_bz_loot.py); disabled";
                Plugin.Log.LogWarning(Status);
                return;
            }
            _loot = new List<Prefab>();
            _infos = new List<Info>();
            try { Read(file); }
            catch (Exception e)
            {
                Status = "BzLoot: bz_loot.json unreadable: " + e.Message;
                Plugin.Log.LogError(Status);
                return;
            }
            // Extra tables in the same format (e.g. data/transition/transition_loot.json); one bad file only skips itself.
            foreach (var extra in extraFiles ?? Enumerable.Empty<string>())
            {
                if (!File.Exists(extra)) { Plugin.Log.LogWarning("BzLoot: extra loot file missing, skipped: " + extra); continue; }
                int lootBefore = _loot.Count, infosBefore = _infos.Count;
                try { Read(extra); Plugin.Log.LogInfo($"BzLoot: +{_loot.Count - lootBefore} loot prefabs from {extra}"); }
                catch (Exception e)
                {
                    _loot.RemoveRange(lootBefore, _loot.Count - lootBefore);
                    _infos.RemoveRange(infosBefore, _infos.Count - infosBefore);
                    Plugin.Log.LogError("BzLoot: extra loot file unreadable, skipped: " + extra + ": " + e.Message);
                }
            }

            var load = AccessTools.Method(typeof(LootDistributionData), nameof(LootDistributionData.Load), new[] { typeof(string) });
            if (load != null) harmony.Patch(load, postfix: new HarmonyMethod(typeof(BzLoot), nameof(LoadPostfix)));
            else _lootStatus = "LootDistributionData.Load not found; loot not merged";

            var ctor = AccessTools.Constructor(typeof(WorldEntityDatabase), Type.EmptyTypes);
            if (ctor != null) harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(BzLoot), nameof(DatabasePostfix)));
            else _infoStatus = "WorldEntityDatabase() not found; infos not merged";

            // If something already created the database (another mod), merge into it now.
            var existing = AccessTools.Field(typeof(WorldEntityDatabase), "_main")?.GetValue(null) as WorldEntityDatabase;
            if (existing != null) DatabasePostfix(existing);

            UpdateStatus();
            Plugin.Log.LogInfo($"BzLoot: {_loot.Count} BZ loot prefabs and {_infos.Count} BZ world entity infos read from {file}");
        }

        private static void Read(string file)
        {
            var doc = JObject.Parse(File.ReadAllText(file));
            foreach (JObject p in (JArray)doc["loot"])
            {
                var dist = new List<Entry>();
                foreach (JObject d in (JArray)p["distribution"])
                    dist.Add(new Entry
                    {
                        Biome = (string)d["biome"],
                        BiomeValue = (int)d["biomeValue"],
                        Count = (int)d["count"],
                        Probability = (float)d["probability"],
                    });
                _loot.Add(new Prefab { ClassId = (string)p["classId"], PrefabPath = (string)p["prefabPath"], Dist = dist });
            }
            foreach (JObject w in (JArray)doc["worldEntityInfos"] ?? new JArray())
            {
                var s = (JArray)w["localScale"];
                _infos.Add(new Info
                {
                    ClassId = (string)w["classId"],
                    TechType = (string)w["techType"],
                    TechTypeValue = (int?)w["techTypeValue"] ?? 0,
                    SlotType = (int)w["slotType"],
                    CellLevel = (int)w["cellLevel"],
                    ZUp = (bool)w["prefabZUp"],
                    Scale = new Vector3((float)s[0], (float)s[1], (float)s[2]),
                });
            }
        }

        /// <summary>BZ biome -> SN BiomeType: same name if SN has it, else BZ's raw value if SN does not use that value.</summary>
        private static bool ResolveBiome(Entry e, out BiomeType biome)
        {
            if (!string.IsNullOrEmpty(e.Biome) && Enum.IsDefined(typeof(BiomeType), e.Biome))
            {
                biome = (BiomeType)Enum.Parse(typeof(BiomeType), e.Biome);
                return true;
            }
            biome = (BiomeType)e.BiomeValue;
            return !Enum.IsDefined(typeof(BiomeType), biome);
        }

        private static void LoadPostfix(string path, LootDistributionData __result)
        {
            if (path != LootPath || __result == null || _loot == null) return;
            try
            {
                var sn = __result.srcDistribution;
                if (sn == null || __result.dstDistribution == null)
                {
                    _lootStatus = "SN loot table failed to load; BZ loot not merged";
                    UpdateStatus();
                    return;
                }
                var snBiomes = new HashSet<BiomeType>(__result.dstDistribution.Keys);
                var merged = new Dictionary<string, LootDistributionData.SrcData>(sn);
                int added = 0, appended = 0, entries = 0, droppedSnBiome = 0, droppedCollision = 0;
                var bzBiomes = new HashSet<BiomeType>();
                foreach (var p in _loot)
                {
                    if (string.IsNullOrEmpty(p.ClassId)) continue;
                    var dist = new List<LootDistributionData.BiomeData>();
                    foreach (var e in p.Dist)
                    {
                        if (!ResolveBiome(e, out var biome)) { droppedCollision++; continue; }
                        if (snBiomes.Contains(biome)) { droppedSnBiome++; continue; }
                        dist.Add(new LootDistributionData.BiomeData { biome = biome, count = e.Count, probability = e.Probability });
                        bzBiomes.Add(biome);
                    }
                    if (dist.Count == 0) continue;
                    entries += dist.Count;
                    if (merged.TryGetValue(p.ClassId, out var have))
                    {
                        var combined = new List<LootDistributionData.BiomeData>();
                        if (have.distribution != null) combined.AddRange(have.distribution);
                        combined.AddRange(dist);
                        merged[p.ClassId] = LootDistributionData.SrcData.Create(have.prefabPath, combined);
                        appended++;
                    }
                    else
                    {
                        merged[p.ClassId] = LootDistributionData.SrcData.Create(p.PrefabPath, dist);
                        added++;
                    }
                }
                __result.Initialize(merged);
                _lootStatus = $"loot +{added} BZ prefabs, {appended} SN prefabs extended, {entries} entries in {bzBiomes.Count} BZ biomes " +
                              $"({droppedSnBiome} dropped: biome SN lists, {droppedCollision} dropped: biome value clash); " +
                              $"{__result.srcDistribution.Count} prefabs, {__result.dstDistribution.Count} biomes in use";
            }
            catch (Exception e)
            {
                _lootStatus = "loot merge FAILED (SN table kept): " + (e.InnerException ?? e).Message;
            }
            UpdateStatus();
            Plugin.Log.LogInfo(Status);
        }

        /// <summary>Adds BZ infos for classIds SN lacks. Never throws (runs inside WorldEntityDatabase.main's getter).</summary>
        private static void DatabasePostfix(WorldEntityDatabase __instance)
        {
            if (_infosMerged || _infos == null || __instance == null) return;
            try
            {
                var dict = AccessTools.Field(typeof(WorldEntityDatabase), "infos")?.GetValue(__instance) as Dictionary<string, WorldEntityInfo>;
                if (dict == null) { _infoStatus = "SN WorldEntityData missing; infos not merged"; UpdateStatus(); return; }
                int added = 0, techNone = 0;
                foreach (var i in _infos)
                {
                    if (string.IsNullOrEmpty(i.ClassId) || dict.ContainsKey(i.ClassId)) continue;
                    var tech = TechType.None;
                    if (!string.IsNullOrEmpty(i.TechType) && i.TechType != "None" && !Enum.TryParse(i.TechType, false, out tech))
                    {
                        tech = (TechType)i.TechTypeValue; // BZ-only value; BzItems registers it under BZ's name
                        techNone++;
                    }
                    dict[i.ClassId] = new WorldEntityInfo
                    {
                        classId = i.ClassId,
                        techType = tech,
                        slotType = (EntitySlot.Type)i.SlotType,
                        prefabZUp = i.ZUp,
                        cellLevel = (LargeWorldEntity.CellLevel)i.CellLevel,
                        localScale = i.Scale,
                    };
                    added++;
                }
                _infosMerged = true;
                _infoStatus = $"infos +{added} BZ ({techNone} with a TechType SN lacks -> None), {dict.Count} in use";
            }
            catch (Exception e)
            {
                _infoStatus = "infos merge FAILED: " + (e.InnerException ?? e).Message;
            }
            UpdateStatus();
        }

        private static void UpdateStatus() => Status = "BzLoot: " + _lootStatus + "; " + _infoStatus;
    }
}
