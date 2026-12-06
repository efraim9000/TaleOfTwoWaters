using System;
using System.Collections;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// AutoTest scenario (request line snowfox=1): at the first land point, spawn a Snowfox next to the player,
    /// mount it, throttle forward for 5 s (boost at 2 s, jump at 3.5 s), and report position, speed, hover
    /// height and energy once per second, then dismount. Called from AutoTest with its Line method.
    /// </summary>
    internal static class SnowfoxTest
    {
        internal static bool Requested;
        private static bool _done;

        internal static bool ShouldRun(string pointName) =>
            Requested && !_done && pointName.StartsWith("land", StringComparison.OrdinalIgnoreCase);

        /// <summary>Never throws: an exception ends the scenario with a FAILED line, the AutoTest goes on.</summary>
        internal static IEnumerator Run(Action<string> line)
        {
            var body = Body(line);
            while (true)
            {
                object cur;
                try
                {
                    if (!body.MoveNext()) yield break;
                    cur = body.Current;
                }
                catch (Exception e)
                {
                    line("snowfox: FAILED with exception: " + e);
                    Snowfox.LastTest = "FAILED: " + e.Message;
                    yield break;
                }
                yield return cur;
            }
        }

        private static IEnumerator Body(Action<string> line)
        {
            _done = true;
            if (Snowfox.Enabled == null || !Snowfox.Enabled.Value) { line("snowfox: module off"); Snowfox.LastTest = "skipped (off)"; yield break; }
            float t0 = Time.realtimeSinceStartup;
            yield return SnowfoxAssets.EnsureLoaded();
            line($"snowfox: {SnowfoxAssets.Summary} (waited {Time.realtimeSinceStartup - t0:F1} s)");
            foreach (var n in SnowfoxAssets.Notes) line("snowfox:   " + n);
            if (SnowfoxAssets.Current != SnowfoxAssets.State.Done) { Snowfox.LastTest = "FAILED: no model"; yield break; }
            SnowfoxSounds.ResolveAll();
            line("snowfox: sounds " + SnowfoxSounds.Summary);

            var player = Player.main;
            var fwd = Vector3.ProjectOnPlane(player.transform.forward, Vector3.up);
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            fwd.Normalize();
            var at = player.transform.position + fwd * 4f;
            if (Physics.Raycast(at + Vector3.up * 30f, Vector3.down, out var hit, 80f, 1 | (1 << 30), QueryTriggerInteraction.Ignore))
                at = hit.point + Vector3.up * 1.5f;
            else line("snowfox: no ground below the spawn point, spawning at player height");
            var rot = Quaternion.LookRotation(fwd, Vector3.up);

            GameObject bike = null;
            if (Snowfox.TechType != TechType.None)
            {
                var result = new TaskResult<GameObject>();
                yield return CraftData.InstantiateFromPrefabAsync(Snowfox.TechType, result);
                bike = result.Get();
                if (bike != null)
                {
                    bike.transform.SetPositionAndRotation(at, rot);
                    try { LargeWorldEntity.Register(bike); } catch { }
                    var energy = bike.GetComponent<EnergyMixin>();
                    if (energy != null && !energy.HasItem()) energy.OnCraftEnd(Snowfox.TechType);
                    line("snowfox: spawned through Nautilus TechType " + (int)Snowfox.TechType);
                }
                else line("snowfox: CraftData.InstantiateFromPrefabAsync returned nothing; spawning directly");
            }
            if (bike == null)
            {
                bike = SnowfoxPrefab.Spawn(at, rot);
                if (bike != null) line("snowfox: spawned directly (no TechType)");
            }
            if (bike == null) { line("snowfox: FAILED to spawn"); Snowfox.LastTest = "FAILED: spawn"; yield break; }
            line("snowfox: prefab " + SnowfoxPrefab.LastBuild);
            var c = bike.GetComponent<SnowfoxController>();
            if (c == null) { line("snowfox: FAILED, no controller on the spawned object"); Snowfox.LastTest = "FAILED: controller"; yield break; }

            yield return new WaitForSeconds(1f); // battery spawn, kinematic release
            for (int i = 0; i < 3; i++)
            {
                yield return new WaitForSeconds(1f);
                line($"snowfox: idle t+{i + 1}s {Sample(c)}");
            }

            c.EnterVehicle();
            yield return new WaitForSeconds(1f);
            line($"snowfox: mounted={c.Piloting} player mode {player.GetMode()} motor {player.motorMode} parent '{(player.transform.parent ? player.transform.parent.name : "-")}' " +
                 $"camera {(Camera.main ? (Camera.main.transform.position - bike.transform.position).ToString("F2") : "-")} rel. bike");
            if (!c.Piloting) { Snowfox.LastTest = "FAILED: could not mount"; yield break; }

            var start = bike.transform.position;
            float charge0 = c.Charge, maxSpeed = 0f, minClear = float.MaxValue, maxClear = 0f;
            float driveStart = Time.time;
            c.TestMove = Vector3.forward;
            int second = 0;
            while (Time.time - driveStart < 5f && c != null)
            {
                float t = Time.time - driveStart;
                c.TestBoost = t >= 2f && t < 2.4f;
                c.TestJump = t >= 3.5f && t < 4f;
                if (c.Body != null) maxSpeed = Mathf.Max(maxSpeed, c.Body.velocity.magnitude);
                if (c.GroundClearance >= 0f) { minClear = Mathf.Min(minClear, c.GroundClearance); maxClear = Mathf.Max(maxClear, c.GroundClearance); }
                if (t >= second + 1) { second++; line($"snowfox: drive t+{second}s {Sample(c)}"); }
                yield return null;
            }
            if (c == null) { line("snowfox: bike destroyed while driving"); Snowfox.LastTest = "FAILED: destroyed"; yield break; }
            c.TestMove = Vector3.zero;
            c.TestBoost = c.TestJump = false;
            float dist = Vector3.Distance(Flat(start), Flat(bike.transform.position));
            float used = charge0 - c.Charge;
            yield return new WaitForSeconds(2f);
            line($"snowfox: coasted 2s {Sample(c)}");
            c.TestMove = null;
            c.ExitVehicle();
            yield return new WaitForSeconds(1f);
            line($"snowfox: dismounted, player {player.transform.position:F1} mode {player.GetMode()} parent '{(player.transform.parent ? player.transform.parent.name : "-")}'");
            Snowfox.LastTest = $"drove {dist:F1} m in 5 s, max speed {maxSpeed:F1} m/s, clearance {(minClear == float.MaxValue ? "-" : minClear.ToString("F2"))}..{maxClear:F2} m, " +
                               $"boosts {c.Boosts}, jumps {c.Jumps}, energy used {used:F3}, health {c.Health:F0}";
            line("snowfox: RESULT " + Snowfox.LastTest);
        }

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

        private static string Sample(SnowfoxController c)
        {
            var rb = c.Body;
            return $"pos {c.transform.position:F1} speed {(rb ? rb.velocity.magnitude : 0f):F1} m/s kinematic {(rb ? rb.isKinematic : true)} " +
                   $"clearance {c.GroundClearance:F2} m pointsGrounded {c.AllPointsGrounded} minPoint {c.MinPointDistance:F2} overWater {c.OverWater} " +
                   $"tilt {Vector3.Angle(c.transform.up, Vector3.up):F0}deg energy {c.Charge:F2}/{c.Capacity:F0} health {c.Health:F0}";
        }
    }
}
