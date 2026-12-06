using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Decides whether a world-data path Subnautica asks for should be served from somewhere else.
    /// Called from IO hooks on streaming worker threads: no IO, no Unity API, no logging in TryRewrite.
    ///
    /// Layers, first match wins:
    ///  1. Overlay (Mode=Overlay): single octree files from the overlay folder.
    ///  2. World mirror (ExpandedWorld=true): any file under the plugin's world folder that has the same
    ///     relative path as a file under Subnautica's SNUnmanagedData, e.g. streaming-high.json, Build18/index.txt,
    ///     Build18/CompiledOctreesCache/compiled-batch-x-y-z.optoctrees, Build18/biomeMap.bin, Build18/CellsCache/...
    ///     Built by tools/build_world_grid.py.
    ///  3. Swap (Mode=Swap): every octree file from Below Zero.
    /// </summary>
    internal static class OctreeRedirect
    {
        public const string OctreeDirName = "CompiledOctreesCache";

        private static RedirectMode _mode = RedirectMode.Off;
        private static string _hostStreamingAssets;
        private static string _target;
        private static HashSet<string> _overlayFiles;

        private static string _hostWorldDir;    // ...\SNUnmanagedData\  (with separator)
        private static string _mirrorDir;       // plugin world folder (with separator)
        private static HashSet<string> _mirrorFiles; // relative paths, case-insensitive
        private static int _redirects;

        public static int RedirectCount => _redirects;
        public static RedirectMode ActiveMode => _mode;
        public static bool MirrorActive => _mirrorFiles != null;
        public static int MirrorFileCount => _mirrorFiles?.Count ?? 0;

        public static void Init(RedirectMode mode, GameInstalls installs, string overlayDir, string worldMirrorDir)
        {
            _hostStreamingAssets = WithSep(installs.HostStreamingAssets);
            InitMirror(installs, worldMirrorDir);

            switch (mode)
            {
                case RedirectMode.Swap:
                    if (installs.BzStreamingAssets == null) { Plugin.Log.LogError("Swap needs Below Zero. Disabled."); return; }
                    var hits = Directory.GetDirectories(installs.BzStreamingAssets, OctreeDirName, SearchOption.AllDirectories);
                    if (hits.Length != 1)
                    {
                        Plugin.Log.LogError($"Swap: expected one {OctreeDirName} in Below Zero, found {hits.Length}. Disabled.");
                        return;
                    }
                    _target = hits[0];
                    break;

                case RedirectMode.Overlay:
                    if (!Directory.Exists(overlayDir))
                    {
                        Plugin.Log.LogError("Overlay: folder not found: " + overlayDir + " (run tools/build_terrain_overlay.py). Disabled.");
                        return;
                    }
                    _target = overlayDir;
                    _overlayFiles = new HashSet<string>(
                        Directory.GetFiles(overlayDir).Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
                    Plugin.Log.LogInfo($"Overlay: {_overlayFiles.Count} files indexed.");
                    break;

                default:
                    return;
            }

            _mode = mode;
            Plugin.Log.LogInfo($"Terrain redirect: {mode} -> {_target}");
        }

        private static void InitMirror(GameInstalls installs, string worldMirrorDir)
        {
            if (string.IsNullOrEmpty(worldMirrorDir)) return;
            try
            {
                if (Directory.GetFiles(worldMirrorDir, "index.txt", SearchOption.AllDirectories).Length != 1)
                {
                    Plugin.Log.LogError("ExpandedWorld: no index.txt in " + worldMirrorDir +
                                        " (run tools/build_world_grid.py). Disabled.");
                    return;
                }
                var idx = Directory.GetFiles(installs.HostStreamingAssets, "index.txt", SearchOption.AllDirectories)
                    .Where(p => File.Exists(Path.Combine(Path.GetDirectoryName(p), "meta.txt"))).ToArray();
                if (idx.Length != 1)
                {
                    Plugin.Log.LogError($"ExpandedWorld: expected one world dir in StreamingAssets, found {idx.Length}. Disabled.");
                    return;
                }
                // Mirror root = SNUnmanagedData (the world dir's parent), so streaming-*.json can be served too.
                _hostWorldDir = WithSep(Path.GetDirectoryName(Path.GetDirectoryName(idx[0])));
                _mirrorDir = WithSep(worldMirrorDir);
                _mirrorFiles = new HashSet<string>(
                    Directory.GetFiles(_mirrorDir, "*", SearchOption.AllDirectories)
                        .Select(f => f.Substring(_mirrorDir.Length))
                        .Where(r => !r.EndsWith("_manifest.json", StringComparison.OrdinalIgnoreCase)),
                    StringComparer.OrdinalIgnoreCase);
                Plugin.Log.LogInfo($"ExpandedWorld: {_mirrorFiles.Count} files mirror {_hostWorldDir}");
            }
            catch (Exception e)
            {
                _mirrorFiles = null;
                Plugin.Log.LogError("ExpandedWorld init failed: " + e.Message);
            }
        }

        public static bool TryRewrite(string path, out string rewritten)
        {
            rewritten = null;
            if (string.IsNullOrEmpty(path)) return false;
            if (_mode == RedirectMode.Off && _mirrorFiles == null) return false;
            if (path.IndexOf("SNUnmanagedData", StringComparison.OrdinalIgnoreCase) < 0) return false;

            string full;
            try { full = Path.GetFullPath(path); }
            catch { return false; }

            // Only the shipped world data. Save slots keep their own copies; never touch those.
            if (!full.StartsWith(_hostStreamingAssets, StringComparison.OrdinalIgnoreCase)) return false;

            bool isOctree = full.IndexOf(OctreeDirName, StringComparison.OrdinalIgnoreCase) >= 0;
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (isOctree && string.Equals(Path.GetFileName(trimmed), OctreeDirName, StringComparison.OrdinalIgnoreCase))
            {
                // The directory itself (enumeration/existence checks). Only meaningful in Swap mode.
                if (_mode != RedirectMode.Swap) return false;
                rewritten = _target;
                return true;
            }

            var file = Path.GetFileName(full);
            if (isOctree && _mode == RedirectMode.Overlay && _overlayFiles.Contains(file))
            {
                rewritten = Path.Combine(_target, file);
                Interlocked.Increment(ref _redirects);
                return true;
            }

            if (_mirrorFiles != null && full.StartsWith(_hostWorldDir, StringComparison.OrdinalIgnoreCase))
            {
                var rel = full.Substring(_hostWorldDir.Length);
                if (_mirrorFiles.Contains(rel))
                {
                    rewritten = _mirrorDir + rel;
                    Interlocked.Increment(ref _redirects);
                    return true;
                }
            }

            if (isOctree && _mode == RedirectMode.Swap &&
                string.Equals(Path.GetFileName(Path.GetDirectoryName(full)), OctreeDirName, StringComparison.OrdinalIgnoreCase))
            {
                rewritten = Path.Combine(_target, file);
                Interlocked.Increment(ref _redirects);
                return true;
            }
            return false;
        }

        private static string WithSep(string p)
        {
            p = Path.GetFullPath(p);
            return p.EndsWith(Path.DirectorySeparatorChar.ToString()) ? p : p + Path.DirectorySeparatorChar;
        }
    }
}
