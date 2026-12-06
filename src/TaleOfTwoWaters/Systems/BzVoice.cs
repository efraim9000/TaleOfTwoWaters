using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Configuration;
using FMOD;
using FMOD.Studio;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Story;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's voice logs in Subnautica, the way BZ presents them. BzPda adds BZ's log/databank entries (sounds
    /// as FMODAssets with id = path) and BzAudio resolves the BZ event paths; this module adds what BZ does on top:
    ///
    /// 1. Sound-driven subtitles. BZ (decomp/bz Subtitles, SoundQueue.PlayImpl, BZ FMODUnity.dll FMODSoundCallback)
    ///    subscribes to the voice event's SOUND_PLAYED callback and, for every FMOD sound that starts, shows the
    ///    SubtitlesData line for that sound name (Language.GetLineText(subtitle, line)) with the speaker's name
    ///    ("ActorFormat") for as long as the sound plays; lines are removed when the event is stopped. SN's
    ///    SoundQueue.Play(sound, subtitles) instead calls Subtitles.Add(key): the whole text at once, timed by
    ///    character count, no speaker names; SN's databank (uGUI_EncyclopediaTab.ToggleAudio → PlayImmediately)
    ///    shows none. Hooks: prefix/postfix on private SoundQueue.Play(string, string) and a postfix on
    ///    FMODUWE.GetEvent(string) set the callback before SN starts the instance (BZ voice paths only, i.e. sounds of
    ///    entries BzPda added); prefix on SoundQueue.Stop() and on the SoundQueue.position setter remove the
    ///    event's pending lines (BZ: Subtitles.OnStopEvent). If the event can't be created, SN's own
    ///    Subtitles.Add(key) runs as before. Data: data/bz_voice/bz_subtitles.json (tools/extract_bz_subtitles.py).
    /// 2. Journal voice logs. BZ's StoryGoal.Trigger: an Encyclopedia goal whose entry is a Journal also schedules
    ///    the PDA goal "Log_" + key (Robin's spoken journal) unless it is complete. SN's Trigger only schedules the
    ///    goal itself. Postfix on StoryGoal.Trigger(), for BZ encyclopedia keys only.
    ///
    /// Test hook (no game files needed): drop bzvoice.request in the plugin folder (lines log=KEY, ency=KEY,
    /// journal=KEY, resolve=all) or use the console command "bzvoice log|ency|journal|resolve|status [key]".
    /// Results: bzvoice_result.txt (FMOD playback state, length, subtitle lines shown).
    /// FMOD callbacks run on FMOD's Studio thread: no Unity API, no logging, never throw; they only enqueue.
    /// </summary>
    internal static class BzVoice
    {
        private struct SubLine
        {
            internal string Subtitle;
            internal int Line;
            internal int Actor;
        }

        private struct Fired
        {
            internal IntPtr Instance;
            internal bool Stopped; // false: SOUND_PLAYED
            internal string Name;
            internal uint LengthMs;
        }

        private sealed class Track
        {
            internal int Id;
            internal string Key;
            internal string Sound;
            internal int Lines;
        }

        private const string Section = "BzVoice";
        private const int ActorNone = 0, ActorVoice = 6, ActorAlAn = 7; // BZ Actor enum (Assembly-CSharp-firstpass)

        private static bool _drivenSubtitles, _databankSubtitles, _journalLogs;
        private static readonly Dictionary<string, List<SubLine>> BySound = new Dictionary<string, List<SubLine>>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> DrivenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static string[] _actors = new string[0];
        private static string _alanNameGoal = "Call_AlAn_Meet";

        // Main thread state.
        private static string _pendingSound, _pendingKey, _pendingOriginal;
        private static bool _attached;
        private static readonly Dictionary<IntPtr, Track> Tracks = new Dictionary<IntPtr, Track>();
        private static int _nextId = 0x54320000;
        private static AccessTools.FieldRef<SoundQueue, EventInstance> _eventInstance;
        private static int _linesShown, _eventsTracked, _journalsScheduled, _fallbacks, _unknownSounds, _hookErrors;
        private static string _lastLine = "";

        // FMOD thread → main thread.
        private static readonly ConcurrentQueue<Fired> Queue = new ConcurrentQueue<Fired>();
        private static readonly EVENT_CALLBACK Callback = OnEventCallback; // kept alive: FMOD holds the pointer
        private static readonly object NameLock = new object();
        private const int NameBytes = 512;
        private static IntPtr _nameBuffer = IntPtr.Zero;
        private static int _callbackErrors;

        public static string Status { get; private set; } = "BzVoice: off";

        /// <summary>Called from BzPda.Apply (Plugin.Awake). Every hook is optional and switchable in [BzVoice].</summary>
        internal static void Apply(Harmony harmony, ConfigFile config, string subtitlesJson)
        {
            if (!config.Bind("Systems", "BzVoice", true,
                    "Below Zero voice logs the way BZ plays them: per-line subtitles with speaker names synced to the voice " +
                    "(data/bz_voice from tools/extract_bz_subtitles.py), databank audio subtitles, and BZ journal entries " +
                    "that also play Robin's spoken log. Needs BzPda and BzAudio.").Value)
                return;
            _drivenSubtitles = config.Bind(Section, "SoundDrivenSubtitles", true,
                "Show BZ voice-log subtitles line by line as each recorded line plays, with the speaker's name (BZ's way). " +
                "Off: Subnautica shows the whole text at once, timed by length.").Value;
            _databankSubtitles = config.Bind(Section, "DatabankSubtitles", true,
                "Also show subtitles when a BZ databank entry's audio log is played (BZ does; Subnautica shows none for its own).").Value;
            _journalLogs = config.Bind(Section, "JournalVoiceLogs", true,
                "When a BZ journal databank entry unlocks, also schedule its spoken log Log_<key> (BZ's StoryGoal.Trigger).").Value;

            string data = "no subtitle data";
            if (_drivenSubtitles) data = LoadSubtitles(subtitlesJson);
            int hooks = 0;
            try
            {
                _eventInstance = AccessTools.FieldRefAccess<SoundQueue, EventInstance>("eventInstance");
                if (_drivenSubtitles && BySound.Count > 0)
                {
                    var play = AccessTools.Method(typeof(SoundQueue), "Play", new[] { typeof(string), typeof(string) });
                    var getEvent = AccessTools.Method(typeof(FMODUWE), "GetEvent", new[] { typeof(string) });
                    var stop = AccessTools.Method(typeof(SoundQueue), nameof(SoundQueue.Stop));
                    var setPos = AccessTools.PropertySetter(typeof(SoundQueue), nameof(SoundQueue.position));
                    if (play == null || getEvent == null || stop == null)
                        Plugin.Log.LogWarning("BzVoice: SoundQueue.Play(string,string) / FMODUWE.GetEvent(string) / SoundQueue.Stop() not found; sound-driven subtitles off");
                    else
                    {
                        harmony.Patch(play, prefix: new HarmonyMethod(typeof(BzVoice), nameof(PlayPrefix)),
                            postfix: new HarmonyMethod(typeof(BzVoice), nameof(PlayPostfix)));
                        harmony.Patch(getEvent, postfix: new HarmonyMethod(typeof(BzVoice), nameof(GetEventPostfix)));
                        harmony.Patch(stop, prefix: new HarmonyMethod(typeof(BzVoice), nameof(StopPrefix)));
                        if (setPos != null) harmony.Patch(setPos, prefix: new HarmonyMethod(typeof(BzVoice), nameof(StopPrefix)));
                        hooks += 4;
                    }
                }
                if (_journalLogs)
                {
                    var trigger = AccessTools.Method(typeof(StoryGoal), nameof(StoryGoal.Trigger), Type.EmptyTypes);
                    if (trigger == null) Plugin.Log.LogWarning("BzVoice: StoryGoal.Trigger() not found; journal voice logs off");
                    else { harmony.Patch(trigger, postfix: new HarmonyMethod(typeof(BzVoice), nameof(TriggerPostfix))); hooks++; }
                }
            }
            catch (Exception e) { Plugin.Log.LogError("BzVoice: patching failed: " + e); }

            var go = new GameObject("TaleOfTwoWaters.BzVoice");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Runner>();
            Status = $"BzVoice: {hooks} hooks; {data}";
            Plugin.Log.LogInfo(Status);
        }

        private static string LoadSubtitles(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                Plugin.Log.LogWarning($"BzVoice: {path} missing (run tools/extract_bz_subtitles.py); Subnautica's subtitles stay");
                return "subtitle data missing";
            }
            try
            {
                var doc = JObject.Parse(File.ReadAllText(path));
                _actors = ((JArray)doc["actors"])?.Select(x => (string)x ?? "").ToArray() ?? new string[0];
                var goal = (string)doc["alanNameGoal"];
                if (!string.IsNullOrEmpty(goal)) _alanNameGoal = goal;
                foreach (JObject e in (JArray)doc["entries"])
                {
                    string key = (string)e["key"], sub = (string)e["subtitle"];
                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(sub)) continue;
                    if (!BySound.TryGetValue(key, out var list)) BySound[key] = list = new List<SubLine>(1);
                    list.Add(new SubLine { Subtitle = sub, Line = (int)e["line"], Actor = (int)e["actor"] });
                    DrivenKeys.Add(sub);
                }
                return $"{BySound.Count} BZ voice sounds, {DrivenKeys.Count} subtitle keys";
            }
            catch (Exception e)
            {
                BySound.Clear();
                DrivenKeys.Clear();
                Plugin.Log.LogError("BzVoice: subtitle data unreadable: " + e.Message);
                return "subtitle data unreadable";
            }
        }

        // ------------------------------------------------------------------ SoundQueue hooks (main thread)

        /// <summary>Prefix on private SoundQueue.Play(string sound, string subtitles).</summary>
        private static void PlayPrefix(string sound, ref string subtitles)
        {
            _pendingSound = null;
            _attached = false;
            try
            {
                if (string.IsNullOrEmpty(sound) || !BzPda.VoicePaths.Contains(sound)) return;
                string key = subtitles;
                if (string.IsNullOrEmpty(key) && _databankSubtitles && BzPda.DatabankAudioKey.TryGetValue(sound, out var ency))
                    key = "EncyDesc_" + ency; // BZ uGUI_EncyclopediaTab.SetAudio(entryData.audio, "EncyDesc_" + key)
                if (string.IsNullOrEmpty(key) || !DrivenKeys.Contains(key)) return;
                _pendingSound = sound;
                _pendingKey = key;
                _pendingOriginal = subtitles;
                subtitles = null; // replaced by the sound-driven lines (restored in the postfix if the event fails)
            }
            catch { _hookErrors++; }
        }

        /// <summary>Postfix on FMODUWE.GetEvent(string eventPath): the instance SoundQueue.Play is about to start.</summary>
        private static void GetEventPostfix(string eventPath, EventInstance __result)
        {
            try
            {
                if (_pendingSound == null || _attached || !string.Equals(eventPath, _pendingSound, StringComparison.Ordinal) || !__result.isValid()) return;
                if (__result.setCallback(Callback, EVENT_CALLBACK_TYPE.SOUND_PLAYED | EVENT_CALLBACK_TYPE.DESTROYED) != RESULT.OK) return;
                Tracks[__result.handle] = new Track { Id = _nextId++, Key = _pendingKey, Sound = _pendingSound };
                _attached = true;
                _eventsTracked++;
            }
            catch { _hookErrors++; }
        }

        private static void PlayPostfix()
        {
            try
            {
                if (_pendingSound != null && !_attached)
                {
                    _fallbacks++;
                    if (!string.IsNullOrEmpty(_pendingOriginal)) Subtitles.Add(_pendingOriginal); // SN's behaviour
                }
            }
            catch { _hookErrors++; }
            finally { _pendingSound = null; _pendingOriginal = null; _attached = false; }
        }

        /// <summary>Prefix on SoundQueue.Stop() and the position setter: an interrupted voice line takes its pending lines along.</summary>
        private static void StopPrefix(SoundQueue __instance)
        {
            try
            {
                if (Tracks.Count == 0 || __instance == null || _eventInstance == null) return;
                var inst = _eventInstance(__instance);
                if (!inst.hasHandle() || !Tracks.TryGetValue(inst.handle, out var t)) return;
                if (!SoundQueue.GetIsStartingOrPlaying(inst)) return;
                var main = Subtitles.main;
                if (main != null && main.queue != null) main.queue.Remove(t.Id);
            }
            catch { _hookErrors++; }
        }

        // ------------------------------------------------------------------ journal → spoken log

        /// <summary>Postfix on StoryGoal.Trigger() (BZ's Trigger tail, for BZ encyclopedia keys).</summary>
        private static void TriggerPostfix(StoryGoal __instance)
        {
            try
            {
                if (__instance == null || __instance.goalType != Story.GoalType.Encyclopedia || string.IsNullOrEmpty(__instance.key)) return;
                if (!BzPda.EncyclopediaKeys.Contains(__instance.key)) return;
                if (!PDAEncyclopedia.GetEntryData(__instance.key, out var entry) || entry.kind != PDAEncyclopedia.EntryData.Kind.Journal) return;
                string log = "Log_" + __instance.key;
                if (!PDALog.GetEntryData(log, out _) || StoryGoalManager.main == null || StoryGoalManager.main.IsGoalComplete(log)) return;
                if (StoryGoalScheduler.main == null) return;
                StoryGoalScheduler.main.Schedule(new StoryGoal(log, Story.GoalType.PDA, __instance.delay));
                _journalsScheduled++;
            }
            catch (Exception e) { _hookErrors++; Plugin.Log.LogWarning("BzVoice: journal log: " + e.Message); }
        }

        // ------------------------------------------------------------------ FMOD callback (Studio thread)

        private static RESULT OnEventCallback(EVENT_CALLBACK_TYPE type, IntPtr instance, IntPtr parameters)
        {
            try
            {
                if (type == EVENT_CALLBACK_TYPE.SOUND_PLAYED)
                {
                    if (parameters == IntPtr.Zero) return RESULT.OK;
                    string name = ReadSoundName(parameters);
                    if (name == null) return RESULT.OK;
                    var sound = new Sound(parameters);
                    if (sound.getLength(out uint ms, TIMEUNIT.MS) != RESULT.OK) ms = 0;
                    Queue.Enqueue(new Fired { Instance = instance, Name = name, LengthMs = ms });
                }
                else if (type == EVENT_CALLBACK_TYPE.DESTROYED)
                    Queue.Enqueue(new Fired { Instance = instance, Stopped = true });
            }
            catch { _callbackErrors++; }
            return RESULT.OK;
        }

        /// <summary>ASCII sound name (BZ FMODSoundCallback.GetName rejects anything else), one shared buffer.</summary>
        private static string ReadSoundName(IntPtr sound)
        {
            lock (NameLock)
            {
                if (_nameBuffer == IntPtr.Zero) _nameBuffer = Marshal.AllocHGlobal(NameBytes); // kept for the process
                Marshal.WriteByte(_nameBuffer, 0, 0);
                if (Sound.FMOD5_Sound_GetName(sound, _nameBuffer, NameBytes) != RESULT.OK) return null;
                var chars = new char[NameBytes];
                int n = 0;
                for (; n < NameBytes; n++)
                {
                    byte b = Marshal.ReadByte(_nameBuffer, n);
                    if (b == 0) break;
                    if (b < 32 || b > 126) return null;
                    chars[n] = (char)b;
                }
                return n > 0 ? new string(chars, 0, n) : null;
            }
        }

        // ------------------------------------------------------------------ main thread

        private static void Drain()
        {
            while (Queue.TryDequeue(out var f))
            {
                if (!Tracks.TryGetValue(f.Instance, out var t)) continue;
                if (f.Stopped) { Tracks.Remove(f.Instance); continue; }
                try { ShowLine(t, f.Name, f.LengthMs); }
                catch (Exception e) { _hookErrors++; Plugin.Log.LogWarning("BzVoice: subtitle line: " + e.Message); }
            }
        }

        private static readonly StringBuilder Text = new StringBuilder();

        private static void ShowLine(Track t, string soundName, uint lengthMs)
        {
            if (!BySound.TryGetValue(soundName, out var list) || list.Count == 0) { _unknownSounds++; return; }
            // A sound can belong to several subtitle keys (e.g. a call and its voicemail): prefer the playing key.
            var e = list[0];
            foreach (var x in list) if (string.Equals(x.Subtitle, t.Key, StringComparison.OrdinalIgnoreCase)) { e = x; break; }
            string line = Language.GetLineText(e.Subtitle, e.Line);
            if (string.IsNullOrEmpty(line)) return;
            int actor = e.Actor;
            if (actor == ActorAlAn && StoryGoalManager.main != null && !StoryGoalManager.main.IsGoalComplete(_alanNameGoal))
                actor = ActorVoice; // BZ StoryGoalManager.GetAlanActor
            Text.Length = 0;
            string actorKey = actor > ActorNone && actor < _actors.Length ? _actors[actor] : null;
            if (!string.IsNullOrEmpty(actorKey)) Language.main.AppendFormat(Text, "ActorFormat", Language.main.Get(actorKey), line);
            else Text.Append(line);
            Subtitles.AddRawLong(t.Id, Text, 0f, -1f, lengthMs * 0.001f);
            t.Lines++;
            _linesShown++;
            _lastLine = Text.ToString();
        }

        private static string Summary() =>
            $"BzVoice: tracked {_eventsTracked} voice events, {_linesShown} subtitle lines shown, {_fallbacks} fell back to Subnautica's subtitles, " +
            $"{_unknownSounds} sounds without a line, {_journalsScheduled} journal logs scheduled, hook errors {_hookErrors}, callback errors {_callbackErrors}";

        // ------------------------------------------------------------------ test hook (request file / console)

        private sealed class Runner : MonoBehaviour
        {
            private readonly List<string> _requests = new List<string>();
            private bool _running;

            private void Start()
            {
                try { DevConsole.RegisterConsoleCommand("bzvoice", OnConsole, caseSensitiveArgs: true); } // static table
                catch (Exception e) { Plugin.Log.LogWarning("BzVoice: console command not registered: " + e.Message); }
            }

            private void Update()
            {
                Drain();
                if (_running || Time.frameCount % 120 != 0) return;
                string req = Path.Combine(Plugin.PluginDir ?? "", "bzvoice.request");
                if (!File.Exists(req) || Player.main == null || PDASounds.queue == null) return;
                try { _requests.AddRange(File.ReadAllLines(req).Where(l => l.Contains("="))); File.Delete(req); }
                catch (Exception e) { Plugin.Log.LogWarning("BzVoice request: " + e.Message); return; }
                StartCoroutine(RunRequests());
            }

            private void OnConsole(NotificationCenter.Notification n)
            {
                string verb = n?.data != null && n.data.Count > 0 ? (string)n.data[0] : "status";
                string key = n?.data != null && n.data.Count > 1 ? (string)n.data[1] : "";
                if (verb == "status") { ErrorMessage.AddDebug(Summary()); Plugin.Log.LogInfo(Summary()); return; }
                _requests.Add(verb + "=" + key);
                if (!_running) StartCoroutine(RunRequests());
            }

            private IEnumerator RunRequests()
            {
                _running = true;
                var report = new List<string> { DateTime.Now.ToString("s") + " " + BzAudio.Status, BzPda.Status, Status };
                // BzAudio loads BZ's banks a few seconds after FMOD starts.
                for (int i = 0; i < 1200 && !BzAudio.Status.Contains("BzAudio: ready"); i++) yield return null;
                while (_requests.Count > 0)
                {
                    var kv = _requests[0].Split(new[] { '=' }, 2);
                    _requests.RemoveAt(0);
                    string verb = kv[0].Trim().ToLowerInvariant(), key = kv.Length > 1 ? kv[1].Trim() : "";
                    if (verb == "resolve") { report.Add(ResolveAll()); continue; }
                    string sound = null, subtitles = null;
                    if (verb == "log" && PDALog.GetEntryData(key, out var le)) { sound = le.sound?.id; subtitles = key; }
                    else if (verb == "ency" && PDAEncyclopedia.GetEntryData(key, out var ee)) sound = ee.audio?.id;
                    else if (verb == "journal")
                    {
                        int before = _journalsScheduled;
                        new StoryGoal(key, Story.GoalType.Encyclopedia, 0f).Trigger();
                        report.Add($"journal {key}: Log_{key} scheduled {_journalsScheduled > before}");
                        continue;
                    }
                    if (string.IsNullOrEmpty(sound)) { report.Add($"{verb} {key}: no entry or no sound"); continue; }
                    var q = PDASounds.queue;
                    int lines = _linesShown;
                    q.Stop();
                    if (subtitles != null) q.PlayImmediately(sound, subtitles); else q.PlayImmediately(sound);
                    float t0 = Time.realtimeSinceStartup;
                    while (Time.realtimeSinceStartup - t0 < 4f) yield return null;
                    var inst = _eventInstance != null ? _eventInstance(q) : default;
                    PLAYBACK_STATE st = PLAYBACK_STATE.STOPPED;
                    if (inst.isValid()) inst.getPlaybackState(out st);
                    report.Add($"{verb} {key}: sound {sound} current={(q.current == sound)} state={st} length={q.lengthSeconds:F1}s " +
                               $"position={q.positionSeconds:F1}s subtitle lines in 4 s={_linesShown - lines} last='{_lastLine}'");
                    q.Stop();
                }
                report.Add(Summary());
                try { File.WriteAllLines(Path.Combine(Plugin.PluginDir ?? "", "bzvoice_result.txt"), report.ToArray()); } catch { }
                foreach (var l in report) Plugin.Log.LogInfo(l);
                ErrorMessage.AddDebug(report[report.Count - 1]);
                _running = false;
            }

            /// <summary>Creates (never starts) an instance of every BZ voice sound: resolves through SN's lookup + BzAudio.</summary>
            private static string ResolveAll()
            {
                int ok = 0, bad = 0, zero = 0;
                var failed = new List<string>();
                foreach (var p in BzPda.VoicePaths)
                {
#pragma warning disable CS0618 // the string overload is what SoundQueue uses
                    var inst = FMODUWE.GetEvent(p);
#pragma warning restore CS0618
                    if (!inst.isValid()) { bad++; if (failed.Count < 20) failed.Add(p); continue; }
                    inst.getDescription(out var d);
                    if (d.getLength(out int len) != RESULT.OK || len <= 0) zero++;
                    ok++;
                    inst.release();
                }
                return $"resolve: {ok}/{BzPda.VoicePaths.Count} BZ voice events resolve ({zero} with length 0), failed {bad}: {string.Join(", ", failed.ToArray())}";
            }
        }
    }
}
