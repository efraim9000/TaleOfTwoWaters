using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Unattended in-game test (Subnautica). Runs only when tools/run_autotest.py drops autotest.request in the
    /// plugin folder; the file is deleted at startup, so normal launches never run it.
    ///
    /// Main menu -> uGUI_MainMenu.StartNewGame(GameMode) (private IEnumerator, run on CoroutineHost)
    /// -> "Press any button" (uGUI_SceneIntro.IntroSequence waits on the GameInput.AnyKeyDown property)
    /// -> skip the cinematic with uGUI_SceneIntro.Stop(true) once skipHintStartTime >= 0
    /// -> for each requested point: teleport, wait for LargeWorldStreamer.IsWorldSettled, raycast down
    ///    (terrain collision), screenshots (MainCameraControl.rotationX = yaw, rotationY = pitch), census
    /// -> autotest/report.txt -> quit.
    /// Request lines: mode=Creative | point=name:x,y,z (repeatable) | shots=0 | settle=90 | shift=x,y,z
    ///
    /// Reference capture in Below Zero (Host == BelowZero, probe-only mode otherwise): the same generic steps, no
    /// world redirect and no SN-only statuses. New game: uGUI_MainMenu.StartNewGameAsync(GameModePresetId, GameOptions)
    /// (private); BZ Creative has no story, so MainGameController skips the intro. If an intro shows anyway, it is
    /// skipped with uGUI_SceneIntro.wantsSkip (private setter) and "Press any button" (GameInput.AnyKeyDown() is a
    /// method in BZ) is answered. Points are SN-world coordinates; shift is added to get the host's local coordinates
    /// (BZ: shift=0,0,-4160). Screenshot names use the point name, so SN and BZ shots pair up.
    /// </summary>
    internal static class AutoTest
    {
        private static bool IsSn => Plugin.Host == HostGame.Subnautica;
        private static Vector3 _shift;
        public const string RequestFile = "autotest.request";
        private static string _outDir;
        private static readonly StringBuilder Report = new StringBuilder();
        private static readonly List<string> Errors = new List<string>();
        private static int _errorCount, _exceptionCount, _octreeErrors;
        private static float _t0;
        private static volatile bool _pressAnyKey;
        private static Quaternion? _forceView;

        // Forces the rendering camera's orientation for test shots; SN's MainCameraControl modes make
        // driving rotationX/rotationY unreliable. Runs just before culling, so it wins over every update.
        private static void OnPreCull(Camera cam)
        {
            if (_forceView.HasValue && cam == Camera.main) cam.transform.rotation = _forceView.Value;
        }

        private sealed class Point { public string Name; public Vector3 Pos; }
        private static readonly List<Point> Points = new List<Point>();
        private static readonly List<string> Prefabs = new List<string>();
        private static bool _shots = true;
        private static float _settle = 90f;
        private static readonly List<string> Spawns = new List<string>(); // request spawn=TechTypeName: spawned in front of the player at spawn* points (SN only)
        private static float _time = -1f; // request time=0..1: DayNightCycle.SetDayNightTime + freeze at each point

        private static readonly (string name, float yaw, float pitch)[] Views =
        {
            ("n", 0, 0), ("e", 90, 0), ("s", 180, 0), ("w", 270, 0), ("down", 0, -35),
        };

        public static bool AnyKeyDownPrefix(ref bool __result)
        {
            if (!_pressAnyKey) return true;
            __result = true;
            return false;
        }

        public static bool TryBegin(Harmony harmony)
        {
            var req = Path.Combine(Plugin.PluginDir, RequestFile);
            if (!File.Exists(req) || Plugin.Host == HostGame.Unknown) return false;
            string mode = "Creative";
            try
            {
                foreach (var raw in File.ReadAllLines(req))
                {
                    var kv = raw.Split(new[] { '=' }, 2);
                    if (kv.Length != 2) continue;
                    string k = kv[0].Trim(), v = kv[1].Trim();
                    if (k == "mode") mode = v;
                    else if (k == "shots") _shots = v != "0";
                    else if (k == "settle") float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _settle);
                    else if (k == "time") float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _time);
                    else if (k == "prefab") Prefabs.Add(v);
                    else if (k == "spawn") Spawns.Add(v);
                    else if (k == "snowfox") { if (IsSn) RequestSnowfox(v == "1"); }
                    else if (k == "hoverpad") { if (IsSn) RequestHoverpad(v == "1"); }
                    else if (k == "shift")
                    {
                        var c = v.Split(',').Select(s => float.Parse(s.Trim(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                        _shift = new Vector3(c[0], c[1], c[2]);
                    }
                    else if (k == "point")
                    {
                        var nv = v.Split(new[] { ':' }, 2);
                        var c = nv[nv.Length - 1].Split(',').Select(s => float.Parse(s.Trim(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                        Points.Add(new Point { Name = nv.Length == 2 ? nv[0].Trim() : $"p{Points.Count}", Pos = new Vector3(c[0], c[1], c[2]) });
                    }
                }
                File.Delete(req);
            }
            catch (Exception e) { Plugin.Log.LogWarning("AutoTest request: " + e.Message); }

            _outDir = Path.Combine(Plugin.PluginDir, "autotest");
            try
            {
                if (Directory.Exists(_outDir)) Directory.Delete(_outDir, true);
                Directory.CreateDirectory(_outDir);
            }
            catch (Exception e) { Plugin.Log.LogWarning("AutoTest out dir: " + e.Message); }

            // SN: static property GameInput.AnyKeyDown; BZ: static method GameInput.AnyKeyDown().
            var gameInput = AccessTools.TypeByName("GameInput");
            var anyKey = AccessTools.PropertyGetter(gameInput, "AnyKeyDown") ?? AccessTools.Method(gameInput, "AnyKeyDown", Type.EmptyTypes);
            if (anyKey != null) harmony.Patch(anyKey, prefix: new HarmonyMethod(typeof(AutoTest), nameof(AnyKeyDownPrefix)));
            else Plugin.Log.LogWarning("AutoTest: GameInput.AnyKeyDown not found; the intro will wait for a real key press.");
            Application.logMessageReceived += OnLog;
            Camera.onPreCull += OnPreCull;
            _t0 = Time.realtimeSinceStartup;
            Line($"AutoTest start on {Plugin.Host}, mode={mode}, points={Points.Count}, shift={_shift:F0}, unity {Application.unityVersion}, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            if (IsSn) SnStartLine();
            Runner.Start(Run(mode));
            return true;
        }

        /// <summary>A host object of our own, so scene changes cannot stop the test coroutine.</summary>
        private sealed class Runner : MonoBehaviour
        {
            public static void Start(IEnumerator co)
            {
                var go = new GameObject("TaleOfTwoWaters.AutoTest");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                go.AddComponent<Runner>().StartCoroutine(co);
            }
        }

        private static void OnLog(string msg, string stack, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            if (type == LogType.Exception) _exceptionCount++; else _errorCount++;
            var first = (msg ?? "").Split('\n')[0];
            if (first.Contains("loading octrees")) _octreeErrors++;
            if (Errors.Count < 60 && !Errors.Any(e => e.EndsWith(first))) Errors.Add($"[{type}] {first}");
        }

        private static IEnumerator Run(string mode)
        {
            float deadline = Time.realtimeSinceStartup + Plugin.AutoTestTimeout.Value;
            bool ok = false;
            IEnumerator body = Body(mode);
            while (true)
            {
                object cur;
                try
                {
                    if (!body.MoveNext()) { ok = true; break; }
                    cur = body.Current;
                }
                catch (Exception e) { Line("FAILED with exception: " + e); break; }
                if (Time.realtimeSinceStartup > deadline) { Line("FAILED: timeout"); break; }
                yield return cur;
            }
            Finish(ok);
        }

        private static IEnumerator Body(string mode)
        {
            // 1. main menu
            var menuType = AccessTools.TypeByName("uGUI_MainMenu");
            while (AccessTools.Field(menuType, "main")?.GetValue(null) == null) yield return new WaitForSecondsRealtime(1f);
            yield return new WaitForSecondsRealtime(4f);
            var menu = (MonoBehaviour)AccessTools.Field(menuType, "main").GetValue(null);
            Line($"main menu ready, starting new game ({mode})");
            if (IsSn)
            {
                var gm = Enum.Parse(AccessTools.TypeByName("GameMode"), mode);
                var co = (IEnumerator)AccessTools.Method(menuType, "StartNewGame").Invoke(menu, new[] { gm });
                var host = AccessTools.TypeByName("UWE.CoroutineHost") ?? AccessTools.TypeByName("CoroutineHost");
                var hostStart = host == null ? null : AccessTools.Method(host, "StartCoroutine", new[] { typeof(IEnumerator) });
                if (hostStart != null) hostStart.Invoke(null, new object[] { co }); else menu.StartCoroutine(co);
            }
            else
            {
                // BZ: private void StartNewGameAsync(GameModePresetId, GameOptions = null) runs StartNewGame on CoroutineHost.
                var preset = Enum.Parse(AccessTools.TypeByName("GameModePresetId"), mode);
                AccessTools.Method(menuType, "StartNewGameAsync").Invoke(menu, new[] { preset, null });
            }

            // 2. load + intro
            var introType = AccessTools.TypeByName("uGUI_SceneIntro");
            var showing = AccessTools.Property(introType, "showing");
            var hintStart = AccessTools.Field(introType, "skipHintStartTime");
            var stop = AccessTools.Method(introType, "Stop", new[] { typeof(bool) });
            var wantsSkip = IsSn ? null : AccessTools.Property(introType, "wantsSkip")?.GetSetMethod(true);
            float loadStart = Time.realtimeSinceStartup;
            bool seen = false, pressed = false;
            while (true)
            {
                var intro = UnityEngine.Object.FindObjectOfType(introType);
                bool introShowing = intro != null && (bool)showing.GetValue(intro, null);
                if (introShowing && !seen)
                {
                    seen = true;
                    Line($"intro showing after {Time.realtimeSinceStartup - loadStart:F0}s");
                    // BZ: the intro manager polls wantsSkip during the cinematic; request the skip up front.
                    if (wantsSkip != null) { wantsSkip.Invoke(intro, new object[] { true }); Line("intro skip requested (wantsSkip)"); }
                }
                if (introShowing && !IsSn)
                {
                    bool waitingForKey = (float)hintStart.GetValue(intro) < 0f;
                    _pressAnyKey = waitingForKey;
                    if (waitingForKey && !pressed && WorldSettled()) { pressed = true; Line($"answering 'Press any button' after {Time.realtimeSinceStartup - loadStart:F0}s"); }
                }
                else if (introShowing)
                {
                    bool waitingForKey = (float)hintStart.GetValue(intro) < 0f;
                    _pressAnyKey = waitingForKey;
                    if (waitingForKey && !pressed && WorldSettled()) { pressed = true; Line($"answering 'Press any button' after {Time.realtimeSinceStartup - loadStart:F0}s"); }
                    if (!waitingForKey)
                    {
                        _pressAnyKey = false;
                        yield return new WaitForSecondsRealtime(1f);
                        stop.Invoke(intro, new object[] { true });
                        Line($"intro skipped after {Time.realtimeSinceStartup - loadStart:F0}s");
                        break;
                    }
                }
                else if (seen || (StaticMain("Player") != null && WorldSettled() && (IsSn || !WaitScreenBusy()) && Time.realtimeSinceStartup - loadStart > 30f))
                {
                    Line(seen ? $"intro finished after {Time.realtimeSinceStartup - loadStart:F0}s" : "intro not showing; continuing");
                    break;
                }
                yield return new WaitForSecondsRealtime(0.25f);
            }
            _pressAnyKey = false;
            yield return new WaitForSecondsRealtime(6f);

            var player = StaticMain("Player");
            var cam = StaticMain("MainCameraControl");
            Line($"player at {player.transform.position:F1}");
            WorldProbe.Probe();
            if (_shots) yield return Capture("start");

            // 2b. prefab loads (classIds), SN only (compiled against SN's PrefabDatabase).
            if (IsSn && Prefabs.Count > 0) yield return LoadPrefabs();

            // 3. points (requested in SN-world coordinates; local = world + shift)
            foreach (var p in Points)
            {
                var pos = p.Pos + _shift;
                Line(_shift == Vector3.zero ? $"--- point {p.Name} {p.Pos:F0}" : $"--- point {p.Name} world {p.Pos:F0} local {pos:F0}");
                SetPos(player, pos);
                ApplyTime();
                float t = Time.realtimeSinceStartup;
                yield return new WaitForSecondsRealtime(2f);
                while (!WorldSettled() && Time.realtimeSinceStartup - t < _settle)
                {
                    SetPos(player, pos);
                    yield return new WaitForSecondsRealtime(1f);
                }
                yield return new WaitForSecondsRealtime(4f);
                SetPos(player, pos);
                Line($"settled={WorldSettled()} after {Time.realtimeSinceStartup - t:F0}s, player {player.transform.position:F1}");
                Ground(pos);
                Column(pos);
                Biome(pos);
                Water(pos);
                ApplyTime();
                Lighting();
                if (_shots)
                {
                    // Hide the first-person body so downward views show the seabed.
                    var hidden = player.GetComponentsInChildren<Renderer>().Where(r => r.enabled).ToList();
                    foreach (var r in hidden) r.enabled = false;
                    foreach (var v in Views)
                    {
                        SetPos(player, pos);
                        _forceView = Quaternion.Euler(-v.pitch, v.yaw, 0f);
                        yield return new WaitForSecondsRealtime(1.5f);
                        yield return Capture($"{p.Name}_{v.name}");
                    }
                    foreach (var r in hidden) if (r) r.enabled = true;
                }
                _forceView = null;
                Census(p.Name, pos);
                if (IsSn && Spawns.Count > 0 && p.Name.StartsWith("spawn", StringComparison.OrdinalIgnoreCase))
                    foreach (var sp in Spawns) yield return SpawnTest(player, sp);
                if (p.Name.StartsWith("land", StringComparison.OrdinalIgnoreCase))
                    yield return LandCheck(player, p.Name, pos);
                if (IsSn && SnowfoxShouldRun(p.Name)) yield return SnowfoxRun(); // request snowfox=1
                if (IsSn && HoverpadShouldRun(p.Name)) yield return HoverpadRun(); // request hoverpad=1
            }
        }

        /// <summary>Release the player and see whether it lands and stands (land movement check). Reflection only,
        /// so it runs in both games (Player.motorMode, Player.IsUnderwater(), Player.groundMotor.IsGrounded()).</summary>
        private static IEnumerator LandCheck(Component player, string name, Vector3 pos)
        {
            SetPos(player, pos);
            var pt = player.GetType();
            var motor = AccessTools.Field(pt, "motorMode");
            var under = AccessTools.Method(pt, "IsUnderwater", Type.EmptyTypes);
            var ground = AccessTools.Field(pt, "groundMotor");
            for (int i = 0; i < 4; i++)
            {
                yield return new WaitForSecondsRealtime(i == 3 ? 10f : 2f);
                string m = "?", u = "?", g = "?";
                try
                {
                    m = motor?.GetValue(player)?.ToString() ?? "?";
                    u = under?.Invoke(player, null)?.ToString() ?? "?";
                    var gm = ground?.GetValue(player) as Component;
                    var isG = gm == null ? null : AccessTools.Method(gm.GetType(), "IsGrounded", Type.EmptyTypes);
                    g = gm == null ? "False" : isG?.Invoke(gm, null)?.ToString() ?? "?";
                }
                catch (Exception e) { m = "<" + e.Message + ">"; }
                Line($"land[{name}] t+{2 * (i + 1)}s pos {player.transform.position:F1} motor {m} underwater {u} grounded {g}");
                if (i == 3 && IsSn) Line($"land[{name}] {SnTemperatureStatus()}");
            }
        }

        /// <summary>SN-only prefab loads (classIds): PrefabDatabase.GetPrefabAsync -> Addressables, as the world streamer does.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static IEnumerator LoadPrefabs()
        {
            int loaded = 0;
            foreach (var cid in Prefabs)
            {
                UWE.PrefabDatabase.TryGetPrefabFilename(cid, out var file);
                var req = UWE.PrefabDatabase.GetPrefabAsync(cid);
                float t0 = Time.realtimeSinceStartup;
                while (req.MoveNext() && Time.realtimeSinceStartup - t0 < 60f) yield return req.Current;
                if (req.TryGetPrefab(out var go) && go != null)
                {
                    loaded++;
                    var comps = go.GetComponentsInChildren<Component>(true);
                    int missing = comps.Count(c => c == null);
                    Line($"prefab OK {cid} {file}: '{go.name}', {go.GetComponentsInChildren<Renderer>(true).Length} renderers, {comps.Length} components ({missing} missing scripts)");
                }
                else Line($"prefab FAILED {cid} {file ?? "(no filename)"}");
            }
            Line($"prefabs loaded {loaded}/{Prefabs.Count}");
        }

        // SN-only members live in their own methods, so the JIT never touches SN-only types when the host is BZ.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void RequestSnowfox(bool on) => SnowfoxParts.SnowfoxTest.Requested = on;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static bool SnowfoxShouldRun(string point) => SnowfoxParts.SnowfoxTest.ShouldRun(point);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static IEnumerator SnowfoxRun() => SnowfoxParts.SnowfoxTest.Run(Line);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void RequestHoverpad(bool on) => SnowfoxParts.HoverpadTest.Requested = on;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static bool HoverpadShouldRun(string point) => SnowfoxParts.HoverpadTest.ShouldRun(point);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static IEnumerator HoverpadRun() => SnowfoxParts.HoverpadTest.Run(Line);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string SnTemperatureStatus() => BzTemperature.Status + " | " + BzWeather.Status;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void SnStartLine() =>
            Line($"expanded world: {OctreeRedirect.MirrorActive} ({OctreeRedirect.MirrorFileCount} files); mode {OctreeRedirect.ActiveMode}");

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void SnStatusLines()
        {
            Line($"redirects {OctreeRedirect.RedirectCount}; octree load errors {_octreeErrors}; region palette swaps {RegionPalette.Swaps}");
            Line(BzPalette.Status);
            Line(BzWater.Status);
            Line(BzAddressables.Status);
            Line(BzScenes.Status);
            Line(FarVisibility.Status);
            Line(SafetyPatches.Status);
            Line(StartLocation.Status);
            Line(BzLoot.Status);
            Line(BzTemperature.Status);
            Line(Snowfox.Status);
            Line(BzWeather.Status);
            Line(BzLighting.Status);
            Line(BzGrading.Status);
            Line(BzMusic.Status);
            Line(BzIndoors.Status);
            Line(BzLadders.Status);
            Line(BzAudio.Status);
        }

        private static IEnumerator Capture(string name)
        {
            var file = Path.Combine(_outDir, name + ".png");
            ScreenCapture.CaptureScreenshot(file);
            yield return new WaitForEndOfFrame();
            yield return new WaitForSecondsRealtime(0.5f);
        }

        /// <summary>Terrain collision: raycast straight down from above the point.</summary>
        private static void Ground(Vector3 pos)
        {
            var from = new Vector3(pos.x, Math.Max(pos.y + 50f, 50f), pos.z);
            var hits = Physics.RaycastAll(from, Vector3.down, 3500f, ~0, QueryTriggerInteraction.Ignore)
                .Where(h => h.collider.GetComponentInParent(AccessTools.TypeByName("Player")) == null)
                .OrderBy(h => h.distance).Take(3).ToArray();
            if (hits.Length == 0) { Line("ground: NO HIT below (no collision)"); return; }
            Line("ground: " + string.Join("; ", hits.Select(h => $"y={h.point.y:F1} {h.collider.name} [{h.collider.transform.root.name}]")));
        }

        /// <summary>Raw terrain block types below the point, read from the loaded octrees
        /// (LargeWorldStreamer.GetBlockType(Vector3)). Shows whether terrain data is loaded there.</summary>
        private static void Column(Vector3 pos)
        {
            try
            {
                var t = AccessTools.TypeByName("LargeWorldStreamer");
                var main = AccessTools.Field(t, "main").GetValue(null);
                var m = AccessTools.Method(t, "GetBlockType", new[] { typeof(Vector3) });
                var sb = new StringBuilder();
                int solid = 0; float first = float.NaN; byte prev = 255;
                for (float y = 60f; y >= -1400f; y -= 4f)
                {
                    var b = (byte)m.Invoke(main, new object[] { new Vector3(pos.x, y, pos.z) });
                    if (b != 0) { solid++; if (float.IsNaN(first)) first = y; }
                    if (b != prev) { if (sb.Length < 300) sb.Append($" {y:F0}:{b}"); prev = b; }
                }
                Line($"column: first solid y={first:F0}, {solid} solid samples; type changes:{sb}");
            }
            catch (Exception e) { Line("column: " + e.Message); }
        }

        /// <summary>Water settings the renderer uses at the point (WaterBiomeManager.GetSettings / GetBiome).</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static IEnumerator SpawnTest(Component player, string name)
        {
            if (!TechTypeExtensions.FromString(name, out TechType tt, true)) { Line($"spawn[{name}]: unknown TechType"); yield break; }
            var task = CraftData.GetPrefabForTechTypeAsync(tt, false);
            yield return task;
            var prefab = task.GetResult();
            if (prefab == null) { Line($"spawn[{name}]: no prefab for {tt}"); yield break; }
            var cam = MainCamera.camera != null ? MainCamera.camera.transform : player.transform;
            var at = player.transform.position + cam.forward * 10f + Vector3.up * 2f;
            GameObject go = null;
            try { go = UnityEngine.Object.Instantiate(prefab, at, Quaternion.LookRotation(Vector3.ProjectOnPlane(cam.forward, Vector3.up))); go.SetActive(true); }
            catch (Exception e) { Line($"spawn[{name}]: instantiate failed: {e.Message}"); yield break; }
            for (int i = 1; i <= 3; i++)
            {
                yield return new WaitForSecondsRealtime(2f);
                if (go == null) { Line($"spawn[{name}] t+{i * 2}s: destroyed"); yield break; }
                var rb = go.GetComponent<Rigidbody>();
                Line($"spawn[{name}] t+{i * 2}s: {go.name} pos {go.transform.position:F1} active {go.activeInHierarchy} " +
                     $"renderers {go.GetComponentsInChildren<Renderer>().Count(r => r.enabled)} colliders {go.GetComponentsInChildren<Collider>().Length} " +
                     $"rb {(rb != null ? $"v {rb.velocity.magnitude:F2} kinematic {rb.isKinematic}" : "-")}");
            }
            yield return Capture($"spawn_{name}");
            try { UnityEngine.Object.Destroy(go); } catch { }
        }

        private static void ApplyTime()
        {
            if (_time < 0f) return;
            try
            {
                var d = DayNightCycle.main;
                if (d == null) return;
                d.SetDayNightTime(_time);
                d.debugFreeze = true;
            }
            catch (Exception e) { Line("time: " + e.Message); }
        }

        private static void Lighting()
        {
            try
            {
                var d = DayNightCycle.main;
                string day = d != null ? $"day {d.GetDayScalar():F3} light {d.GetLocalLightScalar():F2}" : "no DayNightCycle";
                var sun = RenderSettings.sun;
                Line($"lighting: {day}; ambient {RenderSettings.ambientMode} sky {RenderSettings.ambientSkyColor} equator {RenderSettings.ambientEquatorColor} " +
                     $"ground {RenderSettings.ambientGroundColor} intensity {RenderSettings.ambientIntensity:F2}; sun {(sun != null ? $"{sun.name} I {sun.intensity:F2} col {sun.color}" : "-")}; " +
                     $"fog {RenderSettings.fog} {RenderSettings.fogColor} {RenderSettings.fogDensity:F4}; reflection {RenderSettings.reflectionIntensity:F2}");
            }
            catch (Exception e) { Line("lighting: " + e.Message); }
        }

        private static void Water(Vector3 pos)
        {
            try
            {
                var w = WaterBiomeManager.main;
                if (w == null) { Line("water: no WaterBiomeManager"); return; }
                bool ok = w.GetSettings(pos, true, out var s);
                Line($"water: biome '{w.GetBiome(pos)}' found={ok} absorption={s.absorption} scattering={s.scattering:F2} " +
                     $"murkiness={s.murkiness:F2} temperature={s.temperature:F1} (list {w.biomeSettings.Count})");
            }
            catch (Exception e) { Line("water: " + e.Message); }
        }

        private static void Census(string label, Vector3 center)
        {
            var counts = new Dictionary<string, int>();
            var detail = new List<string>();
            int terrain = 0;
            foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                if ((r.bounds.center - center).sqrMagnitude > 250f * 250f) continue;
                var root = r.transform.root.name;
                if (root == "AtmosphereDirector" && detail.Count < 16)
                    detail.Add($"{r.name}({r.GetType().Name}, mat {(r.sharedMaterial != null ? r.sharedMaterial.shader.name : "-")})");
                if (root.IndexOf("Chunk", StringComparison.OrdinalIgnoreCase) >= 0 || r.GetType().Name == "MeshRenderer" && r.name.StartsWith("Chunk")) terrain++;
                counts[root] = counts.TryGetValue(root, out var n) ? n + 1 : 1;
            }
            Line($"census[{label}] renderers within 250 m: {counts.Values.Sum()} in {counts.Count} roots: " +
                 string.Join(", ", counts.OrderByDescending(k => k.Value).Take(12).Select(k => $"{k.Key} x{k.Value}")));
            if (detail.Count > 0) Line($"census[{label}] AtmosphereDirector renderers: " + string.Join(", ", detail));
            Living(label, center, 150f, "Creature");
        }

        private static void Living(string label, Vector3 center, float radius, string typeName)
        {
            var t = AccessTools.TypeByName(typeName);
            if (t == null) return;
            var counts = new Dictionary<string, int>();
            foreach (var o in UnityEngine.Object.FindObjectsOfType(t))
            {
                var c = o as Component;
                if (c == null || (c.transform.position - center).sqrMagnitude > radius * radius) continue;
                var n = c.gameObject.name.Replace("(Clone)", "").Trim();
                counts[n] = counts.TryGetValue(n, out var k) ? k + 1 : 1;
            }
            Line($"{typeName}[{label}] within {radius:F0} m: {counts.Values.Sum()} " +
                 $"({string.Join(", ", counts.OrderByDescending(kv => kv.Value).Take(20).Select(kv => $"{kv.Key} x{kv.Value}"))})");
        }

        private static void Biome(Vector3 pos)
        {
            string b;
            try
            {
                var lw = AccessTools.TypeByName("LargeWorld");
                var main = AccessTools.Field(lw, "main")?.GetValue(null);
                var m = AccessTools.Method(lw, "GetBiome", new[] { typeof(Vector3) });
                b = m == null || main == null ? "<n/a>" : m.Invoke(main, new object[] { pos }) as string;
            }
            catch (Exception e) { b = "<" + e.Message + ">"; }
            Line($"biome: '{b ?? "<null>"}'");
        }

        private static void Finish(bool ok)
        {
            if (IsSn) { try { SnStatusLines(); } catch (Exception e) { Line("statuses: " + e.Message); } }
            else Line($"reference capture on {Plugin.Host}: no redirects, no SN statuses; octree load errors {_octreeErrors}");
            Line($"unity errors {_errorCount}, exceptions {_exceptionCount}; distinct (max 60):");
            foreach (var e in Errors) Line("    " + e);
            Line(ok ? "RESULT: completed" : "RESULT: incomplete");
            _pressAnyKey = false;
            Application.logMessageReceived -= OnLog;
            try { File.WriteAllText(Path.Combine(_outDir, "report.txt"), Report.ToString()); } catch { }
            Plugin.Log.LogInfo("AutoTest finished, quitting.");
            if (Plugin.AutoTestQuit.Value) Application.Quit();
        }

        // ---------- helpers ----------

        private static void Line(string s)
        {
            var l = $"[{Time.realtimeSinceStartup - _t0,6:F1}s] {s}";
            Report.AppendLine(l);
            Plugin.Log.LogInfo("AutoTest " + l);
        }

        private static bool WorldSettled()
        {
            var t = AccessTools.TypeByName("LargeWorldStreamer");
            var main = t == null ? null : AccessTools.Field(t, "main")?.GetValue(null);
            var m = main == null ? null : AccessTools.Method(t, "IsWorldSettled");
            try { return m != null && (bool)m.Invoke(main, null); } catch { return false; }
        }

        /// <summary>WaitScreen.IsWaiting (static property, same in SN and BZ): a loading screen is still up.</summary>
        private static bool WaitScreenBusy()
        {
            try { return AccessTools.Property(AccessTools.TypeByName("WaitScreen"), "IsWaiting")?.GetValue(null, null) is bool b && b; }
            catch { return false; }
        }

        private static Component StaticMain(string type)
        {
            var t = AccessTools.TypeByName(type);
            return t == null ? null : AccessTools.Field(t, "main")?.GetValue(null) as Component;
        }

        private static void SetPos(Component player, Vector3 pos)
        {
            var m = AccessTools.Method(player.GetType(), "SetPosition", new[] { typeof(Vector3) });
            if (m != null) m.Invoke(player, new object[] { pos }); else player.transform.position = pos;
            var rb = player.GetComponent<Rigidbody>();
            if (rb) rb.velocity = Vector3.zero;
        }

        private static void SetView(Component cam, float yaw, float pitch)
        {
            if (cam == null) return;
            AccessTools.Field(cam.GetType(), "rotationX")?.SetValue(cam, yaw);
            AccessTools.Field(cam.GetType(), "rotationY")?.SetValue(cam, pitch);
        }
    }
}
