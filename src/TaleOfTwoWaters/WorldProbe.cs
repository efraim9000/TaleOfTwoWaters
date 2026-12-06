using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// F9: where am I in batch coordinates, and what does the world streamer look like?
    /// F10: teleport to the overlay center.
    ///
    /// All game access is by reflection on names that exist in both games' decompiled code
    /// as far as we know (LargeWorld, LargeWorldStreamer, Player, ErrorMessage). If a name
    /// is wrong the probe says so instead of crashing; fix it after checking the decompile.
    /// </summary>
    internal static class WorldProbe
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        public static void Probe()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== Tale of Two Waters probe ({Plugin.Host}, {DateTime.Now:HH:mm:ss}) ===");

            var playerPos = PlayerPosition();
            sb.AppendLine("player.position = " + (playerPos?.ToString("F1") ?? "<no Player.main>"));

            var streamer = StaticInstance("LargeWorldStreamer");
            var world = StaticInstance("LargeWorld");
            sb.AppendLine("LargeWorldStreamer.main = " + (streamer != null ? "found" : "<not found>"));
            sb.AppendLine("LargeWorld.main = " + (world != null ? "found" : "<not found>"));

            if (playerPos.HasValue)
            {
                sb.AppendLine("batch (game method)   = " + (GameContainingBatch(streamer, playerPos.Value) ?? "<GetContainingBatch not found>"));
                sb.AppendLine("batch (our formula)   = " + (FormulaBatch(world, streamer, playerPos.Value)?.ToString() ?? "<missing origin/batch size>"));
            }
            sb.AppendLine("land origin           = " + (LandOrigin(world)?.ToString("F1") ?? "<unknown>"));
            sb.AppendLine("batch size (blocks)   = " + (BatchSize(streamer)?.ToString() ?? "<unknown>"));
            if (Plugin.Host == HostGame.Subnautica)
                sb.AppendLine($"terrain redirect      = {OctreeRedirect.ActiveMode}, {OctreeRedirect.RedirectCount} files served");

            sb.AppendLine();
            sb.AppendLine("--- LargeWorldStreamer fields ---");
            Dump(sb, streamer, 0);
            sb.AppendLine("--- LargeWorld fields ---");
            Dump(sb, world, 0);

            var text = sb.ToString();
            var file = Path.Combine(Plugin.PluginDir, $"probe_{Plugin.Host}.txt");
            try { File.WriteAllText(file, text); } catch (Exception e) { Plugin.Log.LogWarning(e.Message); }
            Plugin.Log.LogInfo(text);

            var shortLine = playerPos.HasValue
                ? $"T2W: pos {playerPos.Value:F0}  batch {GameContainingBatch(streamer, playerPos.Value) ?? FormulaBatch(world, streamer, playerPos.Value)?.ToString() ?? "?"}"
                : "T2W: no player yet";
            OnScreen(shortLine + "  (full dump in " + Path.GetFileName(file) + ")");
        }

        public static void WarpToOverlay(string overlayDir)
        {
            var warpFile = Path.Combine(overlayDir, "warp_target.txt");
            if (!File.Exists(warpFile)) { OnScreen("T2W: no warp_target.txt in overlay folder"); return; }

            var parts = File.ReadAllText(warpFile).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) { OnScreen("T2W: warp_target.txt should contain 'x y z'"); return; }
            var batch = new Vector3(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));

            var world = StaticInstance("LargeWorld");
            var streamer = StaticInstance("LargeWorldStreamer");
            var origin = LandOrigin(world);
            var size = BatchSize(streamer);
            if (!origin.HasValue || !size.HasValue) { OnScreen("T2W: cannot compute warp (origin/batch size unknown) - press F9 and check the dump"); return; }

            var target = origin.Value + (batch + Vector3.one * 0.5f) * size.Value + Vector3.up * Plugin.WarpHeightOffset.Value;
            if (SetPlayerPosition(target))
                OnScreen($"T2W: warped to batch {batch} at {target:F0}");
            else
                OnScreen($"T2W: could not move player; use the console: warp {target.x:F0} {target.y:F0} {target.z:F0}");
        }

        // ---------- reflection helpers ----------

        private static object StaticInstance(string typeName)
        {
            var t = AccessTools.TypeByName(typeName);
            if (t == null) return null;
            var f = AccessTools.Field(t, "main");
            if (f != null && f.IsStatic) return f.GetValue(null);
            var p = AccessTools.Property(t, "main");
            return p != null ? p.GetValue(null, null) : null;
        }

        private static Vector3? PlayerPosition()
        {
            var player = StaticInstance("Player") as Component;
            return player != null ? player.transform.position : (Vector3?)null;
        }

        private static bool SetPlayerPosition(Vector3 pos)
        {
            var player = StaticInstance("Player") as Component;
            if (player == null) return false;
            var m = AccessTools.Method(player.GetType(), "SetPosition", new[] { typeof(Vector3) });
            try
            {
                if (m != null) m.Invoke(player, new object[] { pos });
                else player.transform.position = pos;
                return true;
            }
            catch (Exception e) { Plugin.Log.LogWarning("SetPosition failed: " + e); return false; }
        }

        private static string GameContainingBatch(object streamer, Vector3 pos)
        {
            if (streamer == null) return null;
            var m = AccessTools.Method(streamer.GetType(), "GetContainingBatch", new[] { typeof(Vector3) });
            try { return m?.Invoke(streamer, new object[] { pos })?.ToString(); }
            catch { return null; }
        }

        private static Vector3? LandOrigin(object world)
        {
            if (world == null) return null;
            var land = AccessTools.Field(world.GetType(), "land")?.GetValue(world) as Component;
            return land != null ? land.transform.position : (Vector3?)null;
        }

        private static float? BatchSize(object streamer)
        {
            if (streamer == null) return null;
            // Property in both games (FACTS.md); field lookup kept as a fallback.
            var t = streamer.GetType();
            var v = AccessTools.Property(t, "blocksPerBatch")?.GetValue(streamer, null)
                    ?? AccessTools.Field(t, "blocksPerBatch")?.GetValue(streamer);
            if (v == null) return null;
            var x = AccessTools.Field(v.GetType(), "x")?.GetValue(v);
            return x != null ? Convert.ToSingle(x) : (float?)null;
        }

        private static Vector3Int? FormulaBatch(object world, object streamer, Vector3 pos)
        {
            var o = LandOrigin(world);
            var s = BatchSize(streamer);
            if (!o.HasValue || !s.HasValue || s.Value <= 0) return null;
            var local = (pos - o.Value) / s.Value;
            return new Vector3Int(Mathf.FloorToInt(local.x), Mathf.FloorToInt(local.y), Mathf.FloorToInt(local.z));
        }

        private static void OnScreen(string msg)
        {
            Plugin.Log.LogInfo(msg);
            var t = AccessTools.TypeByName("ErrorMessage");
            var m = t == null ? null : AccessTools.Method(t, "AddMessage", new[] { typeof(string) });
            try { m?.Invoke(null, new object[] { msg }); } catch { }
        }

        private static void Dump(StringBuilder sb, object obj, int depth)
        {
            if (obj == null) { sb.AppendLine("  <null>"); return; }
            var indent = new string(' ', 2 + depth * 4);
            foreach (var f in obj.GetType().GetFields(All).Where(f => !f.IsStatic || depth == 0).OrderBy(f => f.Name))
            {
                object v;
                try { v = f.GetValue(f.IsStatic ? null : obj); } catch { continue; }
                sb.Append(indent).Append(f.FieldType.Name).Append(' ').Append(f.Name).Append(" = ").AppendLine(Describe(v));

                // Expand one level into plain C# helper objects (streamers, settings) but not Unity objects.
                if (depth == 0 && v != null && !(v is UnityEngine.Object) && !(v is string) && !(v is IEnumerable) &&
                    !f.FieldType.IsPrimitive && !f.FieldType.IsEnum && f.FieldType.IsClass &&
                    f.FieldType.Assembly == obj.GetType().Assembly)
                {
                    Dump(sb, v, depth + 1);
                }
            }
        }

        private static string Describe(object v)
        {
            switch (v)
            {
                case null: return "null";
                case string s: return "\"" + s + "\"";
                case UnityEngine.Object u: return u ? $"<{u.GetType().Name} '{u.name}'>" : "<destroyed>";
                case Array a: return $"{a.GetType().GetElementType()?.Name}[{a.Length}]";
                case ICollection c: return $"{v.GetType().Name}(Count={c.Count})";
                default:
                    var s2 = v.ToString();
                    return s2.Length > 200 ? s2.Substring(0, 200) + "..." : s2;
            }
        }
    }
}
