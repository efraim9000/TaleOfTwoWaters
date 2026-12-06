using System;
using System.Collections;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// AutoTest scenario (request line hoverpad=1): at the first land point,
    ///  1. report registration, scanner entries, blueprint state and fragment progress,
    ///  2. load the BZ fragment and crash-site prefabs (PrefabDatabase) and report their TechTag / scanner entry,
    ///  3. count fragment entities loaded within 300 m,
    ///  4. place a finished Hoverpad 8 m ahead, build a Snowfox at its terminal (blueprint/ingredient checks
    ///     skipped, the normal check result is reported), wait for the 15 s construction,
    ///  5. check charging and repair (battery set to 50 %, 40 damage, 5 s on the pad),
    ///  6. undock with the player riding, drive off, then put the ridden bike back on the pad and check that it
    ///     docks, the rider steps off, and the pad refuses deconstruction.
    /// Called from AutoTest with its Line method. Never throws (an exception ends it with a FAILED line).
    /// </summary>
    internal static class HoverpadTest
    {
        internal static bool Requested;
        internal static string Last = "";
        private static bool _done;

        internal static bool ShouldRun(string pointName) =>
            Requested && !_done && pointName.StartsWith("land", StringComparison.OrdinalIgnoreCase);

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
                    line("hoverpad: FAILED with exception: " + e);
                    Last = "FAILED: " + e.Message;
                    yield break;
                }
                yield return cur;
            }
        }

        private static IEnumerator Body(Action<string> line)
        {
            _done = true;
            if (Snowfox.Enabled == null || !Snowfox.Enabled.Value) { line("hoverpad: module off"); Last = "skipped (off)"; yield break; }

            // 1. registration and progression
            line("hoverpad: registration " + Snowfox.HoverpadRegistration);
            line("hoverpad: snowfox " + Snowfox.Registration + $"; BuildAt {Snowfox.BuildAt.Value}, UnlockAtStart {Snowfox.UnlockAtStart.Value}");
            foreach (var (key, total, name) in new[] { (SnowfoxFragments.HoverbikeFragment, SnowfoxFragments.HoverbikeFragmentsTotal, "Snowfox fragment 1158"),
                                                      (SnowfoxFragments.HoverpadFragment, SnowfoxFragments.HoverpadFragmentsTotal, "Hoverpad fragment 1157") })
            {
                PDAScanner.EntryData e = null;
                try { e = PDAScanner.GetEntryData(key); } catch { }
                line($"hoverpad: scanner entry {name}: " + (e == null ? "MISSING" :
                    $"blueprint {e.blueprint.AsString()} ({(int)e.blueprint}), fragments {e.totalFragments}, scan {e.scanTime} s, destroy {e.destroyAfterScan}, isFragment {e.isFragment}") +
                    $"; progress {SnowfoxFragments.Progress(key, total)}; name '{SafeLang(key.AsString())}'");
            }
            line($"hoverpad: blueprints Snowfox {SnowfoxFragments.Known(Snowfox.TechType)}, Hoverpad {SnowfoxFragments.Known(Snowfox.HoverpadTechType)}; " +
                 $"game mode requires blueprints {SafeBool(() => GameModeUtils.RequiresBlueprints())}, ingredients {SafeBool(() => GameModeUtils.RequiresIngredients())}");

            // 2. fragment prefabs
            foreach (var pair in SnowfoxFragments.ClassIds)
            {
                string cid = pair[0], label = pair[1];
                var req = UWE.PrefabDatabase.GetPrefabAsync(cid);
                float t0 = Time.realtimeSinceStartup;
                while (Time.realtimeSinceStartup - t0 < 60f && req.MoveNext()) yield return req.Current;
                if (req.TryGetPrefab(out var go) && go != null)
                {
                    var tags = go.GetComponentsInChildren<TechTag>(true);
                    var desc = "";
                    foreach (var t in tags)
                    {
                        bool entry = false;
                        try { entry = PDAScanner.GetEntryData(t.type) != null; } catch { }
                        desc += $" [{t.name}: TechTag {(int)t.type} scanner entry {(entry ? "yes" : "no")}]";
                    }
                    int missing = 0;
                    foreach (var c in go.GetComponentsInChildren<Component>(true)) if (c == null) missing++;
                    line($"hoverpad: prefab OK {label}: {go.GetComponentsInChildren<Renderer>(true).Length} renderers, {missing} missing scripts,{(tags.Length == 0 ? " no TechTag" : desc)}");
                }
                else line($"hoverpad: prefab FAILED {label} ({cid})");
            }

            // 3. fragments loaded around this point
            var player = Player.main;
            SnowfoxFragments.Census(player.transform.position, 300f, out int nb, out int np, out float nearest);
            line($"hoverpad: fragment entities within 300 m of {player.transform.position:F0}: Snowfox {nb}, Hoverpad {np}" +
                 (nearest < float.MaxValue ? $", nearest {nearest:F0} m" : "") + "; placed fragments at " +
                 string.Join(", ", Array.ConvertAll(SnowfoxFragments.Placed, p => p.pos.ToString("F0"))));

            // 4. Hoverpad + build
            float l0 = Time.realtimeSinceStartup;
            yield return SnowfoxAssets.EnsureLoaded();
            line($"hoverpad: models {SnowfoxAssets.Summary} (waited {Time.realtimeSinceStartup - l0:F1} s)");
            foreach (var n in SnowfoxAssets.Notes) if (n.StartsWith(Snowfox.HoverpadKey, StringComparison.Ordinal)) line("hoverpad:   " + n);
            if (Snowfox.HoverpadTechType == TechType.None) { line("hoverpad: FAILED, Hoverpad not registered (Nautilus?)"); Last = "FAILED: not registered"; yield break; }

            var fwd = Vector3.ProjectOnPlane(player.transform.forward, Vector3.up);
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            fwd.Normalize();
            var at = player.transform.position + fwd * 8f;
            if (Physics.Raycast(at + Vector3.up * 30f, Vector3.down, out var hit, 80f, 1 | (1 << 30), QueryTriggerInteraction.Ignore)) at = hit.point;
            else line("hoverpad: no ground below the pad spot, placing at player height");
            var result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(Snowfox.HoverpadTechType, result);
            var padGo = result.Get();
            if (padGo == null) { line("hoverpad: FAILED to spawn the Hoverpad"); Last = "FAILED: spawn"; yield break; }
            padGo.transform.SetPositionAndRotation(at, Quaternion.LookRotation(-fwd, Vector3.up));
            padGo.SetActive(true);
            try { LargeWorldEntity.Register(padGo); } catch { }
            yield return new WaitForSeconds(1f);
            var pad = padGo.GetComponent<HoverpadController>();
            var cons = padGo.GetComponent<Constructable>();
            line($"hoverpad: placed at {at:F1}: {HoverpadPrefab.LastBuild}; Constructable {(cons != null ? $"constructed {cons.constructed}, techType {(int)cons.techType}, model '{(cons.model ? cons.model.name : "-")}'" : "MISSING")}");
            if (pad == null) { line("hoverpad: FAILED, no HoverpadController"); Last = "FAILED: controller"; yield break; }
            line($"hoverpad: normal build check: {pad.CannotBuildReason(false) ?? "ok"}");

            float b0 = Time.time;
            if (!pad.TryStartConstruct(true)) { line("hoverpad: FAILED to start building: " + pad.LastMessage); Last = "FAILED: build " + pad.LastMessage; yield break; }
            while (Time.time - b0 < 40f && (pad.IsConstructing || pad.Docked == null)) { yield return new WaitForSeconds(1f); }
            var bike = pad.Docked;
            line($"hoverpad: build finished after {Time.time - b0:F1} s: {pad.Describe()}");
            if (bike == null) { Last = "FAILED: no bike after building"; line("hoverpad: RESULT " + Last); yield break; }
            line($"hoverpad: bike at {bike.transform.position:F2}, attach {pad.AttachPoint.position:F2}, kinematic {(bike.Body ? bike.Body.isKinematic : true)}, " +
                 $"energy {bike.Charge:F1}/{bike.Capacity:F0}, health {bike.Health:F0}");

            // 5. charge and repair
            bike.SetChargeFraction(0.5f);
            var live = bike.GetComponent<LiveMixin>();
            try { live?.TakeDamage(40f, bike.transform.position, DamageType.Normal, null); } catch { }
            float e0 = bike.Charge, h0 = bike.Health, given0 = pad.EnergyGiven;
            yield return new WaitForSeconds(5.2f);
            float dE = bike.Charge - e0, dH = bike.Health - h0;
            line($"hoverpad: charging 5 s: energy {e0:F1} -> {bike.Charge:F1} (+{dE:F1}, BZ +1/s), health {h0:F0} -> {bike.Health:F0} (+{dH:F0}, BZ +5/s), pad gave {pad.EnergyGiven - given0:F1}");
            bool obstacle = !pad.CanDeconstruct(out var why);
            line($"hoverpad: deconstruct while docked refused {obstacle} ('{why}')");
            // 5b. hand targeting the way SN's Targeting.Filter does (user report: docked bike and terminal not clickable)
            line("hoverpad: click docked bike: " + ClickProbe(bike.transform.position + Vector3.up * 0.6f));
            var term = pad.GetComponentInChildren<HoverpadTerminal>(true);
            if (term != null) line("hoverpad: click terminal: " + ClickProbe(term.transform.TransformPoint(new Vector3(0f, 0.8f, 0f))));

            // 6. undock, drive off, dock again with a rider
            bool undocked = pad.Undock(true);
            yield return new WaitForSeconds(1f);
            line($"hoverpad: undock {undocked}: piloting {bike.Piloting}, docked {(bike.DockedPad != null)}, kinematic {(bike.Body ? bike.Body.isKinematic : true)}");
            bool drove = false;
            if (bike.Piloting)
            {
                bike.TestMove = Vector3.forward;
                yield return new WaitForSeconds(2.5f);
                bike.TestMove = Vector3.zero;
                yield return new WaitForSeconds(1.5f);
                float away = Vector3.Distance(bike.transform.position, pad.AttachPoint.position);
                drove = away > 3f;
                line($"hoverpad: drove off: {away:F1} m from the pad, redocked meanwhile {(pad.Docked == bike)}");
                // Back onto the pad, slow, still ridden.
                if (bike.Body != null && !bike.Body.isKinematic) { bike.Body.velocity = Vector3.zero; bike.Body.angularVelocity = Vector3.zero; }
                bike.transform.SetPositionAndRotation(pad.AttachPoint.position + Vector3.up * 0.6f, pad.AttachPoint.rotation);
                float d0 = Time.time;
                while (Time.time - d0 < 4f && (pad.Docked != bike || bike.Piloting)) yield return null;
                bike.TestMove = null;
            }
            bool redocked = pad.Docked == bike;
            line($"hoverpad: re-dock with rider: docked {redocked}, rider off {!bike.Piloting}, player {player.transform.position:F1} " +
                 $"({Vector3.Distance(player.transform.position, padGo.transform.position):F1} m from pad), mode {player.GetMode()}");

            bool ok = bike != null && dE > 2f && dH > 10f && undocked && drove && redocked && !bike.Piloting && obstacle;
            Last = $"{(ok ? "OK" : "PARTIAL")}: built in {pad.Builds} build(s), docks {pad.Docks}, charge +{dE:F1}/5 s, repair +{dH:F0}/5 s, " +
                   $"undock {undocked}, drove off {drove}, re-dock {redocked}, deconstruct blocked {obstacle}, pad model {(HoverpadPrefab.LastBuild.StartsWith("BZ") ? "BZ" : "stand-in")}";
            line("hoverpad: RESULT " + Last);
        }

        private static string SafeLang(string key)
        {
            try { return Language.main != null ? Language.main.Get(key) : key; } catch { return key; }
        }

        private static string SafeBool(Func<bool> f)
        {
            try { return f().ToString(); } catch { return "?"; }
        }
        /// <summary>Rays from 6 directions 2.5 m out toward the point, filtered like decomp/sn Targeting.Filter: mask without
        /// Trigger/OnlyVehicle layers, triggers only on Useable, nearest hit wins. Reports hits that reach an IHandTarget.</summary>
        private static string ClickProbe(Vector3 at)
        {
            int ok = 0, n = 0; string last = "";
            int mask = ~((1 << LayerID.Trigger) | (1 << LayerID.OnlyVehicle));
            foreach (var d in new[] { Vector3.forward, Vector3.back, Vector3.left, Vector3.right, (Vector3.forward + Vector3.up).normalized, (Vector3.left + Vector3.up).normalized })
            {
                n++;
                var hits = Physics.RaycastAll(at + d * 2.5f, -d, 3f, mask, QueryTriggerInteraction.Collide);
                RaycastHit best = default; bool found = false;
                foreach (var h in hits)
                {
                    if (h.collider.isTrigger && h.collider.gameObject.layer != LayerID.Useable) continue;
                    if (h.collider.transform.IsChildOf(Player.main.transform)) continue;
                    if (!found || h.distance < best.distance) { best = h; found = true; }
                }
                if (!found) { last = "nothing"; continue; }
                var t = best.collider.GetComponentInParent<IHandTarget>();
                last = best.collider.name + (t != null ? " -> " + t.GetType().Name : " (no hand target)");
                if (t != null) ok++;
            }
            return $"{ok}/{n} rays reach a hand target (last: {last})";
        }
    }
}
