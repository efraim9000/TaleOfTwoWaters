using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's sky look and weather for the Below Zero half of the merged world. The Subnautica half stays
    /// vanilla: every effect is scaled by a region blend that is 0 south of BlendStartZ and 1 north of BlendEndZ
    /// (smoothstep across the transition band, world z 2048..2112 by default).
    ///
    /// Data: data/bz_weather/bz_weather.json from tools/extract_bz_weather.py (BZ resources.assets weather assets,
    /// BZ Main scene WeatherManager / VFXWeatherManager / uSkyManager / uSkyLight, and the BZ WeatherTrigger volumes).
    ///
    /// Weather (own implementation of BZ's model, see docs/FACTS.md "BZ weather"): a weather profile is chosen by
    /// the trigger volume the player is in (highest priority, else BZ's default profile), a timeline of events is
    /// drawn from the profile's set tunings (weighted by relativeChance, durations min..max, danger level moving one
    /// step at a time), each event's parameters get BZ's +-variance, and events cross-fade over BZ's blendDuration.
    /// Effects in SN: sky fog density/colour, BZ's foggy sun colour, overcast dimming, SN's own skydome clouds and
    /// lightning (VFXWeatherManager on x_Skydome), and snow / rain / hail / mist built in code (mesh billboards; BZ's
    /// PAParticleField does not exist in SN).
    ///
    /// Storms ([BzWeather] NativeVfx, StormVfx below): BZ's own lightning and hail ParticleSystems, copied offline from
    /// BZ's Main scene into data/bz_weather/bz_storm_vfx.bundle (tools/extract_bz_storm_vfx.py) and driven as BZ's
    /// VFXWeatherManager / VFXHailController do. While they run, the code-built hail, the sky flash and SN's skydome
    /// bolts are off; they stay as the fallback when the native systems fail to load. The same bundle carries BZ's meteor
    /// shower ([BzWeather] Meteors; xMeteorShower driven as VFXMeteorController, close-up strikes from BZ's
    /// xMeteorCloseUp prefab loaded through the BZ catalog and moved as VFXMeteor does).
    ///
    /// Sounds ([BzWeather] StormSounds, StormSounds below): BZ's thunder, close-strike and ground-hit one-shots, the wind,
    /// hail and meteor loops and the meteor whoosh/impacts, BZ event paths resolved through BzAudio.
    ///
    /// Sky: uSkyManager / uSkyLight values lerp from SN's live values towards BZ's (sun size and path, scattering,
    /// exposure, night colours, cloud shading, light and ambient gradients).
    ///
    /// Hooks (verified in decomp/sn; all additive, main thread, wrapped in try/catch):
    ///   uSkyManager.Update        prefix (sky fields)  + postfix (_SkyFogColor global)
    ///   uSky.uSkyLight.Update     prefix (sun/moon intensity) + postfix (sun colour, ambient globals, lightning flash)
    ///   WeatherManager.Update     postfix (SN's skydome rain/wind/lightning scalars; SN writes them every frame)
    /// </summary>
    public static class BzWeather
    {
        // ---------------- public API ----------------

        /// <summary>0 in the Subnautica half, 1 in the Below Zero half, smoothstep across the transition band.</summary>
        public static float RegionBlend(Vector3 pos)
        {
            float a = _startZ != null ? _startZ.Value : 2048f, b = _endZ != null ? _endZ.Value : 2112f;
            if (b <= a) return pos.z >= a ? 1f : 0f;
            float t = Mathf.Clamp01((pos.z - a) / (b - a));
            return t * t * (3f - 2f * t);
        }

        /// <summary>Outdoor air temperature (°C, before wind chill) from the current BZ weather event. NaN where the
        /// region blend is 0 (no opinion). In the band it lerps from [BzWeather] SnAirTemperature.</summary>
        public static float AirTemperature(Vector3 pos)
        {
            if (!_weatherOn || !_loaded) return float.NaN;
            float b = RegionBlend(pos);
            if (b <= 0f) return float.NaN;
            return Mathf.Lerp(_snAir.Value, _cur[P.Temperature], b);
        }

        /// <summary>Wind speed in BZ's unit (WeatherParameters.windSpeed, mph), scaled by the region blend. NaN = no opinion.</summary>
        public static float WindSpeed(Vector3 pos)
        {
            if (!_weatherOn || !_loaded) return float.NaN;
            float b = RegionBlend(pos);
            if (b <= 0f) return float.NaN;
            return _cur[P.WindSpeed] * b;
        }

        /// <summary>BZ's feels-like temperature (standard wind-chill index on the air temperature and BZ's wind speed
        /// parameter, as WeatherManager.GetFeelsLikeTemperature). NaN where the region blend is 0.</summary>
        public static float FeelsLikeAirTemperature(Vector3 pos)
        {
            float t = AirTemperature(pos);
            if (float.IsNaN(t)) return t;
            float w = WindSpeed(pos);
            if (float.IsNaN(w) || w <= 0f) return t;
            float p = Mathf.Pow(w, 0.16f);
            return 13.12f + 0.6215f * t - 11.37f * p + 0.3965f * t * p;
        }

        /// <summary>Wind force in m/s at the player (BZ WeatherManager.windForce), scaled by the region blend.</summary>
        public static Vector3 WindForce => _windForce;

        public static string ActiveProfile => _profile != null ? _profile.Name : "";
        public static string ActiveEvent => _target != null ? _target.Event.Id : "";

        public static string Status
        {
            get
            {
                try { return BuildStatus(); }
                catch (Exception e) { return "BzWeather: status failed: " + e.Message; }
            }
        }

        // ---------------- configuration ----------------

        private static ConfigEntry<float> _startZ, _endZ, _durationScale, _badFreq, _fogScale, _overcastDim, _exposureScale,
            _snAir, _cloudScale, _lightningScale, _mistScale;
        private static ConfigEntry<int> _maxSnow;
        private static ConfigEntry<bool> _precip, _skydomeClouds, _skydomePrecip, _lightning, _blendAmbient, _wireTemp, _nativeVfx,
            _stormSounds, _meteors;
        private static Transform _runnerTransform;
        private static ConfigEntry<string> _forceEvent, _forceProfile;

        private static bool _weatherOn, _skyOn, _loaded;
        private static string _dataFile, _loadError;
        private static readonly List<string> Hooks = new List<string>();
        private static int _errors;
        private static string _lastError;

        public static void Apply(Harmony harmony, ConfigFile cfg, string dataFile, bool weather, bool sky)
        {
            _dataFile = dataFile;
            const string S = "BzWeather";
            _startZ = cfg.Bind(S, "BlendStartZ", 2048f, "World z where Below Zero's sky/weather start to blend in (0 south of it).");
            _endZ = cfg.Bind(S, "BlendEndZ", 2112f, "World z where Below Zero's sky/weather are fully on.");
            _durationScale = cfg.Bind(S, "EventDurationScale", 1f, "Multiplier on BZ's weather event durations (WeatherProfile set tunings, seconds).");
            _badFreq = cfg.Bind(S, "BadWeatherFrequency", 1f, "Weight multiplier for Dangerous/Extreme weather sets (BZ game option BadWeatherFrequencyModifier).");
            _fogScale = cfg.Bind(S, "FogScale", 1f, "Multiplier on the weather fog added to Subnautica's sky fog density (_SkyFogDensity).");
            _mistScale = cfg.Bind(S, "MistScale", 1f, "Opacity multiplier of the mist / blowing-snow billboards. 0 = off.");
            _overcastDim = cfg.Bind(S, "OvercastSunDim", 0.35f, "How much full cloud cover dims the sun (0 = never, 1 = fully).");
            _exposureScale = cfg.Bind(S, "SkyExposureScale", 1f, "Multiplier on BZ's uSkyManager.Exposure when blended in.");
            _snAir = cfg.Bind(S, "SnAirTemperature", 25f, "Air temperature (°C) assumed on the Subnautica side of the band, for AirTemperature().");
            _cloudScale = cfg.Bind(S, "SkydomeCloudScale", 0.8f, "Subnautica skydome cloud amount (VFXWeatherManager.cloudScalar) at full BZ cloud cover.");
            _lightningScale = cfg.Bind(S, "LightningScale", 0.25f, "Subnautica skydome lightning rate (lightningsScalar) per unit of BZ lightningIntensity.");
            _maxSnow = cfg.Bind(S, "MaxSnowParticles", 3000, "Snow flakes at intensity 1 (rain uses 80 %, hail 25 %).");
            _precip = cfg.Bind(S, "Precipitation", true, "Snow, rain, hail and mist billboards around the camera.");
            _skydomeClouds = cfg.Bind(S, "SkydomeClouds", true, "Drive Subnautica's skydome clouds (x_Skydome) from BZ cloud cover.");
            _skydomePrecip = cfg.Bind(S, "SkydomePrecipitation", false, "Also drive Subnautica's own skydome rain/snow/hail prefabs (x_Rain_01, x_Snow_01, xHail).");
            _lightning = cfg.Bind(S, "Lightning", true, "Lightning: skydome bolts plus a sky flash during electric storms.");
            _blendAmbient = cfg.Bind(S, "BlendAmbient", true, "Blend uSkyLight ambient colours towards BZ's (keeps SN's ambient strength).");
            _wireTemp = cfg.Bind(S, "DriveTemperature", true, "Feed air temperature and wind into BzTemperature (AirTemperatureOverride / WindSpeedOverride).");
            _forceEvent = cfg.Bind(S, "ForceEvent", "", "Debug: weatherId or asset name of a BZ weather event to hold (e.g. Blizzard, SnowStorm). Empty = timeline.");
            _forceProfile = cfg.Bind(S, "ForceProfile", "", "Debug: BZ weather profile name to use everywhere in the region. Empty = trigger volumes.");
            _nativeVfx = cfg.Bind(S, "NativeVfx", true, "Use Below Zero's own lightning and hail particle systems (data/bz_weather/bz_storm_vfx.bundle " +
                "from tools/extract_bz_storm_vfx.py; materials load through BzAddressables). When they fail to load, the code-built hail and the " +
                "sky flash / skydome bolts stay in use.");
            _stormSounds = cfg.Bind(S, "StormSounds", true, "Below Zero's weather sounds in the Below Zero half, played as BZ's VFXWeatherManager does: " +
                "thunder for each lightning strike (plus close-strike and ground-hit sounds), the wind loop driven by wind speed, the hail loop, " +
                "the meteor-shower loop and the close-up meteor whoosh/impacts. Needs [Systems] BzAudio (BZ's FMOD banks). Volume follows the region blend.");
            _meteors = cfg.Bind(S, "Meteors", true, "Below Zero's meteor shower (xMeteorShower particle systems from bz_storm_vfx.bundle, plus BZ's " +
                "xMeteorCloseUp strikes at high intensity), driven by the weather's meteorIntensity as BZ's VFXMeteorController does.");

            if (!File.Exists(dataFile))
            {
                _loadError = dataFile + " missing (run tools/extract_bz_weather.py --out <plugin>/data/bz_weather)";
                Plugin.Log.LogError("BzWeather: " + _loadError + "; disabled.");
                return;
            }
            try { Load(dataFile); _loaded = true; }
            catch (Exception e)
            {
                _loadError = "data unreadable: " + e.Message;
                Plugin.Log.LogError("BzWeather: " + e);
                return;
            }
            _weatherOn = weather;
            _skyOn = sky;

            if (sky || weather)
            {
                Patch(harmony, typeof(uSkyManager), "Update", nameof(SkyManagerPrefix), nameof(SkyManagerPostfix));
                Patch(harmony, typeof(uSky.uSkyLight), "Update", nameof(SkyLightPrefix), nameof(SkyLightPostfix));
            }
            if (weather)
                Patch(harmony, typeof(WeatherManager), "Update", null, nameof(SnWeatherManagerPostfix));

            var go = new GameObject("T2W_BzWeather");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave; // SN's SceneCleaner destroys visible root objects on game start
            _runnerTransform = go.transform;
            go.AddComponent<Runner>();
            if (weather) { StormVfx.Init(Path.GetDirectoryName(dataFile)); StormSounds.Init(Path.GetDirectoryName(dataFile)); }
            Plugin.Log.LogInfo($"BzWeather: on (weather {weather}, sky {sky}); {Profiles.Count} profiles, {Sets.Count} sets, " +
                               $"{Events.Count} events, {Volumes.Count} trigger volumes; hooks: {string.Join(", ", Hooks)}");
        }

        private static void Patch(Harmony h, Type t, string method, string prefix, string postfix)
        {
            var m = AccessTools.Method(t, method);
            if (m == null) { Plugin.Log.LogWarning($"BzWeather: {t.Name}.{method} not found; that part is off."); return; }
            h.Patch(m, prefix: prefix != null ? new HarmonyMethod(typeof(BzWeather), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(BzWeather), postfix) : null);
            Hooks.Add($"{t.Name}.{method}" + (prefix != null ? " pre" : "") + (postfix != null ? " post" : ""));
        }

        private static void Fail(string where, Exception e)
        {
            _errors++;
            _lastError = where + ": " + e.Message;
            if (_errors <= 5) Plugin.Log.LogError("BzWeather " + where + ": " + e);
        }

        // ---------------- data ----------------

        private static class P
        {
            public const int Temperature = 0, WindSpeed = 1, WindDir = 2, CloudCoverage = 3, FogDensity = 4, FogHeight = 5,
                Smokiness = 6, Snow = 7, Rain = 8, Hail = 9, Lightning = 10, Meteor = 11, Aurora = 12, Count = 13;
            public static readonly string[] Names = { "temperature", "windSpeed", "windDir", "cloudCoverage", "fogDensity", "fogHeight",
                "smokinessIntensity", "snowIntensity", "rainIntensity", "hailIntensity", "lightningIntensity", "meteorIntensity",
                "auroraBorealisIntensity" };
            public static readonly float[] Min = { -80f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };
            public static readonly float[] Max = { 40f, 75f, 360f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f };
        }

        private sealed class EventDef { public string Name, Id; public float[] Base = new float[P.Count], Var = new float[P.Count]; }
        private sealed class SetDef { public string Name; public int Danger; public List<EventDef> Events = new List<EventDef>(); }
        private sealed class Tuning { public SetDef Set; public float Min, Max; public int Chance; }
        private sealed class Profile { public string Name; public List<Tuning> Tunings = new List<Tuning>(); }
        private sealed class Volume
        {
            public string Name, Source; public int Priority; public Profile Profile;
            public Vector3 Center, Half; public Quaternion InvRot;
            public bool Contains(Vector3 p)
            {
                var l = InvRot * (p - Center);
                return Mathf.Abs(l.x) <= Half.x && Mathf.Abs(l.y) <= Half.y && Mathf.Abs(l.z) <= Half.z;
            }
        }

        private sealed class SkyLook
        {
            public float Exposure, Rayleigh, Mie, Anisotropy, SunSize, SunMaxAngle, NorthPole, SunDirection, StarIntensity, MoonSize,
                CloudNight, CloudAtten, CloudAlpha, SunColorMul, SkyColorMul, CloudScatMul, CloudScatExp, SkyFogDensity,
                SunIntensity, MoonIntensity, AmbientLight;
            public Color SkyTint, Ground, NightHorizon, MoonInner, MoonOuter;
            public Vector3 Wavelengths;
            public Gradient SkyFogColor, LightColor, FoggyLightColor;
            public uSky.uSkyAmbient Ambient;
        }

        private static readonly Dictionary<string, EventDef> Events = new Dictionary<string, EventDef>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, SetDef> Sets = new Dictionary<string, SetDef>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Profile> Profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<Volume> Volumes = new List<Volume>();
        private static Profile _defaultProfile;
        private static float _blendDuration = 10f, _zShift = 4160f;
        private static SkyLook _bzSky;
        private static float _bzMinFog = 1e-5f, _bzMaxFog = 25f, _bzCloseThreshold = 100f;

        private static void Load(string file)
        {
            var j = JObject.Parse(File.ReadAllText(file));
            _zShift = (float?)j["zShift"] ?? 4160f;
            foreach (JObject e in j["events"])
            {
                var d = new EventDef { Name = (string)e["name"], Id = (string)e["weatherId"] };
                for (int i = 0; i < P.Count; i++)
                {
                    d.Base[i] = (float?)e["parameters"]?[P.Names[i]] ?? 0f;
                    d.Var[i] = (float?)e["variance"]?[P.Names[i]] ?? 0f;
                }
                Events[d.Name] = d;
            }
            foreach (JObject s in j["sets"])
            {
                var d = new SetDef { Name = (string)s["name"], Danger = DangerOf(s["dangerLevel"]) };
                foreach (var n in s["events"])
                    if (n.Type == JTokenType.String && Events.TryGetValue((string)n, out var ev)) d.Events.Add(ev);
                if (d.Events.Count > 0) Sets[d.Name] = d;
            }
            foreach (JObject p in j["profiles"])
            {
                var d = new Profile { Name = (string)p["name"] };
                foreach (JObject t in p["setTunings"])
                {
                    var sn = (string)t["set"];
                    if (sn == null || !Sets.TryGetValue(sn, out var set)) continue;
                    d.Tunings.Add(new Tuning { Set = set, Min = (float)t["minTime"], Max = (float)t["maxTime"], Chance = (int)t["relativeChance"] });
                }
                if (d.Tunings.Count > 0) Profiles[d.Name] = d;
            }
            var wm = j["weatherManager"] as JObject;
            if (wm != null)
            {
                var def = (string)wm["defaultWeatherProfile"];
                if (def != null) Profiles.TryGetValue(def, out _defaultProfile);
                _blendDuration = Mathf.Max(0.5f, (float?)wm["blendDuration"] ?? 10f);
            }
            if (_defaultProfile == null) Profiles.TryGetValue("DefaultWeatherProfile", out _defaultProfile);
            if (_defaultProfile == null) _defaultProfile = Profiles.Values.FirstOrDefault();
            if (_defaultProfile == null) throw new InvalidDataException("no usable weather profile");

            foreach (JObject v in j["triggerVolumes"] ?? new JArray())
            {
                var pn = v["weatherProfile"]?.Type == JTokenType.String ? (string)v["weatherProfile"] : null;
                if (pn == null || !Profiles.TryGetValue(pn, out var prof)) continue;
                var pos = V3(v["position"]); pos.z += _zShift;
                var rot = Q(v["rotation"]);
                var scl = V3(v["scale"]);
                var c = Vector3.Scale(V3(v["center"]), scl);
                var size = Vector3.Scale(V3(v["size"]), scl);
                Volumes.Add(new Volume
                {
                    Name = (string)v["name"], Source = (string)v["source"], Priority = (int?)v["priority"] ?? 0, Profile = prof,
                    Center = pos + rot * c, Half = new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z)) * 0.5f,
                    InvRot = Quaternion.Inverse(rot),
                });
            }

            var vfx = j["vfxWeatherManager"] as JObject;
            if (vfx != null)
            {
                _bzMinFog = (float?)vfx["minFogDensity"] ?? _bzMinFog;
                _bzMaxFog = (float?)vfx["maxFogDensity"] ?? _bzMaxFog;
                _bzCloseThreshold = (float?)vfx["lightningCloseDistanceThreshold"] ?? _bzCloseThreshold;
            }
            var us = j["uSkyManager"] as JObject;
            var ul = j["uSkyLight"] as JObject;
            if (us != null && ul != null)
            {
                _bzSky = new SkyLook
                {
                    Exposure = F(us, "Exposure"), Rayleigh = F(us, "RayleighScattering"), Mie = F(us, "MieScattering"),
                    Anisotropy = F(us, "SunAnisotropyFactor"), SunSize = F(us, "SunSize"), SunMaxAngle = F(us, "sunMaxAngle"),
                    NorthPole = F(us, "NorthPoleOffset"), SunDirection = F(us, "SunDirection"), StarIntensity = F(us, "StarIntensity"),
                    MoonSize = F(us, "MoonSize"), CloudNight = F(us, "cloudNightBrightness"), CloudAtten = F(us, "cloudsAttenuation"),
                    CloudAlpha = F(us, "cloudsAlphaSaturation"), SunColorMul = F(us, "sunColorMultiplier"), SkyColorMul = F(us, "skyColorMultiplier"),
                    CloudScatMul = F(us, "cloudsScatteringMultiplier"), CloudScatExp = F(us, "cloudsScatteringExponent"),
                    SkyFogDensity = F(us, "skyFogDensity"),
                    SkyTint = C(us["SkyTint"]), Ground = C(us["m_GroundColor"]), NightHorizon = C(us["NightHorizonColor"]),
                    MoonInner = C(us["MoonInnerCorona"]), MoonOuter = C(us["MoonOuterCorona"]), Wavelengths = V3(us["Wavelengths"]),
                    SkyFogColor = G(us["skyFogColor"]),
                    SunIntensity = F(ul, "SunIntensity"), MoonIntensity = F(ul, "MoonIntensity"), AmbientLight = F(ul, "ambientLight"),
                    LightColor = G(ul["LightColor"]), FoggyLightColor = G(ul["FoggyLightColor"] ?? ul["LightColor"]),
                    Ambient = new uSky.uSkyAmbient
                    {
                        SkyColor = G(ul["Ambient"]["SkyColor"]), EquatorColor = G(ul["Ambient"]["EquatorColor"]),
                        GroundColor = G(ul["Ambient"]["GroundColor"]),
                    },
                };
            }
        }

        private static int DangerOf(JToken t)
        {
            if (t == null) return 0;
            if (t.Type == JTokenType.Integer) return (int)t;
            switch (((string)t ?? "").ToLowerInvariant()) { case "mild": return 1; case "dangerous": return 2; case "extreme": return 3; default: return 0; }
        }

        private static float F(JObject o, string k) => (float?)o[k] ?? 0f;
        private static Vector3 V3(JToken t) { var a = (JArray)t; return new Vector3((float)a[0], (float)a[1], (float)a[2]); }
        private static Quaternion Q(JToken t)
        {
            if (!(t is JArray a) || a.Count < 4) return Quaternion.identity;
            var q = new Quaternion((float)a[0], (float)a[1], (float)a[2], (float)a[3]);
            float n = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            return n > 1e-4f ? new Quaternion(q.x / n, q.y / n, q.z / n, q.w / n) : Quaternion.identity;
        }
        private static Color C(JToken t) { var a = (JArray)t; return new Color((float)a[0], (float)a[1], (float)a[2], a.Count > 3 ? (float)a[3] : 1f); }
        private static Gradient G(JToken t)
        {
            var g = new Gradient();
            if (t == null) return g;
            var ck = ((JArray)t["colorKeys"]).Select(k => new GradientColorKey(new Color((float)k["c"][0], (float)k["c"][1], (float)k["c"][2]), (float)k["t"])).ToArray();
            var ak = ((JArray)t["alphaKeys"]).Select(k => new GradientAlphaKey((float)k["a"], (float)k["t"])).ToArray();
            if (ck.Length == 0) ck = new[] { new GradientColorKey(Color.white, 0f) };
            if (ak.Length == 0) ak = new[] { new GradientAlphaKey(1f, 0f) };
            g.SetKeys(ck, ak);
            g.mode = (int?)t["mode"] == 1 ? GradientMode.Fixed : GradientMode.Blend;
            return g;
        }

        // ---------------- weather simulation ----------------

        private sealed class Node { public EventDef Event; public SetDef Set; public float Start, Duration; public float[] Params = new float[P.Count]; public float End => Start + Duration; }

        private static readonly System.Random Rng = new System.Random();
        private static readonly List<Node> Timeline = new List<Node>();
        private static Profile _profile;
        private static Volume _volume;
        private static Node _target;
        private static readonly float[] _prev = new float[P.Count], _cur = new float[P.Count];
        private static float _xfade = 1f, _nextProfileCheck;
        private static Vector3 _windForce, _windRaw;
        private static string _forcedEventApplied = "";

        private static float RandRange(float a, float b) => a + (float)Rng.NextDouble() * (b - a);

        private static int Weight(Tuning t) => (int)(t.Chance * 1000 * (t.Set.Danger >= 2 ? Mathf.Max(0f, _badFreq.Value) : 1f));

        private static Tuning Pick(List<Tuning> from)
        {
            int total = 0;
            foreach (var t in from) total += Weight(t);
            if (total <= 0) return from.Count > 0 ? from[Rng.Next(from.Count)] : null;
            int r = Rng.Next(total), acc = 0;
            foreach (var t in from) { acc += Weight(t); if (r < acc) return t; }
            return from[from.Count - 1];
        }

        private static Tuning PickFirst(Profile p, int danger)
        {
            var c = p.Tunings.Where(t => t.Set.Danger == danger).ToList();
            return Pick(c.Count > 0 ? c : p.Tunings);
        }

        // Next event: the danger level moves to the nearest level above or below that the profile has.
        private static Tuning PickNext(Profile p, int danger)
        {
            int up = danger + 1; while (up <= 3 && !p.Tunings.Any(t => t.Set.Danger == up)) up++;
            int down = danger - 1; while (down >= 0 && !p.Tunings.Any(t => t.Set.Danger == down)) down--;
            var c = p.Tunings.Where(t => t.Set.Danger == up || t.Set.Danger == down).ToList();
            return c.Count > 0 ? Pick(c) : PickFirst(p, danger);
        }

        private static Node MakeNode(EventDef ev, SetDef set, float start, float duration)
        {
            var n = new Node { Event = ev, Set = set, Start = start, Duration = duration };
            for (int i = 0; i < P.Count; i++)
                n.Params[i] = Mathf.Clamp(ev.Base[i] + RandRange(-ev.Var[i], ev.Var[i]), P.Min[i], P.Max[i]);
            return n;
        }

        private static void Extend(float now)
        {
            if (_profile == null) return;
            int guard = 0;
            while ((Timeline.Count < 4 || Timeline[Timeline.Count - 1].End - now < 600f) && guard++ < 64)
            {
                var last = Timeline.Count > 0 ? Timeline[Timeline.Count - 1] : null;
                var t = last == null ? PickFirst(_profile, _target != null ? _target.Set?.Danger ?? 0 : 0) : PickNext(_profile, last.Set.Danger);
                if (t == null) return;
                float dur = Mathf.Max(5f, RandRange(t.Min, t.Max) * Mathf.Max(0.05f, _durationScale.Value));
                var ev = t.Set.Events[Rng.Next(t.Set.Events.Count)];
                Timeline.Add(MakeNode(ev, t.Set, last?.End ?? now, dur));
            }
        }

        private static void SetTarget(Node n, bool crossfade)
        {
            if (_target == null || !crossfade) Array.Copy(n.Params, _cur, P.Count);
            Array.Copy(_cur, _prev, P.Count);
            _target = n;
            _xfade = crossfade ? 0f : 1f;
        }

        private static void ActivateProfile(Profile p, Volume v, float now)
        {
            _profile = p;
            _volume = v;
            _forcedEventApplied = "";
            Timeline.Clear();
            Extend(now);
            if (Timeline.Count > 0) SetTarget(Timeline[0], true);
        }

        private static Vector3 PlayerPos()
        {
            try
            {
                if (Player.main != null) return Player.main.transform.position;
                var cam = MainCamera.camera;
                if (cam != null) return cam.transform.position;
            }
            catch { }
            return Vector3.zero;
        }

        private static void Simulate(Vector3 pos, float now, float dt)
        {
            if (now >= _nextProfileCheck || _profile == null)
            {
                _nextProfileCheck = now + 1f;
                Profile want = null; Volume wv = null;
                if (!string.IsNullOrEmpty(_forceProfile.Value)) Profiles.TryGetValue(_forceProfile.Value.Trim(), out want);
                if (want == null)
                {
                    foreach (var v in Volumes)
                        if ((wv == null || v.Priority > wv.Priority) && v.Contains(pos)) wv = v;
                    want = wv != null ? wv.Profile : _defaultProfile;
                }
                if (want != _profile) ActivateProfile(want, wv, now);
                else _volume = wv;
            }

            var forced = (_forceEvent.Value ?? "").Trim();
            if (forced.Length > 0)
            {
                if (!string.Equals(forced, _forcedEventApplied, StringComparison.OrdinalIgnoreCase))
                {
                    var ev = Events.Values.FirstOrDefault(e => string.Equals(e.Id, forced, StringComparison.OrdinalIgnoreCase) ||
                                                               string.Equals(e.Name, forced, StringComparison.OrdinalIgnoreCase));
                    if (ev != null)
                    {
                        var set = Sets.Values.FirstOrDefault(s => s.Events.Contains(ev));
                        SetTarget(MakeNode(ev, set, now, float.MaxValue / 4f), true);
                        _forcedEventApplied = forced;
                    }
                }
            }
            else
            {
                if (_forcedEventApplied.Length > 0) { _forcedEventApplied = ""; Timeline.Clear(); }
                while (Timeline.Count > 0 && now >= Timeline[0].End) Timeline.RemoveAt(0);
                if (Timeline.Count < 4) Extend(now);
                if (Timeline.Count > 0 && (_target == null || _target != Timeline[0]))
                {
                    bool same = _target != null && _target.Event == Timeline[0].Event;
                    if (same)
                    {
                        // BZ only re-targets when the weather id changes: keep the running parameters
                        Array.Copy(_target.Params, Timeline[0].Params, P.Count);
                        _target = Timeline[0];
                    }
                    else SetTarget(Timeline[0], true);
                }
            }

            if (_target != null)
            {
                _xfade = Mathf.Clamp01(_xfade + dt / _blendDuration);
                for (int i = 0; i < P.Count; i++) _cur[i] = Mathf.Lerp(_prev[i], _target.Params[i], _xfade);
            }
        }

        // ---------------- runner ----------------

        private static float _b;            // region blend at the camera / player this frame
        private static Vector3 _pos;

        private sealed class Runner : MonoBehaviour
        {
            private void Update()
            {
                try { Tick(); }
                catch (Exception e) { Fail("Update", e); }
            }

            private void LateUpdate()
            {
                try { Late(); }
                catch (Exception e) { Fail("LateUpdate", e); }
            }
        }

        private static float _wiredCheck;
        private static bool _wired;

        private static void Tick()
        {
            if (!_loaded) return;
            float now = Time.time, dt = Time.deltaTime;
            _pos = PlayerPos();
            var cam = MainCamera.camera;
            var camPos = cam != null ? cam.transform.position : _pos;
            _b = RegionBlend(camPos);
            if (_weatherOn)
            {
                Simulate(_pos, now, dt);
                float wb = RegionBlend(_pos);
                // BZ WeatherManager.windForce: windSpeed (mph) * 0.44704 along (cos windDir, 0, sin windDir)
                float rad = _cur[P.WindDir] * Mathf.Deg2Rad, ms = _cur[P.WindSpeed] * 0.44704f;
                _windRaw = new Vector3(Mathf.Cos(rad) * ms, 0f, Mathf.Sin(rad) * ms);
                _windForce = _windRaw * wb;
                StormVfx.Tick();
                UpdateLightningFlash(dt);
            }
            if (!_wired && _wireTemp.Value && _weatherOn && Time.realtimeSinceStartup >= _wiredCheck)
            {
                _wiredCheck = Time.realtimeSinceStartup + 5f;
                WireTemperature();
            }
        }

        private static void Late()
        {
            if (!_loaded || !_weatherOn) return;
            var cam = MainCamera.camera;
            var v = Visible();
            StormVfx.Late(cam, _b, v);
            try { StormSounds.Update(cam, _b, v); }
            catch (Exception e) { Fail("storm sounds", e); }
            Precip.Update(cam, _b, v);
            Skydome.Apply(_b, v);
        }

        private static readonly float[] _vis = new float[P.Count];

        /// <summary>Weather values for visuals: BZ fades fog, fog height, hail and smokiness to 0 (meteors capped at 0.84)
        /// inside weather-free volumes over WeatherManager.weatherFreeBlendDuration; BzIndoors supplies that fade.</summary>
        private static float[] Visible()
        {
            Array.Copy(_cur, _vis, P.Count);
            float s = 0f;
            try { s = BzIndoors.CameraShelter01; } catch { }
            if (s > 0f)
            {
                _vis[P.FogDensity] = Mathf.Lerp(_cur[P.FogDensity], 0f, s);
                _vis[P.FogHeight] = Mathf.Lerp(_cur[P.FogHeight], 0f, s);
                _vis[P.Hail] = Mathf.Lerp(_cur[P.Hail], 0f, s);
                _vis[P.Smokiness] = Mathf.Lerp(_cur[P.Smokiness], 0f, s);
                _vis[P.Meteor] = Mathf.Lerp(_cur[P.Meteor], Mathf.Min(_cur[P.Meteor], 0.84f), s);
            }
            return _vis;
        }

        private static string _wiredTo = "no";

        private static void WireTemperature()
        {
            var t = AccessTools.TypeByName("TaleOfTwoWaters.BzTemperature");
            if (t == null) return;
            int n = 0;
            var air = t.GetField("AirTemperatureOverride", BindingFlags.Public | BindingFlags.Static);
            if (air != null && air.FieldType == typeof(Func<Vector3, float>) && air.GetValue(null) == null)
            { air.SetValue(null, (Func<Vector3, float>)AirTemperature); n++; }
            var wind = t.GetField("WindSpeedOverride", BindingFlags.Public | BindingFlags.Static);
            if (wind != null && wind.FieldType == typeof(Func<Vector3, float>) && wind.GetValue(null) == null)
            { wind.SetValue(null, (Func<Vector3, float>)WindSpeed); n++; }
            _wired = true;
            _wiredTo = n > 0 ? $"BzTemperature ({n} hooks)" : "BzTemperature hooks already set by someone else";
            Plugin.Log.LogInfo("BzWeather: temperature wiring: " + _wiredTo);
        }

        // ---------------- lightning flash ----------------

        private static float _flash, _nextFlash = -1f, _flashT;

        private static void UpdateLightningFlash(float dt)
        {
            float li = _cur[P.Lightning] * _b;
            // BZ's own lightning (StormVfx) lights the sky with its glowLight; the flash is only the fallback.
            if (!_lightning.Value || li < 0.05f || !MiscFlashes() || StormVfx.LightningActive) { _flash = 0f; _nextFlash = -1f; return; }
            if (_nextFlash < 0f) _nextFlash = Time.time + RandRange(Mathf.Lerp(10f, 2f, li), Mathf.Lerp(20f, 6f, li));
            if (Time.time >= _nextFlash) { _flashT = 0f; _nextFlash = -1f; StormSounds.FallbackThunder(); }
            if (_flashT < 0.6f)
            {
                _flashT += dt;
                // double pulse
                float a = Mathf.Exp(-_flashT * 18f), b2 = _flashT > 0.18f ? Mathf.Exp(-(_flashT - 0.18f) * 12f) * 0.7f : 0f;
                _flash = Mathf.Clamp01(a + b2) * li;
            }
            else _flash = 0f;
        }

        private static bool MiscFlashes()
        {
            try { return MiscSettings.flashes; } catch { return true; }
        }

        // ---------------- sky ----------------

        private sealed class SnSky
        {
            public float Exposure, Rayleigh, Mie, Anisotropy, SunSize, SunMaxAngle, NorthPole, SunDirection, StarIntensity, MoonSize,
                CloudNight, CloudAtten, CloudAlpha, SunColorMul, SkyColorMul, CloudScatMul, CloudScatExp, SkyFogDensity;
            public Color SkyTint, Ground, NightHorizon, MoonInner, MoonOuter;
            public Vector3 Wavelengths;
            public float SunIntensity, MoonIntensity; public bool HaveLight;
        }

        private static uSkyManager _skyOwner;
        private static SnSky _sn;
        private static float _appliedB = -1f, _appliedFog = -1f, _nextConst;
        private static bool _skyTouched;
        private static MethodInfo _starMatGetter;
        private static float _lastFogDensity, _lastSunIntensity;
        private static Color _lastFogColor, _lastSunColor;

        private static float WeatherFogDensity()
        {
            // SN's above-water haze is _SkyFogDensity (uSkyManager.skyFogDensity, ~0.0002). BZ fogs with AerialPerspective
            // (density lerp(minFogDensity, maxFogDensity, fogDensity) in its own shader units), which SN shaders lack, so
            // the weather is mapped to an equivalent exponential density: clear ~1/1000 m, light fog ~1/350 m,
            // heavy fog ~1/150 m, whiteout ~1/30 m.
            var vis = Visible();
            float fd = vis[P.FogDensity], fh = vis[P.FogHeight];
            // Clear-weather term lowered 0.0006 -> 0.00025 (SN's own skyFogDensity is 0.0002): at 0.0006 the Aurora and the
            // ice cliffs, 3-4 km apart, were lost in haze even with the 7500 m far plane (2026-12-06 farview run).
            // fogDensity exponent 1.3 -> 2.2: ClearSkies (fd 0.05) gave 0.0006/m from this term alone (3 % of the light left at
            // 3.9 km); with 2.2 it is 0.00004/m, while heavy fog (fd 0.5, ~1/150 m) and whiteout (fd 1, 1/30 m) are kept.
            return (0.00025f * fh + 0.03f * Mathf.Pow(Mathf.Clamp01(fd), 2.2f)) * Mathf.Max(0f, _fogScale.Value);
        }

        private static void CaptureSn(uSkyManager m)
        {
            _skyOwner = m;
            _sn = new SnSky
            {
                Exposure = m.Exposure, Rayleigh = m.RayleighScattering, Mie = m.MieScattering, Anisotropy = m.SunAnisotropyFactor,
                SunSize = m.SunSize, SunMaxAngle = m.sunMaxAngle, NorthPole = m.NorthPoleOffset, SunDirection = m.SunDirection,
                StarIntensity = m.StarIntensity, MoonSize = m.MoonSize, CloudNight = m.cloudNightBrightness, CloudAtten = m.cloudsAttenuation,
                CloudAlpha = m.cloudsAlphaSaturation, SunColorMul = m.sunColorMultiplier, SkyColorMul = m.skyColorMultiplier,
                CloudScatMul = m.cloudsScatteringMultiplier, CloudScatExp = m.cloudsScatteringExponent, SkyFogDensity = m.skyFogDensity,
                SkyTint = m.SkyTint, Ground = m.m_GroundColor, NightHorizon = m.NightHorizonColor, MoonInner = m.MoonInnerCorona,
                MoonOuter = m.MoonOuterCorona, Wavelengths = m.Wavelengths,
            };
            var l = m.GetComponent<uSky.uSkyLight>();
            if (l != null) { _sn.SunIntensity = l.SunIntensity; _sn.MoonIntensity = l.MoonIntensity; _sn.HaveLight = true; }
            _appliedB = -1f;
        }

        private static float SkyB => _skyOn && _bzSky != null ? _b : 0f;

        private static void SkyManagerPrefix(uSkyManager __instance)
        {
            try
            {
                if (!_loaded || __instance == null) return;
                if (_skyOwner != __instance) CaptureSn(__instance);
                float b = SkyB, wb = _weatherOn ? _b : 0f;
                if (b <= 0f && wb <= 0f)
                {
                    if (_skyTouched) { Restore(__instance); _skyTouched = false; }
                    return;
                }
                _skyTouched = true;
                var s = _sn; var z = _bzSky ?? new SkyLook();
                var m = __instance;
                if (b > 0f)
                {
                    m.Exposure = Mathf.Lerp(s.Exposure, z.Exposure * _exposureScale.Value, b);
                    m.RayleighScattering = Mathf.Lerp(s.Rayleigh, z.Rayleigh, b);
                    m.MieScattering = Mathf.Lerp(s.Mie, z.Mie, b);
                    m.SunAnisotropyFactor = Mathf.Lerp(s.Anisotropy, z.Anisotropy, b);
                    m.SunSize = Mathf.Lerp(s.SunSize, z.SunSize, b);
                    m.sunMaxAngle = Mathf.Lerp(s.SunMaxAngle, z.SunMaxAngle, b);
                    m.NorthPoleOffset = Mathf.Lerp(s.NorthPole, z.NorthPole, b);
                    m.SunDirection = Mathf.LerpAngle(s.SunDirection, z.SunDirection, b);
                    if (m.SunDirection > 180f) m.SunDirection -= 360f;
                    if (m.SunDirection < -180f) m.SunDirection += 360f;
                    m.StarIntensity = Mathf.Lerp(s.StarIntensity, z.StarIntensity, b);
                    m.MoonSize = Mathf.Lerp(s.MoonSize, z.MoonSize, b);
                    m.cloudNightBrightness = Mathf.Lerp(s.CloudNight, z.CloudNight, b);
                    m.cloudsAttenuation = Mathf.Lerp(s.CloudAtten, z.CloudAtten, b);
                    m.cloudsAlphaSaturation = Mathf.Lerp(s.CloudAlpha, z.CloudAlpha, b);
                    m.sunColorMultiplier = Mathf.Lerp(s.SunColorMul, z.SunColorMul, b);
                    m.skyColorMultiplier = Mathf.Lerp(s.SkyColorMul, z.SkyColorMul, b);
                    m.cloudsScatteringMultiplier = Mathf.Lerp(s.CloudScatMul, z.CloudScatMul, b);
                    m.cloudsScatteringExponent = Mathf.Lerp(s.CloudScatExp, z.CloudScatExp, b);
                    m.SkyTint = Color.Lerp(s.SkyTint, z.SkyTint, b);
                    m.m_GroundColor = Color.Lerp(s.Ground, z.Ground, b);
                    m.NightHorizonColor = Color.Lerp(s.NightHorizon, z.NightHorizon, b);
                    m.MoonInnerCorona = Color.Lerp(s.MoonInner, z.MoonInner, b);
                    m.MoonOuterCorona = Color.Lerp(s.MoonOuter, z.MoonOuter, b);
                    m.Wavelengths = Vector3.Lerp(s.Wavelengths, z.Wavelengths, b);
                }
                float baseFog = b > 0f ? Mathf.Lerp(s.SkyFogDensity, z.SkyFogDensity, b) : s.SkyFogDensity;
                float wfog = wb > 0f ? WeatherFogDensity() * wb : 0f;
                m.skyFogDensity = baseFog + wfog;
                _lastFogDensity = m.skyFogDensity;

                // SetConstantMaterialProperties runs only in OnEnable/Start in SN; re-run it when the blend moves.
                float now = Time.unscaledTime;
                if ((Mathf.Abs(b - _appliedB) > 0.005f || Mathf.Abs(wfog - _appliedFog) > 1e-5f) && now >= _nextConst)
                {
                    ApplyConstants(m);
                    _appliedB = b; _appliedFog = wfog; _nextConst = now + 0.1f;
                }
            }
            catch (Exception e) { Fail("uSkyManager.Update prefix", e); }
        }

        private static void ApplyConstants(uSkyManager m)
        {
            if (m.SkyboxMaterial != null) m.SetConstantMaterialProperties(m.SkyboxMaterial);
            try
            {
                if (_starMatGetter == null) _starMatGetter = AccessTools.PropertyGetter(typeof(uSkyManager), "starMaterial");
                if (_starMatGetter?.Invoke(m, null) is Material star && star != null) m.SetConstantMaterialProperties(star);
            }
            catch { }
        }

        private static void Restore(uSkyManager m)
        {
            var s = _sn;
            m.Exposure = s.Exposure; m.RayleighScattering = s.Rayleigh; m.MieScattering = s.Mie; m.SunAnisotropyFactor = s.Anisotropy;
            m.SunSize = s.SunSize; m.sunMaxAngle = s.SunMaxAngle; m.NorthPoleOffset = s.NorthPole; m.SunDirection = s.SunDirection;
            m.StarIntensity = s.StarIntensity; m.MoonSize = s.MoonSize; m.cloudNightBrightness = s.CloudNight; m.cloudsAttenuation = s.CloudAtten;
            m.cloudsAlphaSaturation = s.CloudAlpha; m.sunColorMultiplier = s.SunColorMul; m.skyColorMultiplier = s.SkyColorMul;
            m.cloudsScatteringMultiplier = s.CloudScatMul; m.cloudsScatteringExponent = s.CloudScatExp; m.skyFogDensity = s.SkyFogDensity;
            m.SkyTint = s.SkyTint; m.m_GroundColor = s.Ground; m.NightHorizonColor = s.NightHorizon; m.MoonInnerCorona = s.MoonInner;
            m.MoonOuterCorona = s.MoonOuter; m.Wavelengths = s.Wavelengths;
            var l = m.GetComponent<uSky.uSkyLight>();
            if (l != null && s.HaveLight) { l.SunIntensity = s.SunIntensity; l.MoonIntensity = s.MoonIntensity; }
            ApplyConstants(m);
            _appliedB = 0f; _appliedFog = 0f;
        }

        private static readonly int IdSkyFogColor = Shader.PropertyToID("_SkyFogColor");
        private static readonly int IdTopAmbient = Shader.PropertyToID("_UweTopAmbientColor");
        private static readonly int IdBottomAmbient = Shader.PropertyToID("_UweBottomAmbientColor");

        private static void SkyManagerPostfix(uSkyManager __instance)
        {
            try
            {
                if (!_loaded || __instance == null || !__instance.SkyUpdate) return;
                float b = SkyB, wb = _weatherOn ? _b : 0f;
                if (b <= 0f && wb <= 0f) return;
                float t = __instance.Timeline01;
                var c = __instance.skyFogColor.Evaluate(t);
                if (b > 0f && _bzSky?.SkyFogColor != null) c = Color.Lerp(c, _bzSky.SkyFogColor.Evaluate(t), b);
                // BZ: uSkyManager darkens the sky fog colour with cloud cover (towards black by up to 0.6).
                if (wb > 0f) c = Color.Lerp(c, Color.black, Mathf.Lerp(0f, 0.6f, _cur[P.CloudCoverage]) * wb);
                Shader.SetGlobalColor(IdSkyFogColor, c);
                _lastFogColor = c;
            }
            catch (Exception e) { Fail("uSkyManager.Update postfix", e); }
        }

        private static void SkyLightPrefix(uSky.uSkyLight __instance)
        {
            try
            {
                if (!_loaded || __instance == null || _sn == null || !_sn.HaveLight) return;
                if (_skyOwner == null || _skyOwner.gameObject != __instance.gameObject) return;   // baseline not captured yet
                float b = SkyB, wb = _weatherOn ? _b : 0f;
                if (b <= 0f && wb <= 0f) return;
                float sun = b > 0f ? Mathf.Lerp(_sn.SunIntensity, _bzSky.SunIntensity, b) : _sn.SunIntensity;
                float moon = b > 0f ? Mathf.Lerp(_sn.MoonIntensity, _bzSky.MoonIntensity, b) : _sn.MoonIntensity;
                if (wb > 0f) sun *= 1f - Mathf.Clamp01(_overcastDim.Value) * _cur[P.CloudCoverage] * wb;
                __instance.SunIntensity = sun;
                __instance.MoonIntensity = moon;
            }
            catch (Exception e) { Fail("uSkyLight.Update prefix", e); }
        }

        private static Light _sunLight;

        private static void SkyLightPostfix(uSky.uSkyLight __instance)
        {
            try
            {
                if (!_loaded || __instance == null) return;
                var m = uSkyManager.main;
                if (m == null || !m.SkyUpdate) return;
                float b = SkyB, wb = _weatherOn ? _b : 0f;
                if (b <= 0f && wb <= 0f) return;
                if (_sunLight == null && m.SunLight != null) _sunLight = m.SunLight.GetComponent<Light>();

                if (b > 0f && _bzSky != null && _sunLight != null && m.spaceTransition <= 0f)
                {
                    var snCol = __instance.CurrentLightColor;
                    var keep = __instance.LightColor;
                    __instance.LightColor = _bzSky.LightColor;
                    var bzCol = __instance.CurrentLightColor;
                    if (wb > 0f)
                    {
                        // BZ uSkyLight.CurrentLightColor: lerp(LightColor, FoggyLightColor, fogHeight * 0.5 + fogDensity * 5)
                        __instance.LightColor = _bzSky.FoggyLightColor;
                        var fog = __instance.CurrentLightColor;
                        var vis = Visible();
                        bzCol = Color.Lerp(bzCol, fog, Mathf.Clamp01(vis[P.FogHeight] * 0.5f + vis[P.FogDensity] * 5f));
                    }
                    __instance.LightColor = keep;
                    _sunLight.color = Color.Lerp(snCol, bzCol, b) * (m.DayTime + m.NightTime);

                    if (_blendAmbient.Value)
                    {
                        float ind = m.GetIndirectLightFraction() * (1f - m.Eclipse()) * __instance.ambientLight;
                        var snTop = __instance.CurrentSkyColor; var snBot = __instance.CurrentGroundColor;
                        var keepA = __instance.Ambient;
                        __instance.Ambient = _bzSky.Ambient;
                        var bzTop = __instance.CurrentSkyColor; var bzBot = __instance.CurrentGroundColor;
                        __instance.Ambient = keepA;
                        Shader.SetGlobalVector(IdBottomAmbient, Color.Lerp(snBot, bzBot, b).linear * ind);
                        Shader.SetGlobalVector(IdTopAmbient, Color.Lerp(snTop, bzTop, b).linear * ind);
                    }
                }
                if (_flash > 0f && _sunLight != null)
                {
                    _sunLight.intensity += _flash * 2.5f;
                    _sunLight.color = Color.Lerp(_sunLight.color, new Color(0.72f, 0.82f, 1f), Mathf.Clamp01(_flash * 1.5f));
                }
                if (_sunLight != null) { _lastSunIntensity = _sunLight.intensity; _lastSunColor = _sunLight.color; }
            }
            catch (Exception e) { Fail("uSkyLight.Update postfix", e); }
        }

        // ---------------- Subnautica skydome (VFXWeatherManager on x_Skydome) ----------------

        private static class Skydome
        {
            public static VFXWeatherManager Vfx;
            private static bool _have;
            private static float _cloud, _sunS, _horizon, _snow, _hail;
            private static Color _cloudsColor;
            private static float _nextFind;
            private static bool _touched;

            public static void Find()
            {
                if (Vfx != null || Time.realtimeSinceStartup < _nextFind) return;
                _nextFind = Time.realtimeSinceStartup + 5f;
                Vfx = UnityEngine.Object.FindObjectOfType<VFXWeatherManager>();
                if (Vfx != null && !_have)
                {
                    _cloud = Vfx.cloudScalar; _sunS = Vfx.sunScalar; _horizon = Vfx.horizonFogScalar;
                    _snow = Vfx.snowScalar; _hail = Vfx.hailScalar; _cloudsColor = Vfx.cloudsColor; _have = true;
                }
            }

            public static void Apply(float b, float[] p)
            {
                Find();
                if (Vfx == null) return;
                if (b <= 0f)
                {
                    if (_touched)
                    {
                        Vfx.cloudScalar = _cloud; Vfx.sunScalar = _sunS; Vfx.horizonFogScalar = _horizon;
                        Vfx.snowScalar = _snow; Vfx.hailScalar = _hail; Vfx.cloudsColor = _cloudsColor; _touched = false;
                    }
                    return;
                }
                _touched = true;
                float cc = p[P.CloudCoverage];
                if (_skydomeClouds.Value)
                {
                    Vfx.cloudScalar = Mathf.Lerp(_cloud, Mathf.Max(_cloud, cc * _cloudScale.Value), b);
                    Vfx.sunScalar = Mathf.Lerp(_sunS, _sunS * (1f - cc), b);
                    var storm = Color.Lerp(Color.white, new Color(0.45f, 0.48f, 0.52f), Mathf.Clamp01(cc * 0.6f + p[P.Lightning] * 0.4f));
                    Vfx.cloudsColor = Color.Lerp(_cloudsColor, storm, b);
                    Vfx.horizonFogScalar = Mathf.Lerp(_horizon, Mathf.Clamp01(_horizon + p[P.FogHeight] * 0.4f + p[P.FogDensity]), b);
                }
                bool sp = _skydomePrecip.Value;
                Vfx.snowScalar = Mathf.Lerp(_snow, sp ? p[P.Snow] : 0f, b);
                Vfx.hailScalar = Mathf.Lerp(_hail, sp ? p[P.Hail] : 0f, b);
            }

            public static string Describe() => Vfx == null ? "not found" :
                F2("cloud {0:F2} sun {1:F2} horizon {2:F2} rain {3:F2} snow {4:F2} hail {5:F2} lightning {6:F2}",
                    Vfx.cloudScalar, Vfx.sunScalar, Vfx.horizonFogScalar, Vfx.rainScalar, Vfx.snowScalar, Vfx.hailScalar, Vfx.lightningsScalar);
        }

        private static void SnWeatherManagerPostfix(WeatherManager __instance)
        {
            try
            {
                if (!_loaded || __instance == null) return;
                var v = __instance.vfxWeatherManager;
                if (v == null) return;
                if (Skydome.Vfx == null) Skydome.Vfx = v;
                float b = _b;
                if (b <= 0f) return;
                v.rainScalar = Mathf.Lerp(v.rainScalar, _skydomePrecip.Value ? _cur[P.Rain] : 0f, b);
                v.windScalar = Mathf.Lerp(v.windScalar, Mathf.Clamp01(_cur[P.WindSpeed] / 75f), b);
                float li = _lightning.Value && !StormVfx.LightningActive ? _cur[P.Lightning] * Mathf.Max(0f, _lightningScale.Value) : 0f;
                v.lightningsScalar = Mathf.Lerp(v.lightningsScalar, li, b);
            }
            catch (Exception e) { Fail("WeatherManager.Update postfix", e); }
        }

        // ---------------- precipitation and mist (code-built billboards) ----------------

        private static class Precip
        {
            private static Field _snow, _rain, _hail, _mist;
            private static bool _init, _ok;
            public static string ShaderName = "none";

            private static void Init()
            {
                _init = true;
                var shader = FindShader(out ShaderName);
                if (shader == null) { ShaderName = "none found (precipitation off)"; return; }
                int n = Mathf.Clamp(_maxSnow.Value, 100, 15000);
                _snow = new Field("T2W_Snow", shader, MakeDot(32, 0.5f), n, 32f, Field.Kind.Billboard);
                _rain = new Field("T2W_Rain", shader, MakeStreak(8, 32), Mathf.Max(100, n * 4 / 5), 28f, Field.Kind.Streak);
                _hail = new Field("T2W_Hail", shader, MakeDot(16, 0.8f), Mathf.Max(50, n / 4), 24f, Field.Kind.Streak);
                _mist = new Field("T2W_Mist", shader, MakeDot(64, 0.15f), 48, 150f, Field.Kind.Billboard);
                _ok = true;
            }

            public static int Active(Field f) => f?.ActiveCount ?? 0;
            public static string Describe() => !_ok ? "off (" + ShaderName + ")" :
                $"snow {Active(_snow)}/{_snow.Count} rain {Active(_rain)}/{_rain.Count} hail {Active(_hail)}/{_hail.Count} mist {Active(_mist)}/{_mist.Count} shader '{ShaderName}'";

            public static void Update(Camera cam, float b, float[] p)
            {
                if (!_precip.Value || cam == null || b <= 0f)
                {
                    if (_ok) { _snow.Hide(); _rain.Hide(); _hail.Hide(); _mist.Hide(); }
                    return;
                }
                if (!_init) Init();
                if (!_ok) return;
                var ct = cam.transform;
                float ocean = 0f;
                try { ocean = Ocean.GetOceanLevel(); } catch { }
                // Off under water and indoors (BZ hides its fields under water and clips them with a depth camera).
                float above = Mathf.Clamp01((ct.position.y - ocean + 0.5f) / 1.5f);
                bool inside = false;
                try { inside = BzIndoors.IsSheltered(ct.position); var pl = Player.main; inside |= pl != null && (pl.IsInside() || pl.currentEscapePod != null); } catch { }
                float k = inside ? 0f : above * b;
                float day = 1f;
                try { if (uSkyManager.main != null) day = Mathf.Clamp01(0.2f + 0.8f * Mathf.Max(uSkyManager.main.DayTime, 0f)); } catch { }
                var wind = _windRaw;
                float dt = Mathf.Min(Time.deltaTime, 0.1f);
                var tint = new Color(day, day, day * 1.02f, 1f);

                // BZ VFXWeatherManager: snow force = wind * 0.35 + (0, -5.566, 0); rain = wind * 0.5 + (0, -18.3, 0).
                _snow.Step(ct, ocean, p[P.Snow] * k, wind * 0.35f + new Vector3(0f, -5.566f * 0.35f, 0f), 0.045f, 0f, tint, 0.85f,
                    Mathf.Lerp(0.1f, 2f, Mathf.Clamp01(wind.magnitude / 40f)), dt);
                _rain.Step(ct, ocean, p[P.Rain] * k, wind * 0.5f + new Vector3(0f, -18.3f * 0.6f, 0f), 0.012f, 0.012f, tint, 0.45f, 0.05f, dt);
                // BZ's own hail (StormVfx) replaces the code-built hail when it loaded.
                _hail.Step(ct, ocean, StormVfx.HailActive ? 0f : p[P.Hail] * k,wind * 0.3f + new Vector3(0f, -16f, 0f), 0.006f, 0.03f, tint, 0.9f, 0.1f, dt);
                float mist = Mathf.Clamp01(Mathf.Max(p[P.FogDensity] * 2.5f, p[P.Smokiness] * 0.6f)) * Mathf.Max(0f, _mistScale.Value);
                var mistTint = Color.Lerp(tint, _lastFogColor, 0.35f);
                _mist.Step(ct, ocean, mist * k, wind * 0.6f + new Vector3(0.3f, 0f, 0.2f), 18f, 0f, mistTint, Mathf.Clamp01(0.10f + 0.12f * mist), 0.5f, dt);
            }

            private static Shader FindShader(out string name)
            {
                foreach (var n in new[] { "Legacy Shaders/Particles/Alpha Blended", "Particles/Alpha Blended", "Sprites/Default", "UI/Default" })
                {
                    var s = Shader.Find(n);
                    if (s != null) { name = n; return s; }
                }
                name = null;
                return null;
            }

            private static Texture2D MakeDot(int size, float hardness)
            {
                var t = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, name = "T2W_Dot" };
                var px = new Color32[size * size];
                float r = (size - 1) * 0.5f;
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        float d = Mathf.Sqrt((x - r) * (x - r) + (y - r) * (y - r)) / r;
                        float a = Mathf.Clamp01((1f - d) / Mathf.Max(0.01f, 1f - hardness));
                        a = a * a * (3f - 2f * a);
                        px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255));
                    }
                t.SetPixels32(px);
                t.Apply(false, true);
                return t;
            }

            private static Texture2D MakeStreak(int w, int h)
            {
                var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, name = "T2W_Streak" };
                var px = new Color32[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        float u = Mathf.Abs((x + 0.5f) / w * 2f - 1f), v = (y + 0.5f) / h;
                        float a = Mathf.Clamp01(1f - u) * Mathf.Sin(v * Mathf.PI);
                        px[y * w + x] = new Color32(255, 255, 255, (byte)(a * 255));
                    }
                t.SetPixels32(px);
                t.Apply(false, true);
                return t;
            }
        }

        /// <summary>World-space particles wrapped in a box around the camera, drawn as one mesh of quads.</summary>
        private sealed class Field
        {
            public enum Kind { Billboard, Streak }
            private readonly Kind _kind;
            private readonly Mesh _mesh;
            private readonly GameObject _go;
            private readonly Vector3[] _p, _v;
            private readonly float[] _phase, _speed, _size;
            private readonly Vector3[] _verts;
            private readonly Color32[] _cols;
            private readonly float _box;
            public readonly int Count;
            public int ActiveCount;
            private bool _hidden = true, _seeded;

            public Field(string name, Shader shader, Texture2D tex, int count, float box, Kind kind)
            {
                Count = count; _box = box; _kind = kind;
                _p = new Vector3[count]; _v = new Vector3[count];
                _phase = new float[count]; _speed = new float[count]; _size = new float[count];
                _verts = new Vector3[count * 4]; _cols = new Color32[count * 4];
                var uv = new Vector2[count * 4];
                var tri = new int[count * 6];
                for (int i = 0; i < count; i++)
                {
                    _phase[i] = RandRange(0f, 6.283f); _speed[i] = RandRange(0.75f, 1.25f); _size[i] = RandRange(0.6f, 1.4f);
                    uv[i * 4] = new Vector2(0, 0); uv[i * 4 + 1] = new Vector2(1, 0); uv[i * 4 + 2] = new Vector2(1, 1); uv[i * 4 + 3] = new Vector2(0, 1);
                    tri[i * 6] = i * 4; tri[i * 6 + 1] = i * 4 + 2; tri[i * 6 + 2] = i * 4 + 1;
                    tri[i * 6 + 3] = i * 4; tri[i * 6 + 4] = i * 4 + 3; tri[i * 6 + 5] = i * 4 + 2;
                }
                _mesh = new Mesh { name = name };
                _mesh.MarkDynamic();
                _mesh.vertices = _verts; _mesh.uv = uv; _mesh.colors32 = _cols; _mesh.triangles = tri;
                _go = new GameObject(name);
                // Under the HideAndDontSave runner: SN's SceneCleaner destroys visible root objects (back to the menu).
                if (_runnerTransform != null) _go.transform.SetParent(_runnerTransform, false);
                else UnityEngine.Object.DontDestroyOnLoad(_go);
                _go.AddComponent<MeshFilter>().sharedMesh = _mesh;
                var mr = _go.AddComponent<MeshRenderer>();
                var mat = new Material(shader) { name = name, mainTexture = tex, renderQueue = 3100 };
                if (mat.HasProperty("_TintColor")) mat.SetColor("_TintColor", new Color(0.5f, 0.5f, 0.5f, 0.5f));
                if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
                mat.SetColor("_RendererColor", Color.white);   // Sprites/Default multiplies by it (0 when not a SpriteRenderer)
                mat.SetVector("_Flip", new Vector4(1, 1, 1, 1));
                mr.sharedMaterial = mat;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
                _go.SetActive(false);
            }

            public void Hide()
            {
                if (_hidden) return;
                _go.SetActive(false); _hidden = true; ActiveCount = 0;
            }

            /// <param name="size">half size (billboard) or streak length in seconds of travel / 4 (streak)</param>
            /// <param name="width">streak half width in metres</param>
            public void Step(Transform cam, float ocean, float intensity, Vector3 vel, float size, float width, Color tint, float alpha, float turb, float dt)
            {
                int active = Mathf.Clamp(Mathf.RoundToInt(Count * Mathf.Clamp01(intensity)), 0, Count);
                ActiveCount = active;
                if (active == 0) { Hide(); return; }
                if (_hidden) { _go.SetActive(true); _hidden = false; }
                var c = cam.position;
                float half = _box * 0.5f;
                if (!_seeded)
                {
                    for (int i = 0; i < Count; i++) _p[i] = c + new Vector3(RandRange(-half, half), RandRange(-half, half), RandRange(-half, half));
                    _seeded = true;
                }
                var right = cam.right; var up = cam.up; var fwd = cam.forward;
                float t = Time.time;
                bool streak = _kind == Kind.Streak;
                for (int i = 0; i < Count; i++)
                {
                    int q = i * 4;
                    if (i >= active) { _verts[q] = _verts[q + 1] = _verts[q + 2] = _verts[q + 3] = c; continue; }
                    var v = vel * _speed[i];
                    if (turb > 0f) v += new Vector3(Mathf.Sin(t * 1.3f + _phase[i]), 0f, Mathf.Cos(t * 1.1f + _phase[i] * 1.7f)) * turb;
                    var p = _p[i] + v * dt;
                    var r = p - c;
                    r.x = Wrap(r.x, half); r.y = Wrap(r.y, half); r.z = Wrap(r.z, half);
                    p = c + r;
                    _p[i] = p;
                    if (p.y < ocean) { _verts[q] = _verts[q + 1] = _verts[q + 2] = _verts[q + 3] = c; continue; }
                    float dist = r.magnitude;
                    float fade = Mathf.Clamp01((half - dist) / (half * 0.35f)) * (streak ? 1f : Mathf.Clamp01((dist - size * 0.8f) / Mathf.Max(0.3f, size)));
                    var col = new Color32((byte)(Mathf.Clamp01(tint.r) * 255), (byte)(Mathf.Clamp01(tint.g) * 255), (byte)(Mathf.Clamp01(tint.b) * 255),
                        (byte)(Mathf.Clamp01(alpha * fade) * 255));
                    if (!streak)
                    {
                        float s = size * _size[i];
                        var a = right * s; var b = up * s;
                        _verts[q] = p - a - b; _verts[q + 1] = p + a - b; _verts[q + 2] = p + a + b; _verts[q + 3] = p - a + b;
                    }
                    else
                    {
                        float len = Mathf.Max(0.05f, v.magnitude * size * 4f);
                        var dir = v.sqrMagnitude > 1e-6f ? v.normalized : Vector3.down;
                        var side = Vector3.Cross(dir, fwd);
                        side = side.sqrMagnitude > 1e-6f ? side.normalized * (width * _size[i]) : right * 0.01f;
                        var tail = p - dir * len;
                        _verts[q] = tail - side; _verts[q + 1] = tail + side; _verts[q + 2] = p + side; _verts[q + 3] = p - side;
                    }
                    _cols[q] = _cols[q + 1] = _cols[q + 2] = _cols[q + 3] = col;
                }
                _mesh.vertices = _verts;
                _mesh.colors32 = _cols;
                _mesh.bounds = new Bounds(c, Vector3.one * (_box * 2f + 10f));
            }

            private static float Wrap(float x, float half)
            {
                float w = half * 2f;
                if (x < -half) x += w * Mathf.Ceil((-half - x) / w);
                else if (x >= half) x -= w * Mathf.Ceil((x - half + 1e-4f) / w);
                return x;
            }
        }

        // ---------------- Below Zero's own storm particle systems ----------------

        /// <summary>BZ's lightning and hail particle systems (BZ Main scene, AtmosphereDirector/VFXWeatherManager), copied
        /// offline into data/bz_weather/bz_storm_vfx.bundle by tools/extract_bz_storm_vfx.py, driven like BZ's
        /// VFXWeatherManager.UpdateLightnings / SpawnLightning(FX) and VFXHailController.LateUpdate (decomp/bz).
        /// Materials and meshes live in other BZ bundles: their Addressables keys (manifest "dependencies") are loaded
        /// through BzAddressables' BZ locator first, so the bundle's references resolve by CAB name.</summary>
        private static class StormVfx
        {
            private const string BzLocatorId = "T2W_BelowZeroCatalog";   // BzAddressables' ResourceLocationMap id
            public static bool HailActive, LightningActive;

            private enum State { Off, Waiting, LoadingDeps, LoadingBundle, LoadingAsset, Ready, Failed }
            private static State _state = State.Off;
            private static string _why = "not started";
            private static string _bundlePath, _assetPath = "assets/t2w/bz_storm_vfx.prefab", _rootName = "T2W_BzStormVfx", _impactKey;

            private sealed class Dep
            {
                public string Key, Bundle, Result = "not started";
                public bool Started;
                public UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle<UnityEngine.Object> H;
            }
            private static readonly List<Dep> Deps = new List<Dep>();
            private static AssetBundleCreateRequest _bundleReq;
            private static AssetBundleRequest _assetReq;
            private static AssetBundle _bundle;
            private static GameObject _root, _impactPrefab;
            private static readonly Dictionary<string, string> PathOf = new Dictionary<string, string>();
            private static string _mainName = "xLightningMain", _glowName = "xGlow", _glowCloudName = "xGlowClouds", _lightName = "glowLight",
                _hailName = "xFallingHailStone", _impactName = "xHailImpact", _underName = "xUnderwaterHailStone";
            private static string[] _branchNames = { "xBranches", "xBranches2" };

            private static ParticleSystem _main, _glow, _glowCloud, _hail, _hailImpact, _hailUnder;
            private static ParticleSystem[] _branches = new ParticleSystem[0];
            private static Light _glowLight;
            private static readonly List<KeyValuePair<string, ParticleSystem>> Systems = new List<KeyValuePair<string, ParticleSystem>>();
            private static readonly Dictionary<ParticleSystem, int> Emitted = new Dictionary<ParticleSystem, int>();
            private static int _matMissing, _matShaderSwapped, _matOk;

            // BZ tuning (VFXWeatherManager / VFXHailController in BZ's Main scene; defaults = those values)
            private static float _hailMaxRate = 800f, _closeRatio = 0.03f, _closeMax = 180f, _maxDist = 5000f, _minDelay = 0.15f,
                _maxDelay = 1.5f, _glowRange = 5f, _glowDur = 1f;
            private static int _rayLayers = 1073872897;
            private static float _impMin = 1f, _impMax = 10f, _div = 45f, _uMin = 8f, _uMax = 10f, _posOffset = 15f;

            // runtime state
            private static float _timer = -1f, _glowFade, _ocean, _hailRate;
            private static Vector3 _randomVec;
            private static ParticleSystem.EmitParams _emit, _glowEmit, _impactEmit, _underEmit;
            private static ParticleSystem.Particle[] _hailBuf;
            private static readonly List<ParticleCollisionEvent> Collisions = new List<ParticleCollisionEvent>();
            private static int _strikes, _ground, _close, _impacts, _underwater, _hailHits;
            private static bool _inside;

            /// <summary>BZ lightningMaxDistance (strike radius around the camera), for the fallback thunder.</summary>
            public static float MaxDistance => _maxDist;

            // ---- meteor shower (BZ VFXMeteorController on xMeteorShower; close-up strikes = VFXWeatherManager.UpdateMeteor /
            // CallMeteorStrike + VFXMeteorController.CallStrike + VFXMeteor, decomp/bz; tuning from the manifest)
            public static bool MeteorActive;
            private static string _meteorFgName = "xMeteorShower", _meteorBgName = "xBackgroundMeteor";
            private static ParticleSystem _meteorFg, _meteorBg;
            private static float _mMinDelay = 0.075f, _mMaxDelay = 3f, _mMinSpeed = 130f, _mMaxSpeed = 150f, _mDiv = 0.75f, _mMinStart = 1500f,
                _mMaxStart = 2500f, _mMinTarget = 1800f, _mMaxTarget = 3500f, _mOptDist = 2500f, _mSafe = 35f;
            private static Vector3 _mDir = new Vector3(0f, 0.5f, -0.8f);
            private static float _cuMinDelay = 1.25f, _cuMaxDelay = 12f, _cuRange = 130f, _cuPosCorr = 15f;
            private static string _closeUpKey, _meteorImpactKey, _waterImpactName = "xMeteorImpactWater";
            private static float _mvSpeed = 0.5f, _shakeI = 20f, _shakeR = 50f, _shakeD = 0.3f, _shakeF = 33f;
            private static int _shakeMode = 3;
            private static GameObject _closeUpPrefab, _meteorImpactPrefab, _closeUpT, _meteorImpactT, _waterImpactT;
            private static Transform _templates;
            private static float _meteorIntensity, _ambTimer = -1f, _cuTimer = -1f;
            private static bool _prevCamSet;
            private static Vector3 _prevCam;
            private static ParticleSystem.EmitParams _meteorEmit;
            private static int _ambFg, _ambBg, _ambLow, _closeUps, _cuSafe, _cuUnderwater, _cuSnSide, _meteorGround, _meteorWater;
            private sealed class Meteor
            {
                public GameObject Go;
                public ParticleSystem Ps;
                public Vector3 Target, Dir;
                public float WhooshDist, KillAt;
                public bool Whooshed, Crashed;
                public FMOD.Studio.EventInstance Whoosh;
            }
            private static readonly List<Meteor> Meteors = new List<Meteor>();

            public static void Init(string dir)
            {
                try
                {
                    if (!_nativeVfx.Value) { _why = "disabled ([BzWeather] NativeVfx)"; return; }
                    var man = Path.Combine(dir, "bz_storm_vfx.json");
                    if (!File.Exists(man)) { _why = "data/bz_weather/bz_storm_vfx.json missing (run tools/extract_bz_storm_vfx.py)"; return; }
                    var j = JObject.Parse(File.ReadAllText(man));
                    _bundlePath = Path.Combine(dir, (string)j["bundle"] ?? "bz_storm_vfx.bundle");
                    if (!File.Exists(_bundlePath)) { _why = Path.GetFileName(_bundlePath) + " missing (run tools/extract_bz_storm_vfx.py)"; return; }
                    _assetPath = (string)j["assetPath"] ?? _assetPath;
                    _rootName = (string)j["rootName"] ?? _rootName;
                    foreach (JObject s in j["systems"] ?? new JArray())
                    {
                        var n = (string)s["name"];
                        if (n != null && !PathOf.ContainsKey(n)) PathOf[n] = (string)s["path"];
                    }
                    PathOf[_lightName] = _lightName;
                    if (j["roles"] is JObject r)
                    {
                        _mainName = (string)r["lightningMainPs"] ?? _mainName;
                        _glowName = (string)r["lightningGlowPs"] ?? _glowName;
                        _glowCloudName = (string)r["lightningGlowCloudPs"] ?? _glowCloudName;
                        _lightName = (string)r["glowLight"] ?? _lightName;
                        if (r["lightningBranches"] is JArray br && br.Count > 0) _branchNames = br.Select(t => (string)t).ToArray();
                    }
                    if (j["vfxWeatherManager"] is JObject v)
                    {
                        _hailMaxRate = (float?)v["hailMaxRate"] ?? _hailMaxRate;
                        _closeRatio = (float?)v["closeLightningRatio"] ?? _closeRatio;
                        _closeMax = (float?)v["closeLightningMaxDistance"] ?? _closeMax;
                        _maxDist = (float?)v["lightningMaxDistance"] ?? _maxDist;
                        _minDelay = (float?)v["lightningMinDelay"] ?? _minDelay;
                        _maxDelay = (float?)v["lightningMaxDelay"] ?? _maxDelay;
                        _rayLayers = unchecked((int)((uint?)v["raycastLayers"] ?? (uint)_rayLayers));
                        _glowRange = (float?)v["glowLightRange"] ?? _glowRange;
                        _glowDur = Mathf.Max(0.01f, (float?)v["glowLightDuration"] ?? _glowDur);
                        _impactKey = (string)v["lightningImpactLandKey"];
                    }
                    if (j["hailController"] is JObject h)
                    {
                        _hailName = (string)h["fallingHailPs"] ?? _hailName;
                        _impactName = (string)h["impactHailPs"] ?? _impactName;
                        _underName = (string)h["underwaterHailPs"] ?? _underName;
                        _impMin = (float?)h["impactMinVelocity"] ?? _impMin;
                        _impMax = (float?)h["impactMaxVelocity"] ?? _impMax;
                        _div = (float?)h["directionDivergence"] ?? _div;
                        _uMin = (float?)h["underwaterMinVelocity"] ?? _uMin;
                        _uMax = (float?)h["underwaterMaxVelocity"] ?? _uMax;
                        _posOffset = (float?)h["positionOffset"] ?? _posOffset;
                    }
                    if (j["vfxWeatherManager"] is JObject vm)
                    {
                        _cuMinDelay = (float?)vm["meteorCloseUpMinDelay"] ?? _cuMinDelay;
                        _cuMaxDelay = (float?)vm["meteorCloseUpMaxDelay"] ?? _cuMaxDelay;
                        _cuRange = (float?)vm["meteorCloseUpRange"] ?? _cuRange;
                        _cuPosCorr = (float?)vm["meteorPosCorrection"] ?? _cuPosCorr;
                    }
                    if (j["meteorController"] is JObject mc)
                    {
                        _meteorFgName = (string)mc["foregroundPs"] ?? _meteorFgName;
                        _meteorBgName = (string)mc["backgroundPs"] ?? _meteorBgName;
                        _mMinDelay = (float?)mc["minDelay"] ?? _mMinDelay;
                        _mMaxDelay = (float?)mc["maxDelay"] ?? _mMaxDelay;
                        _mMinSpeed = (float?)mc["minSpeed"] ?? _mMinSpeed;
                        _mMaxSpeed = (float?)mc["maxSpeed"] ?? _mMaxSpeed;
                        if (mc["direction"] is JArray dv && dv.Count == 3) _mDir = new Vector3((float)dv[0], (float)dv[1], (float)dv[2]);
                        _mDiv = (float?)mc["directionDivergence"] ?? _mDiv;
                        _mMinStart = (float?)mc["minStartDistance"] ?? _mMinStart;
                        _mMaxStart = (float?)mc["maxStartDistance"] ?? _mMaxStart;
                        _mMinTarget = (float?)mc["minTargetDistance"] ?? _mMinTarget;
                        _mMaxTarget = (float?)mc["maxTargetDistance"] ?? _mMaxTarget;
                        _mOptDist = (float?)mc["optimizedDistanceThreshold"] ?? _mOptDist;
                        _mSafe = (float?)mc["safeDistance"] ?? _mSafe;
                        if (mc["closeUp"] is JObject cu)
                        {
                            _closeUpKey = (string)cu["key"];
                            _meteorImpactKey = (string)cu["impactPrefab"]?["key"];
                            _waterImpactName = (string)cu["waterImpactPrefab"]?["name"] ?? _waterImpactName;
                            _mvSpeed = (float?)cu["speed"] ?? _mvSpeed;
                            _shakeI = (float?)cu["cameraShakeIntensity"] ?? _shakeI;
                            _shakeR = Mathf.Max(0.01f, (float?)cu["cameraShakeRadius"] ?? _shakeR);
                            _shakeD = (float?)cu["cameraShakeDuration"] ?? _shakeD;
                            _shakeF = (float?)cu["cameraShakeFrequency"] ?? _shakeF;
                            _shakeMode = (int?)cu["cameraShakeMode"] ?? _shakeMode;
                        }
                        foreach (var n in new[] { _meteorFgName, _meteorBgName })
                            if (n != null && !PathOf.ContainsKey(n)) PathOf[n] = n;
                    }
                    foreach (JObject d in j["dependencies"] ?? new JArray())
                    {
                        var key = (string)d["key"];
                        if (!string.IsNullOrEmpty(key)) Deps.Add(new Dep { Key = key, Bundle = (string)d["bundle"] });
                    }
                    if (!string.IsNullOrEmpty(_impactKey) && !Deps.Any(d => d.Key == _impactKey)) Deps.Add(new Dep { Key = _impactKey, Bundle = "(impact prefab)" });
                    if (_meteors.Value)
                    {
                        if (!string.IsNullOrEmpty(_closeUpKey) && !Deps.Any(d => d.Key == _closeUpKey)) Deps.Add(new Dep { Key = _closeUpKey, Bundle = "(close-up meteor prefab)" });
                        if (!string.IsNullOrEmpty(_meteorImpactKey) && !Deps.Any(d => d.Key == _meteorImpactKey)) Deps.Add(new Dep { Key = _meteorImpactKey, Bundle = "(meteor impact prefab)" });
                    }
                    _state = State.Waiting;
                    _why = "waiting for the Below Zero region";
                }
                catch (Exception e) { Fail2("manifest unreadable: " + e.Message); }
            }

            private static void Fail2(string why)
            {
                _state = State.Failed;
                _why = why;
                HailActive = LightningActive = MeteorActive = false;
                if (_root != null) { try { UnityEngine.Object.Destroy(_root); } catch { } _root = null; }
                foreach (var m in Meteors) { try { if (m.Go != null) UnityEngine.Object.Destroy(m.Go); StormSounds.Stop(ref m.Whoosh); } catch { } }
                Meteors.Clear();
                Plugin.Log.LogWarning("BzWeather: native storm VFX off (fallback in use): " + why);
            }

            private static UnityEngine.AddressableAssets.ResourceLocators.IResourceLocator FindLocator()
            {
                try
                {
                    foreach (var l in UnityEngine.AddressableAssets.Addressables.ResourceLocators)
                        if (l != null && l.LocatorId == BzLocatorId) return l;
                }
                catch { }
                return null;
            }

            /// <summary>Main thread (Runner.Update): asynchronous loading, started the first time the camera is in the BZ region.</summary>
            public static void Tick()
            {
                try { TickInner(); }
                catch (Exception e) { Fail2("load failed: " + e.Message); }
            }

            private static void TickInner()
            {
                switch (_state)
                {
                    case State.Waiting:
                    {
                        if (_b <= 0f) return;
                        var loc = FindLocator();
                        if (loc == null) { _why = "waiting for BzAddressables' BZ catalog"; return; }
                        foreach (var d in Deps)
                        {
                            if (loc.Locate(d.Key, typeof(UnityEngine.Object), out var list) && list != null && list.Count > 0)
                            {
                                d.H = UnityEngine.AddressableAssets.Addressables.LoadAssetAsync<UnityEngine.Object>(list[0]);
                                d.Started = true;
                                d.Result = "loading";
                            }
                            else d.Result = "key not in the BZ catalog";
                        }
                        _state = State.LoadingDeps;
                        _why = "loading materials";
                        return;
                    }
                    case State.LoadingDeps:
                    {
                        foreach (var d in Deps) if (d.Started && !d.H.IsDone) return;
                        foreach (var d in Deps)
                        {
                            if (!d.Started) continue;
                            bool ok = d.H.Status == UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded && d.H.Result != null;
                            d.Result = ok ? "ok" : "failed" + (d.H.OperationException != null ? ": " + d.H.OperationException.Message : "");
                            if (ok && d.Key == _impactKey) _impactPrefab = d.H.Result as GameObject;
                            if (ok && d.Key == _closeUpKey) _closeUpPrefab = d.H.Result as GameObject;
                            if (ok && d.Key == _meteorImpactKey) _meteorImpactPrefab = d.H.Result as GameObject;
                        }
                        _bundleReq = AssetBundle.LoadFromFileAsync(_bundlePath);
                        _state = State.LoadingBundle;
                        _why = "loading bz_storm_vfx.bundle";
                        return;
                    }
                    case State.LoadingBundle:
                    {
                        if (!_bundleReq.isDone) return;
                        _bundle = _bundleReq.assetBundle;
                        if (_bundle == null) { Fail2("Unity refused " + Path.GetFileName(_bundlePath)); return; }
                        _assetReq = _bundle.LoadAssetAsync<GameObject>(_assetPath);
                        _state = State.LoadingAsset;
                        return;
                    }
                    case State.LoadingAsset:
                    {
                        if (!_assetReq.isDone) return;
                        var prefab = _assetReq.asset as GameObject;
                        if (prefab == null) prefab = _bundle.LoadAllAssets<GameObject>().FirstOrDefault(g => g != null && g.name == _rootName);
                        if (prefab == null) { Fail2("prefab " + _assetPath + " not in the bundle"); return; }
                        Build(prefab);
                        return;
                    }
                }
            }

            private static ParticleSystem Ps(string name)
            {
                if (name == null || !PathOf.TryGetValue(name, out var path) || path == null) return null;
                var t = _root.transform.Find(path);
                return t != null ? t.GetComponent<ParticleSystem>() : null;
            }

            private static void Build(GameObject prefab)
            {
                _root = UnityEngine.Object.Instantiate(prefab, _runnerTransform, false);
                _root.name = _rootName;
                _main = Ps(_mainName);
                _branches = _branchNames.Select(Ps).Where(p => p != null).ToArray();
                _glow = Ps(_glowName);
                _glowCloud = Ps(_glowCloudName);
                _hail = Ps(_hailName);
                _hailImpact = Ps(_impactName);
                _hailUnder = Ps(_underName);
                var lt = _root.transform.Find(_lightName);
                _glowLight = lt != null ? lt.GetComponent<Light>() : null;
                if (_glowLight != null) { _glowLight.intensity = 0f; _glowLight.enabled = false; }

                Systems.Clear();
                foreach (var ps in _root.GetComponentsInChildren<ParticleSystem>(true))
                    Systems.Add(new KeyValuePair<string, ParticleSystem>(ps.name, ps));

                // Materials come from BZ bundles; a BZ shader SN cannot run is replaced by SN's shader of the same name
                // (ParticlesUBER exists in both games).
                _matMissing = _matShaderSwapped = _matOk = 0;
                foreach (var r in _root.GetComponentsInChildren<ParticleSystemRenderer>(true))
                {
                    var m = r.sharedMaterial;
                    if (m == null) { _matMissing++; continue; }
                    if (m.shader == null || !m.shader.isSupported)
                    {
                        var s = (m.shader != null ? Shader.Find(m.shader.name) : null) ?? Shader.Find("ParticlesUBER");
                        if (s != null && s.isSupported) { m.shader = s; _matShaderSwapped++; }
                        else _matMissing++;
                    }
                    else _matOk++;
                }

                bool lightningOk = _main != null && _branches.Length > 0;
                bool hailOk = _hail != null && _hailImpact != null && _hailUnder != null;
                _meteorFg = Ps(_meteorFgName);
                _meteorBg = Ps(_meteorBgName);
                bool meteorOk = _meteorFg != null && _meteorBg != null;
                if (meteorOk)
                {
                    // BZ starts these only once meteorIntensity > 0 (VFXMeteorController.Update); keep them quiet until then
                    _meteorFg.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    if (!_meteors.Value) _meteorFg.gameObject.SetActive(false);
                    BuildMeteorTemplates();
                }
                if (!lightningOk && !hailOk && !meteorOk) { Fail2("particle systems not found in the prefab"); return; }
                if (_hail != null)
                {
                    _hail.gameObject.AddComponent<HailCollisionRelay>();
                    _hailBuf = new ParticleSystem.Particle[Mathf.Max(1, _hail.main.maxParticles)];
                    _impactEmit.applyShapeToPosition = false;
                }
                LightningActive = lightningOk;
                HailActive = hailOk;
                MeteorActive = meteorOk && _meteors.Value;
                _state = State.Ready;
                _why = "ready";
                Plugin.Log.LogInfo($"BzWeather: native storm VFX ready ({Systems.Count} particle systems, lightning {lightningOk}, hail {hailOk}, " +
                                   $"meteors {meteorOk} (on {_meteors.Value}, sim space {(meteorOk ? _meteorFg.main.simulationSpace.ToString() : "-")}, close-up {(_closeUpT != null)}, " +
                                   $"impact {(_meteorImpactT != null)}, water impact {(_waterImpactT != null)}), " +
                                   $"materials ok {_matOk} / shader swapped {_matShaderSwapped} / missing {_matMissing}; impact prefab {(_impactPrefab != null)})");
            }

            /// <summary>Main thread (Runner.LateUpdate), before the code-built precipitation.</summary>
            public static void Late(Camera cam, float b, float[] p)
            {
                if (_state != State.Ready) { HailActive = LightningActive = MeteorActive = false; return; }
                try
                {
                    if (_root == null) { Fail2("instance destroyed"); return; }
                    if (cam == null) return;
                    var ct = cam.transform;
                    var cp = ct.position;
                    _root.transform.position = cp;   // BZ: VFXWeatherManager.Update follows the camera
                    _ocean = 0f;
                    try { if (Ocean.main != null) _ocean = Ocean.GetOceanLevel(); } catch { }
                    bool deep = cp.y < _ocean - 20f;   // BZ cameraIsIndeepWater
                    _inside = false;
                    try { _inside = BzIndoors.IsSheltered(cp); var pl = Player.main; _inside |= pl != null && (pl.IsInside() || pl.currentEscapePod != null); } catch { }
                    float dt = Time.deltaTime;
                    _randomVec = new Vector3(UnityEngine.Random.Range(-_div, _div), UnityEngine.Random.Range(-_div, _div), UnityEngine.Random.Range(-_div, _div));
                    if (_hail != null && HailActive) UpdateHail(ct, b > 0f ? p[P.Hail] * b : 0f, deep);
                    if (LightningActive) UpdateLightning(cp, b > 0f ? p[P.Lightning] * b : 0f, deep, dt);
                    if (MeteorActive) UpdateMeteor(cp, b > 0f && _meteors.Value ? p[P.Meteor] * b : 0f, deep, dt);
                    TickMeteors(cp, dt);
                }
                catch (Exception e) { Fail2("drive failed: " + e.Message); }
            }

            // BZ VFXWeatherManager.UpdateHail + VFXHailController.LateUpdate
            private static void UpdateHail(Transform ct, float hi, bool deep)
            {
                bool on = hi > 0f && _precip.Value && !deep;
                _hailRate = on ? _hailMaxRate * hi : 0f;
                var pos = ct.position + ct.forward * _posOffset;
                pos.y += 20f;
                _hail.transform.position = pos;
                var em = _hail.emission;
                em.rateOverTime = _hailRate;
                em.enabled = !_inside;   // BZ: !isInCollider (a trigger capsule on the hail object); SN: player indoors
                if (Mathf.Approximately(_hailRate, 0f)) { if (_hail.isPlaying) _hail.Stop(); }
                else if (!_hail.isPlaying) _hail.Play();

                int n = _hail.GetParticles(_hailBuf);
                bool changed = false;
                for (int i = 0; i < n; i++)
                {
                    if (_hailBuf[i].position.y >= _ocean) continue;
                    _hailBuf[i].remainingLifetime = 0f;
                    changed = true;
                    var at = _hailBuf[i].position;
                    at.y = _ocean;
                    _underEmit.position = at;
                    _underEmit.velocity = Vector3.Normalize(_hailBuf[i].totalVelocity + _randomVec) * UnityEngine.Random.Range(_uMin, _uMax);
                    _hailUnder.Emit(_underEmit, 1);
                    _underwater++;
                }
                if (changed) _hail.SetParticles(_hailBuf, n);
            }

            // BZ VFXHailController.OnParticleCollision
            public static void OnHailCollision(GameObject other)
            {
                try
                {
                    if (_state != State.Ready || _hail == null || _hailImpact == null || _inside) return;
                    int n = _hail.GetCollisionEvents(other, Collisions);
                    for (int i = 0; i < n; i++)
                    {
                        if (Collisions[i].intersection.y < _ocean) continue;
                        _impactEmit.position = Collisions[i].intersection;
                        _impactEmit.velocity = Vector3.Normalize(Collisions[i].normal + _randomVec) * UnityEngine.Random.Range(_impMin, _impMax);
                        _hailImpact.Emit(_impactEmit, 1);
                        _hailHits++;
                    }
                }
                catch (Exception e) { Fail("hail collision", e); }
            }

            // BZ VFXWeatherManager.UpdateLightnings
            private static void UpdateLightning(Vector3 cp, float li, bool deep, float dt)
            {
                if (_glowLight != null)
                {
                    _glowLight.intensity = Mathf.Max(_glowLight.intensity - _glowFade * dt, 0f);
                    _glowLight.enabled = _glowLight.intensity > 0f;
                }
                if (!_lightning.Value || deep) return;
                if (li > 0f)
                {
                    if (_timer < 0f) _timer = UnityEngine.Random.value * Mathf.Lerp(_maxDelay, _minDelay, li);
                    _timer -= dt;
                    if (_timer <= 0f)
                    {
                        _timer = UnityEngine.Random.value * Mathf.Lerp(_maxDelay, _minDelay, li);
                        SpawnLightning(cp, UnityEngine.Random.value < _closeRatio);
                    }
                }
                else _timer = -1f;
            }

            // BZ VFXWeatherManager.SpawnLightning(bool closeStrike)
            private static void SpawnLightning(Vector3 cp, bool closeStrike)
            {
                float range = closeStrike ? _closeMax : _maxDist;
                float groundRatio = closeStrike ? 1f : 0.3f;
                var target = cp + UnityEngine.Random.insideUnitSphere * range;
                target.y = 0f;
                var origin = target + UnityEngine.Random.insideUnitSphere * 300f;
                origin.y = UnityEngine.Random.Range(500f, 600f);
                SpawnLightning(cp, origin, target, groundRatio, 100f);
            }

            // BZ VFXWeatherManager.SpawnLightning(origin, target, groundStrikesRatio, maxDistOffset). Damage and the
            // close-strike cover check depend on BZ's IsPlayerUnderCover, which returns false whenever Player.main
            // exists (decomp/bz), so neither ever applies in BZ; this port leaves both out.
            private static void SpawnLightning(Vector3 cp, Vector3 origin, Vector3 target, float groundRatio, float maxDistOffset)
            {
                var dir = Vector3.Normalize(target - origin);
                float maxDistance = Vector3.Distance(origin, target) + maxDistOffset;
                bool ground = UnityEngine.Random.value <= groundRatio;
                bool close = Vector3.Distance(target, cp) < _bzCloseThreshold;
                if (close && !MiscFlashes()) return;
                bool landHit = false;
                if (ground && Physics.Raycast(origin, dir, out var hit, maxDistance, _rayLayers, QueryTriggerInteraction.Ignore))
                {
                    target = hit.point;
                    landHit = target.y > _ocean;   // BZ flag2: set even without the impact prefab
                    if (landHit && _impactPrefab != null)
                    {
                        var go = UnityEngine.Object.Instantiate(_impactPrefab, _runnerTransform, false);
                        go.transform.position = target;
                        go.transform.eulerAngles = hit.normal;   // as BZ does
                        UnityEngine.Object.Destroy(go, 10f);
                        _impacts++;
                    }
                }
                SpawnLightningFx(cp, origin, target, ground);
                // BZ: close strike -> lightningCloseOSSound at the origin (+ lightningHitOSSound at the target on a land hit);
                // every strike -> lightningOSSound at the target with "depth" = camera y
                if (close)
                {
                    StormSounds.OneShot("close strike", StormSounds.ClosePath, origin, _b);
                    if (landHit) StormSounds.OneShot("close hit", StormSounds.HitPath, target, _b);
                }
                StormSounds.OneShot("thunder", StormSounds.StrikePath, target, _b, "depth", cp.y);
                _strikes++;
                if (ground) _ground++;
                if (close) _close++;
            }

            private static void Count(ParticleSystem ps, int n)
            {
                Emitted.TryGetValue(ps, out var c);
                Emitted[ps] = c + n;
            }

            // BZ VFXWeatherManager.SpawnLightningFX
            private static void SpawnLightningFx(Vector3 cp, Vector3 origin, Vector3 target, bool enableMainBranch)
            {
                // BZ: lightningBranches[Random.Range(0, Length - 1)] (int range, max exclusive): with 2 entries always the first.
                var branch = _branches[UnityEngine.Random.Range(0, Mathf.Max(1, _branches.Length - 1))];
                float dist = Vector3.Distance(origin, target);
                var v = new Vector3(UnityEngine.Random.Range(-1f, 1f), UnityEngine.Random.Range(-1f, 1f), UnityEngine.Random.Range(-1f, 1f));
                _emit.startSize = dist * 100f;
                _emit.position = origin;
                var q = Quaternion.LookRotation(target - origin, v);
                _emit.rotation3D = q.eulerAngles;
                _emit.applyShapeToPosition = true;
                _glowEmit.position = origin;
                _glowEmit.applyShapeToPosition = true;
                bool flashes = MiscFlashes();
                if (enableMainBranch)
                {
                    _main.Emit(_emit, 1); Count(_main, 1);
                    int nb = UnityEngine.Random.Range(1, 3);
                    branch.Emit(_emit, nb); Count(branch, nb);
                    if (flashes && _glow != null) { _glow.Emit(_glowEmit, 1); Count(_glow, 1); }
                }
                else if (UnityEngine.Random.value > 0.5f)
                {
                    _emit.rotation3D = Vector3.Normalize(q.eulerAngles + v * 0.4f);
                    branch.Emit(_emit, 1); Count(branch, 1);   // BZ: Random.Range(1, 2) == 1
                }
                if (!flashes) return;
                if (_glowCloud != null) { int nc = UnityEngine.Random.Range(1, 3); _glowCloud.Emit(_glowEmit, nc); Count(_glowCloud, nc); }
                if (_glowLight != null && enableMainBranch &&
                    (_glowLight.intensity < 0.1f || Vector3.Distance(cp, _glowLight.transform.position) > Vector3.Distance(cp, origin)))
                {
                    _glowFade = 1f / _glowDur;
                    _glowLight.transform.position = origin;
                    _glowLight.range = dist * _glowRange;
                    float k = 1f - Mathf.Clamp01(dist / 700f);
                    _glowLight.intensity = Mathf.Lerp(UnityEngine.Random.Range(0f, 0.5f), UnityEngine.Random.Range(0.5f, 1.5f), k);
                    _glowLight.enabled = true;
                }
            }

            // ---- meteors

            /// <summary>Inactive copies of BZ's close-up meteor, meteor impact and water impact prefabs with the components
            /// that would act on their own in SN removed (physics, world-entity registration, emitters; VFXMeteor itself is
            /// a missing script in SN). Instantiated per strike.</summary>
            private static void BuildMeteorTemplates()
            {
                if (_closeUpPrefab == null) return;
                if (_templates == null)
                {
                    var holder = new GameObject("T2W_BzMeteorTemplates");
                    holder.SetActive(false);
                    holder.transform.SetParent(_runnerTransform, false);
                    _templates = holder.transform;
                }
                // xMeteorImpactWater is a second root in the close-up meteor's bundle, referenced only by VFXMeteor
                // (waterImpactPrefab); it is loaded with the prefab's preload table, so find it among loaded objects.
                GameObject water = null;
                try
                {
                    foreach (var g in Resources.FindObjectsOfTypeAll<GameObject>())
                        if (g != null && g.name == _waterImpactName && g.transform.parent == null && !g.scene.IsValid()) { water = g; break; }
                }
                catch { }
                _closeUpT = Template(_closeUpPrefab);
                _meteorImpactT = Template(_meteorImpactPrefab);
                _waterImpactT = Template(water);
            }

            private static GameObject Template(GameObject prefab)
            {
                if (prefab == null) return null;
                var t = UnityEngine.Object.Instantiate(prefab, _templates, false);
                t.name = prefab.name;
                // scripts first (some require the Rigidbody), then physics
                foreach (var c in t.GetComponentsInChildren<Component>(true))
                    if (c != null && (c is LargeWorldEntity || c is UniqueIdentifier || c is FMOD_CustomEmitter || c is WorldForces))
                        UnityEngine.Object.DestroyImmediate(c);
                foreach (var c in t.GetComponentsInChildren<Component>(true))
                    if (c != null && (c is Rigidbody || c is Collider))
                        UnityEngine.Object.DestroyImmediate(c);
                return t;
            }

            private static Vector3 MeteorRandomVector()
            {
                return new Vector3(UnityEngine.Random.Range(-_mDiv, _mDiv), UnityEngine.Random.Range(-_mDiv, _mDiv), UnityEngine.Random.Range(-_mDiv, _mDiv));
            }

            // BZ VFXWeatherManager.UpdateMeteor + VFXMeteorController.Update / UpdateTransformPosition
            private static void UpdateMeteor(Vector3 cp, float mi, bool deep, float dt)
            {
                var fp = cp;
                fp.y = Mathf.Max(_ocean, fp.y);
                _meteorFg.transform.position = fp;
                if (deep) _meteorIntensity = 0f;
                else
                {
                    float inten = _meteorIntensity;   // BZ reads meteorController.intensity (last frame's) before writing it
                    if (inten > 0.85f && _closeUpT != null)
                    {
                        float t = Mathf.Clamp01(inten * 2f - 1f);
                        if (_cuTimer < 0f) _cuTimer = UnityEngine.Random.value * Mathf.Lerp(_cuMaxDelay, _cuMinDelay, t);
                        _cuTimer -= dt;
                        if (_cuTimer <= 0f)
                        {
                            _cuTimer = UnityEngine.Random.value * Mathf.Lerp(_cuMaxDelay, _cuMinDelay, t);
                            var pos = cp + UnityEngine.Random.insideUnitSphere * UnityEngine.Random.Range(0f, _cuRange);
                            pos.y = cp.y;
                            CallMeteorStrike(cp, pos);
                        }
                    }
                    else _cuTimer = -1f;
                    _meteorIntensity = mi;
                }

                if (_meteorIntensity > 0f)
                {
                    if (_meteorFg.isStopped) { _meteorBg.Play(); _meteorFg.Play(); }
                    if (_ambTimer < 0f) _ambTimer = UnityEngine.Random.value * Mathf.Lerp(_mMaxDelay, _mMinDelay, _meteorIntensity);
                    _ambTimer -= dt;
                    if (_ambTimer <= 0f)
                    {
                        _ambTimer = UnityEngine.Random.value * Mathf.Lerp(_mMaxDelay, _mMinDelay, _meteorIntensity);
                        SpawnAmbientMeteor();
                    }
                }
                else if (_ambTimer >= 0f)
                {
                    _ambTimer = -1f;
                    _meteorBg.Stop();
                    _meteorFg.Stop();
                }
            }

            // BZ VFXMeteorController.SpawnAmbiantMeteor. EmitParams.position is in the system's simulation space: BZ passes
            // the offset as is; with a world-space system that would put the meteors around the world origin (the
            // Subnautica half here), so the controller's position is added in that case.
            private static void SpawnAmbientMeteor()
            {
                float f = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
                float num = UnityEngine.Random.Range(_mMinTarget, _mMaxTarget);
                var v = new Vector3(Mathf.Sin(f), 0f, Mathf.Cos(f)) * num;
                var v2 = _mDir + MeteorRandomVector() * _mDiv;
                float num2 = UnityEngine.Random.Range(_mMinStart, _mMaxStart);
                var position = v + v2 * num2;
                if (position.y < 50f) { _ambLow++; return; }
                var ps = num > _mOptDist ? _meteorBg : _meteorFg;
                _meteorEmit.position = ps.main.simulationSpace == ParticleSystemSimulationSpace.World ? _meteorFg.transform.position + position : position;
                _meteorEmit.velocity = -v2 * UnityEngine.Random.Range(_mMinSpeed, _mMaxSpeed);
                ps.Emit(_meteorEmit, 1);
                Count(ps, 1);
                if (ps == _meteorBg) _ambBg++; else _ambFg++;
            }

            // BZ VFXWeatherManager.CallMeteorStrike(target, correction: true) + VFXMeteorController.CallStrike
            private static void CallMeteorStrike(Vector3 cp, Vector3 target)
            {
                var origin = target + UnityEngine.Random.insideUnitSphere * _cuRange;
                // BZ's prevCameraPos starts at Vector3.zero, which throws its first close-up meteor (camera position x 15)
                // far away; here it starts at the first strike's camera position.
                if (!_prevCamSet) { _prevCam = cp; _prevCamSet = true; }
                var corr = (cp - _prevCam) * _cuPosCorr;
                target += corr;
                origin += corr;
                _prevCam = cp;
                origin.y += UnityEngine.Random.Range(300f, 400f);
                if (origin.y < _ocean) { _cuUnderwater++; return; }               // BZ: !Ocean.GetIsUnderwater(origin)
                if (Vector3.Distance(target, cp) < _mSafe) { _cuSafe++; return; } // VFXMeteorController.safeDistance
                if (RegionBlend(target) <= 0f) { _cuSnSide++; return; }           // no BZ meteors landing in the SN half
                var go = UnityEngine.Object.Instantiate(_closeUpT, _runnerTransform, false);
                go.transform.position = origin;
                go.transform.LookAt(target);
                var m = new Meteor { Go = go, Ps = go.GetComponent<ParticleSystem>(), Target = target, Dir = target - origin };
                m.WhooshDist = m.Dir.magnitude * _mvSpeed;
                if (m.Ps != null) m.Ps.Play();
                Meteors.Add(m);
                _closeUps++;
            }

            // BZ VFXMeteor.Update / OnTriggerEnter / StopAndKill. The trigger contact is a line cast along each frame's
            // step (the prefab's trigger collider and rigidbody are removed). Damage is left out: BZ applies
            // RadiusDamage(20, target, 10 m) at the target, which is never within VFXMeteorController.safeDistance (35 m)
            // of the camera.
            private static void TickMeteors(Vector3 cp, float dt)
            {
                for (int i = Meteors.Count - 1; i >= 0; i--)
                {
                    var m = Meteors[i];
                    if (m.Go == null || (m.Crashed && Time.time >= m.KillAt))
                    {
                        if (m.Go != null) UnityEngine.Object.Destroy(m.Go);
                        StormSounds.Stop(ref m.Whoosh);
                        Meteors.RemoveAt(i);
                        continue;
                    }
                    var tr = m.Go.transform;
                    var prev = tr.position;
                    tr.Translate(m.Dir * (_mvSpeed * dt), Space.World);
                    var pos = tr.position;
                    if (!m.Crashed)
                    {
                        if (Physics.Linecast(prev, pos, out var hit, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) && hit.point.y >= _ocean)
                        {
                            var at = hit.point;
                            if (_meteorImpactT != null) Spawn(_meteorImpactT, at, new Vector3(-90f, 0f, 0f) + m.Dir * 0.12f);
                            StormSounds.OneShot("meteor impact", StormSounds.CrashPath, at, _b);
                            try
                            {
                                var pl = Player.main;
                                if (pl != null && !pl.cinematicModeActive && MainCameraControl.main != null)
                                {
                                    float k = (1f - Mathf.Clamp01(Vector3.Distance(at, cp) / _shakeR)) * _shakeI;
                                    MainCameraControl.main.ShakeCamera(k, _shakeD, (MainCameraControl.ShakeMode)_shakeMode, _shakeF);
                                }
                            }
                            catch { }
                            _meteorGround++;
                            Crash(m);
                        }
                        else
                        {
                            float d = Vector3.Distance(pos, m.Target);
                            bool under = pos.y < _ocean;
                            if (d < 0.001f || under)
                            {
                                if (under)
                                {
                                    var at = pos;
                                    at.y = _ocean;
                                    if (_waterImpactT != null) Spawn(_waterImpactT, at, new Vector3(-90f, 0f, 0f) + m.Dir * 0.12f);
                                    float depth = 0f;
                                    try { if (Player.main != null) depth = Player.main.GetDepth(); } catch { }
                                    StormSounds.OneShot("meteor water", StormSounds.WaterPath, at, _b, "depth", depth);
                                    _meteorWater++;
                                }
                                Crash(m);
                            }
                            else if (!m.Whooshed && d < m.WhooshDist)
                            {
                                m.Whooshed = true;
                                m.Whoosh = StormSounds.Start3D("meteor whoosh", StormSounds.WhooshPath, pos, _b);
                            }
                        }
                    }
                    StormSounds.Move(m.Whoosh, pos);   // FMOD_CustomEmitter followParent
                }
            }

            private static void Crash(Meteor m)
            {
                if (m.Ps != null) m.Ps.Stop();
                m.Crashed = true;
                m.KillAt = Time.time + 2f;
            }

            private static void Spawn(GameObject template, Vector3 pos, Vector3 euler)
            {
                var go = UnityEngine.Object.Instantiate(template, _runnerTransform, false);
                go.transform.position = pos;
                go.transform.eulerAngles = euler;
                UnityEngine.Object.Destroy(go, 10f);
            }

            public static string DescribeMeteors()
            {
                if (!_meteors.Value) return "off ([BzWeather] Meteors)";
                if (_state != State.Ready) return "not loaded (" + _state.ToString().ToLowerInvariant() + ")";
                if (_meteorFg == null || _meteorBg == null) return "missing from bz_storm_vfx.bundle (rebuild with tools/extract_bz_storm_vfx.py)";
                return F2("{0}, intensity {1:F2}, sim space {2}, playing {3}, ambient emitted fg {4} bg {5} (below 50 m skipped {6}), particles fg {7} bg {8}; " +
                          "close-up prefab {9} impact {10} water impact {11}; close-ups {12} (in flight {13}, ground {14}, water {15}; skipped: safe distance {16}, " +
                          "origin under water {17}, SN side {18}), close-up timer {19:F1}",
                    MeteorActive ? "native" : "off", _meteorIntensity, _meteorFg.main.simulationSpace, _meteorFg.isPlaying ? "yes" : "no", _ambFg, _ambBg, _ambLow,
                    _meteorFg.particleCount, _meteorBg.particleCount, _closeUpT != null ? "yes" : "no", _meteorImpactT != null ? "yes" : "no",
                    _waterImpactT != null ? "yes" : "no", _closeUps, Meteors.Count, _meteorGround, _meteorWater, _cuSafe, _cuUnderwater, _cuSnSide, _cuTimer);
            }

            public static string Describe()
            {
                var sb = new System.Text.StringBuilder();
                sb.Append(_state.ToString().ToLowerInvariant());
                if (_state != State.Ready) sb.Append(" (").Append(_why).Append(')');
                if (Deps.Count > 0)
                {
                    int ok = Deps.Count(d => d.Result == "ok");
                    sb.Append(F2(", deps {0}/{1}", ok, Deps.Count));
                    var bad = Deps.Where(d => d.Result != "ok" && d.Result != "not started" && d.Result != "loading").ToList();
                    if (bad.Count > 0) sb.Append(" [").Append(string.Join("; ", bad.Select(d => d.Key + ": " + d.Result).ToArray())).Append(']');
                }
                if (_state != State.Ready) return sb.ToString();
                sb.Append(F2(", materials ok {0} swapped {1} missing {2}, impact prefab {3}", _matOk, _matShaderSwapped, _matMissing, _impactPrefab != null ? "yes" : "no"));
                sb.Append(F2(", hail {0} lightning {1}", HailActive ? "native" : "off", LightningActive ? "native" : "off"));
                sb.Append(F2(", hail rate {0:F0}/s (underwater {1}, impacts {2})", _hailRate, _underwater, _hailHits));
                sb.Append(F2(", strikes {0} (ground {1}, close {2}, land impacts {3}), glowLight {4:F2}", _strikes, _ground, _close, _impacts,
                    _glowLight != null ? _glowLight.intensity : 0f));
                sb.Append("; systems:");
                foreach (var kv in Systems)
                {
                    var ps = kv.Value;
                    if (ps == null) { sb.Append(' ').Append(kv.Key).Append(" gone"); continue; }
                    Emitted.TryGetValue(ps, out var em);
                    sb.Append(F2(" {0} n={1} rate={2:F0}{3}{4}", kv.Key, ps.particleCount, ps.emission.enabled ? ps.emission.rateOverTime.constant : 0f,
                        em > 0 ? " emitted=" + em : "", ps.isPlaying ? "" : " (stopped)"));
                }
                return sb.ToString();
            }
        }

        /// <summary>On BZ's falling-hail particle system: Unity sends OnParticleCollision here (collision module, send messages).</summary>
        private sealed class HailCollisionRelay : MonoBehaviour
        {
            private void OnParticleCollision(GameObject other) => StormVfx.OnHailCollision(other);
        }

        /// <summary>BZ's weather sounds (VFXWeatherManager "SFX" fields and its four FMOD_CustomLoopingEmitters on
        /// VFXWeatherManager/AudioAssets, VFXMeteor's sounds; paths read offline into bz_storm_vfx.json "sounds" and
        /// "meteorController.closeUp"). The events are BZ's, resolved through BzAudio's path hooks on FMODUWE.PathToGUID.
        /// Played as BZ does (decomp/bz):
        ///   lightning strike   lightningOSSound at the target, parameter "depth" = camera y; close strike (target nearer than
        ///                      lightningCloseDistanceThreshold) also lightningCloseOSSound at the origin and, on a land hit,
        ///                      lightningHitOSSound at the target. No extra delay: BZ starts them in the strike's frame.
        ///   wind loop          always on (playOnAwake), "wind" = windSpeed (0 indoors), "surface" = 1 when the player is underwater
        ///   hail loop          while hailIntensity > 0, precipitation on, camera not deeper than ocean - 20 m
        ///   meteor loop        while meteorIntensity > 0 and the camera is not in deep water
        ///   whiteout loop, hail_os one-shots: BZ gates both on IsPlayerUnderCover(), which is always false in BZ, so never.
        /// Loops sit at the camera (AudioAssets follows it). Region blend: nothing plays where the camera's blend is 0,
        /// volumes are scaled by the blend and the wind parameter uses the blended wind speed.
        /// Every start is checked one frame later with EventInstance.getPlaybackState (logged for the first 3 per sound).</summary>
        private static class StormSounds
        {
            public static string StrikePath = "event:/bz/env/gen/arctic_surface_lightning_strike", ClosePath = "event:/bz/env/gen/closelightning_strike",
                HitPath = "event:/bz/env/gen/closelightning_explosion", HailOsPath = "event:/bz/env/gen/hail_os",
                WhooshPath = "event:/bz/env/gen/meteor_whoosh", CrashPath = "event:/bz/env/gen/meteor_impact", WaterPath = "event:/bz/env/gen/meteor_impact_water";

            private sealed class Loop
            {
                public string Name, Path, State = "idle";
                public FMOD.Studio.EventInstance Inst;
                public bool Playing;
                public float NextTry, Volume, P1, P2;
                public int Starts;
            }
            private static readonly Loop Wind = new Loop { Name = "wind", Path = "event:/bz/env/gen/wind" };
            private static readonly Loop Hail = new Loop { Name = "hail", Path = "event:/bz/env/gen/hail" };
            private static readonly Loop MeteorLoop = new Loop { Name = "meteor", Path = "event:/bz/env/gen/meteor_shower_loop" };
            private static readonly Loop Whiteout = new Loop { Name = "whiteout", Path = "event:/bz/env/gen/whiteout" };
            private static readonly Loop[] Loops = { Wind, Hail, MeteorLoop, Whiteout };

            private sealed class Check { public string Label, Path; public FMOD.Studio.EventInstance Inst; public int Frame; }
            private static readonly List<Check> Checks = new List<Check>();
            private static readonly Dictionary<string, int> Played = new Dictionary<string, int>();
            private static readonly Dictionary<string, int> NotFound = new Dictionary<string, int>();
            private static readonly Dictionary<string, int> CheckedN = new Dictionary<string, int>();
            private static readonly Dictionary<string, string> LastCheck = new Dictionary<string, string>();
            private static string _source = "built-in paths";

            private static bool On => _stormSounds != null && _stormSounds.Value;

            public static void Init(string dir)
            {
                try
                {
                    var man = Path.Combine(dir, "bz_storm_vfx.json");
                    if (!File.Exists(man)) return;
                    var j = JObject.Parse(File.ReadAllText(man));
                    if (j["sounds"] is JObject s)
                    {
                        string Pth(JToken t, string def) => (string)t?["path"] ?? def;
                        var os = s["oneShots"] as JObject;
                        StrikePath = Pth(os?["lightningOSSound"], StrikePath);
                        ClosePath = Pth(os?["lightningCloseOSSound"], ClosePath);
                        HitPath = Pth(os?["lightningHitOSSound"], HitPath);
                        HailOsPath = Pth(os?["hailOSSound"], HailOsPath);
                        var lp = s["loops"] as JObject;
                        Wind.Path = Pth(lp?["windSound"], Wind.Path);
                        Hail.Path = Pth(lp?["hailSound"], Hail.Path);
                        MeteorLoop.Path = Pth(lp?["meteorSound"], MeteorLoop.Path);
                        Whiteout.Path = Pth(lp?["whiteOutSound"], Whiteout.Path);
                        _source = "bz_storm_vfx.json";
                    }
                    if (j["meteorController"]?["closeUp"] is JObject cu)
                    {
                        WhooshPath = (string)cu["whoosh"]?["path"] ?? WhooshPath;
                        CrashPath = (string)cu["crash"]?["path"] ?? CrashPath;
                        WaterPath = (string)cu["hitWater"]?["path"] ?? WaterPath;
                    }
                }
                catch (Exception e) { Plugin.Log.LogWarning("BzWeather: storm sound paths unreadable, using built-in ones: " + e.Message); }
            }

            private static bool FmodReady()
            {
                try { return FMODUnity.RuntimeManager.IsInitialized; } catch { return false; }
            }

#pragma warning disable 618 // FMODUWE.GetEvent(string) is [Obsolete] in SN (prefers FMODAsset); same lookup, BzAudio hooks included
            private static FMOD.Studio.EventInstance Create(string path)
            {
                try
                {
                    var ev = FMODUWE.GetEvent(path);
                    if (ev.isValid() && Described.Add(path)) LogEventInfo(path, ev);
                    return ev;
                }
                catch { return default(FMOD.Studio.EventInstance); }
            }
#pragma warning restore 618

            private static readonly HashSet<string> Described = new HashSet<string>();

            // once per event: its parameters, 3D and one-shot flags (to check the parameter names BZ's code sets)
            private static void LogEventInfo(string path, FMOD.Studio.EventInstance ev)
            {
                try
                {
                    if (ev.getDescription(out var d) != FMOD.RESULT.OK) return;
                    d.is3D(out var is3d);
                    d.isOneshot(out var oneshot);
                    d.getParameterDescriptionCount(out var n);
                    var names = new List<string>();
                    for (int i = 0; i < n; i++)
                        if (d.getParameterDescriptionByIndex(i, out var pd) == FMOD.RESULT.OK)
                            names.Add(F2("{0} [{1:G3}..{2:G3}]", (string)pd.name, pd.minimum, pd.maximum));
                    Plugin.Log.LogInfo($"BzWeather: storm sound {path}: 3D {is3d}, one-shot {oneshot}, parameters: {(names.Count == 0 ? "none" : string.Join(", ", names.ToArray()))}");
                }
                catch { }
            }

            private static void Bump(Dictionary<string, int> d, string k)
            {
                d.TryGetValue(k, out var n);
                d[k] = n + 1;
            }

            private static void AddCheck(string label, string path, FMOD.Studio.EventInstance inst)
            {
                CheckedN.TryGetValue(label, out var n);
                if (n >= 3) return;
                CheckedN[label] = n + 1;
                Checks.Add(new Check { Label = label, Path = path, Inst = inst, Frame = Time.frameCount });
            }

            /// <summary>BZ VFXWeatherManager.PlayOneShotSound: create, parameter, volume, 3D position, start, release.</summary>
            public static void OneShot(string label, string path, Vector3 pos, float volume, string param = null, float value = 0f)
            {
                try
                {
                    if (!On || volume <= 0f || !FmodReady()) return;
                    var ev = Create(path);
                    if (!ev.isValid()) { Bump(NotFound, label); return; }
                    if (param != null) ev.setParameterByName(param, value);
                    ev.setVolume(volume);
                    ev.set3DAttributes(FMODUnity.RuntimeUtils.To3DAttributes(pos));
                    var r = ev.start();
                    ev.release();
                    if (r != FMOD.RESULT.OK) { Bump(NotFound, label + " (start " + r + ")"); return; }
                    Bump(Played, label);
                    AddCheck(label, path, ev);
                }
                catch (Exception e) { Fail("sound " + label, e); }
            }

            /// <summary>A started 3D event the caller keeps (VFXMeteor's whoosh emitter, which follows the meteor).</summary>
            public static FMOD.Studio.EventInstance Start3D(string label, string path, Vector3 pos, float volume)
            {
                try
                {
                    if (!On || volume <= 0f || !FmodReady()) return default(FMOD.Studio.EventInstance);
                    var ev = Create(path);
                    if (!ev.isValid()) { Bump(NotFound, label); return ev; }
                    ev.setVolume(volume);
                    ev.set3DAttributes(FMODUnity.RuntimeUtils.To3DAttributes(pos));
                    if (ev.start() != FMOD.RESULT.OK) { ev.release(); Bump(NotFound, label + " (start failed)"); return default(FMOD.Studio.EventInstance); }
                    Bump(Played, label);
                    AddCheck(label, path, ev);
                    return ev;
                }
                catch (Exception e) { Fail("sound " + label, e); return default(FMOD.Studio.EventInstance); }
            }

            public static void Move(FMOD.Studio.EventInstance ev, Vector3 pos)
            {
                try { if (ev.isValid()) ev.set3DAttributes(FMODUnity.RuntimeUtils.To3DAttributes(pos)); } catch { }
            }

            public static void Stop(ref FMOD.Studio.EventInstance ev)
            {
                try
                {
                    if (ev.isValid()) { ev.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT); ev.release(); }
                }
                catch { }
                ev = default(FMOD.Studio.EventInstance);
            }

            /// <summary>Thunder for the fallback sky flash (native lightning not loaded): one BZ strike sound at a random far
            /// target, as BZ's non-close SpawnLightning picks it.</summary>
            public static void FallbackThunder()
            {
                var cam = MainCamera.camera;
                if (cam == null) return;
                var cp = cam.transform.position;
                var target = cp + UnityEngine.Random.insideUnitSphere * StormVfx.MaxDistance;
                target.y = 0f;
                float vol = _b;
                try { vol *= BzIndoors.OutdoorSoundScale; } catch { }
                OneShot("thunder (fallback flash)", StrikePath, target, vol, "depth", cp.y);
            }

            private static void SetLoop(Loop l, bool play, Vector3 pos, float volume, string p1 = null, float v1 = 0f, string p2 = null, float v2 = 0f)
            {
                if (!play)
                {
                    if (l.Playing)
                    {
                        try { l.Inst.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT); } catch { }
                        l.Playing = false;
                        l.State = "stopped";
                    }
                    return;
                }
                if (!l.Inst.isValid())
                {
                    if (Time.realtimeSinceStartup < l.NextTry) return;
                    l.Inst = Create(l.Path);
                    if (!l.Inst.isValid())
                    {
                        l.NextTry = Time.realtimeSinceStartup + 2f;
                        if (l.State != "event not found")
                            Plugin.Log.LogWarning($"BzWeather: storm sound {l.Name} loop: {l.Path} not found (BzAudio off or not ready yet); retrying every 2 s");
                        l.State = "event not found";
                        Bump(NotFound, l.Name + " loop");
                        return;
                    }
                }
                if (p1 != null) { l.Inst.setParameterByName(p1, v1); l.P1 = v1; }
                if (p2 != null) { l.Inst.setParameterByName(p2, v2); l.P2 = v2; }
                l.Inst.setVolume(volume);
                l.Volume = volume;
                l.Inst.set3DAttributes(FMODUnity.RuntimeUtils.To3DAttributes(pos));
                if (!l.Playing)
                {
                    var r = l.Inst.start();
                    l.Playing = r == FMOD.RESULT.OK;
                    l.State = l.Playing ? "started" : "start failed: " + r;
                    if (l.Playing) { l.Starts++; AddCheck(l.Name + " loop", l.Path, l.Inst); }
                    else l.NextTry = Time.realtimeSinceStartup + 2f;
                }
            }

            private static void StopLoops()
            {
                foreach (var l in Loops)
                {
                    if (!l.Inst.isValid()) { l.Playing = false; continue; }
                    try { l.Inst.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT); l.Inst.release(); } catch { }
                    l.Inst = default(FMOD.Studio.EventInstance);
                    if (l.Playing) l.State = "stopped (region/off)";
                    l.Playing = false;
                }
            }

            // one frame after a start: is FMOD actually playing it?
            private static void VerifyTick()
            {
                for (int i = Checks.Count - 1; i >= 0; i--)
                {
                    var c = Checks[i];
                    if (Time.frameCount <= c.Frame) continue;
                    Checks.RemoveAt(i);
                    string state;
                    try
                    {
                        var r = c.Inst.getPlaybackState(out var st);
                        bool virt = false;
                        if (r == FMOD.RESULT.OK) c.Inst.isVirtual(out virt);
                        state = r == FMOD.RESULT.OK ? st + (virt ? " (virtual)" : "") : "query failed " + r;
                    }
                    catch (Exception e) { state = "query threw " + e.GetType().Name; }
                    LastCheck[c.Label] = state;
                    Plugin.Log.LogInfo($"BzWeather: storm sound check: {c.Label} {c.Path} -> {state}, {Time.frameCount - c.Frame} frame(s) after start");
                }
            }

            /// <summary>Main thread (Runner.LateUpdate), after StormVfx.Late.</summary>
            public static void Update(Camera cam, float b, float[] p)
            {
                VerifyTick();
                if (!On || cam == null || b <= 0f || !FmodReady()) { StopLoops(); return; }
                var pos = cam.transform.position;
                float ocean = 0f;
                try { if (Ocean.main != null) ocean = Ocean.GetOceanLevel(); } catch { }
                bool deep = pos.y < ocean - 20f;   // BZ cameraIsIndeepWater
                bool inside = false, underwater = false;
                try
                {
                    var pl = Player.main;
                    if (pl != null)
                    {
                        inside = pl.IsInside() || pl.currentEscapePod != null;   // BZ: IsInWeatherFreeVolume() || IsInside()
                        underwater = pl.IsUnderwater();
                    }
                }
                catch { }
                try { inside |= BzIndoors.CameraSheltered || BzIndoors.InWeatherFreeVolume(pos); } catch { }
                float outdoor = 1f;
                try { outdoor = BzIndoors.OutdoorSoundScale; } catch { }
                // BZ VFXWeatherManager.UpdateWind: wind = windSpeed * (indoors ? 0 : 1), surface = underwater ? 1 : 0
                SetLoop(Wind, true, pos, b, "wind", inside ? 0f : p[P.WindSpeed] * b, "surface", underwater ? 1f : 0f);
                // BZ UpdateHail: hailIntensity > 0 && precipitationEnabled && !isInSpace && !cameraIsIndeepWater
                SetLoop(Hail, p[P.Hail] * b > 0f && _precip.Value && !deep, pos, b * outdoor);
                // BZ UpdateMeteor: meteorEnabled && !isInSpace && !cameraIsIndeepWater && meteorIntensity > 0
                SetLoop(MeteorLoop, _meteors.Value && !deep && p[P.Meteor] * b > 0f, pos, b * outdoor);
                // BZ UpdateFog: whiteOutSound needs IsPlayerUnderCover() (always false in BZ)
                SetLoop(Whiteout, false, pos, b);
            }

            private static string LoopText(Loop l)
            {
                string live = "";
                try
                {
                    if (l.Inst.isValid() && l.Inst.getPlaybackState(out var st) == FMOD.RESULT.OK) live = " " + st;
                }
                catch { }
                return F2("{0} {1}{2} (starts {3}, vol {4:F2}{5})", l.Name, l.Playing ? "on" : "off", live, l.Starts, l.Volume,
                    l == Wind ? F2(", wind {0:F1}, surface {1:F0}", l.P1, l.P2) : "") + (l.State == "event not found" ? " [event not found]" : "");
            }

            public static string Describe()
            {
                if (!On) return "off ([BzWeather] StormSounds)";
                var sb = new System.Text.StringBuilder();
                Played.TryGetValue("thunder", out var thunder);
                sb.Append(F2("thunder {0}", thunder));
                foreach (var kv in Played) if (kv.Key != "thunder") sb.Append(F2(", {0} {1}", kv.Key, kv.Value));
                sb.Append("; loops: ").Append(string.Join(", ", Loops.Select(LoopText).ToArray()));
                sb.Append("; whiteout and hail_os never play (BZ IsPlayerUnderCover() is always false)");
                if (NotFound.Count > 0) sb.Append("; not found/failed: ").Append(string.Join(", ", NotFound.Select(kv => kv.Key + " " + kv.Value).ToArray()));
                if (LastCheck.Count > 0) sb.Append("; playback 1 frame after start: ").Append(string.Join(", ", LastCheck.Select(kv => kv.Key + "=" + kv.Value).ToArray()));
                sb.Append("; paths from ").Append(_source);
                return sb.ToString();
            }
        }

        // ---------------- status ----------------

        private static string F2(string fmt, params object[] a) => string.Format(CultureInfo.InvariantCulture, fmt, a);

        private static string BuildStatus()
        {
            if (!_loaded) return "BzWeather: off" + (_loadError != null ? " (" + _loadError + ")" : "");
            var sb = new System.Text.StringBuilder("BzWeather: ");
            sb.Append(_weatherOn ? "weather on" : "weather off").Append(_skyOn ? ", sky on" : ", sky off");
            sb.Append(F2("; region blend {0:F2} at player ({1:F0},{2:F0},{3:F0}), camera blend {4:F2}", RegionBlend(_pos), _pos.x, _pos.y, _pos.z, _b));
            if (_weatherOn)
            {
                sb.Append("; profile ").Append(_profile?.Name ?? "-");
                sb.Append(_volume != null ? F2(" (trigger {0} prio {1})", _volume.Name, _volume.Priority) : " (default, no trigger)");
                if (_target != null)
                {
                    float left = _target.Duration > 1e6f ? -1f : _target.End - Time.time;
                    sb.Append(F2("; event {0} [{1}] set {2} danger {3}, {4}, crossfade {5:F2}", _target.Event.Id, _target.Event.Name,
                        _target.Set?.Name ?? "-", _target.Set != null ? new[] { "None", "Mild", "Dangerous", "Extreme" }[Mathf.Clamp(_target.Set.Danger, 0, 3)] : "-",
                        left < 0f ? "held (ForceEvent)" : F2("{0:F0}/{1:F0} s left", left, _target.Duration), _xfade));
                    if (Timeline.Count > 1) sb.Append("; next ").Append(string.Join(" > ", Timeline.Skip(1).Take(3).Select(n => n.Event.Id)));
                }
                sb.Append(F2("; T {0:F1} C, wind {1:F1} mph dir {2:F0} ({3:F1} m/s at player), feels-like {4}",
                    _cur[P.Temperature], _cur[P.WindSpeed], _cur[P.WindDir], _windForce.magnitude,
                    float.IsNaN(FeelsLikeAirTemperature(_pos)) ? "n/a (SN side)" : FeelsLikeAirTemperature(_pos).ToString("F1", CultureInfo.InvariantCulture) + " C"));
                sb.Append(F2("; cloud {0:F2} fog {1:F2}/{2:F2} smoke {3:F2} snow {4:F2} rain {5:F2} hail {6:F2} lightning {7:F2} meteor {8:F2} aurora {9:F2}",
                    _cur[P.CloudCoverage], _cur[P.FogDensity], _cur[P.FogHeight], _cur[P.Smokiness], _cur[P.Snow], _cur[P.Rain], _cur[P.Hail],
                    _cur[P.Lightning], _cur[P.Meteor], _cur[P.Aurora]));
                sb.Append("; native VFX ").Append(StormVfx.Describe());
                sb.Append("; meteors ").Append(StormVfx.DescribeMeteors());
                sb.Append("; storm sounds ").Append(StormSounds.Describe());
                sb.Append("; particles ").Append(Precip.Describe());
                sb.Append("; skydome ").Append(Skydome.Describe());
                sb.Append("; temperature wiring ").Append(_wiredTo);
                try { sb.Append("; ").Append(BzIndoors.Status).Append("; ").Append(BzLadders.Status); } catch { }
            }
            var m = uSkyManager.main;
            if (m != null)
                sb.Append(F2("; sky: Exposure {0:F2} SunSize {1:F2} Rayleigh {2:F2} Mie {3:F2} NorthPole {4:F0} SunDir {5:F0} sunMaxAngle {6:F0} " +
                             "skyFogDensity {7:F5} fogColor ({8:F2},{9:F2},{10:F2}) sun I {11:F2} col ({12:F2},{13:F2},{14:F2}) time {15:F2}",
                    m.Exposure, m.SunSize, m.RayleighScattering, m.MieScattering, m.NorthPoleOffset, m.SunDirection, m.sunMaxAngle,
                    m.skyFogDensity, _lastFogColor.r, _lastFogColor.g, _lastFogColor.b, _lastSunIntensity, _lastSunColor.r, _lastSunColor.g,
                    _lastSunColor.b, m.Timeline01));
            else sb.Append("; sky: no uSkyManager");
            sb.Append(F2("; data {0} profiles {1} sets {2} events {3} volumes; hooks {4}; errors {5}", Profiles.Count, Sets.Count, Events.Count,
                Volumes.Count, Hooks.Count == 0 ? "none" : string.Join(", ", Hooks), _errors));
            if (_lastError != null) sb.Append(" (last: ").Append(_lastError).Append(')');
            return sb.ToString();
        }
    }
}
