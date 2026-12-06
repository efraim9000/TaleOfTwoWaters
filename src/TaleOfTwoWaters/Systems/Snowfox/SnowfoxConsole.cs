using System;
using System.Collections;
using System.Linq;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Dev console command "snowfox" (SN DevConsole.RegisterConsoleCommand(string, Callback); no patches):
    ///   snowfox          status line (registration, model, fragments, blueprints, pads)
    ///   snowfox frags    fragment entities near the player and the known fragment spots
    ///   snowfox pad      places a finished Hoverpad 8 m ahead (needs Nautilus)
    ///   snowfox build    builds a Snowfox at the nearest Hoverpad within 30 m (normal blueprint/ingredient checks)
    ///   snowfox pads     state of every Hoverpad in the world
    /// </summary>
    internal static class SnowfoxConsole
    {
        internal static void Register()
        {
            DevConsole.RegisterConsoleCommand("snowfox", OnCommand, false, false);
        }

        private static void Say(string s)
        {
            Plugin.Log.LogInfo("snowfox: " + s);
            try { ErrorMessage.AddMessage(s); } catch { }
        }

        private static void OnCommand(NotificationCenter.Notification n)
        {
            try
            {
                string arg = n != null && n.data != null && n.data.Count > 0 ? (n.data[0] as string ?? "").ToLowerInvariant() : "";
                switch (arg)
                {
                    case "frags":
                        Frags();
                        break;
                    case "pad":
                        Snowfox.StartRoutine(PlacePad());
                        break;
                    case "build":
                        Build();
                        break;
                    case "pads":
                        if (HoverpadController.All.Count == 0) Say("no Hoverpads in the world");
                        foreach (var p in HoverpadController.All)
                            if (p != null) Say($"Hoverpad at {p.transform.position:F1}: {p.Describe()}");
                        break;
                    default:
                        foreach (var part in Snowfox.Status.Split(new[] { "; " }, StringSplitOptions.None)) Say(part);
                        break;
                }
            }
            catch (Exception e) { Say("snowfox command failed: " + e.Message); }
        }

        private static void Frags()
        {
            var p = Player.main;
            if (p == null) return;
            SnowfoxFragments.Census(p.transform.position, 300f, out int bike, out int pad, out float nearest);
            Say($"fragments loaded within 300 m: Snowfox {bike}, Hoverpad {pad}" + (nearest < float.MaxValue ? $", nearest {nearest:F0} m" : ""));
            Say($"progress: Snowfox {SnowfoxFragments.Progress(SnowfoxFragments.HoverbikeFragment, SnowfoxFragments.HoverbikeFragmentsTotal)}, " +
                $"Hoverpad {SnowfoxFragments.Progress(SnowfoxFragments.HoverpadFragment, SnowfoxFragments.HoverpadFragmentsTotal)}");
            foreach (var (what, pos) in SnowfoxFragments.Placed)
                Say($"{what}: warp {pos.x:F0} {pos.y + 2f:F0} {pos.z:F0}");
            var cs = SnowfoxFragments.CrashSiteExample;
            Say($"Snowfox crash sites ({SnowfoxFragments.CrashSiteSlots} loot slots, Glacial Basin): e.g. warp {cs.x:F0} {cs.y + 3f:F0} {cs.z:F0}");
        }

        private static IEnumerator PlacePad()
        {
            if (Snowfox.HoverpadTechType == TechType.None) { Say("Hoverpad not registered (needs Nautilus)"); yield break; }
            var player = Player.main;
            if (player == null) yield break;
            var fwd = Vector3.ProjectOnPlane(MainCamera.camera != null ? MainCamera.camera.transform.forward : player.transform.forward, Vector3.up);
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            fwd.Normalize();
            var at = player.transform.position + fwd * 8f;
            if (Physics.Raycast(at + Vector3.up * 30f, Vector3.down, out var hit, 80f, 1 | (1 << 30), QueryTriggerInteraction.Ignore)) at = hit.point;
            var result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(Snowfox.HoverpadTechType, result);
            var go = result.Get();
            if (go == null) { Say("Hoverpad spawn failed"); yield break; }
            go.transform.SetPositionAndRotation(at, Quaternion.LookRotation(-fwd, Vector3.up)); // terminal (+z) faces the player
            go.SetActive(true);
            try { LargeWorldEntity.Register(go); } catch { }
            Say($"Hoverpad placed at {at:F1} ({HoverpadPrefab.LastBuild})");
        }

        private static void Build()
        {
            var p = Player.main;
            if (p == null) return;
            var pad = HoverpadController.All.Where(x => x != null)
                .OrderBy(x => (x.transform.position - p.transform.position).sqrMagnitude).FirstOrDefault();
            if (pad == null || Vector3.Distance(pad.transform.position, p.transform.position) > 30f) { Say("no Hoverpad within 30 m"); return; }
            Say(pad.TryStartConstruct(false) ? "building a Snowfox at the Hoverpad" : "can't build: " + pad.LastMessage);
        }
    }
}
