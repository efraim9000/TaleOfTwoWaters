using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Lets Subnautica load Below Zero prefabs straight from the user's BZ install (read in place, never copied).
    ///
    /// Verified (decomp/sn_fp/UWE/PrefabDatabase.cs, decomp/sn_aa): PrefabDatabase.prefabFiles (classId -> addressable
    /// key) is filled by LoadPrefabDatabase(prefabs.db); GetPrefabAsync loads the key through Addressables, whose
    /// AddressablesImpl walks the resource locators in order. BZ's catalog is binary (SN cannot read it), so it is
    /// decoded offline (tools/decode_bz_catalog.py, tools/prepare_bz_aa.py) and added here as a ResourceLocationMap
    /// AFTER SN's own locator: keys both games have still resolve to SN.
    ///
    /// Bundles: BZ bundles whose CAB names SN already uses (bundle_map.json "same_cab") point at SN's own location
    /// object, because Unity refuses to load two bundles with the same CAB names and the ResourceManager caches loads by
    /// location. All other bundles load from BZ's aa folder. Bundles listed as "refused" fail in Unity with
    /// "references scripts that are not compatible" (script layout hashes differ): converting them is roadmap step 4.
    ///
    /// Bundles named in data/bz_aa/converted.json (tools/convert_bz_bundles.py: script data re-written to SN's layouts,
    /// classes SN lacks stripped) load from data/bz_aa/bundles/ instead, uncompressed, CRC 0.
    ///
    /// classIds from BZ's prefabs.db that SN lacks are added to prefabFiles after SN's own (SN wins).
    /// </summary>
    internal static class BzAddressables
    {
        private const string RuntimePathToken = "{UnityEngine.AddressableAssets.Addressables.RuntimePath}";
        private static string _bzAa, _catalog, _bzPrefabDb;
        private static Dictionary<string, string> _sameCab;
        private static HashSet<string> _refused, _converted;
        /// <summary>BZ variants (tools/bz_variants.py): variant classId -> BZ prefab key, served as "bz/" + key.</summary>
        private const string VariantPrefix = "bz/";
        private static readonly Dictionary<string, string> _variants = new Dictionary<string, string>();
        private static readonly HashSet<string> _variantKeys = new HashSet<string>(StringComparer.Ordinal);
        public static int VariantIdsAdded, VariantKeysMapped;
        private static string _convertedDir;
        private static bool _enabled, _requested;
        public static int PrefabIdsAdded, BundlesSn, BundlesBz, BundlesRefused, BundlesSnMissing, BundlesConverted;
        private static string _status = "BzAddressables: off";
        public static string Status { get => _status + (PrefabIdsAdded > 0 ? $"; BZ prefab ids added {PrefabIdsAdded}; BZ variants {VariantIdsAdded} ids, {VariantKeysMapped} keys" : ""); private set => _status = value; }

        public static void Apply(Harmony harmony, GameInstalls installs)
        {
            _bzAa = Path.Combine(installs.BzStreamingAssets, "aa");
            _bzPrefabDb = Path.Combine(installs.BzStreamingAssets, "SNUnmanagedData", "prefabs.db");
            var data = Path.Combine(Plugin.PluginDir, "data", "bz_aa");
            _catalog = Path.Combine(data, "bz_catalog.json.gz");
            var map = Path.Combine(data, "bundle_map.json");
            if (!File.Exists(_catalog) || !File.Exists(map) || !File.Exists(_bzPrefabDb))
            {
                Status = "BzAddressables: data/bz_aa (tools/prepare_bz_aa.py) or BZ prefabs.db missing; disabled";
                Plugin.Log.LogWarning(Status);
                return;
            }
            try
            {
                var j = JObject.Parse(File.ReadAllText(map));
                _sameCab = ((JObject)j["same_cab"]).Properties().ToDictionary(p => p.Name, p => (string)p.Value, StringComparer.OrdinalIgnoreCase);
                _refused = new HashSet<string>(j["refused"].Select(t => (string)t), StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception e) { Status = "BzAddressables: bundle_map.json unreadable: " + e.Message; Plugin.Log.LogWarning(Status); return; }
            try
            {
                var vf = Path.Combine(data, "variants.json");
                if (File.Exists(vf))
                    foreach (var p in ((JObject)JObject.Parse(File.ReadAllText(vf))["variants"]).Properties())
                    {
                        var key = (string)p.Value["key"];
                        if (string.IsNullOrEmpty(key)) continue;
                        _variants[p.Name] = key;
                        _variantKeys.Add(key);
                    }
            }
            catch (Exception e) { Plugin.Log.LogWarning("BzAddressables: variants.json unreadable, BZ variants off: " + e.Message); }
            _converted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _convertedDir = Path.Combine(data, "bundles");
            var conv = Path.Combine(data, "converted.json");
            if (File.Exists(conv))
            {
                try
                {
                    var cj = JObject.Parse(File.ReadAllText(conv));
                    foreach (var t in cj["converted"] ?? new JArray())
                    {
                        var name = (string)t;
                        if (!string.IsNullOrEmpty(name) && File.Exists(Path.Combine(_convertedDir, name))) _converted.Add(name);
                    }
                }
                catch (Exception e) { Plugin.Log.LogWarning("BzAddressables: converted.json unreadable, using BZ's bundles: " + e.Message); }
            }
            var load = AccessTools.Method(typeof(UWE.PrefabDatabase), nameof(UWE.PrefabDatabase.LoadPrefabDatabase));
            if (load == null) { Status = "BzAddressables: PrefabDatabase.LoadPrefabDatabase not found; disabled"; Plugin.Log.LogWarning(Status); return; }
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(BzAddressables), nameof(PrefabDbPostfix)));
            _enabled = true;
            Status = "BzAddressables: waiting for Addressables";
            Plugin.Log.LogInfo("BzAddressables: on, BZ content from " + _bzAa);
        }

        /// <summary>Main thread (Plugin.Update): add BZ's catalog once SN's own catalog is in place.</summary>
        public static void Tick()
        {
            if (!_enabled || _requested) return;
            try { if (!Addressables.ResourceLocators.Any()) return; } catch { return; }
            _requested = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var snLocators = Addressables.ResourceLocators.ToList();
                var map = Build(snLocators, out int locations, out int keys, out int skipped);
                Addressables.AddResourceLocator(map);
                Status = $"BzAddressables: BZ catalog added, {keys} keys, {locations} locations ({skipped} skipped); bundles " +
                         $"SN copy {BundlesSn}, BZ {BundlesBz} (of which converted {BundlesConverted}, still refused {BundlesRefused}), " +
                         $"SN copy missing {BundlesSnMissing}; " +
                         $"{sw.ElapsedMilliseconds} ms; locators {Addressables.ResourceLocators.Count()}";
                Plugin.Log.LogInfo(Status);
            }
            catch (Exception e)
            {
                Status = "BzAddressables: catalog FAILED: " + (e.InnerException ?? e).Message;
                Plugin.Log.LogError("BzAddressables: " + e);
            }
        }

        private static ResourceLocationMap Build(List<IResourceLocator> snLocators, out int locationCount, out int keyCount, out int skipped)
        {
            JObject cat;
            using (var fs = File.OpenRead(_catalog))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            using (var sr = new StreamReader(gz))
            using (var jr = new JsonTextReader(sr))
                cat = JObject.Load(jr);

            var providers = cat["providerIds"].Select(t => (string)t).ToArray();
            var types = cat["resourceTypes"].Select(t => ResolveType((string)t["assembly"], (string)t["class"])).ToArray();
            var keys = cat["keys"].Select(KeyOf).ToArray();
            var locs = (JArray)cat["locations"];
            int n = locs.Count;
            var made = new IResourceLocation[n];
            var state = new byte[n]; // 0 new, 1 making, 2 done
            var bzBundles = Path.Combine(_bzAa, "StandaloneWindows64");
            int skip = 0;

            IResourceLocation Make(int i)
            {
                if (state[i] == 2) return made[i];
                if (state[i] == 1) return null; // cycle: treat as missing
                state[i] = 1;
                var l = (JObject)locs[i];
                int p = (int)l["p"];
                string provider = p >= 0 && p < providers.Length ? providers[p] : "";
                var type = types[(int)l["t"]];
                string id = (string)l["id"];
                IResourceLocation result = null;
                if (string.IsNullOrEmpty(provider) || provider.EndsWith("LegacyResourcesProvider", StringComparison.Ordinal) || type == null) { skip++; }
                else if (id.StartsWith(RuntimePathToken, StringComparison.Ordinal) && id.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
                {
                    var name = id.Substring(id.LastIndexOfAny(new[] { '\\', '/' }) + 1);
                    if (_sameCab.TryGetValue(name, out var snName))
                    {
                        result = FindLocation(snLocators, snName, type);
                        if (result != null) BundlesSn++;
                        else { BundlesSnMissing++; skip++; } // loading BZ's copy would collide with SN's CAB names
                    }
                    else
                    {
                        bool converted = _converted.Contains(name);
                        var path = converted ? Path.Combine(_convertedDir, name) : Path.Combine(bzBundles, name);
                        var loc = new ResourceLocationBase(name, path, provider, type);
                        if (l["o"] is JObject o)
                        {
                            var opts = JsonUtility.FromJson<AssetBundleRequestOptions>(o.ToString(Formatting.None));
                            if (opts != null) { opts.Crc = 0; loc.Data = opts; }
                        }
                        result = loc;
                        BundlesBz++;
                        if (converted) BundlesConverted++;
                        else if (_refused.Contains(name)) BundlesRefused++;
                    }
                }
                else
                {
                    var deps = new List<IResourceLocation>();
                    if (l["d"] is JArray d)
                        foreach (var t in d) { var dl = Make((int)t); if (dl != null) deps.Add(dl); }
                    var pk = l["pk"] != null ? keys[(int)l["pk"]]?.ToString() : id;
                    result = new ResourceLocationBase(pk ?? id, id, provider, type, deps.ToArray());
                }
                made[i] = result;
                state[i] = 2;
                return result;
            }
            for (int i = 0; i < n; i++) Make(i);

            var kl = (JArray)cat["keyLocations"];
            var map = new ResourceLocationMap("T2W_BelowZeroCatalog", keys.Length);
            int kc = 0;
            for (int k = 0; k < keys.Length && k < kl.Count; k++)
            {
                if (keys[k] == null) continue;
                var list = new List<IResourceLocation>();
                foreach (var t in (JArray)kl[k]) { var m = made[(int)t]; if (m != null) list.Add(m); }
                if (list.Count == 0) continue;
                map.Add(keys[k], list);
                kc++;
                // "bz/<key>": only this locator answers it, so BZ variants of shared classIds get BZ's prefab.
                if (keys[k] is string sk && _variantKeys.Contains(sk)) { map.Add(VariantPrefix + sk, list); VariantKeysMapped++; }
            }
            locationCount = made.Count(m => m != null);
            keyCount = kc;
            skipped = skip;
            return map;
        }

        private static object KeyOf(JToken t)
        {
            if (t.Type == JTokenType.String) return (string)t;
            if (t is JObject o)
            {
                var ty = (string)o["type"];
                var v = o["value"];
                if (ty == "Int32") return (int)v;
                if (ty == "String") return (string)v;
                if (ty == "Hash128") return Hash128.Parse((string)v);
            }
            return null;
        }

        private static Type ResolveType(string assembly, string cls)
        {
            if (string.IsNullOrEmpty(cls)) return null;
            var asmName = assembly?.Split(',')[0].Trim();
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asmName != null && a.GetName().Name != asmName) continue;
                var t = a.GetType(cls, false);
                if (t != null) return t;
            }
            return AccessTools.TypeByName(cls);
        }

        private static IResourceLocation FindLocation(List<IResourceLocator> locators, string key, Type type)
        {
            foreach (var l in locators)
                if (l.Locate(key, type, out var found) && found != null && found.Count > 0) return found[0];
            return null;
        }

        private static void PrefabDbPostfix()
        {
            try
            {
                var files = UWE.PrefabDatabase.prefabFiles;
                int added = 0;
                using (var r = new BinaryReader(File.OpenRead(_bzPrefabDb)))
                {
                    int count = r.ReadInt32();
                    for (int i = 0; i < count; i++)
                    {
                        string k = r.ReadString(), v = r.ReadString();
                        if (!files.ContainsKey(k)) { files[k] = v; added++; }
                    }
                }
                PrefabIdsAdded = added;
                foreach (var kv in _variants)
                    if (!files.ContainsKey(kv.Key)) { files[kv.Key] = VariantPrefix + kv.Value; VariantIdsAdded++; }
                Plugin.Log.LogInfo($"BzAddressables: added {added} BZ-only prefab ids to PrefabDatabase.");
            }
            catch (Exception e) { Plugin.Log.LogError("BzAddressables prefab ids: " + e.Message); }
        }
    }
}
