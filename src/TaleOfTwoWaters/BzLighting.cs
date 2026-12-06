using System;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's sun and ambient light in the Below Zero half (region blend from <see cref="BzWeather.RegionBlend"/>,
    /// at the camera). See docs/FACTS.md "BZ lighting".
    ///
    /// Both games run the same uSkyLight code (decomp/sn and decomp/bz):
    ///   sun intensity  = Exposure * (SunIntensity * DayTime + MoonIntensity * NightTime) * max(directLightFraction * (1 - eclipse), 0.01)
    ///   _UweTop/BottomAmbientColor = CurrentSky/GroundColor.linear * indirectLightFraction * (1 - eclipse) * ambientLight
    /// with Main-scene values SN Exposure 0.66, SunIntensity 1.37, ambientLight 0.35 and BZ 0.9, 1.52, 1.0
    /// (data/bz_weather/bz_weather.json). BZ does not dim the sun with cloud cover (its sun light reads 1.37 in every
    /// weather), and BZ's deferred shader ("Hidden/Internal-DeferredShadingCustom") multiplies the ambient term by the
    /// GBuffer occlusion and by pow(1 - saturate(N.V - 0.25), 0.33) (0.63 facing .. 1 grazing), which SN's does not;
    /// [BzLighting] AmbientScale stands in for that factor.
    ///
    /// Hook: postfix on uSky.uSkyLight.Update (private, main thread), Priority.Low so it runs after BzWeather's
    /// postfix. It overwrites the sun intensity (BZ formula without the overcast dimming; a lightning flash that
    /// BzWeather added on top is kept) and the two ambient globals (BZ gradients at BZ strength). SN's own Update
    /// recomputes both every frame, so nothing needs restoring when the camera leaves the region.
    /// It also drives the day/night terrain emission of the BZ palette (<see cref="BzPalette.UpdateEmission"/>).
    /// </summary>
    internal static class BzLighting
    {
        private static ConfigEntry<float> _ambientScale;
        private static ConfigEntry<bool> _matchSun, _matchAmbient, _terrainEmission;

        // Main-scene values; replaced by data/bz_weather/bz_weather.json when present.
        private static float _snExp = 0.66f, _snSun = 1.37f, _snMoon = 0.5f, _snAmb = 0.35f;
        private static float _bzExp = 0.9f, _bzSun = 1.52f, _bzMoon = 1f, _bzAmb = 1f;
        private static uSky.uSkyAmbient _bzAmbient;
        private static string _source = "built-in values";
        private static bool _hooked;

        private static Light _sunLight;
        private static float _b, _lastTarget, _lastBefore, _lastExtra, _lastStrength;
        private static Color _lastTop;
        private static long _frames;
        private static int _errors;
        private static string _lastError;

        public static string Status
        {
            get
            {
                try
                {
                    if (!_hooked) return "BzLighting: off or not hooked" + (_lastError != null ? " (" + _lastError + ")" : "");
                    return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "BzLighting: on ({0}); camera blend {1:F2}; sun I {2:F2} (before {3:F2}, flash +{4:F2}; match {5}); " +
                        "ambient top ({6:F3},{7:F3},{8:F3}) strength {9:F2} (SN {10:F2} -> BZ {11:F2} x AmbientScale {12:F2}; match {13}); " +
                        "SN exp/sun {14:F2}/{15:F2}, BZ {16:F2}/{17:F2}; {18}; frames {19}, errors {20}{21}",
                        _source, _b, _lastTarget, _lastBefore, _lastExtra, _matchSun.Value,
                        _lastTop.r, _lastTop.g, _lastTop.b, _lastStrength, _snAmb, _bzAmb, _ambientScale.Value, _matchAmbient.Value,
                        _snExp, _snSun, _bzExp, _bzSun, BzPalette.EmissionStatus, _frames, _errors,
                        _lastError != null ? " (last: " + _lastError + ")" : "");
                }
                catch (Exception e) { return "BzLighting: status failed: " + e.Message; }
            }
        }

        public static void Apply(Harmony harmony, ConfigFile cfg, string weatherJson)
        {
            const string S = "BzLighting";
            _matchSun = cfg.Bind(S, "MatchSun", true,
                "Sun intensity in the BZ region as BZ computes it (BZ exposure and SunIntensity, no dimming by cloud cover). " +
                "Overrides [BzWeather] OvercastSunDim there; lightning flashes are kept.");
            _matchAmbient = cfg.Bind(S, "MatchAmbient", true,
                "Ambient globals (_UweTopAmbientColor/_UweBottomAmbientColor) in the BZ region from BZ's ambient gradients at BZ's strength (uSkyLight.ambientLight 1.0 instead of SN's 0.35).");
            _ambientScale = cfg.Bind(S, "AmbientScale", 1.0f,
                "Multiplier on BZ's ambient strength. BZ's deferred shader scales ambient by pow(1 - saturate(N.V - 0.25), 0.33) (0.63..1) and SN's does not; 0.8 is about its average. 1 = BZ's raw value.");
            _terrainEmission = cfg.Bind(S, "TerrainEmission", true,
                "Day/night terrain emission of the BZ palette as BZ's terrain shader does it (lerp of _Cap/_SideEmissionScale and their Night values by _UweLocalLightScalar).");
            try { Load(weatherJson); }
            catch (Exception e) { _source = "built-in values (" + e.Message + ")"; }

            var update = AccessTools.Method(typeof(uSky.uSkyLight), "Update");
            if (update == null) { _lastError = "uSkyLight.Update not found"; Plugin.Log.LogWarning("BzLighting: " + _lastError + "; disabled."); return; }
            harmony.Patch(update, postfix: new HarmonyMethod(typeof(BzLighting), nameof(SkyLightPostfix)) { priority = Priority.Low });
            _hooked = true;
            Plugin.Log.LogInfo($"BzLighting: uSkyLight.Update postfix (after BzWeather); {_source}; SN exp {_snExp} sun {_snSun} amb {_snAmb}, " +
                               $"BZ exp {_bzExp} sun {_bzSun} amb {_bzAmb}");
        }

        private static void Load(string file)
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) { _source = "built-in values (no bz_weather.json)"; return; }
            var j = JObject.Parse(File.ReadAllText(file));
            var bzL = j["uSkyLight"] as JObject; var bzM = j["uSkyManager"] as JObject;
            var snL = j["sn"]?["uSkyLight"] as JObject; var snM = j["sn"]?["uSkyManager"] as JObject;
            _bzSun = F(bzL, "SunIntensity", _bzSun); _bzMoon = F(bzL, "MoonIntensity", _bzMoon); _bzAmb = F(bzL, "ambientLight", _bzAmb);
            _bzExp = F(bzM, "Exposure", _bzExp);
            _snSun = F(snL, "SunIntensity", _snSun); _snMoon = F(snL, "MoonIntensity", _snMoon); _snAmb = F(snL, "ambientLight", _snAmb);
            _snExp = F(snM, "Exposure", _snExp);
            if (bzL?["Ambient"] is JObject a)
                _bzAmbient = new uSky.uSkyAmbient { SkyColor = G(a["SkyColor"]), EquatorColor = G(a["EquatorColor"]), GroundColor = G(a["GroundColor"]) };
            _source = "bz_weather.json" + (_bzAmbient == null ? " without BZ ambient gradients" : "");
        }

        private static float F(JObject o, string k, float def) => o?[k] != null && o[k].Type != JTokenType.Null ? (float)o[k] : def;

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

        private static readonly int IdTop = Shader.PropertyToID("_UweTopAmbientColor");
        private static readonly int IdBottom = Shader.PropertyToID("_UweBottomAmbientColor");
        private static readonly int IdLocalLight = Shader.PropertyToID("_UweLocalLightScalar");

        private static void SkyLightPostfix(uSky.uSkyLight __instance)
        {
            try
            {
                var m = uSkyManager.main;
                if (__instance == null || m == null || !m.SkyUpdate) return;
                _frames++;
                if (_terrainEmission.Value) BzPalette.UpdateEmission(Shader.GetGlobalFloat(IdLocalLight));

                var cam = MainCamera.camera;
                Vector3 pos = cam != null ? cam.transform.position : (Player.main != null ? Player.main.transform.position : Vector3.zero);
                _b = BzWeather.RegionBlend(pos);
                if (_b <= 0f || m.spaceTransition > 0f) return;
                float b = _b;
                // BzSky blends uSkyManager.Exposure itself; without it the live value is SN's.
                bool skyBlended = Plugin.BzSkySetting != null && Plugin.BzSkySetting.Value;
                float expTarget = skyBlended ? m.Exposure : Mathf.Lerp(_snExp, _bzExp, b);
                float eclipse = m.Eclipse();

                if (_matchSun.Value)
                {
                    if (_sunLight == null && m.SunLight != null) _sunLight = m.SunLight.GetComponent<Light>();
                    if (_sunLight != null)
                    {
                        float dlf = Mathf.Max(m.GetDirectLightFraction() * (1f - eclipse), 0.01f);
                        float day = m.DayTime, night = m.NightTime;
                        float target = expTarget * (Mathf.Lerp(_snSun, _bzSun, b) * day + Mathf.Lerp(_snMoon, _bzMoon, b) * night) * dlf;
                        // What uSkyLight computed from the fields BzWeather's prefix set; anything above it is BzWeather's flash.
                        float computed = m.Exposure * (__instance.SunIntensity * day + __instance.MoonIntensity * night) * dlf;
                        float extra = _sunLight.intensity - computed;
                        if (extra < 0.01f) extra = 0f;
                        _lastBefore = _sunLight.intensity;
                        _sunLight.intensity = target + extra;
                        _lastTarget = target + extra;
                        _lastExtra = extra;
                    }
                }

                if (_matchAmbient.Value && _bzAmbient != null && __instance.Ambient != null)
                {
                    float ind = m.GetIndirectLightFraction() * (1f - eclipse);
                    float expFix = skyBlended ? 1f : expTarget / Mathf.Max(m.Exposure, 1e-4f);
                    Color snTop = __instance.CurrentSkyColor, snBot = __instance.CurrentGroundColor, bzTop, bzBot;
                    var keep = __instance.Ambient;
                    try
                    {
                        __instance.Ambient = _bzAmbient;
                        bzTop = __instance.CurrentSkyColor * expFix;
                        bzBot = __instance.CurrentGroundColor * expFix;
                    }
                    finally { __instance.Ambient = keep; }
                    float snS = __instance.ambientLight, bzS = _bzAmb * Mathf.Max(0f, _ambientScale.Value);
                    Color top = Color.Lerp(snTop.linear * snS, bzTop.linear * bzS, b) * ind;
                    Color bot = Color.Lerp(snBot.linear * snS, bzBot.linear * bzS, b) * ind;
                    Shader.SetGlobalVector(IdTop, top);
                    Shader.SetGlobalVector(IdBottom, bot);
                    _lastTop = top;
                    _lastStrength = Mathf.Lerp(snS, bzS, b);
                }
            }
            catch (Exception e)
            {
                if (_errors++ < 5) Plugin.Log.LogError("BzLighting: uSkyLight.Update postfix: " + e);
                _lastError = e.GetType().Name + ": " + e.Message;
            }
        }
    }
}
