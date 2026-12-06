using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.U2D;
using UWE;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's items in Subnautica. Converted BZ prefabs keep BZ's raw TechType values (tools/convert_bz_bundles.py
    /// only remaps enum names both games define), e.g. TechTag 4524 on a BZ pickup. SN defines none of the 358 BZ-only
    /// values, so before this module: name = the number (TechTypeExtensions.AsString), icon = SpriteManager.defaultSprite
    /// ("Unknown"), TechData defaults (1x1, no equipment slot, no recipe, default sounds), no classId for the TechType
    /// (CraftData.GetClassIdForTechType null → crafting/spawning a BZ item makes generic loot). Names/tooltips are BzText's
    /// job (number aliases); this module adds:
    ///  * TechData: postfix on TechData.Initialize (static, called from Player.Awake) runs SN's private
    ///    TechData.Deserialize on BZ's TechData entries for BZ-only TechTypes (same JSON format, data/bz_items/bz_items.json
    ///    "techData"), skipping TechTypes SN or a mod already has, then private TechData.Cache(). Sizes, equipment and
    ///    quick-slot types, craft amounts/times, ingredients, linked items, energy, harvest data and cold resistance follow.
    ///  * classIds: postfix on CraftData.PreparePrefabIDCache adds BZ-only TechType → classId (BZ EntTechData + BZ
    ///    prefabs.db, "classIds") to the private techMapping / entClassTechTable when the classId is in
    ///    UWE.PrefabDatabase.prefabFiles (BzAddressables adds BZ-only classIds there).
    ///  * Icons: loads data/bz_items/bz_atlases.bundle (all 9 BZ sprite atlases with a renamed CAB, written by
    ///    tools/extract_bz_items.py --icons) and puts the BZ "Items" sprites of BZ-only TechTypes into SN's private
    ///    SpriteManager.atlases["Items"] under the name and the number, once SpriteManager.hasInitialized. Sprites are
    ///    matched case-insensitively like BZ's SpriteManager does (BZ sprite names are mostly lower case: "thumper");
    ///    SpriteAtlas.GetSprite(name) is case-sensitive, which is why only 63 of 201 were found before. BZ-only
    ///    fragments without a BZ sprite get their scanner blueprint's icon (bz_items.json "icons.fragmentFallback";
    ///    [BzItems] FragmentIcons). [BzItems] FillMissingSprites also adds every BZ sprite whose name SN's same-named
    ///    atlas lacks (Items, Categories for BZ craft-tree tabs, Pings), never replacing SN's or other mods' sprites.
    ///    Other modules read BZ sprites through <see cref="TryGetSprite(string, string, out Sprite)"/>.
    ///  * Optional ([BzItems] RegisterNames, needs Nautilus): registers the BZ-only names at their BZ values through
    ///    Nautilus (BzItemsNautilus), after every plugin's Awake so other mods' same-named TechTypes win.
    /// Not done yet: craft-tree nodes (BZ fabricator recipes are defined in BZ code), item-action behaviour of BZ-only
    /// tools, BZ TechData soundType → pickup sounds, BZ categories (TechGroup/TechCategory) in the PDA blueprints tab.
    /// </summary>
    internal static class BzItems
    {
        private static JObject _doc;
        private static Dictionary<string, int> _names = new Dictionary<string, int>();
        private static object _lastTechMapping;
        private static string _bundlePath;
        private static bool _registerNames, _fragmentIcons, _fillMissing;
        private static readonly Dictionary<string, Dictionary<string, Sprite>> _bzAtlases =
            new Dictionary<string, Dictionary<string, Sprite>>(StringComparer.OrdinalIgnoreCase);
        private static readonly string[] AtlasOrder = { "Items", "Categories", "Tabs", "Pings", "Log", "Portraits", "ItemActions", "Backgrounds", "Default" };

        /// <summary>True once BZ's atlases are loaded (before they are merged into SpriteManager, which waits for a game).</summary>
        public static bool IconsLoaded { get; private set; }

        /// <summary>A sprite from one of BZ's atlases ("Items", "Categories", "Tabs", "Pings", "Log", "Portraits",
        /// "ItemActions", "Backgrounds", "Default"), name case-insensitive as in BZ's SpriteManager. Craft-tree tab icons
        /// are "Categories" sprites named "&lt;tree id&gt;_&lt;node id&gt;" in lower case (e.g. "fabricator_seatruckupgrades").
        /// False until <see cref="IconsLoaded"/>. Main thread only.</summary>
        public static bool TryGetSprite(string atlas, string name, out Sprite sprite)
        {
            sprite = null;
            return atlas != null && name != null && _bzAtlases.TryGetValue(atlas, out var d) && d.TryGetValue(name, out sprite) && sprite != null;
        }

        /// <summary>Like <see cref="TryGetSprite(string, string, out Sprite)"/>, searching Items, Categories, Tabs, Pings,
        /// Log, Portraits, ItemActions, Backgrounds, Default in that order.</summary>
        public static bool TryGetSprite(string name, out Sprite sprite)
        {
            foreach (var a in AtlasOrder)
                if (TryGetSprite(a, name, out sprite)) return true;
            sprite = null;
            return false;
        }
        private static string _techDataStatus = "TechData not merged yet", _classStatus = "classIds not merged yet", _iconStatus = "icons off";

        public static string Status => $"BzItems: {_techDataStatus}; {_classStatus}; {_iconStatus}; names {BzItemsNames.Status}";

        internal static void Apply(Harmony harmony, ConfigFile config, string itemsJson, string atlasBundle)
        {
            if (!config.Bind("Systems", "BzItems", true,
                    "Below Zero item data for BZ-only TechTypes: TechData (size, slots, recipes), classIds for crafting/spawning, " +
                    "inventory icons (data/bz_items from tools/extract_bz_items.py).").Value)
                return;
            bool icons = config.Bind("BzItems", "Icons", true, "Load BZ item icons from data/bz_items/bz_atlases.bundle (--icons).").Value;
            _fragmentIcons = config.Bind("BzItems", "FragmentIcons", true,
                "BZ-only fragments without an icon of their own (BZ shows 'Unknown') use their blueprint's icon, e.g. in the scanner room.").Value;
            _fillMissing = config.Bind("BzItems", "FillMissingSprites", true,
                "Also add BZ sprites whose names SN's atlases lack (SN TechTypes without an SN icon, BZ craft-tree category icons, " +
                "BZ ping icons). Existing sprites are never replaced.").Value;
            _registerNames = config.Bind("BzItems", "RegisterNames", true,
                "Register BZ-only TechType names at their Below Zero values through Nautilus (console 'item <BZ name>', " +
                "names instead of numbers for other mods). Names another mod already registered are skipped.").Value;
            if (!File.Exists(itemsJson)) { Plugin.Log.LogWarning("BzItems: " + itemsJson + " missing (run tools/extract_bz_items.py); off"); return; }
            try
            {
                _doc = JObject.Parse(File.ReadAllText(itemsJson));
                _names = BzText.ReadTechTypes(itemsJson);
            }
            catch (Exception e) { Plugin.Log.LogError("BzItems: bz_items.json unreadable: " + e.Message); return; }

            var init = AccessTools.Method(typeof(TechData), nameof(TechData.Initialize), Type.EmptyTypes);
            if (init != null) harmony.Patch(init, postfix: new HarmonyMethod(typeof(BzItems), nameof(TechDataPostfix)));
            else _techDataStatus = "TechData.Initialize() not found";

            var prep = AccessTools.Method(typeof(CraftData), nameof(CraftData.PreparePrefabIDCache), Type.EmptyTypes);
            if (prep != null) harmony.Patch(prep, postfix: new HarmonyMethod(typeof(BzItems), nameof(PrefabCachePostfix)));
            else _classStatus = "CraftData.PreparePrefabIDCache() not found";

            if (icons)
            {
                if (File.Exists(atlasBundle)) _bundlePath = atlasBundle;
                else _iconStatus = "icons: " + Path.GetFileName(atlasBundle) + " missing (tools/extract_bz_items.py --icons)";
            }
            // Runner: icons need coroutines; name registration waits until every plugin's Awake has run.
            var go = new GameObject("TaleOfTwoWaters.BzItems") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Runner>();
            Plugin.Log.LogInfo($"BzItems: {_names.Count} BZ-only TechTypes, {((JArray)_doc["techData"]?["entries"])?.Count ?? 0} TechData entries, " +
                               $"{((JObject)_doc["classIds"])?.Count ?? 0} classIds");
        }

        private sealed class Runner : MonoBehaviour
        {
            private IEnumerator Start()
            {
                // Start runs after every plugin's Awake (BepInEx chainloader finishes in one frame).
                if (_registerNames) BzItemsNames.Register(_names);
                if (_bundlePath != null) yield return LoadIcons();
            }
        }

        // ---------------------------------------------------------------- TechData

        private static void TechDataPostfix()
        {
            try
            {
                var src = (JArray)_doc["techData"]?["entries"];
                if (src == null) { _techDataStatus = "no techData in bz_items.json"; return; }
                var keep = new JArray();
                int skipped = 0;
                foreach (JObject e in src)
                {
                    var t = (TechType)(int)e["techType"];
                    if (TechData.Contains(t)) { skipped++; continue; }
                    keep.Add(e);
                }
                if (keep.Count > 0)
                {
                    var json = new JObject { ["entries"] = keep }.ToString(Formatting.None);
                    AccessTools.Method(typeof(TechData), "Deserialize", new[] { typeof(string) }).Invoke(null, new object[] { json });
                    AccessTools.Method(typeof(TechData), "Cache").Invoke(null, null);
                }
                _techDataStatus = $"TechData +{keep.Count} BZ entries ({skipped} already present)";
                Plugin.Log.LogInfo("BzItems: " + _techDataStatus);
            }
            catch (Exception e)
            {
                _techDataStatus = "TechData merge failed: " + e.Message;
                Plugin.Log.LogError("BzItems: " + _techDataStatus + "\n" + e);
            }
        }

        // ---------------------------------------------------------------- classIds

        private static void PrefabCachePostfix()
        {
            try
            {
                var techMapping = AccessTools.Field(typeof(CraftData), "techMapping")?.GetValue(null) as Dictionary<TechType, string>;
                var entTable = AccessTools.Field(typeof(CraftData), "entClassTechTable")?.GetValue(null) as Dictionary<string, TechType>;
                if (techMapping == null || ReferenceEquals(techMapping, _lastTechMapping)) return; // once per (re)build
                _lastTechMapping = techMapping;
                var ids = (JObject)_doc["classIds"];
                int added = 0, missing = 0;
                foreach (var p in ids?.Properties() ?? Enumerable.Empty<JProperty>())
                {
                    var tech = (TechType)int.Parse(p.Name);
                    var cid = (string)p.Value;
                    if (!PrefabDatabase.prefabFiles.ContainsKey(cid)) { missing++; continue; }
                    if (!techMapping.ContainsKey(tech)) { techMapping[tech] = cid; added++; }
                    if (entTable != null && (!entTable.TryGetValue(cid, out var t) || t == TechType.None)) entTable[cid] = tech;
                }
                _classStatus = $"classIds +{added} ({missing} not in prefabFiles)";
                Plugin.Log.LogInfo("BzItems: " + _classStatus);
            }
            catch (Exception e)
            {
                _classStatus = "classId merge failed: " + e.Message;
                Plugin.Log.LogError("BzItems: " + _classStatus);
            }
        }

        // ---------------------------------------------------------------- icons

        private static IEnumerator LoadIcons()
        {
            var req = AssetBundle.LoadFromFileAsync(_bundlePath);
            yield return req;
            var bundle = req.assetBundle;
            if (bundle == null) { _iconStatus = "icons: bundle did not load"; Plugin.Log.LogWarning("BzItems: " + _iconStatus); yield break; }
            var all = bundle.LoadAllAssetsAsync<SpriteAtlas>();
            yield return all;
            try
            {
                foreach (var atlas in all.allAssets.OfType<SpriteAtlas>())
                {
                    // Same as SpriteManager.OnLoadedSpriteAtlases: GetSprites returns clones named "<name>(Clone)".
                    // BZ's "Default" atlas has one sprite ("unknown") in duplicateassetssorted_assets_bundle1 (not loaded): null here.
                    var arr = new Sprite[atlas.spriteCount];
                    atlas.GetSprites(arr);
                    var d = new Dictionary<string, Sprite>(arr.Length, StringComparer.OrdinalIgnoreCase);
                    foreach (var sp in arr)
                    {
                        if (sp == null) continue;
                        var n = sp.name;
                        if (n.EndsWith("(Clone)", StringComparison.Ordinal)) n = n.Substring(0, n.Length - "(Clone)".Length);
                        sp.name = n;
                        if (!d.ContainsKey(n)) d[n] = sp;
                    }
                    _bzAtlases[atlas.name] = d;
                }
            }
            catch (Exception e)
            {
                _iconStatus = "icons: atlases unreadable: " + e.Message;
                Plugin.Log.LogError("BzItems: " + _iconStatus);
                yield break;
            }
            if (!_bzAtlases.ContainsKey("Items")) { _iconStatus = "icons: no 'Items' atlas in the bundle"; Plugin.Log.LogWarning("BzItems: " + _iconStatus); yield break; }
            IconsLoaded = true;
            Plugin.Log.LogInfo("BzItems: BZ atlases loaded: " + string.Join(", ", _bzAtlases.Select(kv => kv.Key + " " + kv.Value.Count)));
            // Touch SpriteManager only once a game runs: its static constructor starts loading the atlases, and
            // triggering it earlier than vanilla could change the order against BzAddressables' locator.
            while (Player.main == null) yield return null;
            while (!SpriteManager.hasInitialized) yield return null;
            InsertIcons();
        }

        private static bool Put(Dictionary<string, Sprite> sn, string name, int value, Sprite sprite)
        {
            bool added = false;
            if (!sn.ContainsKey(name)) { sn[name] = sprite; added = true; }
            var num = value.ToString();
            if (!sn.ContainsKey(num)) { sn[num] = sprite; added = true; }
            return added;
        }

        private static void InsertIcons()
        {
            try
            {
                var atlases = AccessTools.Field(typeof(SpriteManager), "atlases")?.GetValue(null) as Dictionary<string, Dictionary<string, Sprite>>;
                if (atlases == null || !atlases.TryGetValue("Items", out var sn))
                {
                    _iconStatus = "icons: SpriteManager.atlases['Items'] not found";
                    Plugin.Log.LogWarning("BzItems: " + _iconStatus);
                    return;
                }
                var items = _bzAtlases["Items"];
                int direct = 0, frag = 0, present = 0, none = 0;
                var pending = new List<KeyValuePair<string, int>>();
                foreach (var kv in _names)
                {
                    if (!items.TryGetValue(kv.Key, out var sprite)) { pending.Add(kv); continue; }
                    if (Put(sn, kv.Key, kv.Value, sprite)) direct++; else present++;
                }
                // Fragments: blueprint's icon (SN/mod sprite first, then BZ's), after the BZ-only names are in.
                var fallback = _fragmentIcons ? _doc["icons"]?["fragmentFallback"] as JObject : null;
                var noIcon = new List<string>();
                foreach (var kv in pending)
                {
                    var bp = (string)fallback?[kv.Key];
                    Sprite sprite = null;
                    if (bp != null && !(sn.TryGetValue(bp, out sprite) && sprite != null)) items.TryGetValue(bp, out sprite);
                    if (sprite == null) { none++; noIcon.Add(kv.Key); continue; }
                    if (Put(sn, kv.Key, kv.Value, sprite)) frag++; else present++;
                }
                var extra = new List<string>();
                if (_fillMissing)
                {
                    foreach (var a in _bzAtlases)
                    {
                        if (!atlases.TryGetValue(a.Key, out var dst)) continue; // e.g. "Portraits": SN has no such group
                        int n = 0;
                        foreach (var kv in a.Value)
                            if (!dst.ContainsKey(kv.Key)) { dst[kv.Key] = kv.Value; n++; }
                        if (n > 0) extra.Add(a.Key + " " + n);
                    }
                }
                _iconStatus = $"icons +{direct} BZ-only from BZ Items, +{frag} fragments with their blueprint's icon, {present} already present, " +
                              $"{none} without an icon in BZ; other BZ sprites SN lacked: " + (extra.Count > 0 ? string.Join(", ", extra) : "none");
                Plugin.Log.LogInfo("BzItems: " + _iconStatus);
                if (noIcon.Count > 0) Plugin.Log.LogDebug("BzItems: no BZ icon: " + string.Join(", ", noIcon));
            }
            catch (Exception e)
            {
                _iconStatus = "icons failed: " + e.Message;
                Plugin.Log.LogError("BzItems: " + _iconStatus);
            }
        }
    }
}
