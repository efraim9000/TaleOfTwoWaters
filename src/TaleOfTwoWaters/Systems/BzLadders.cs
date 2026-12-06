using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's timeline-driven cinematics (the interactive ice ladders first of all) for BZ prefabs loaded in
    /// Subnautica.
    ///
    /// Why the player got stuck (docs/FACTS.md "BZ ladders and timeline cinematics"): BZ's ladder prefabs
    /// (e.g. WorldEntities/Alterra/Base/Ladders_Interactive/Alterra_GlacialBasin_Ladder) put a CinematicModeTrigger,
    /// a PlayableDirector and a PlayerCinematicController on each grab collider. BZ's PlayerCinematicController has a
    /// `director` field: it plays the timeline (IceLadder_Up / IceLadder_Down), which animates the attach point
    /// (`animatedTransform`, Player_loc8ion under ladder_climbCineAttach), and ends the cinematic from
    /// `PlayableDirector.stopped` (plus a fail-safe Invoke after the timeline's duration). Its `animParam` is empty.
    /// Subnautica's PlayerCinematicController has no director field (the converter drops it), so in SN nothing plays
    /// the timeline, the empty animParam drives no animator, there is no animation event and
    /// enforceCinematicModeEnd is off: the controller stays in its Update state forever, pinning the player to the
    /// motionless attach point with the player controller disabled.
    ///
    /// Fix (additive): a postfix on SN's PlayerCinematicController.StartCinematicMode recognises such controllers
    /// (a PlayableDirector with a timeline on the same GameObject) and
    /// drives them as BZ does: plays the director (the player-view "Player" track is left unbound: BZ's arm
    /// animation targets BZ's player rig), ends the cinematic when the timeline stops (SN then lerps to endTransform
    /// and restores control), and stops the director. If the timeline does not run, the climb is scripted (attach
    /// point moved along the ladder to the end point). A watchdog always ends the cinematic (timeline length +
    /// FailSafeSeconds), then forces control back, and the Exit button leaves at the end point.
    ///
    /// Hooks (verified in decomp/sn): PlayerCinematicController.StartCinematicMode(Player) prefix + postfix.
    /// PlayableDirector is reached by reflection (UnityEngine.DirectorModule is not a compile reference).
    /// </summary>
    internal static class BzLadders
    {
        private enum Mode { Timeline, Scripted, Teleport }

        private static ConfigEntry<Mode> _mode;
        private static ConfigEntry<float> _failSafe, _climbSpeed;
        private static ConfigEntry<bool> _exitButton, _bindPlayerTrack;
        private static readonly List<Session> Sessions = new List<Session>();
        private static int _started, _timelineRuns, _scripted, _failSafes, _forced, _errors;
        private static string _lastError = "";

        internal static void Apply(Harmony harmony, ConfigFile cfg)
        {
            const string S = "BzLadders";
            _mode = cfg.Bind(S, "Mode", Mode.Timeline, "How Below Zero ladders (and other BZ timeline cinematics) are driven in Subnautica. " +
                "Timeline: play BZ's own timeline (as BZ does), scripted climb if it does not run. Scripted: always the scripted climb. " +
                "Teleport: end at once (the player is moved to the ladder's end point).");
            _climbSpeed = cfg.Bind(S, "ClimbSpeed", 1.6f, "Scripted climb: vertical speed in m/s.");
            _failSafe = cfg.Bind(S, "FailSafeSeconds", 3f, "Seconds after the expected end (timeline length or scripted climb) before the " +
                "cinematic is ended by force. BZ's own fail-safe is the timeline length + 0.2 s.");
            _exitButton = cfg.Bind(S, "ExitButtonLeaves", true, "While on a BZ ladder, the Exit button ends the climb at the ladder's end point.");
            _bindPlayerTrack = cfg.Bind(S, "BindPlayerAnimation", false, "Experimental: bind the timeline's 'Player' track (BZ's arm/view " +
                "animation) to Subnautica's player animator, as BZ does. Off by default: the clips target BZ's player rig.");

            var t = typeof(PlayerCinematicController);
            var m = AccessTools.Method(t, "StartCinematicMode", new[] { typeof(Player) });
            if (m == null) { Plugin.Log.LogWarning("BzLadders: PlayerCinematicController.StartCinematicMode(Player) not found; off."); return; }
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(BzLadders), nameof(StartPrefix)),
                postfix: new HarmonyMethod(typeof(BzLadders), nameof(StartPostfix)));
            _endMethod = AccessTools.Method(t, "EndCinematicMode");

            var go = new GameObject("T2W_BzLadders");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Runner>();
            Plugin.Log.LogInfo($"BzLadders: on (mode {_mode.Value}, PlayableDirector {(Director.Type != null ? "found" : "NOT found")}).");
        }

        public static string Status =>
            $"BzLadders: {Sessions.Count} active, started {_started}, timeline {_timelineRuns}, scripted {_scripted}, " +
            $"fail-safe ends {_failSafes}, forced {_forced}, errors {_errors}{(_lastError.Length > 0 ? " (" + _lastError + ")" : "")}";

        private static MethodInfo _endMethod;

        private static void Fail(string where, Exception e)
        {
            _errors++;
            _lastError = where + ": " + e.Message;
            if (_errors <= 5) Plugin.Log.LogError("BzLadders " + where + ": " + e);
        }

        // ---------------- recognising BZ cinematics ----------------

        /// <summary>A BZ controller SN cannot finish by itself: a PlayableDirector with a timeline on the same GameObject.
        /// Subnautica itself never puts a PlayableDirector next to a PlayerCinematicController (no SN Addressables bundle has
        /// a PlayableDirector at all), so SN's own cinematics are never touched.</summary>
        private static bool IsBzCinematic(PlayerCinematicController c, out Component director)
        {
            director = Director.Type != null ? c.GetComponent(Director.Type) : null;
            if (director != null && Director.Asset(director) != null) return true;
            director = null;
            return false;
        }

        // SN's StartCinematicMode dereferences `animator` before anything else; BZ timeline controllers may have none.
        private static void StartPrefix(PlayerCinematicController __instance)
        {
            try
            {
                if (__instance == null || __instance.cinematicModeActive || __instance.animator != null) return;
                if (Director.Type == null || __instance.GetComponent(Director.Type) == null) return;
                var a = __instance.GetComponentInChildren<Animator>();
                __instance.animator = a != null ? a : __instance.gameObject.AddComponent<Animator>();
            }
            catch (Exception e) { Fail("StartCinematicMode prefix", e); }
        }

        private static void StartPostfix(PlayerCinematicController __instance, Player setplayer)
        {
            try
            {
                if (__instance == null || !__instance.cinematicModeActive) return;
                if (!IsBzCinematic(__instance, out var director)) return;
                foreach (var s in Sessions) if (s.C == __instance) return;
                var s2 = new Session(__instance, director, setplayer != null ? setplayer : Player.main);
                Sessions.Add(s2);
                _started++;
                s2.Begin();
            }
            catch (Exception e) { Fail("StartCinematicMode postfix", e); }
        }

        // ---------------- one running cinematic ----------------

        private sealed class Session
        {
            public readonly PlayerCinematicController C;
            private readonly Component _director;
            private readonly Player _player;
            private readonly Transform _attach, _end;
            private readonly Vector3 _attachLocalPos;
            private readonly Quaternion _attachLocalRot;
            private readonly float _t0;
            private float _deadline, _forceAt = -1f;
            private bool _timeline, _sawPlaying, _scriptedOn, _endRequested;
            private Vector3[] _path;
            private float _pathT, _pathDur;
            private double _lastTime = -1;
            private float _stallSince = -1f;

            public Session(PlayerCinematicController c, Component director, Player player)
            {
                C = c;
                _director = director;
                _player = player;
                _attach = c.animatedTransform;
                _end = c.endTransform;
                if (_attach != null) { _attachLocalPos = _attach.localPosition; _attachLocalRot = _attach.localRotation; }
                _t0 = Time.time;
            }

            public void Begin()
            {
                var mode = _mode.Value;
                if (mode == Mode.Teleport || (_attach == null && _director == null)) { RequestEnd("teleport"); return; }
                if (mode == Mode.Timeline && _director != null && StartTimeline()) return;
                if (!StartScripted())
                {
                    // Not a ladder (no end point or no height): there is nothing to animate in SN; end after a moment.
                    _deadline = Time.time + 0.5f;
                }
            }

            private bool StartTimeline()
            {
                try
                {
                    BindPlayerTrack();
                    Director.SetTime(_director, 0.0);
                    Director.Play(_director);
                    double dur = Director.Duration(_director);
                    if (dur <= 0.0 || double.IsNaN(dur)) dur = 5.0;
                    _deadline = Time.time + (float)dur + Mathf.Max(0.2f, _failSafe.Value);
                    _timeline = true;
                    _timelineRuns++;
                    return true;
                }
                catch (Exception e) { Fail("timeline start", e); return false; }
            }

            private void BindPlayerTrack()
            {
                var asset = Director.Asset(_director);
                if (asset == null) return;
                foreach (var b in Director.Outputs(asset))
                {
                    if (b.Key != "Player" || b.Value == null) continue;   // BZ InitDirector: AnimationTrack "Player" -> player.playerAnimator
                    UnityEngine.Object target = null;
                    if (_bindPlayerTrack.Value && _player != null) target = _player.playerAnimator;
                    Director.SetBinding(_director, b.Value, target);
                }
            }

            /// <summary>Climb path: onto the ladder line, along it to the end height, off to the end point.</summary>
            private bool StartScripted()
            {
                if (_attach == null || _end == null || _player == null) return false;
                var from = _player.transform.position;
                var end = _end.position;
                // the attach point's rest pose lies on the ladder line (BZ: Player_loc8ion at the ladder's foot)
                var line = _attach.position;
                if (Mathf.Abs(end.y - from.y) < 0.75f) return false;
                float lo = Mathf.Min(from.y, end.y), hi = Mathf.Max(from.y, end.y);
                var onLadder = new Vector3(line.x, Mathf.Clamp(from.y, lo, hi), line.z);
                var offLadder = new Vector3(line.x, end.y, line.z);
                _path = new[] { from, onLadder, offLadder, end };
                float speed = Mathf.Max(0.3f, _climbSpeed.Value);
                _pathDur = 0.35f + Mathf.Abs(end.y - onLadder.y) / speed + 0.35f;
                _pathT = 0f;
                _scriptedOn = true;
                _attach.position = from;
                _deadline = Time.time + _pathDur + Mathf.Max(0.2f, _failSafe.Value);
                _scripted++;
                return true;
            }

            private Vector3 PathAt(float t)
            {
                float a = 0.35f / _pathDur, b = 1f - a;
                if (t < a) return Vector3.Lerp(_path[0], _path[1], Smooth(t / a));
                if (t < b) return Vector3.Lerp(_path[1], _path[2], (t - a) / Mathf.Max(1e-4f, b - a));
                return Vector3.Lerp(_path[2], _path[3], Smooth((t - b) / Mathf.Max(1e-4f, 1f - b)));
            }

            private static float Smooth(float x) { x = Mathf.Clamp01(x); return x * x * (3f - 2f * x); }

            /// <summary>Returns false when the session is over.</summary>
            public bool Tick()
            {
                if (C == null) return false;
                if (!C.cinematicModeActive) { Cleanup(); return false; }
                float now = Time.time;

                if (_forceAt > 0f)
                {
                    if (now >= _forceAt) { ForceRestore(); Cleanup(); return false; }
                    return true;
                }

                if (_exitButton.Value && now - _t0 > 0.3f && ExitPressed()) { RequestEnd("exit button"); return true; }

                if (_timeline && !_endRequested)
                {
                    bool playing = Director.IsPlaying(_director);
                    double time = Director.Time(_director);
                    if (playing) _sawPlaying = true;
                    // BZ: PlayableDirector.stopped -> OnPlayerCinematicModeEnd
                    if (_sawPlaying && !playing) { RequestEnd(null); return true; }
                    // timeline did not start or does not advance: fall back to the scripted climb
                    if (playing && Math.Abs(time - _lastTime) < 1e-6) { if (_stallSince < 0f) _stallSince = now; }
                    else _stallSince = -1f;
                    _lastTime = time;
                    if ((!_sawPlaying && now - _t0 > 0.5f) || (_stallSince > 0f && now - _stallSince > 0.75f))
                    {
                        _timeline = false;
                        try { Director.Stop(_director); } catch { }
                        if (_mode.Value != Mode.Teleport && StartScripted()) return true;
                        RequestEnd("timeline did not run");
                        return true;
                    }
                }
                else if (_scriptedOn && !_endRequested)
                {
                    _pathT += Time.deltaTime / Mathf.Max(0.1f, _pathDur);
                    if (_attach != null) _attach.position = PathAt(Mathf.Clamp01(_pathT));
                    if (_pathT >= 1f) { RequestEnd(null); return true; }
                }

                if (now >= _deadline)
                {
                    if (!_endRequested) { _failSafes++; RequestEnd("fail-safe"); }
                    else { _forced++; _forceAt = now; }
                }
                return true;
            }

            /// <summary>SN's own end path: snap to the attach point, lerp to endTransform, restore control.</summary>
            private void RequestEnd(string why)
            {
                if (why != null && why != "teleport") Plugin.Log.LogInfo($"BzLadders: {C.name}: ending cinematic ({why}).");
                _endRequested = true;
                _scriptedOn = false;
                try { C.OnPlayerCinematicModeEnd(); }
                catch (Exception e) { Fail("OnPlayerCinematicModeEnd", e); }
                StopDirector();
                // SN's Out state takes interpolationTimeOut; give it that plus a margin, then force.
                _deadline = Time.time + Mathf.Max(0.25f, C.interpolationTimeOut) + 1.5f;
            }

            private void StopDirector()
            {
                if (_director == null) return;
                try { Director.Stop(_director); } catch (Exception e) { Fail("director stop", e); }
            }

            /// <summary>Last resort: SN's private EndCinematicMode, then the player's own flags.</summary>
            private void ForceRestore()
            {
                Plugin.Log.LogWarning($"BzLadders: {C.name}: cinematic still active, restoring control by force.");
                try { _endMethod?.Invoke(C, null); } catch (Exception e) { Fail("EndCinematicMode", e); }
                try
                {
                    if (C.cinematicModeActive) C.cinematicModeActive = false;
                    var p = _player != null ? _player : Player.main;
                    if (p != null && p.cinematicModeActive)
                    {
                        if (_end != null) p.SetPosition(_end.position);
                        p.cinematicModeActive = false;   // also MainCameraControl.cinematicMode and playerController.SetEnabled
                    }
                }
                catch (Exception e) { Fail("force restore", e); }
            }

            private void Cleanup()
            {
                StopDirector();
                if (_attach != null && !_timeline)
                {
                    _attach.localPosition = _attachLocalPos;
                    _attach.localRotation = _attachLocalRot;
                }
            }

            private static bool ExitPressed()
            {
                try { return GameInput.GetButtonDown(GameInput.Button.Exit); } catch { return false; }
            }
        }

        private sealed class Runner : MonoBehaviour
        {
            // Update runs before SN's managed LateUpdate (PlayerCinematicController.ManagedLateUpdate pins the player to the
            // attach point), so a moved attach point is used in the same frame.
            private void Update()
            {
                for (int i = Sessions.Count - 1; i >= 0; i--)
                {
                    bool keep;
                    try { keep = Sessions[i].Tick(); }
                    catch (Exception e) { Fail("tick", e); keep = false; }
                    if (!keep) Sessions.RemoveAt(i);
                }
            }
        }

        // ---------------- PlayableDirector by reflection ----------------

        private static class Director
        {
            public static readonly Type Type = Find();
            private static PropertyInfo _asset, _time, _duration, _state, _outputs, _streamName, _sourceObject;
            private static MethodInfo _play, _stop, _setBinding;

            private static Type Find()
            {
                var t = Type.GetType("UnityEngine.Playables.PlayableDirector, UnityEngine.DirectorModule");
                if (t == null) return null;
                _asset = t.GetProperty("playableAsset");
                _time = t.GetProperty("time");
                _duration = t.GetProperty("duration");
                _state = t.GetProperty("state");
                _play = t.GetMethod("Play", Type.EmptyTypes);
                _stop = t.GetMethod("Stop", Type.EmptyTypes);
                _setBinding = t.GetMethod("SetGenericBinding", new[] { typeof(UnityEngine.Object), typeof(UnityEngine.Object) });
                return _asset != null && _play != null && _stop != null && _state != null ? t : null;
            }

            public static UnityEngine.Object Asset(Component d) => _asset.GetValue(d, null) as UnityEngine.Object;
            public static void Play(Component d) => _play.Invoke(d, null);
            public static void Stop(Component d) { if (d != null) _stop.Invoke(d, null); }
            public static double Time(Component d) => _time != null ? (double)_time.GetValue(d, null) : 0.0;
            public static void SetTime(Component d, double t) { if (_time != null) _time.SetValue(d, t, null); }
            public static double Duration(Component d) => _duration != null ? (double)_duration.GetValue(d, null) : 0.0;
            // UnityEngine.Playables.PlayState: Paused = 0, Playing = 1
            public static bool IsPlaying(Component d) => Convert.ToInt32(_state.GetValue(d, null)) == 1;

            public static void SetBinding(Component d, UnityEngine.Object key, UnityEngine.Object value)
            {
                _setBinding?.Invoke(d, new object[] { key, value });
            }

            /// <summary>PlayableAsset.outputs as (streamName, sourceObject).</summary>
            public static IEnumerable<KeyValuePair<string, UnityEngine.Object>> Outputs(UnityEngine.Object asset)
            {
                var list = new List<KeyValuePair<string, UnityEngine.Object>>();
                try
                {
                    if (_outputs == null) _outputs = asset.GetType().GetProperty("outputs");
                    if (!(_outputs?.GetValue(asset, null) is IEnumerable e)) return list;
                    foreach (var b in e)
                    {
                        if (b == null) continue;
                        var bt = b.GetType();
                        if (_streamName == null || _streamName.DeclaringType != bt)
                        {
                            _streamName = bt.GetProperty("streamName");
                            _sourceObject = bt.GetProperty("sourceObject");
                        }
                        list.Add(new KeyValuePair<string, UnityEngine.Object>(_streamName?.GetValue(b, null) as string,
                            _sourceObject?.GetValue(b, null) as UnityEngine.Object));
                    }
                }
                catch (Exception ex) { Fail("timeline outputs", ex); }
                return list;
            }
        }
    }
}
