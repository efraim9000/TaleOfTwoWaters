using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using BepInEx;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Locates the host game (Subnautica) and the Below Zero install it borrows from.
    /// Nothing is copied; Below Zero data is read in place.
    /// </summary>
    internal sealed class GameInstalls
    {
        public string HostRoot;
        public string HostStreamingAssets;
        public string BzRoot;
        public string BzDataDir;
        public string BzStreamingAssets;

        public bool BelowZeroFound => BzStreamingAssets != null;

        public static GameInstalls Detect(string bzOverride)
        {
            var g = new GameInstalls
            {
                HostRoot = Paths.GameRootPath,
                HostStreamingAssets = Path.GetFullPath(Application.streamingAssetsPath),
            };

            foreach (var candidate in Candidates(bzOverride, g.HostRoot))
            {
                if (TryResolve(candidate, out var dataDir) &&
                    !string.Equals(Path.GetFullPath(dataDir), Path.GetFullPath(Application.dataPath), StringComparison.OrdinalIgnoreCase))
                {
                    g.BzRoot = candidate;
                    g.BzDataDir = dataDir;
                    g.BzStreamingAssets = Path.Combine(dataDir, "StreamingAssets");
                    Plugin.Log.LogInfo("Below Zero found: " + dataDir);
                    break;
                }
            }
            return g;
        }

        private static IEnumerable<string> Candidates(string bzOverride, string hostRoot)
        {
            if (!string.IsNullOrWhiteSpace(bzOverride)) yield return bzOverride.Trim().Trim('"');

            var parent = Path.GetDirectoryName(hostRoot.TrimEnd('/', '\\'));
            if (parent != null)
            {
                yield return Path.Combine(parent, "SubnauticaZero"); // Steam / Epic siblings

                // .../steamapps/common/Subnautica -> .../steamapps/libraryfolders.vdf
                var steamapps = Path.GetDirectoryName(parent);
                var vdf = steamapps == null ? null : Path.Combine(steamapps, "libraryfolders.vdf");
                if (vdf != null && File.Exists(vdf))
                {
                    string text = null;
                    try { text = File.ReadAllText(vdf); } catch (Exception e) { Plugin.Log.LogDebug(e.Message); }
                    if (text != null)
                        foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"(.+?)\""))
                            yield return Path.Combine(m.Groups[1].Value.Replace("\\\\", "\\"), "steamapps", "common", "SubnauticaZero");
                }
            }

            yield return @"C:\Program Files\Epic Games\SubnauticaZero";
            yield return @"C:\Program Files (x86)\Steam\steamapps\common\SubnauticaZero";
        }

        private static bool TryResolve(string root, out string dataDir)
        {
            dataDir = null;
            try
            {
                if (!Directory.Exists(root)) return false;
                foreach (var d in new[] { root, Path.Combine(root, "SubnauticaZero_Data"),
                                          Path.Combine(root, "SubnauticaZero.app", "Contents", "Resources", "Data") })
                {
                    // Managed/Assembly-CSharp.dll present = a real install, not a leftover folder.
                    if (Directory.Exists(Path.Combine(d, "StreamingAssets")) &&
                        File.Exists(Path.Combine(d, "Managed", "Assembly-CSharp.dll")))
                    {
                        dataDir = d;
                        return true;
                    }
                }
            }
            catch (Exception e) { Plugin.Log.LogDebug($"{root}: {e.Message}"); }
            return false;
        }
    }
}
