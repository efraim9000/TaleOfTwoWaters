using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Hooks the lowest common file APIs so the redirect does not depend on the game's
    /// internal class names. File.ReadAllBytes, BinaryReader on a FileStream, etc. all end
    /// in a FileStream constructor.
    /// </summary>
    internal static class FileIoPatches
    {
        public static void Apply(Harmony harmony)
        {
            var prefix = new HarmonyMethod(typeof(FileIoPatches), nameof(PathPrefix));
            int patched = 0;

            foreach (var ctor in typeof(FileStream).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var ps = ctor.GetParameters();
                if (ps.Length == 0 || ps[0].ParameterType != typeof(string) || ps[0].Name != "path") continue;
                if (TryPatch(harmony, ctor, prefix)) patched++;
            }

            var exists = AccessTools.Method(typeof(File), nameof(File.Exists), new[] { typeof(string) });
            if (TryPatch(harmony, exists, prefix)) patched++;

            var dirExists = AccessTools.Method(typeof(Directory), nameof(Directory.Exists), new[] { typeof(string) });
            if (TryPatch(harmony, dirExists, prefix)) patched++;

            foreach (var m in typeof(Directory).GetMethods(BindingFlags.Static | BindingFlags.Public)
                         .Where(m => m.Name == nameof(Directory.GetFiles) || m.Name == nameof(Directory.EnumerateFiles)))
            {
                var ps = m.GetParameters();
                if (ps.Length > 0 && ps[0].ParameterType == typeof(string) && ps[0].Name == "path" &&
                    TryPatch(harmony, m, prefix)) patched++;
            }

            Plugin.Log.LogInfo($"File IO hooks installed: {patched}");
        }

        private static bool TryPatch(Harmony harmony, MethodBase target, HarmonyMethod prefix)
        {
            if (target == null) return false;
            try { harmony.Patch(target, prefix: prefix); return true; }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Could not hook {target.DeclaringType?.Name}.{target.Name}: {e.Message}");
                return false;
            }
        }

        // Runs on any thread. Keep it allocation-light and never throw.
        public static void PathPrefix(ref string path)
        {
            try
            {
                if (path == null) return;
                if (OctreeRedirect.TryRewrite(path, out var rewritten))
                {
                    IoTrace.Record(path, rewritten);
                    path = rewritten;
                }
                else
                {
                    IoTrace.Record(path, null);
                }
            }
            catch { /* never break the game's IO */ }
        }
    }

    /// <summary>Optional postfixes on game methods that build paths (configured by name).</summary>
    internal static class ExtraPathPatches
    {
        public static void Apply(Harmony harmony, string targets)
        {
            if (string.IsNullOrWhiteSpace(targets)) return;
            var postfix = new HarmonyMethod(typeof(ExtraPathPatches), nameof(ResultPostfix));

            foreach (var spec in targets.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()))
            {
                MethodInfo m = null;
                try { m = AccessTools.Method(spec); } catch (Exception e) { Plugin.Log.LogWarning($"{spec}: {e.Message}"); }

                if (m == null) { Plugin.Log.LogWarning($"Extra patch target not found: {spec}"); continue; }
                if (m.ReturnType != typeof(string)) { Plugin.Log.LogWarning($"{spec} does not return string; skipped"); continue; }

                try { harmony.Patch(m, postfix: postfix); Plugin.Log.LogInfo($"Extra patch target hooked: {spec}"); }
                catch (Exception e) { Plugin.Log.LogWarning($"Could not hook {spec}: {e.Message}"); }
            }
        }

        public static void ResultPostfix(ref string __result)
        {
            try
            {
                if (OctreeRedirect.TryRewrite(__result, out var rewritten)) __result = rewritten;
            }
            catch { }
        }
    }
}
