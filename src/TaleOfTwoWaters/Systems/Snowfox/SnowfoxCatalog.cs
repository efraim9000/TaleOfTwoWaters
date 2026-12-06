using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Finds the bundle files a Below Zero prefab key needs, from the decoded BZ catalog
    /// (data/bz_aa/bz_catalog.json.gz written by tools/prepare_bz_aa.py, same file BzAddressables reads).
    ///
    /// Pure file work, no Unity API: safe to run on a worker thread.
    /// </summary>
    internal sealed class SnowfoxCatalog
    {
        private const string RuntimePathToken = "{UnityEngine.AddressableAssets.Addressables.RuntimePath}";

        internal sealed class Bundle
        {
            /// <summary>File name as BZ's catalog names it.</summary>
            internal string Name;
            /// <summary>Full path of the file to open (BZ's, SN's same-CAB copy, or a converted copy).</summary>
            internal string Path;
            /// <summary>Where Path points: "bz", "sn-same-cab", "converted".</summary>
            internal string Source;
            /// <summary>bundle_map.json lists it as refused by SN (scripts with another layout).</summary>
            internal bool KnownRefused;
        }

        internal sealed class Entry
        {
            internal string Key;
            internal string AssetInternalId;
            internal readonly List<Bundle> Bundles = new List<Bundle>();
        }

        internal readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        internal readonly List<string> Notes = new List<string>();

        /// <param name="catalogGz">data/bz_aa/bz_catalog.json.gz</param>
        /// <param name="bundleMap">data/bz_aa/bundle_map.json (same_cab, refused); optional</param>
        /// <param name="bzBundleDir">BZ StreamingAssets/aa/StandaloneWindows64</param>
        /// <param name="snBundleDir">SN StreamingAssets/aa/StandaloneWindows64</param>
        /// <param name="convertedDir">data/bz_aa/bundles (tools/convert_bz_bundles.py output); optional</param>
        internal static SnowfoxCatalog Load(string catalogGz, string bundleMap, string bzBundleDir, string snBundleDir,
            string convertedDir, IEnumerable<string> keys)
        {
            var result = new SnowfoxCatalog();
            var sameCab = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (bundleMap != null && File.Exists(bundleMap))
            {
                var j = JObject.Parse(File.ReadAllText(bundleMap));
                if (j["same_cab"] is JObject sc)
                    foreach (var p in sc.Properties()) sameCab[p.Name] = (string)p.Value;
                if (j["refused"] is JArray rf)
                    foreach (var t in rf) refused.Add((string)t);
            }
            else result.Notes.Add("bundle_map.json missing: same-CAB bundles are opened from BZ's folder");

            JObject cat;
            using (var fs = File.OpenRead(catalogGz))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            using (var sr = new StreamReader(gz))
            using (var jr = new JsonTextReader(sr))
                cat = JObject.Load(jr);

            var keyArr = (JArray)cat["keys"];
            var keyLocations = (JArray)cat["keyLocations"];
            var locations = (JArray)cat["locations"];
            var types = ((JArray)cat["resourceTypes"]).Select(t => (string)t["class"]).ToArray();
            var wanted = new HashSet<string>(keys, StringComparer.Ordinal);
            for (int k = 0; k < keyArr.Count && k < keyLocations.Count; k++)
            {
                if (keyArr[k].Type != JTokenType.String) continue;
                var key = (string)keyArr[k];
                if (!wanted.Contains(key)) continue;
                JObject asset = null;
                foreach (var li in (JArray)keyLocations[k])
                {
                    var l = (JObject)locations[(int)li];
                    int t = (int)l["t"];
                    if (t >= 0 && t < types.Length && types[t] == "UnityEngine.GameObject") { asset = l; break; }
                }
                if (asset == null) { result.Notes.Add(key + ": no GameObject location in BZ's catalog"); continue; }
                var e = new Entry { Key = key, AssetInternalId = (string)asset["id"] };
                var seen = new HashSet<int>();
                var stack = new Stack<int>();
                if (asset["d"] is JArray deps)
                    for (int i = deps.Count - 1; i >= 0; i--) stack.Push((int)deps[i]);
                while (stack.Count > 0)
                {
                    int di = stack.Pop();
                    if (!seen.Add(di)) continue;
                    var dl = (JObject)locations[di];
                    var id = (string)dl["id"] ?? "";
                    if (id.StartsWith(RuntimePathToken, StringComparison.Ordinal) && id.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
                    {
                        var name = id.Substring(id.LastIndexOfAny(new[] { '\\', '/' }) + 1);
                        e.Bundles.Add(Locate(name, sameCab, refused, bzBundleDir, snBundleDir, convertedDir));
                    }
                    if (dl["d"] is JArray more)
                        for (int i = more.Count - 1; i >= 0; i--) stack.Push((int)more[i]);
                }
                result.Entries[key] = e;
            }
            foreach (var key in wanted)
                if (!result.Entries.ContainsKey(key)) result.Notes.Add(key + ": not in BZ's catalog");
            return result;
        }

        private static Bundle Locate(string name, Dictionary<string, string> sameCab, HashSet<string> refused,
            string bzDir, string snDir, string convertedDir)
        {
            if (!string.IsNullOrEmpty(convertedDir))
            {
                var conv = Path.Combine(convertedDir, name);
                if (File.Exists(conv)) return new Bundle { Name = name, Path = conv, Source = "converted" };
            }
            // Unity refuses a second bundle with the same CAB names; SN's own copy is the same build.
            if (sameCab.TryGetValue(name, out var snName))
            {
                var sn = Path.Combine(snDir, snName);
                if (File.Exists(sn)) return new Bundle { Name = name, Path = sn, Source = "sn-same-cab" };
            }
            return new Bundle { Name = name, Path = Path.Combine(bzDir, name), Source = "bz", KnownRefused = refused.Contains(name) };
        }
    }
}
