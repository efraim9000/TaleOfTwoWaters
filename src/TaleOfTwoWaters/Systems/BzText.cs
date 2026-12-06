using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's text in Subnautica. BZ prefabs carry Language keys SN's language files lack (hand-target labels such
    /// as StorageContainer.hoverText "UseFridge", storageLabel "FridgeStorageLabel", StoryHandTarget "AlterraPDA" /
    /// "Tooltip_AlterraPDA", ToggleOnClick "UseProp", BreakableResource "BreakRock", PDA log and databank keys). SN's
    /// HandReticle.SetText(…, translate: true) shows the raw key when Language.Get misses, which is the "labels not
    /// working" symptom. Offline scan (all BZ bundles, 2026-12-06): 445 distinct keys used by BZ prefabs are in BZ's
    /// English.json but not SN's; BZ English has 1,886 keys SN lacks.
    ///
    /// Hook (decomp/sn Language): postfix on private bool Language.LoadLanguageFile(string language). When it returns
    /// true, the keys of BZ's own LanguageFiles/&lt;language&gt;.json (read from the user's BZ install) that SN's private
    /// Dictionary strings lacks are added; optionally BZ English for keys still missing. SN's keys always win, and so do
    /// lines other mods set later (Nautilus LanguageHandler writes after load). Then private ParseMetaData() is re-run
    /// (subtitle timing lines) and LanguageCache.OnLanguageChanged() clears the pickup/button caches.
    ///
    /// BZ-only TechTypes: converted BZ prefabs keep BZ's raw TechType values; SN's TechTypeExtensions.AsString returns the
    /// number for undefined values, so names/tooltips are looked up as "&lt;value&gt;" / "Tooltip_&lt;value&gt;". Those
    /// aliases are added from BZ's "&lt;Name&gt;" / "Tooltip_&lt;Name&gt;" (map from data/bz_items/bz_items.json).
    /// When BzItems registers the names, AsString returns the name and the plain BZ keys apply.
    /// Main thread only (Language.LoadLanguageFile is called from SetCurrentLanguage on the main thread).
    /// </summary>
    internal static class BzText
    {
        private static string _bzLanguageDir;
        private static bool _fallbackEnglish;
        private static readonly Dictionary<string, Dictionary<string, string>> Cache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, int> _bzOnlyTech = new Dictionary<string, int>();
        private static FieldInfo _strings;
        private static MethodInfo _parseMetaData;

        public static string Status { get; private set; } = "BzText: off";

        internal static void Apply(Harmony harmony, ConfigFile config, GameInstalls installs, string itemsJson)
        {
            if (!config.Bind("Systems", "BzText", true,
                    "Add Below Zero's language lines (labels, PDA logs, databank, item names) for keys Subnautica lacks. " +
                    "Read from the BZ install at run time; Subnautica's and other mods' lines win.").Value)
                return;
            _fallbackEnglish = config.Bind("BzText", "FallbackToEnglish", true,
                "When playing in a language other than English, fill keys BZ's file for that language lacks with BZ's English text.").Value;
            if (installs == null || !installs.BelowZeroFound) { Status = "BzText: Below Zero not found; off"; Plugin.Log.LogWarning(Status); return; }
            _bzLanguageDir = Path.Combine(Path.Combine(installs.BzStreamingAssets, "SNUnmanagedData"), "LanguageFiles");
            if (!Directory.Exists(_bzLanguageDir)) { Status = "BzText: " + _bzLanguageDir + " missing; off"; Plugin.Log.LogWarning(Status); return; }

            _bzOnlyTech = ReadTechTypes(itemsJson);
            _strings = AccessTools.Field(typeof(Language), "strings");
            _parseMetaData = AccessTools.Method(typeof(Language), "ParseMetaData");
            var load = AccessTools.Method(typeof(Language), "LoadLanguageFile", new[] { typeof(string) });
            if (_strings == null || load == null)
            {
                Status = "BzText: Language.strings / LoadLanguageFile(string) not found; off";
                Plugin.Log.LogWarning(Status);
                return;
            }
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(BzText), nameof(LoadPostfix)) { priority = Priority.High });
            Status = $"BzText: hooked ({_bzOnlyTech.Count} BZ-only TechType name aliases)";
            Plugin.Log.LogInfo(Status);

            // Language may already be loaded (another mod touched Language.main first): merge now.
            var main = AccessTools.Field(typeof(Language), "_main")?.GetValue(null) as Language;
            if (main != null && !string.IsNullOrEmpty(main.GetCurrentLanguage())) LoadPostfix(main, main.GetCurrentLanguage(), true);
        }

        /// <summary>BZ-only TechType name -> BZ value (data/bz_items/bz_items.json "techTypes"). Empty when absent.</summary>
        internal static Dictionary<string, int> ReadTechTypes(string itemsJson)
        {
            var map = new Dictionary<string, int>();
            try
            {
                if (itemsJson != null && File.Exists(itemsJson))
                    foreach (var p in ((JObject)JObject.Parse(File.ReadAllText(itemsJson))["techTypes"]).Properties())
                        map[p.Name] = (int)p.Value;
            }
            catch (Exception e) { Plugin.Log.LogWarning("BzText: bz_items.json unreadable: " + e.Message); }
            return map;
        }

        private static void LoadPostfix(Language __instance, string language, bool __result)
        {
            if (!__result || __instance == null) return;
            try
            {
                var strings = _strings.GetValue(__instance) as Dictionary<string, string>;
                if (strings == null) return;
                int added = Merge(strings, Read(language));
                bool english = string.Equals(language, "English", StringComparison.OrdinalIgnoreCase);
                if (!english && _fallbackEnglish) added += Merge(strings, Read("English"));
                int aliases = AddTechAliases(strings, Read(language)) + (english ? 0 : AddTechAliases(strings, Read("English")));
                if (added + aliases > 0)
                {
                    _parseMetaData?.Invoke(__instance, null);
                    LanguageCache.OnLanguageChanged();
                }
                Status = $"BzText: {language}: +{added} BZ lines, +{aliases} TechType number aliases";
                Plugin.Log.LogInfo(Status);
            }
            catch (Exception e)
            {
                Status = "BzText: merge failed: " + e.Message;
                Plugin.Log.LogError(Status);
            }
        }

        private static int Merge(Dictionary<string, string> strings, Dictionary<string, string> bz)
        {
            int n = 0;
            foreach (var kv in bz)
                if (!strings.ContainsKey(kv.Key)) { strings[kv.Key] = kv.Value; n++; }
            return n;
        }

        private static int AddTechAliases(Dictionary<string, string> strings, Dictionary<string, string> bz)
        {
            int n = 0;
            foreach (var kv in _bzOnlyTech)
            {
                string num = kv.Value.ToString();
                if (bz.TryGetValue(kv.Key, out var name) && !strings.ContainsKey(num)) { strings[num] = name; n++; }
                if (bz.TryGetValue("Tooltip_" + kv.Key, out var tip) && !strings.ContainsKey("Tooltip_" + num)) { strings["Tooltip_" + num] = tip; n++; }
            }
            return n;
        }

        /// <summary>BZ's language file as a flat dictionary (cached). LitJson-style: a // comment line and raw control
        /// characters inside strings, both accepted by Newtonsoft's reader. Empty when the file is missing or bad.</summary>
        private static Dictionary<string, string> Read(string language)
        {
            if (Cache.TryGetValue(language, out var d)) return d;
            d = new Dictionary<string, string>();
            var file = Path.Combine(_bzLanguageDir, language + ".json");
            if (File.Exists(file))
            {
                try
                {
                    using (var reader = new JsonTextReader(new StreamReader(file)))
                    {
                        string key = null;
                        while (reader.Read())
                        {
                            if (reader.Depth != 1) continue;
                            if (reader.TokenType == JsonToken.PropertyName) key = (string)reader.Value;
                            else if (reader.TokenType == JsonToken.String && key != null) { d[key] = (string)reader.Value; key = null; }
                        }
                    }
                }
                catch (Exception e) { Plugin.Log.LogWarning($"BzText: {file}: {e.Message} ({d.Count} lines read before the error kept)"); }
            }
            Cache[language] = d;
            return d;
        }
    }
}
