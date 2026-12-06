using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
#if HAS_NAUTILUS
using Nautilus.Handlers;
#endif

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's craft recipes in Subnautica's crafting menus: BZ-only TechTypes get a node in the SN craft tree that
    /// matches the BZ tree and path (BZ Fabricator > Survival/CookedFood > CookedArcticPeeper → SN Fabricator, same path),
    /// BZ blueprint/builder groups (TechGroup/TechCategory) for the PDA blueprints tab, and BZ buildables in the Habitat
    /// Builder menu. Only BZ-only TechTypes are added (SN's own items keep SN's nodes), and only when BzItems merged
    /// their TechData (recipes, "buildable").
    ///
    /// Why (decomp/bz CraftTree.cs, CraftData.cs): BZ defines its trees in code (CraftTree.&lt;X&gt;Scheme) and its groups
    /// in the static CraftData.groups initializer, so BzItems' TechData merge alone leaves BZ items uncraftable.
    /// tools/extract_bz_crafttree.py parses both from the decompile into data/bz_items/bz_crafttree.json, with per-node
    /// recipe / ingredient / unlock checks.
    ///
    /// Mapping: BZ CraftTree.Type name → SN CraftTree.Type of the same name (Fabricator, Constructor, Workbench,
    /// SeamothUpgrades, MapRoom, CyclopsFabricator). BZ SeaTruckFabricator reuses FabricatorScheme (same nodes) and is
    /// skipped; the PrecursorPart trees have no SN counterpart. Tabs missing in SN's vanilla tree (read from SN's private
    /// CraftTree.&lt;X&gt;Scheme(), no side effects) are added with BZ's id, BZ's English name and BZ's tab icon (BzItems
    /// "Categories" atlas, else the first item's icon) once a game runs, because Nautilus' tab sprite overwrites the
    /// atlas entry and must never be null. Group: BZ's group/category when SN has them; BZ FoodAndDrinks (and items BZ
    /// lists in no group, e.g. cooked fish) → the fabricator tab (Survival/Water, CookedFood, CuredFood).
    ///
    /// Unlocks stay BZ's: nothing is unlocked at start unless BZ's PDADataV2.defaultTech lists it (it is empty in BZ),
    /// BZ compoundTech is applied the same way (also empty); scanner/analysis unlocks come from BzPda.
    /// Skipped: names in [BzCraftTree] ExcludeTechTypePrefixes (Seatruck/Snowfox are other modules or mods), names another
    /// mod registered through Nautilus, buildables whose prefab lost listed BZ-only scripts in conversion.
    /// Needs Nautilus (CraftTreeHandler, CraftDataHandler, KnownTechHandler); no Harmony patches of its own.
    /// </summary>
    internal static class BzCraftTree
    {
        private static JObject _doc;
        private static string[] _exclude = new string[0];
        private static string[] _skipStripped = new string[0];
        private static bool _buildables, _groups;
        private static readonly Dictionary<string, CraftNode> SnTrees = new Dictionary<string, CraftNode>();

        public static string Status { get; private set; } = "BzCraftTree: off";

        /// <summary>Enum.IsDefined(type, string) throws under Nautilus' IsDefined prefix for the enums it caches (it converts the
        /// value with Convert.ToInt32: FormatException, seen in game 2026-12-06), so names are checked against GetNames.</summary>
        private static bool NameDefined(Type enumType, string name) => name != null && Array.IndexOf(Enum.GetNames(enumType), name) >= 0;

        internal static void Apply(ConfigFile config, string craftTreeJson)
        {
            if (!config.Bind("Systems", "BzCraftTree", true,
                    "Craft Below Zero-only items in Subnautica's fabricators at BZ's menu path, BZ blueprint groups, BZ " +
                    "buildables in the Habitat Builder (data/bz_items/bz_crafttree.json from tools/extract_bz_crafttree.py). Needs Nautilus.").Value)
                return;
            _buildables = config.Bind("BzCraftTree", "Buildables", true,
                "Add BZ-only buildables (beds, desks, fridge, snowman, ...) to the Habitat Builder.").Value;
            _groups = config.Bind("BzCraftTree", "BlueprintGroups", true,
                "Put BZ-only crafted items into SN's blueprint groups (PDA blueprints tab).").Value;
            _exclude = Split(config.Bind("BzCraftTree", "ExcludeTechTypePrefixes", "Hoverbike,Hoverpad,SeaTruck,Seatruck",
                "BZ TechType name prefixes left out (systems ported by other modules or mods, e.g. SeatruckPort, Snowfox).").Value);
            _skipStripped = Split(config.Bind("BzCraftTree", "SkipBuildablesMissingScripts", "Recyclotron,JukeboxInstance,Speaker,Hoverpad",
                "Leave out a buildable when its converted BZ prefab lost one of these BZ-only scripts (it would build but do nothing). " +
                "Empty = add them anyway.").Value);

            if (config.TryGetEntry<bool>("Systems", "BzItems", out var items) && !items.Value)
            { Status = "BzCraftTree: off ([Systems] BzItems is off, BZ recipes would be missing)"; Plugin.Log.LogWarning(Status); return; }
            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Snowfox.NautilusGuid))
            { Status = "BzCraftTree: off (Nautilus not installed)"; Plugin.Log.LogWarning(Status); return; }
            if (!File.Exists(craftTreeJson))
            { Status = "BzCraftTree: " + craftTreeJson + " missing (run tools/extract_bz_crafttree.py); off"; Plugin.Log.LogWarning(Status); return; }
            try { _doc = JObject.Parse(File.ReadAllText(craftTreeJson)); }
            catch (Exception e) { Status = "BzCraftTree: data unreadable: " + e.Message; Plugin.Log.LogError(Status); return; }

            var go = new GameObject("TaleOfTwoWaters.BzCraftTree") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Runner>();
            Status = "BzCraftTree: waiting for plugins to load";
        }

        private static string[] Split(string s) => (s ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();

        private sealed class Runner : MonoBehaviour
        {
            private IEnumerator Start()
            {
                // Start runs after every plugin's Awake; one more frame so BzItems' Start has registered the BZ names.
                yield return null;
                List<PendingTab> pending = null;
                try { pending = Register(); }
                catch (Exception e) { Status = "BzCraftTree: registration failed: " + e; Plugin.Log.LogError(Status); }
                if (pending == null || pending.Count == 0) { Destroy(gameObject); yield break; }
                // Tabs SN lacks: their icon comes from BZ's atlases (BzItems) and Nautilus needs a non-null sprite.
                while (Player.main == null || !BzItems.IconsLoaded) yield return null;
                try { RegisterTabs(pending); }
                catch (Exception e) { Plugin.Log.LogError("BzCraftTree: tab registration failed: " + e); }
                Destroy(gameObject);
            }
        }

        private sealed class PendingTab
        {
            public CraftTree.Type Type;
            public string BzTreeId, Id, Text;
            public string[] Parent;
            public readonly List<KeyValuePair<TechType, string[]>> Nodes = new List<KeyValuePair<TechType, string[]>>();
            public string FirstItem;
        }

        private static bool Excluded(string name) => !string.IsNullOrEmpty(name) &&
            _exclude.Any(x => name.StartsWith(x, StringComparison.OrdinalIgnoreCase));

        // ---------------------------------------------------------------- SN vanilla trees (structure only)

        private static CraftNode SnTree(CraftTree.Type type)
        {
            var key = type.ToString();
            if (SnTrees.TryGetValue(key, out var n)) return n;
            // SN: private static CraftNode FabricatorScheme() ... MapRoomSheme() (sic); pure node construction.
            var m = AccessTools.Method(typeof(CraftTree), key + "Scheme", Type.EmptyTypes) ?? AccessTools.Method(typeof(CraftTree), key + "Sheme", Type.EmptyTypes);
            n = m?.Invoke(null, null) as CraftNode;
            SnTrees[key] = n;
            return n;
        }

        private static bool TreeHas(CraftNode root, TechType t)
        {
            using (var e = root.Traverse(false))
                while (e.MoveNext())
                    if (e.Current.action == TreeAction.Craft && e.Current.techType0 == t) return true;
            return false;
        }

        // ---------------------------------------------------------------- registration

        private static List<PendingTab> Register()
        {
            var st = new Dictionary<string, int>();
            void Count(string k) { st.TryGetValue(k, out var v); st[k] = v + 1; }
            var pending = new Dictionary<string, PendingTab>();
            var tabText = new Dictionary<string, string>();
            foreach (JObject t in (JArray)_doc["tabs"] ?? new JArray())
                tabText[(string)t["tree"] + "|" + string.Join("/", ((JArray)t["path"]).Select(x => (string)x).Concat(new[] { (string)t["id"] }))] = (string)t["text"];
            var bzTreeIds = ((JArray)_doc["trees"] ?? new JArray()).OfType<JObject>().ToDictionary(t => (string)t["type"], t => (string)t["id"]);

            // BZ group/category per TechType value
            var bzGroup = new Dictionary<int, KeyValuePair<string, string>>();
            foreach (JObject g in (JArray)_doc["groups"] ?? new JArray())
                foreach (JObject e in (JArray)g["techTypes"])
                    if (!bzGroup.ContainsKey((int)e["techType"])) bzGroup[(int)e["techType"]] = new KeyValuePair<string, string>((string)g["group"], (string)g["category"]);

            var added = new HashSet<int>();
            foreach (JObject c in (JArray)_doc["crafts"] ?? new JArray())
            {
                if (!(bool)c["bzOnly"] || c["sameAs"]?.Type == JTokenType.String) continue; // SN items; SeaTruckFabricator = Fabricator
                var name = (string)c["name"];
                int value = (int)c["techType"];
                var tech = (TechType)value;
                if (Excluded(name)) { Count("excluded"); continue; }
                if (!(bool)c["recipe"] || !(bool)c["ingredientsOk"]) { Count("no recipe / unresolved ingredient"); continue; }
                if (OwnedByOtherMod(name, value)) { Count("owned by another mod"); continue; }
                var treeName = (string)c["tree"];
                if (!NameDefined(typeof(CraftTree.Type), treeName)) { Count("tree without SN counterpart"); continue; }
                var type = (CraftTree.Type)Enum.Parse(typeof(CraftTree.Type), treeName);
                var root = SnTree(type);
                if (root == null) { Count("SN tree structure unknown"); continue; }
                if (TreeHas(root, tech)) { Count("already in SN tree"); continue; }
                var path = ((JArray)c["path"]).Select(x => (string)x).ToArray();

                // First tab of the path SN lacks (if any): register it (and everything below) once a game runs.
                int missing = -1;
                for (int i = 0; i < path.Length; i++)
                    if (root.FindNodeByPath(path.Take(i + 1).ToArray()) == null) { missing = i; break; }
                if (missing < 0)
                {
                    AddNode(type, tech, path);
                    Count("craft nodes");
                }
                else
                {
                    for (int i = missing; i < path.Length; i++)
                    {
                        var key = treeName + "|" + string.Join("/", path.Take(i + 1));
                        if (!pending.TryGetValue(key, out var p))
                        {
                            tabText.TryGetValue(key, out var text);
                            pending[key] = p = new PendingTab
                            {
                                Type = type, BzTreeId = bzTreeIds.TryGetValue(treeName, out var bid) ? bid : treeName,
                                Id = path[i], Text = text ?? path[i], Parent = path.Take(i).ToArray(), FirstItem = name,
                            };
                        }
                        if (i == path.Length - 1) p.Nodes.Add(new KeyValuePair<TechType, string[]>(tech, path));
                    }
                    Count("craft nodes in new tabs");
                }
                added.Add(value);
                if (_groups && MapGroup(bzGroup, value, path, out var g, out var cat)) { AddToGroup(g, cat, tech); Count("blueprint group entries"); }
            }

            if (_buildables)
                foreach (JObject b in (JArray)_doc["buildables"] ?? new JArray())
                {
                    var name = (string)b["name"];
                    int value = (int)b["techType"];
                    if (Excluded(name)) { Count("buildables excluded"); continue; }
                    if (!(bool)b["recipe"] || !(bool)b["buildableFlag"] || !(bool)b["ingredientsOk"]) { Count("buildables without recipe"); continue; }
                    var state = (string)b["bundleState"];
                    if (b["classId"]?.Type != JTokenType.String || (state != "shipped" && state != "converted")) { Count("buildables without loadable prefab"); continue; }
                    var stripped = ((JArray)b["stripped"])?.Select(x => ((string)x).Split('|').Last()) ?? Enumerable.Empty<string>();
                    if (stripped.Any(s => _skipStripped.Contains(s, StringComparer.OrdinalIgnoreCase))) { Count("buildables missing scripts"); continue; }
                    if (OwnedByOtherMod(name, value)) { Count("buildables owned by another mod"); continue; }
                    if (!MapGroup(bzGroup, value, new string[0], out var g, out var cat)) { Count("buildables without SN group"); continue; }
                    AddToGroup(g, cat, (TechType)value);
                    added.Add(value);
                    Count("buildables");
                }

            // BZ unlocked-at-start / compound unlocks for what was added (both lists are empty in BZ's PDADataV2).
            foreach (var v in ((JArray)_doc["defaultTech"] ?? new JArray()).Select(x => (int)x))
                if (added.Contains(v)) { UnlockOnStart((TechType)v); Count("unlocked at start"); }
            foreach (JObject e in (JArray)_doc["compoundTech"] ?? new JArray())
                if (added.Contains((int)e["techType"]))
                { SetCompound((TechType)(int)e["techType"], ((JArray)e["dependencies"]).Select(x => (TechType)(int)x).ToList()); Count("compound unlocks"); }

            var list = pending.Values.ToList();
            Status = "BzCraftTree: " + string.Join(", ", st.Select(kv => kv.Key + " " + kv.Value)) +
                     (list.Count > 0 ? $", {list.Count} BZ tabs waiting for a game" : "");
            Plugin.Log.LogInfo(Status);
            return list;
        }

        private static void RegisterTabs(List<PendingTab> tabs)
        {
            int ok = 0, noSprite = 0, nodes = 0;
            var skipped = new HashSet<string>();
            foreach (var p in tabs.OrderBy(t => t.Parent.Length))
            {
                var parentKey = p.Type + "|" + string.Join("/", p.Parent);
                if (skipped.Contains(parentKey)) { skipped.Add(p.Type + "|" + string.Join("/", p.Parent.Concat(new[] { p.Id }))); continue; }
                // BZ's tab icon: "Categories" sprite "<bz tree id>_<node id>" (lower case), else the first item's icon.
                if (!BzItems.TryGetSprite("Categories", (p.BzTreeId + "_" + p.Id).ToLowerInvariant(), out var sprite) &&
                    !BzItems.TryGetSprite(p.FirstItem, out sprite))
                {
                    noSprite++;
                    skipped.Add(p.Type + "|" + string.Join("/", p.Parent.Concat(new[] { p.Id })));
                    continue;
                }
                AddTab(p.Type, p.Id, p.Text, sprite, p.Parent);
                ok++;
                foreach (var n in p.Nodes) { AddNode(p.Type, n.Key, n.Value); nodes++; }
            }
            var msg = $"BzCraftTree: +{ok} BZ tabs with {nodes} craft nodes" + (noSprite > 0 ? $" ({noSprite} tabs skipped: no BZ icon)" : "");
            Status += "; " + msg.Substring("BzCraftTree: ".Length);
            Plugin.Log.LogInfo(msg);
        }

        /// <summary>SN group/category for a BZ-only TechType: BZ's when SN has that group (and category), else the
        /// fabricator tab names (Survival/CookedFood, Personal/Tools, Machines).</summary>
        private static bool MapGroup(Dictionary<int, KeyValuePair<string, string>> bzGroup, int value, string[] path, out TechGroup group, out TechCategory category)
        {
            group = default; category = default;
            string g = null, c = null;
            if (bzGroup.TryGetValue(value, out var gc)) { g = gc.Key; c = gc.Value; }
            else if (path.Length > 0) { g = path[0]; c = path[path.Length - 1]; }
            if (g == null || !NameDefined(typeof(TechGroup), g)) return false;
            group = (TechGroup)Enum.Parse(typeof(TechGroup), g);
            var cats = new List<TechCategory>();
            CraftData.GetBuilderCategories(group, cats);
            if (cats.Count == 0) return false;
            foreach (var cand in new[] { c, path.Length > 0 ? path[path.Length - 1] : null })
                if (cand != null && NameDefined(typeof(TechCategory), cand))
                {
                    var tc = (TechCategory)Enum.Parse(typeof(TechCategory), cand);
                    if (cats.Contains(tc)) { category = tc; return true; }
                }
            category = cats[0];
            return true;
        }

        // ---------------------------------------------------------------- Nautilus calls (only reached when installed)

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool OwnedByOtherMod(string name, int bzValue)
        {
#if HAS_NAUTILUS
            if (EnumHandler.TryGetValue<TechType>(name, out var v, out var by))
                return (int)v != bzValue || by != typeof(BzCraftTree).Assembly;
#endif
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AddNode(CraftTree.Type type, TechType tech, string[] path)
        {
#if HAS_NAUTILUS
            CraftTreeHandler.AddCraftingNode(type, tech, path);
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AddTab(CraftTree.Type type, string id, string text, Sprite sprite, string[] parent)
        {
#if HAS_NAUTILUS
            CraftTreeHandler.AddTabNode(type, id, text, sprite, parent);
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AddToGroup(TechGroup group, TechCategory category, TechType tech)
        {
#if HAS_NAUTILUS
            CraftDataHandler.AddToGroup(group, category, tech);
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnlockOnStart(TechType tech)
        {
#if HAS_NAUTILUS
            KnownTechHandler.UnlockOnStart(tech);
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SetCompound(TechType tech, List<TechType> deps)
        {
#if HAS_NAUTILUS
            KnownTechHandler.SetCompoundUnlock(tech, deps);
#endif
        }
    }
}
