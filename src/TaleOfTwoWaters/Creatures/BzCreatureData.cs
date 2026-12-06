using System;
using System.Collections.Generic;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// BZ CreatureData tables in SN (tools/extract_bz_creatures.py "creatureData"). SN's CreatureData has hard-coded
    /// private static dictionaries behaviourTypeList (TechType -> BehaviourType) and creatureTypeList
    /// (TechType -> TechType); BZ creatures are missing from them, so in SN a BZ fish is BehaviourType.Unknown
    /// (MeleeAttack.CanEat refuses it: penguins kill arctic peepers but do not eat them, nor take them from the hand)
    /// and a Pengling is not the same creature type as a Penguin (MeleeAttack/GoToPlayerHoldingFish ignoreSameKind).
    /// Entries are added only where SN has no key (additive). A TechType name resolves to SN's enum value when SN
    /// defines it, else to the BZ value, used only when that value's registered name (TechType.AsString) is the BZ name
    /// (BzItems registers BZ names at BZ values; a value SN uses for another name is skipped). Original code.
    /// </summary>
    internal static class BzCreatureData
    {
        internal static int Added;

        internal static void Apply(JObject data)
        {
            try
            {
                var beh = AccessTools.Field(typeof(CreatureData), "behaviourTypeList")?.GetValue(null) as Dictionary<TechType, BehaviourType>;
                var cre = AccessTools.Field(typeof(CreatureData), "creatureTypeList")?.GetValue(null) as Dictionary<TechType, TechType>;
                var values = data["techTypeValues"] as JObject;
                int skipped = 0;
                if (beh != null && data["behaviourTypes"] is JObject bt)
                {
                    foreach (var p in bt.Properties())
                    {
                        if (!Resolve(p.Name, values, out var tt) || !Enum.TryParse((string)p.Value, out BehaviourType b)) { skipped++; continue; }
                        if (beh.ContainsKey(tt)) continue;
                        beh[tt] = b;
                        Added++;
                    }
                }
                if (cre != null && data["creatureTypes"] is JObject ct)
                {
                    foreach (var p in ct.Properties())
                    {
                        if (!Resolve(p.Name, values, out var from) || !Resolve((string)p.Value, values, out var to)) { skipped++; continue; }
                        if (cre.ContainsKey(from)) continue;
                        cre[from] = to;
                        Added++;
                    }
                }
                Plugin.Log.LogInfo($"BzCreatures: CreatureData +{Added} BZ entries ({skipped} names unresolved)" +
                                   (beh == null || cre == null ? "; CreatureData tables not found" : ""));
            }
            catch (Exception e) { BzCreatures.Errors++; Plugin.Log.LogWarning("BzCreatures: CreatureData tables: " + e.Message); }
        }

        private static bool Resolve(string name, JObject values, out TechType tt)
        {
            tt = TechType.None;
            if (string.IsNullOrEmpty(name)) return false;
            if (Enum.TryParse(name, false, out tt) && Enum.IsDefined(typeof(TechType), tt)) return tt != TechType.None;
            var v = values?[name];
            if (v == null) return false;
            tt = (TechType)(int)v;
            string registered;
            try { registered = tt.AsString(); } catch { return false; }
            return string.Equals(registered, name, StringComparison.OrdinalIgnoreCase);
        }
    }
}
