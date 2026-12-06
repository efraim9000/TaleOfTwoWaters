using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using BepInEx.Configuration;
using FMOD;
using FMOD.Studio;
using FMODUnity;
using HarmonyLib;
using TaleOfTwoWaters.BzAudioParts;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's own sounds for Below Zero content in Subnautica.
    ///
    /// SN resolves every FMODAsset by PATH (FMODUWE.PathToGUID → Studio.System.lookupID, i.e. SN's strings bank;
    /// the asset's id field is never read), then by GUID (getEventByID). So BZ prefabs fail on BZ-only paths.
    ///
    /// 1. Once FMOD is up, BZ's banks are loaded from the BZ install into SN's Studio system (loadBankCustom:
    ///    patched metadata in memory, sample data streamed from BZ's file on demand, nothing written to disk).
    ///    Every same-named bank has the same bank GUID in both games, and ~1,100 BZ events (plus their timelines,
    ///    instruments, curves...) reuse SN GUIDs with different content, which crashes FMOD. So each BZ object
    ///    id SN also defines is rewritten to a derived GUID; BZ-only buses go to SN's nearest ancestor bus,
    ///    BZ-only return buses to SN's closest return bus, VCAs to SN's same-path VCA. Skipped: Master Bank (its
    ///    mixer and snapshots are BZ's), Master Bank.strings (read, not kept), Seatruck (SeatruckPort loads it).
    /// 2. BZ's strings bank is loaded briefly (bank GUID rewritten) to read its path → GUID table, then unloaded.
    /// 3. Postfix on FMODUWE.PathToGUID and finalizer on RuntimeManager.PathToGUID: only when SN fails to resolve
    ///    a path, the BZ table is used (SN-first: a path both games know is always SN's event).
    ///
    /// Offline check (tools/fmod_banks.py merge, SN's fmodstudio.dll, no sound): all 21 banks load, 1,582 of
    /// 1,633 BZ-only events start (the 51 others are Seatruck's), +13 MB FMOD memory for the metadata.
    /// </summary>
    public static class BzAudio
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<string> SkipBanks;

        private static readonly string[] AlwaysSkip = { "Master Bank.bank", "Master Bank.strings.bank", "Seatruck.bank" };

        private static GameInstalls _installs;
        private static volatile bool _ready;
        private static Dictionary<string, Guid> _bzPaths = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<Guid> _verified = new HashSet<Guid>();
        private static readonly HashSet<Guid> _missing = new HashSet<Guid>();
        private static readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
        private static readonly HashSet<string> _resolvedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly object _lock = new object();

        private static string _phase = "not started";
        private static Guid _seatruckBankId = Guid.Empty;
        private static readonly List<string> _loaded = new List<string>();
        private static readonly List<string> _skipped = new List<string>();
        private static readonly List<string> _failed = new List<string>();
        private static int _events, _clashIds, _busRewrites, _patched;
        private static long _metadataBytes;
        private static int _memBeforeKb = -1, _memAfterKb = -1;
        private static float _loadSeconds;
        private static int _resolvedUwe, _resolvedRm, _notLoaded, _unknownBzPaths, _hookErrors;
        private static int _logged;
        private const int MaxLogLines = 300;

        public static string Status
        {
            get
            {
                if (Enabled == null || !Enabled.Value) return "BzAudio: off";
                int memKb = -1;
                try { if (RuntimeManager.IsInitialized && FMOD.Memory.GetStats(out int cur, out _, false) == RESULT.OK) memKb = cur / 1024; }
                catch { }
                string seatruck = "";
                try
                {
                    if (_seatruckBankId != Guid.Empty)
                        seatruck = RuntimeManager.StudioSystem.getBankByID(_seatruckBankId, out _) == RESULT.OK ? "; Seatruck.bank loaded by SeatruckPort/another mod" : "; Seatruck.bank not loaded (SeatruckPort's job)";
                }
                catch { }
                return $"BzAudio: {_phase}; banks loaded {_loaded.Count} ({_events} events), skipped {_skipped.Count} [{string.Join(", ", _skipped.ToArray())}], " +
                       $"failed {_failed.Count}{(_failed.Count > 0 ? " [" + string.Join(", ", _failed.ToArray()) + "]" : "")}; " +
                       $"BZ paths {_bzPaths.Count}; ids rewritten {_clashIds} clashing + {_busRewrites} bus/vca ({_patched} GUIDs patched), metadata {_metadataBytes / 1024} KB, " +
                       $"load {_loadSeconds:F1}s; FMOD memory {Kb(_memBeforeKb)} before, {Kb(_memAfterKb)} after load, {Kb(memKb)} now; " +
                       $"resolved at runtime {_resolvedUwe + _resolvedRm} (FMODUWE {_resolvedUwe}, RuntimeManager {_resolvedRm}; {_resolvedPaths.Count} distinct paths), " +
                       $"BZ event not loaded {_notLoaded}, unknown event:/bz paths {_unknownBzPaths}, hook errors {_hookErrors}, " +
                       $"file callback failures open {BankFileSystem.OpenFailures} read {BankFileSystem.ReadFailures}{seatruck}";
            }
        }

        private static string Kb(int kb) => kb < 0 ? "?" : (kb / 1024) + " MB";

        /// <summary>Plugin.Awake: binds [Systems] BzAudio, applies the two lookup hooks, starts the bank loader.</summary>
        internal static void Apply(Harmony harmony, ConfigFile cfg, GameInstalls installs)
        {
            Enabled = cfg.Bind("Systems", "BzAudio", true,
                "Below Zero's sounds for Below Zero content: loads BZ's FMOD banks from the BZ install into Subnautica's FMOD " +
                "(in memory, GUIDs that clash with Subnautica rewritten) and resolves BZ event paths Subnautica doesn't know. " +
                "Subnautica's own events always win.");
            SkipBanks = cfg.Bind("BzAudio", "SkipBanks", "",
                "Comma-separated BZ bank file names not to load (e.g. music.bank). Master Bank, Master Bank.strings and Seatruck are never loaded.");
            if (!Enabled.Value) { Plugin.Log.LogInfo("BzAudio: off ([Systems] BzAudio)"); return; }
            if (installs == null || !installs.BelowZeroFound) { _phase = "disabled, Below Zero not found"; Plugin.Log.LogWarning("BzAudio: " + _phase); return; }
            _installs = installs;

            try
            {
                var uwe = AccessTools.Method(typeof(FMODUWE), "PathToGUID", new[] { typeof(string), typeof(Guid).MakeByRefType() });
                if (uwe == null) Plugin.Log.LogWarning("BzAudio: FMODUWE.PathToGUID(string, out Guid) not found; FMODUWE paths won't fall back to BZ");
                else harmony.Patch(uwe, postfix: new HarmonyMethod(typeof(BzAudio), nameof(UwePathToGuidPostfix)));
                var rm = AccessTools.Method(typeof(RuntimeManager), nameof(RuntimeManager.PathToGUID), new[] { typeof(string) });
                if (rm == null) Plugin.Log.LogWarning("BzAudio: RuntimeManager.PathToGUID(string) not found");
                else harmony.Patch(rm, finalizer: new HarmonyMethod(typeof(BzAudio), nameof(RuntimeManagerPathToGuidFinalizer)));
            }
            catch (Exception e) { Plugin.Log.LogError("BzAudio: patching failed: " + e); }

            var go = new GameObject("TaleOfTwoWaters.BzAudio");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Runner>();
            _phase = "waiting for FMOD";
        }

        // ---------------------------------------------------------------- lookup hooks (main thread, never throw)

        /// <summary>Postfix on FMODUWE.PathToGUID(string path, out Guid guid): RESULT. Only acts when SN failed.</summary>
        private static void UwePathToGuidPostfix(string path, ref Guid guid, ref RESULT __result)
        {
            try
            {
                if (__result == RESULT.OK || !_ready) return;
                if (TryResolve(path, out var bz))
                {
                    guid = bz;
                    __result = RESULT.OK;
                    Interlocked.Increment(ref _resolvedUwe);
                }
            }
            catch { Interlocked.Increment(ref _hookErrors); }
        }

        /// <summary>Finalizer on RuntimeManager.PathToGUID(string): Guid, which throws EventNotFoundException.</summary>
        private static Exception RuntimeManagerPathToGuidFinalizer(Exception __exception, string path, ref Guid __result)
        {
            try
            {
                if (!_ready) return __exception;
                bool failed = __exception is EventNotFoundException || (__exception == null && __result == Guid.Empty);
                if (!failed) return __exception;
                if (TryResolve(path, out var bz))
                {
                    __result = bz;
                    Interlocked.Increment(ref _resolvedRm);
                    return null;
                }
            }
            catch { Interlocked.Increment(ref _hookErrors); }
            return __exception;
        }

        private static bool TryResolve(string path, out Guid guid)
        {
            guid = Guid.Empty;
            if (string.IsNullOrEmpty(path) || path[0] == '{') return false;
            if (!_bzPaths.TryGetValue(path, out guid))
            {
                if (path.StartsWith("event:/bz/", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref _unknownBzPaths);
                return false;
            }
            bool first = false;
            lock (_lock)
            {
                if (_missing.Contains(guid)) { _notLoaded++; return false; }
                if (!_verified.Contains(guid))
                {
                    if (RuntimeManager.StudioSystem.getEventByID(guid, out _) != RESULT.OK)
                    {
                        _missing.Add(guid);
                        _notLoaded++;
                        Enqueue($"BzAudio: {path} {guid:B} is BZ's but its bank isn't loaded");
                        return false;
                    }
                    _verified.Add(guid);
                }
                first = _resolvedPaths.Add(path);
            }
            if (first) Enqueue($"BzAudio: resolved {path} -> BZ {guid:B}");
            return true;
        }

        private static void Enqueue(string line)
        {
            if (_logged < MaxLogLines) _logQueue.Enqueue(line);
        }

        // ---------------------------------------------------------------- bank loading

        private sealed class Runner : MonoBehaviour
        {
            private IEnumerator Start()
            {
                while (!RuntimeManager.IsInitialized) yield return null;
                // SN loads all of its banks inside RuntimeManager's initialisation; give it a frame, then check.
                yield return null;
                for (int i = 0; i < 600 && RuntimeManager.StudioSystem.getBank("bank:/Master Bank", out _) != RESULT.OK; i++) yield return null;
                yield return LoadAll();
            }

            private void Update()
            {
                while (_logged < MaxLogLines && _logQueue.TryDequeue(out var line)) { _logged++; Plugin.Log.LogInfo(line); }
            }
        }

        private static IEnumerator LoadAll()
        {
            float t0 = Time.realtimeSinceStartup;
            _phase = "loading";
            var studio = RuntimeManager.StudioSystem;
            try { if (FMOD.Memory.GetStats(out int cur, out _, true) == RESULT.OK) _memBeforeKb = cur / 1024; } catch { }

            Dictionary<string, Guid> strings = null;
            BankMerger plan = null;
            Bank stringsBank = default;
            int stringsSource = 0;
            string snSa = _installs.HostStreamingAssets ?? Application.streamingAssetsPath;
            try
            {
                strings = BankMerger.ReadStrings(studio, Path.Combine(_installs.BzStreamingAssets, "Master Bank.strings.bank"), out stringsBank, out stringsSource);
                Plugin.Log.LogInfo($"BzAudio: read {strings.Count} paths from BZ's Master Bank.strings");
            }
            catch (Exception e)
            {
                _phase = "FAILED reading BZ strings: " + e.Message;
                Plugin.Log.LogError("BzAudio: " + e);
                yield break;
            }
            // The unload happens at RuntimeManager's next studio update; until then SN's lookups also see BZ paths.
            int frames = 0;
            while (!BankMerger.StringsGone(studio, stringsBank, strings, snSa) && frames++ < 600) yield return null;
            BankFileSystem.Forget(stringsSource);
            if (frames >= 600)
            {
                _phase = "FAILED: BZ's strings bank did not unload";
                Plugin.Log.LogError("BzAudio: " + _phase);
                yield break;
            }
            try
            {
                plan = new BankMerger(studio, strings, snSa, _installs.BzStreamingAssets);
                Plugin.Log.LogInfo($"BzAudio: {plan.SnObjects.Count} SN object ids, {plan.Named.Count} BZ bus/vca ids routed to SN: " + string.Join("; ", plan.Notes.ToArray()));
            }
            catch (Exception e)
            {
                _phase = "FAILED preparing: " + e.Message;
                Plugin.Log.LogError("BzAudio: " + e);
                yield break;
            }
            yield return null;

            var skip = new HashSet<string>(AlwaysSkip, StringComparer.OrdinalIgnoreCase);
            foreach (var s in (SkipBanks.Value ?? "").Split(',')) if (s.Trim().Length > 0) skip.Add(s.Trim());
            string[] files;
            try { files = Directory.GetFiles(_installs.BzStreamingAssets, "*.bank").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray(); }
            catch (Exception e) { _phase = "FAILED listing BZ banks: " + e.Message; yield break; }

            foreach (var file in files)
            {
                string name = Path.GetFileName(file);
                if (skip.Contains(name)) { _skipped.Add(name.Replace(".bank", "")); continue; }
                try
                {
                    var res = plan.Load(file);
                    if (res.AlreadyLoaded) _skipped.Add(name.Replace(".bank", "") + " (loaded by another mod, left alone)");
                    else if (res.Result != RESULT.OK) { _failed.Add($"{name}: {res.Result}"); Plugin.Log.LogWarning($"BzAudio: {name} not loaded: {res.Result}"); }
                    else
                    {
                        _loaded.Add(name);
                        _events += res.Events;
                        _clashIds += res.Clashing;
                        _patched += res.Patched;
                        _busRewrites = plan.Named.Count;
                        Plugin.Log.LogInfo($"BzAudio: loaded {name} ({res.Events} events, metadata {res.MetadataBytes / 1024} KB, {res.Clashing} clashing ids rewritten, {res.Patched} GUIDs patched)");
                    }
                }
                catch (Exception e) { _failed.Add(name + ": " + e.Message); Plugin.Log.LogError($"BzAudio: {name}: {e}"); }
                yield return null; // spread the work: each bank is a blocking metadata load
            }

            // Path table: only paths of events/snapshots; SN-first is applied at lookup time.
            var table = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in strings)
                if ((kv.Key.StartsWith("event:/", StringComparison.Ordinal) || kv.Key.StartsWith("snapshot:/", StringComparison.Ordinal)) && !table.ContainsKey(kv.Key))
                    table[kv.Key] = kv.Value;
            _bzPaths = table;
            strings.TryGetValue("bank:/Seatruck", out _seatruckBankId);
            _ready = true;
            _loadSeconds = Time.realtimeSinceStartup - t0;
            _metadataBytes = BankFileSystem.HeadBytes();
            try { if (FMOD.Memory.GetStats(out int cur, out _, true) == RESULT.OK) _memAfterKb = cur / 1024; } catch { }
            _phase = "ready";
            Plugin.Log.LogInfo(Status);
        }
    }
}
