using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using FMOD.Studio;
using FMODUnity;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's biome music and biome ambience in the Below Zero half.
    ///
    /// Why the BZ half was quiet: Subnautica has no MusicManager. Its music and background loops are FMODGameParams
    /// emitters under its PlayerSounds prefab, keyed by SN biome-name prefixes, so in the BZ half (BZ biome names)
    /// nothing matches except a few SN prefixes that happen to start BZ names ("arctic" -> arcticKelp, arcticSpires,
    /// arcticCaldera; "kelpForest"; "wreck"; "Precursor"), which play SN's tracks there. BZ's banks are loaded by
    /// BzAudio, but nothing starts BZ's playlists or BZ's 26 ambience loops.
    ///
    /// This module ports both from BZ's own data (data/bz_music/bz_music.json, tools/extract_bz_music.py):
    ///  * Music: the BZ MusicManager / MusicBiomePlaylist / MusicTrackData behaviour (decomp/bz): playlist by longest
    ///    biomeId prefix of Player.GetBiomeString(); states Silent / Playing / Transitioning; on a playlist change the
    ///    old track keeps playing for the old playlist's fadeOutDuration, is stopped (fade-out), then transitionDuration
    ///    of silence; FirstThenRandom / Random order; silence tracks are ordinary tracks; music_filter_type = 2 inside,
    ///    1 above water, 0 under water. Outside the BZ half the playlist is "none", so music winds down the same way.
    ///  * Ambience: BZ's FMODGameParams rules (onlyInBiome prefix, interiorState, alwaysActive, 0.5 s updates, depth,
    ///    alien_base_distance, meteor_shower). 3D loops sit at the player, as BZ's emitters (children of PlayerSounds).
    ///    BZ emitters with no biome prefix that SN also has (surface_generic_background, sub_ambieance) are left to SN.
    ///  * SN's own PlayerSounds emitters with a biome prefix are held silent where the region blend is at least
    ///    [BzMusic] MuteSnBiomeAmbienceFrom (prefix on the private FMODGameParams.UpdateParams, skips only those).
    /// Volumes follow the region blend (BzWeather.RegionBlend at the player). BzAudio routes BZ's music buses
    /// (bus:/master/Music_no_pause/...) to bus:/master, which bypasses SN's music volume and the in-game menu pause, so
    /// by default the music volume is multiplied by SN's music setting and the music is paused while the menu is open.
    /// </summary>
    public static class BzMusic
    {
        internal static ConfigEntry<bool> Enabled;
        private static ConfigEntry<bool> _musicOn, _ambienceOn, _muteSn, _followSnMusicVolume, _pauseInMenu, _log;
        private static ConfigEntry<float> _musicVolume, _ambienceVolume, _muteFrom;

        private sealed class Playlist
        {
            public string Id, Asset;
            public bool Random;
            public float FadeOut, Transition;
            public readonly List<string> Tracks = new List<string>();
            public readonly List<bool> Locked = new List<bool>();
            public bool FirstPlay = true;
        }

        private sealed class Amb
        {
            public string Name, Path, Prefix, Interior;
            public bool Always, AlienBase, Meteor, Is3D, HasDepth;
            public Vector3 AlienPos;
            public EventInstance Inst;
            public bool Playing;
            public float RetryAt;
        }

        private enum St { Silent, Playing, Transitioning }

        private static readonly List<Playlist> _playlists = new List<Playlist>();
        private static readonly List<Amb> _amb = new List<Amb>();
        private static readonly Dictionary<string, bool> _is3D = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<int, bool> _snEmitter = new Dictionary<int, bool>();
        private static bool _loaded, _audioReady, _patched;
        private static string _loadError = "";
        private static FieldInfo _bzAudioReady, _weatherCur;
        private static MethodInfo _snMusicVolume;
        private static Func<float> _snMusicVolumeFn; // delegate of _snMusicVolume: read every frame while a track plays

        // music state (BZ MusicManager semantics)
        private static St _st = St.Silent;
        private static float _t, _silentEnd, _nextAt;
        private static Playlist _cur, _next;
        private static EventInstance _track;
        private static string _trackPath = "", _biome = "", _lastPlaylistLog = "";
        private static bool _inBz, _paused;
        private static float _blend;
        private static int _tracksStarted, _trackFailures, _ambStarts, _ambFailures, _snMuted, _hookErrors, _tickErrors;
        private static float _nextAmbTick;

        public static string Status
        {
            get
            {
                if (Enabled == null || !Enabled.Value) return "BzMusic: off";
                if (!_loaded) return "BzMusic: not loaded (" + _loadError + ")";
                var sb = new StringBuilder("BzMusic: ");
                sb.Append(_audioReady ? "audio ready" : "waiting for BzAudio");
                sb.Append($"; biome '{_biome}' blend {_blend:F2}{(_inBz ? "" : " (SN side)")}; music {_st}");
                sb.Append(_cur != null ? $" playlist {_cur.Id}" : " no playlist");
                if (_st == St.Transitioning) sb.Append($" -> {(_next != null ? _next.Id : "none")} in {Mathf.Max(0f, _nextAt - _t):F0}s");
                if (_st == St.Silent && _cur != null) sb.Append($" (silence {Mathf.Max(0f, _silentEnd - _t):F0}s)");
                if (_track.isValid()) sb.Append($", track {_trackPath}");
                if (_paused) sb.Append(" [paused]");
                int on = 0;
                var names = new List<string>();
                foreach (var a in _amb) if (a.Playing) { on++; names.Add(a.Name); }
                sb.Append($"; ambience {on}/{_amb.Count} [{string.Join(", ", names.ToArray())}]");
                sb.Append($"; tracks started {_tracksStarted}, failed {_trackFailures}; ambience starts {_ambStarts}, failed {_ambFailures}; " +
                          $"SN emitters held {_snMuted}; hook errors {_hookErrors}, tick errors {_tickErrors}");
                return sb.ToString();
            }
        }

        /// <summary>Plugin.Awake, after BzAudio.Apply: binds [Systems] BzMusic and [BzMusic], reads the data file, applies the
        /// FMODGameParams.UpdateParams prefix and starts the runner.</summary>
        internal static void Apply(Harmony harmony, ConfigFile cfg, string dataFile)
        {
            Enabled = cfg.Bind("Systems", "BzMusic", true,
                "Below Zero's biome music (BZ playlists) and biome ambience loops in the Below Zero half " +
                "(data/bz_music/bz_music.json from tools/extract_bz_music.py; needs [Systems] BzAudio). Tuning in [BzMusic].");
            _musicOn = cfg.Bind("BzMusic", "Music", true, "Play BZ's biome playlists in the BZ half.");
            _ambienceOn = cfg.Bind("BzMusic", "Ambience", true, "Play BZ's biome ambience loops in the BZ half.");
            _muteSn = cfg.Bind("BzMusic", "MuteSnBiomeAmbience", true,
                "Hold Subnautica's own biome-keyed music/ambience emitters silent in the BZ half (SN's 'arctic', 'kelpForest', " +
                "'wreck' and 'Precursor' prefixes also match BZ biome names).");
            _muteFrom = cfg.Bind("BzMusic", "MuteSnBiomeAmbienceFrom", 0.5f,
                new ConfigDescription("Region blend (0 = SN half, 1 = BZ half) from which SN's biome emitters are held silent.",
                    new AcceptableValueRange<float>(0.01f, 1f)));
            _musicVolume = cfg.Bind("BzMusic", "MusicVolume", 1f,
                new ConfigDescription("Volume factor for BZ music.", new AcceptableValueRange<float>(0f, 2f)));
            _ambienceVolume = cfg.Bind("BzMusic", "AmbienceVolume", 1f,
                new ConfigDescription("Volume factor for BZ ambience loops.", new AcceptableValueRange<float>(0f, 2f)));
            _followSnMusicVolume = cfg.Bind("BzMusic", "FollowSnMusicVolume", true,
                "Multiply BZ music by Subnautica's music volume setting. Needed while BzAudio routes BZ's music buses to bus:/master " +
                "(outside SN's music VCA). Turn off if BZ music is routed to SN's music bus.");
            _pauseInMenu = cfg.Bind("BzMusic", "PauseInMenu", true,
                "Pause BZ music while the in-game menu is open or the game says music should pause (SN pauses its own music bus there).");
            _log = cfg.Bind("BzMusic", "LogTracks", false, "Log playlist changes and track starts.");
            if (!Enabled.Value) { Plugin.Log.LogInfo("BzMusic: off ([Systems] BzMusic)"); return; }
            if (BzAudio.Enabled == null || !BzAudio.Enabled.Value) Plugin.Log.LogWarning("BzMusic: [Systems] BzAudio is off; BZ event paths will not resolve");

            try { Load(dataFile); _loaded = true; }
            catch (Exception e) { _loadError = e.Message; Plugin.Log.LogError("BzMusic: could not read " + dataFile + ": " + e.Message); return; }

            _bzAudioReady = AccessTools.Field(typeof(BzAudio), "_ready");
            _weatherCur = AccessTools.Field(typeof(BzWeather), "_cur");
            var ss = AccessTools.TypeByName("SoundSystem");
            _snMusicVolume = ss != null ? AccessTools.Method(ss, "GetMusicVolume") : null;
            if (_snMusicVolume == null) Plugin.Log.LogWarning("BzMusic: SoundSystem.GetMusicVolume not found; BZ music ignores SN's music volume");
            else try { _snMusicVolumeFn = (Func<float>)Delegate.CreateDelegate(typeof(Func<float>), _snMusicVolume); } catch { _snMusicVolumeFn = null; }

            if (_muteSn.Value)
            {
                try
                {
                    var m = AccessTools.Method(typeof(FMODGameParams), "UpdateParams");
                    if (m == null) Plugin.Log.LogWarning("BzMusic: FMODGameParams.UpdateParams not found; SN biome emitters keep playing in the BZ half");
                    else { harmony.Patch(m, prefix: new HarmonyMethod(typeof(BzMusic), nameof(UpdateParamsPrefix))); _patched = true; }
                }
                catch (Exception e) { Plugin.Log.LogError("BzMusic: patching FMODGameParams.UpdateParams failed: " + e.Message); }
            }

            var go = new GameObject("TaleOfTwoWaters.BzMusic");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Runner>();
            Plugin.Log.LogInfo($"BzMusic: {_playlists.Count} playlists, {_amb.Count} ambience loops; SN biome emitters held from blend {_muteFrom.Value:F2}: {_patched}");
        }

        private static void Load(string file)
        {
            var j = JObject.Parse(File.ReadAllText(file));
            if ((string)j["format"] != "t2w-bz-music/1") throw new Exception("unexpected format " + (string)j["format"]);
            if (j["events"] is JObject ev)
                foreach (var kv in ev)
                    if (kv.Value is JObject d && (bool?)d["found"] == true) _is3D[kv.Key] = (bool?)d["is3D"] ?? false;
            foreach (JObject p in j["playlists"])
            {
                var pl = new Playlist
                {
                    Id = (string)p["biomeId"] ?? "", Asset = (string)p["asset"] ?? "",
                    Random = (string)p["playbackOrder"] == "Random",
                    FadeOut = (float?)p["fadeOutDuration"] ?? 10f, Transition = (float?)p["transitionDuration"] ?? 10f,
                };
                foreach (JObject t in p["tracks"]) { pl.Tracks.Add((string)t["path"]); pl.Locked.Add((bool?)t["startLocked"] ?? false); }
                if (pl.Id.Length > 0 && pl.Tracks.Count > 0) _playlists.Add(pl);
            }
            // BZ emitters with no biome prefix that SN's PlayerSounds also has (same event, no prefix) are SN's to play.
            var snShared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JObject s in j["snAmbienceEmitters"] ?? new JArray())
                if (string.IsNullOrEmpty((string)s["onlyInBiome"]) && (string)s["path"] != null) snShared.Add((string)s["path"]);
            foreach (JObject a in j["ambience"])
            {
                string prefix = (string)a["onlyInBiome"] ?? "", path = (string)a["path"];
                if (string.IsNullOrEmpty(path) || (prefix.Length == 0 && snShared.Contains(path))) continue;
                var pos = a["alienBasePosition"] as JArray;
                _amb.Add(new Amb
                {
                    Name = (string)a["gameObject"] ?? path, Path = path, Prefix = prefix,
                    Interior = (string)a["interiorState"] ?? "OnlyOutside", Always = (bool?)a["alwaysActive"] ?? false,
                    AlienBase = (bool?)a["passAlienBaseDistance"] ?? false, Meteor = (bool?)a["passMeteorIntensity"] ?? false,
                    AlienPos = pos != null && pos.Count == 3 ? new Vector3((float)pos[0], (float)pos[1], (float)pos[2] + BzScenes.ShiftZ) : Vector3.zero,
                    Is3D = _is3D.TryGetValue(path, out var d3) && d3,
                });
            }
        }

        // ---------------------------------------------------------------- SN emitters in the BZ half

        /// <summary>Prefix on SN's private FMODGameParams.UpdateParams (InvokeRepeating, 0.5 s). Only for SN's own
        /// PlayerSounds emitters with a biome prefix, and only where the region blend is at least MuteSnBiomeAmbienceFrom:
        /// stops the loop and skips the method. Everything else runs the original untouched.</summary>
        private static bool UpdateParamsPrefix(FMODGameParams __instance)
        {
            try
            {
                if (!_muteSn.Value || __instance == null || __instance.alwaysActive || string.IsNullOrEmpty(__instance.onlyInBiome)) return true;
                var p = Player.main;
                if (p == null || BzWeather.RegionBlend(p.transform.position) < _muteFrom.Value) return true;
                if (!IsSnPlayerEmitter(__instance)) return true;
                if (__instance.isPlaying) _snMuted++;
                __instance.isPlaying = false;
                var le = __instance.loopingEmitter;
                if (le != null && le.playing) le.Stop();
                return false;
            }
            catch { _hookErrors++; return true; }
        }

        private static bool IsSnPlayerEmitter(FMODGameParams c)
        {
            int id = c.GetInstanceID();
            if (_snEmitter.TryGetValue(id, out bool v)) return v;
            v = false;
            for (var t = c.transform; t != null; t = t.parent)
                if (t.name == "PlayerSounds" || t.GetComponent<Player>() != null) { v = true; break; }
            _snEmitter[id] = v;
            return v;
        }

        // ---------------------------------------------------------------- runner

        private sealed class Runner : MonoBehaviour
        {
            private void Update()
            {
                try { Tick(); }
                catch (Exception e)
                {
                    if (_tickErrors++ < 5) Plugin.Log.LogError("BzMusic: " + e);
                    StopAll();
                }
            }

            private void OnDestroy() { StopAll(); }
        }

        private static bool AudioReady()
        {
            if (_audioReady) return true;
            if (!RuntimeManager.IsInitialized) return false;
            try
            {
                if (_bzAudioReady != null) _audioReady = (bool)_bzAudioReady.GetValue(null);
                else _audioReady = BzAudio.Status.StartsWith("BzAudio: ready", StringComparison.Ordinal);
            }
            catch { _audioReady = BzAudio.Status.StartsWith("BzAudio: ready", StringComparison.Ordinal); }
            return _audioReady;
        }

        private static void Tick()
        {
            var player = Player.main;
            if (player == null || LargeWorld.main == null || !AudioReady())
            {
                if (_track.isValid() || _st != St.Silent || AnyAmb()) StopAll();
                return;
            }
            Vector3 pos = player.transform.position;
            _blend = BzWeather.RegionBlend(pos);
            _inBz = _blend > 0f;
            string biome = player.GetBiomeString() ?? "";
            _paused = _pauseInMenu.Value && (UWE.FreezeTime.ShouldPauseMusic() || UWE.FreezeTime.Contains(UWE.FreezeTime.Id.IngameMenu));

            if (_musicOn.Value) MusicTick(player, biome);
            else if (_track.isValid() || _st != St.Silent) StopMusic();

            if (_ambienceOn.Value)
            {
                if (Time.unscaledTime >= _nextAmbTick) { _nextAmbTick = Time.unscaledTime + 0.5f; AmbienceTick(player, biome, pos); }
                foreach (var a in _amb)
                {
                    if (!a.Playing || !a.Inst.isValid()) continue;
                    a.Inst.setVolume(_ambienceVolume.Value * _blend);
                    if (a.Is3D) a.Inst.set3DAttributes(pos.To3DAttributes());
                }
            }
            else if (AnyAmb()) StopAmbience();
        }

        // ---------------------------------------------------------------- music (BZ MusicManager rules)

        private static Playlist Find(string biome)
        {
            if (!_inBz || string.IsNullOrEmpty(biome)) return null;
            Playlist best = null;
            foreach (var p in _playlists)
                if (biome.StartsWith(p.Id, StringComparison.OrdinalIgnoreCase) && (best == null || best.Id.Length < p.Id.Length)) best = p;
            return best;
        }

        private static void MusicTick(Player player, string biome)
        {
            // BZ ignores empty biome strings (keeps the playlist); here leaving the BZ half means "no playlist".
            bool biomeChanged = biome != _biome, regionChanged = _wasInBz != _inBz;
            _biome = biome;
            _wasInBz = _inBz;
            if ((biomeChanged || regionChanged) && !(_inBz && biome.Length == 0)) // an empty biome keeps the playlist, as BZ
                OnPlaylist(Find(biome), biome);

            if (_track.isValid())
            {
                _track.setPaused(_paused);
                float snVol = 1f;
                if (_followSnMusicVolume.Value && _snMusicVolumeFn != null)
                    try { snVol = _snMusicVolumeFn(); } catch { _snMusicVolumeFn = null; }
                _track.setVolume(_musicVolume.Value * snVol * _blend);
                if (_trackHasFilter)
                    _track.setParameterByName("music_filter_type", player.IsInsideWalkable() ? 2f : !player.IsUnderwater() ? 1f : 0f);
            }
            if (_paused) return; // timers stand still while the music is paused

            _t += Time.unscaledDeltaTime;
            switch (_st)
            {
                case St.Silent:
                    if (_t > _silentEnd) { _silentEnd = 0f; BeginPlaying(); }
                    break;
                case St.Playing:
                    if (!TrackPlaying()) BeginPlaying();
                    break;
                case St.Transitioning:
                    if (_t > _nextAt)
                    {
                        StopTrack();
                        _cur = _next;
                        if (_cur != null) _cur.FirstPlay = true;
                        _next = null;
                        BeginSilence(_cur == null ? 5f : _cur.Transition);
                    }
                    break;
            }
        }

        private static bool _wasInBz, _trackHasFilter;

        private static bool HasParam(EventInstance inst, string name)
        {
            try { return inst.getDescription(out var d) == FMOD.RESULT.OK && d.getParameterDescriptionByName(name, out _) == FMOD.RESULT.OK; }
            catch { return false; }
        }

        private static void OnPlaylist(Playlist p, string biome)
        {
            string key = (p != null ? p.Id : "none") + "@" + _st;
            if (_log.Value && key != _lastPlaylistLog && (p != _cur || _st == St.Transitioning))
                Plugin.Log.LogInfo($"BzMusic: biome '{biome}' (blend {_blend:F2}) -> playlist {(p != null ? p.Id : "none")} (state {_st}, current {(_cur != null ? _cur.Id : "none")})");
            _lastPlaylistLog = key;
            switch (_st)
            {
                case St.Silent:
                    _cur = p;
                    break;
                case St.Playing:
                    if (_cur != p) BeginTransition(p);
                    break;
                case St.Transitioning:
                    if (_cur == p) { _next = null; _st = St.Playing; }
                    else BeginTransition(p);
                    break;
            }
        }

        private static void BeginTransition(Playlist p)
        {
            _next = p;
            _nextAt = _t + (_cur != null ? _cur.FadeOut : 1f);
            _st = St.Transitioning;
        }

        private static void BeginSilence(float seconds)
        {
            _silentEnd = _t + seconds;
            _st = St.Silent;
        }

        private static void BeginPlaying()
        {
            if (_cur == null) return; // stays Silent, as BZ's BeginPlaying with no playlist
            var avail = new List<int>();
            for (int i = 0; i < _cur.Tracks.Count; i++) if (!_cur.Locked[i]) avail.Add(i);
            if (avail.Count == 0) { BeginSilence(30f); return; }
            int pick = !_cur.Random && _cur.FirstPlay ? avail[0] : avail[UnityEngine.Random.Range(0, avail.Count)];
            _cur.FirstPlay = false;
            if (StartTrack(_cur.Tracks[pick])) _st = St.Playing;
            else BeginSilence(10f); // BZ would retry every frame; a missing event should not spin
        }

        private static bool StartTrack(string path)
        {
            StopTrack();
#pragma warning disable 618 // FMODUWE.GetEvent(string): path lookup, BZ paths resolved by BzAudio's PathToGUID postfix
            var inst = FMODUWE.GetEvent(path);
#pragma warning restore 618
            if (!inst.isValid())
            {
                if (_trackFailures++ < 20) Plugin.Log.LogWarning($"BzMusic: no FMOD event for {path} (BzAudio loaded music.bank?)");
                return false;
            }
            inst.setVolume(0f); // set properly on the next tick
            if (inst.start() != FMOD.RESULT.OK)
            {
                inst.release();
                _trackFailures++;
                return false;
            }
            _track = inst;
            _trackPath = path;
            _trackHasFilter = HasParam(inst, "music_filter_type");
            _tracksStarted++;
            if (_log.Value) Plugin.Log.LogInfo($"BzMusic: playlist {_cur?.Id} plays {path}");
            return true;
        }

        private static bool TrackPlaying()
        {
            if (!_track.isValid()) return false;
            _track.getPlaybackState(out var s);
            return s != PLAYBACK_STATE.STOPPED;
        }

        private static void StopTrack()
        {
            if (!_track.isValid()) return;
            _track.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
            _track.release();
            _track.clearHandle();
            _trackPath = "";
        }

        private static void StopMusic()
        {
            StopTrack();
            _cur = _next = null;
            _st = St.Silent;
            _silentEnd = 0f;
            _biome = "";
        }

        // ---------------------------------------------------------------- ambience (BZ FMODGameParams rules)

        private static void AmbienceTick(Player player, string biome, Vector3 pos)
        {
            bool inside = player.IsInsideWalkable();
            float meteor = -1f;
            foreach (var a in _amb)
            {
                bool on;
                switch (a.Interior)
                {
                    case "Always": on = true; break;
                    case "OnlyOutside": on = !inside; break;
                    case "OnlyInside": on = inside; break;
                    case "OnlyInSubOrBase": on = player.IsInSub() && player.currentWaterPark == null; break;
                    case "OnlyInSub": on = player.IsInSubmarine(); break;
                    case "OnlyInBase": on = player.IsInBase() && player.currentWaterPark == null; break;
                    default: on = false; break;
                }
                if (a.Prefix.Length > 0) on &= biome.StartsWith(a.Prefix, StringComparison.OrdinalIgnoreCase);
                on |= a.Always;
                on &= _inBz;

                if (on && !a.Playing && Time.unscaledTime >= a.RetryAt) StartAmb(a, pos);
                else if (!on && a.Playing) StopAmb(a);
                if (!a.Playing || !a.Inst.isValid()) continue;

                // BZ sets depth = player y; time/playerDamage/oxygenLeft/distance_to_entrance are not parameters of these
                // events or end at their defaults (checked offline: tools/extract_bz_music.py "events").
                if (a.HasDepth) a.Inst.setParameterByName("depth", pos.y);
                if (a.AlienBase) a.Inst.setParameterByName("alien_base_distance", (pos - a.AlienPos).magnitude);
                if (a.Meteor)
                {
                    if (meteor < 0f) meteor = MeteorIntensity();
                    a.Inst.setParameterByName("meteor_shower", meteor);
                }
                a.Inst.getPlaybackState(out var st);
                if (st == PLAYBACK_STATE.STOPPED) { StopAmb(a); a.RetryAt = Time.unscaledTime + 5f; }
            }
        }

        private static float MeteorIntensity()
        {
            try
            {
                if (_weatherCur?.GetValue(null) is float[] cur && cur.Length > 11) return Mathf.Clamp01(cur[11]); // BzWeather P.Meteor
            }
            catch { _weatherCur = null; }
            return 0f;
        }

        private static void StartAmb(Amb a, Vector3 pos)
        {
#pragma warning disable 618
            var inst = FMODUWE.GetEvent(a.Path);
#pragma warning restore 618
            if (!inst.isValid())
            {
                a.RetryAt = Time.unscaledTime + 10f;
                if (_ambFailures++ < 20) Plugin.Log.LogWarning($"BzMusic: no FMOD event for ambience {a.Name} ({a.Path})");
                return;
            }
            if (a.Is3D) inst.set3DAttributes(pos.To3DAttributes());
            inst.setVolume(_ambienceVolume.Value * _blend);
            a.HasDepth = HasParam(inst, "depth");
            a.AlienBase &= HasParam(inst, "alien_base_distance");
            a.Meteor &= HasParam(inst, "meteor_shower");
            if (a.HasDepth) inst.setParameterByName("depth", pos.y);
            if (inst.start() != FMOD.RESULT.OK) { inst.release(); _ambFailures++; a.RetryAt = Time.unscaledTime + 10f; return; }
            a.Inst = inst;
            a.Playing = true;
            _ambStarts++;
            if (_log.Value) Plugin.Log.LogInfo($"BzMusic: ambience {a.Name} on ({a.Path})");
        }

        private static void StopAmb(Amb a)
        {
            if (a.Inst.isValid())
            {
                a.Inst.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
                a.Inst.release();
                a.Inst.clearHandle();
            }
            a.Playing = false;
        }

        private static bool AnyAmb()
        {
            foreach (var a in _amb) if (a.Playing) return true;
            return false;
        }

        private static void StopAmbience()
        {
            foreach (var a in _amb) if (a.Playing) StopAmb(a);
        }

        private static void StopAll()
        {
            try { StopMusic(); } catch { }
            try { StopAmbience(); } catch { }
        }
    }
}
