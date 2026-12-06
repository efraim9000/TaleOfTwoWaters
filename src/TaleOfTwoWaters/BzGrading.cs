using System;
using System.Globalization;
using System.IO;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.PostProcessing;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's camera post-processing (colour grading, eye adaptation, bloom) in the Below Zero half, blended by
    /// <see cref="BzWeather.RegionBlend"/> at the camera. See docs/FACTS.md "BZ camera post-processing".
    ///
    /// Both games use Unity's Post-processing Stack v1 on the MainCamera (PostProcessingBehaviour, then ColorCorrection),
    /// with the same component code (decomp/sn and decomp/bz, UnityEngine.PostProcessing.*). What differs is the profile
    /// (tools/extract_bz_grading.py, data/bz_grading/bz_grading.json):
    ///   SN default_Post-FXProfile: colour grading off in the asset (the Graphics > Color Grading option turns it on with
    ///     Neutral (1) or ACES (2), postExposure 0, saturation 1), no eye adaptation, bloom intensity 0.2.
    ///   BZ filmic_Post-FXProfile (always used, always ACES): postExposure 1.15 EV, saturation 1.1, eye adaptation on
    ///     (progressive, dynamic key, luminance clamped to 2^-5 .. 2^-1.15), bloom intensity 0.08.
    /// Both games multiply the result by 2 * ColorCorrection exposure (0.5 above water, 1 below): SN in its own blit,
    /// BZ through colorGrading.basic.brightness. That part already matches.
    ///
    /// Hook: postfix on UwePostProcessingManager.Update (private, main thread). SN's manager re-applies the grading
    /// option (enabled + tonemapper) only when an option changes, and that runs inside Update, so the postfix sees the
    /// final value each frame. Values are written only when they change (writing ColorGradingModel.settings marks the
    /// LUT dirty). SN's own values are captured while the camera is in the SN half and written back when it returns.
    ///
    /// Eye adaptation blend: with min = max luminance L the auto exposure is a constant key(L)/L
    /// (key = 1.03 - 2 / (2 + log2(L + 1)), "Hidden/Post FX/Eye Adaptation" AUTO_KEY_VALUE). key(L0)/L0 = 1 at
    /// L0 = 2^-3.53, so lerping min/max from log2(L0) to BZ's (-5, -1.15) starts at exactly SN's exposure.
    /// </summary>
    internal static class BzGrading
    {
        private static ConfigEntry<bool> _matchGrading, _matchEye, _matchBloom;
        private static ConfigEntry<float> _switchAt, _exposureOffset;

        // BZ filmic_Post-FXProfile; replaced by data/bz_grading/bz_grading.json when present.
        private static float _bzPostExposure = 1.15f, _bzSaturation = 1.1f, _bzContrast = 1f, _bzBloom = 0.08f;
        private static float _bzEaLow = 45f, _bzEaHigh = 95f, _bzEaMin = -5f, _bzEaMax = -1.15f, _bzEaKey = 0.25f;
        private static float _bzEaSpeedUp = 2f, _bzEaSpeedDown = 1f;
        private static bool _bzEaDynamic = true;
        private static int _bzEaType = 0, _bzEaLogMin = -8, _bzEaLogMax = 4;
        private static string _source = "built-in values";
        private static bool _hooked;
        private static float _ev0;

        // SN baseline (captured while the camera is outside the BZ region).
        private static PostProcessingProfile _profile;
        private static bool _applied, _captured;
        private static float _snBloom, _snPostExposure, _snSaturation, _snContrast;
        private static bool _snEaEnabled;
        private static EyeAdaptationModel.Settings _snEa;

        private static float _b;
        private static int _mode;
        private static long _frames, _writes;
        private static int _errors;
        private static string _lastError;

        public static string Status
        {
            get
            {
                try
                {
                    if (!_hooked) return "BzGrading: off or not hooked" + (_lastError != null ? " (" + _lastError + ")" : "");
                    var p = _profile;
                    string live = "no profile yet";
                    if (p != null)
                    {
                        var cg = p.colorGrading.settings;
                        var ea = p.eyeAdaptation.settings;
                        live = string.Format(CultureInfo.InvariantCulture,
                            "grading {0} {1} postExposure {2:F2} saturation {3:F2}; eye adaptation {4} min {5:F2} max {6:F2} EV; bloom {7:F3}",
                            p.colorGrading.enabled ? "on" : "off", cg.tonemapping.tonemapper, cg.basic.postExposure, cg.basic.saturation,
                            p.eyeAdaptation.enabled ? "on" : "off", ea.minLuminance, ea.maxLuminance, p.bloom.settings.bloom.intensity);
                    }
                    return string.Format(CultureInfo.InvariantCulture,
                        "BzGrading: on ({0}); camera blend {1:F2}; SN option ColorGrading {2} ({3}); applied {4}; live: {5}; " +
                        "SN baseline bloom {6:F3} postExposure {7:F2} saturation {8:F2} eye {9}; BZ postExposure {10:F2} saturation {11:F2} " +
                        "bloom {12:F3} eye {13:F2}..{14:F2} EV; EV0 {15:F2}; match grading {16} eye {17} bloom {18}; writes {19}, frames {20}, errors {21}{22}",
                        _source, _b, _mode, _mode == 0 ? "Off" : _mode == 1 ? "Neutral" : "Filmic", _applied, live,
                        _snBloom, _snPostExposure, _snSaturation, _snEaEnabled ? "on" : "off", _bzPostExposure, _bzSaturation,
                        _bzBloom, _bzEaMin, _bzEaMax, _ev0, _matchGrading.Value, _matchEye.Value, _matchBloom.Value,
                        _writes, _frames, _errors, _lastError != null ? " (last: " + _lastError + ")" : "");
                }
                catch (Exception e) { return "BzGrading: status failed: " + e.Message; }
            }
        }

        public static void Apply(Harmony harmony, ConfigFile cfg, string json)
        {
            const string S = "BzGrading";
            _matchGrading = cfg.Bind(S, "MatchGrading", true,
                "In the BZ region use BZ's colour grading: ACES tonemapper, postExposure 1.15 EV, saturation 1.1 (blended from SN's values). " +
                "If SN's Graphics > Color Grading option is Off or Neutral, the tonemapper switches to ACES at TonemapperSwitchBlend.");
            _matchEye = cfg.Bind(S, "EyeAdaptation", true,
                "In the BZ region use BZ's eye adaptation (auto exposure, luminance clamp 2^-5 .. 2^-1.15). BZ pairs it with the +1.15 EV " +
                "postExposure of MatchGrading; on its own it darkens bright scenes.");
            _matchBloom = cfg.Bind(S, "MatchBloom", true, "In the BZ region use BZ's bloom intensity (0.08; SN 0.2).");
            _switchAt = cfg.Bind(S, "TonemapperSwitchBlend", 0.5f,
                "Region blend (0..1) at which the ACES tonemapper replaces SN's Off/Neutral setting. Unused when SN's option is Filmic.");
            _exposureOffset = cfg.Bind(S, "ExposureOffsetEV", 0f,
                "Extra exposure in EV added in the BZ region on top of BZ's (scaled by the region blend). 0 = BZ's own image.");
            try { Load(json); }
            catch (Exception e) { _source = "built-in values (" + e.Message + ")"; }
            _ev0 = SolveNeutralEv();

            var update = AccessTools.Method(typeof(UwePostProcessingManager), "Update");
            if (update == null) { _lastError = "UwePostProcessingManager.Update not found"; Plugin.Log.LogWarning("BzGrading: " + _lastError + "; disabled."); return; }
            harmony.Patch(update, postfix: new HarmonyMethod(typeof(BzGrading), nameof(UpdatePostfix)));
            _hooked = true;
            Plugin.Log.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "BzGrading: UwePostProcessingManager.Update postfix; {0}; BZ postExposure {1} saturation {2} bloom {3} eye {4}..{5} EV, EV0 {6:F3}",
                _source, _bzPostExposure, _bzSaturation, _bzBloom, _bzEaMin, _bzEaMax, _ev0));
        }

        private static void Load(string file)
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) { _source = "built-in values (no bz_grading.json)"; return; }
            var bz = JObject.Parse(File.ReadAllText(file))["bz"] as JObject;
            if (bz == null) { _source = "built-in values (bz_grading.json has no 'bz')"; return; }
            var basic = bz["colorGrading"]?["basic"] as JObject;
            _bzPostExposure = F(basic, "postExposure", _bzPostExposure);
            _bzSaturation = F(basic, "saturation", _bzSaturation);
            _bzContrast = F(basic, "contrast", _bzContrast);
            _bzBloom = F(bz["bloom"] as JObject, "intensity", _bzBloom);
            var ea = bz["eyeAdaptation"] as JObject;
            _bzEaLow = F(ea, "lowPercent", _bzEaLow); _bzEaHigh = F(ea, "highPercent", _bzEaHigh);
            _bzEaMin = F(ea, "minLuminance", _bzEaMin); _bzEaMax = F(ea, "maxLuminance", _bzEaMax);
            _bzEaKey = F(ea, "keyValue", _bzEaKey); _bzEaSpeedUp = F(ea, "speedUp", _bzEaSpeedUp); _bzEaSpeedDown = F(ea, "speedDown", _bzEaSpeedDown);
            _bzEaDynamic = F(ea, "dynamicKeyValue", _bzEaDynamic ? 1f : 0f) != 0f;
            _bzEaType = (int)F(ea, "adaptationType", _bzEaType);
            _bzEaLogMin = (int)F(ea, "logMin", _bzEaLogMin); _bzEaLogMax = (int)F(ea, "logMax", _bzEaLogMax);
            _source = "bz_grading.json (" + ((string)bz["activeProfile"] ?? "?") + ")";
        }

        private static float F(JObject o, string k, float def) => o?[k] != null && o[k].Type != JTokenType.Null ? (float)o[k] : def;

        /// <summary>log2 L with key(L)/L = 1 (dynamic key of PPv1's eye adaptation), about -3.53.</summary>
        private static float SolveNeutralEv()
        {
            double lo = 1.0 / 256, hi = 1.0;
            for (int i = 0; i < 60; i++)
            {
                double m = 0.5 * (lo + hi);
                double key = 1.03 - 2.0 / (2.0 + Math.Log(m + 1.0, 2.0));
                if (key > m) lo = m; else hi = m;
            }
            return (float)Math.Log(0.5 * (lo + hi), 2.0);
        }

        private static void UpdatePostfix(UwePostProcessingManager __instance)
        {
            try
            {
                if (__instance == null || __instance.behaviour == null) return;
                var p = __instance.behaviour.profile;
                if (p == null) return;
                _frames++;
                if (!ReferenceEquals(p, _profile)) { _profile = p; _applied = false; _captured = false; }
                _mode = UwePostProcessingManager.GetColorGradingMode();

                var cam = MainCamera.camera;
                Vector3 pos = cam != null ? cam.transform.position : (Player.main != null ? Player.main.transform.position : Vector3.zero);
                _b = BzWeather.RegionBlend(pos);

                if (_b <= 0f)
                {
                    if (_applied) Restore(p);
                    else Capture(p);
                    return;
                }
                if (!_captured) Capture(p);
                _applied = true;
                Blend(p, _b);
            }
            catch (Exception e)
            {
                if (_errors++ < 5) Plugin.Log.LogError("BzGrading: UwePostProcessingManager.Update postfix: " + e);
                _lastError = e.GetType().Name + ": " + e.Message;
            }
        }

        private static void Capture(PostProcessingProfile p)
        {
            _snBloom = p.bloom.settings.bloom.intensity;
            var cg = p.colorGrading.settings;
            _snPostExposure = cg.basic.postExposure;
            _snSaturation = cg.basic.saturation;
            _snContrast = cg.basic.contrast;
            _snEaEnabled = p.eyeAdaptation.enabled;
            _snEa = p.eyeAdaptation.settings;
            _captured = true;
        }

        // SN's UwePostProcessingManager.SetColorGrading: enabled = mode > 0; mode < 2 -> Neutral, mode < 3 -> ACES.
        private static void SnGrading(ColorGradingModel.Tonemapper current, out bool enabled, out ColorGradingModel.Tonemapper tm)
        {
            enabled = _mode > 0;
            tm = _mode < 2 ? ColorGradingModel.Tonemapper.Neutral : (_mode < 3 ? ColorGradingModel.Tonemapper.ACES : current);
        }

        private static void Restore(PostProcessingProfile p)
        {
            SetBloom(p, _snBloom);
            var cg = p.colorGrading.settings;
            SnGrading(cg.tonemapping.tonemapper, out bool on, out var tm);
            SetGrading(p, on, tm, _snPostExposure, _snSaturation, _snContrast);
            if (p.eyeAdaptation.enabled != _snEaEnabled) { p.eyeAdaptation.enabled = _snEaEnabled; _writes++; }
            var ea = p.eyeAdaptation.settings;
            if (!Mathf.Approximately(ea.minLuminance, _snEa.minLuminance) || !Mathf.Approximately(ea.maxLuminance, _snEa.maxLuminance))
            { p.eyeAdaptation.settings = _snEa; _writes++; }
            _applied = false;
        }

        private static void Blend(PostProcessingProfile p, float b)
        {
            if (_matchBloom.Value) SetBloom(p, Mathf.Lerp(_snBloom, _bzBloom, b));
            else SetBloom(p, _snBloom);

            var cg = p.colorGrading.settings;
            SnGrading(cg.tonemapping.tonemapper, out bool snOn, out var snTm);
            if (_matchGrading.Value)
            {
                bool bzCurve = (snOn && snTm == ColorGradingModel.Tonemapper.ACES) || b >= Mathf.Clamp01(_switchAt.Value);
                bool on = bzCurve || snOn;
                var tm = bzCurve ? ColorGradingModel.Tonemapper.ACES : snTm;
                float pe = bzCurve ? Mathf.Lerp(_snPostExposure, _bzPostExposure, b) + _exposureOffset.Value * b : _snPostExposure;
                SetGrading(p, on, tm, pe, Mathf.Lerp(_snSaturation, _bzSaturation, b), Mathf.Lerp(_snContrast, _bzContrast, b));
            }
            else SetGrading(p, snOn, snTm, _snPostExposure, _snSaturation, _snContrast);

            if (_matchEye.Value)
            {
                if (!p.eyeAdaptation.enabled) { p.eyeAdaptation.enabled = true; _writes++; }
                float min = Mathf.Lerp(_ev0, _bzEaMin, b), max = Mathf.Lerp(_ev0, _bzEaMax, b);
                var ea = p.eyeAdaptation.settings;
                if (Mathf.Abs(ea.minLuminance - min) > 0.005f || Mathf.Abs(ea.maxLuminance - max) > 0.005f || ea.dynamicKeyValue != _bzEaDynamic)
                {
                    ea.lowPercent = _bzEaLow; ea.highPercent = _bzEaHigh;
                    ea.minLuminance = min; ea.maxLuminance = max;
                    ea.keyValue = _bzEaKey; ea.dynamicKeyValue = _bzEaDynamic;
                    ea.adaptationType = (EyeAdaptationModel.EyeAdaptationType)_bzEaType;
                    ea.speedUp = _bzEaSpeedUp; ea.speedDown = _bzEaSpeedDown;
                    ea.logMin = _bzEaLogMin; ea.logMax = _bzEaLogMax;
                    p.eyeAdaptation.settings = ea;
                    _writes++;
                }
            }
            else if (p.eyeAdaptation.enabled != _snEaEnabled) { p.eyeAdaptation.enabled = _snEaEnabled; p.eyeAdaptation.settings = _snEa; _writes++; }
        }

        private static void SetBloom(PostProcessingProfile p, float intensity)
        {
            var s = p.bloom.settings;
            if (Mathf.Abs(s.bloom.intensity - intensity) <= 0.0005f) return;
            s.bloom.intensity = intensity;
            p.bloom.settings = s;
            _writes++;
        }

        private static void SetGrading(PostProcessingProfile p, bool on, ColorGradingModel.Tonemapper tm, float postExposure, float saturation, float contrast)
        {
            if (p.colorGrading.enabled != on) { p.colorGrading.enabled = on; _writes++; }
            var s = p.colorGrading.settings;
            if (s.tonemapping.tonemapper == tm && Mathf.Abs(s.basic.postExposure - postExposure) <= 0.002f
                && Mathf.Abs(s.basic.saturation - saturation) <= 0.002f && Mathf.Abs(s.basic.contrast - contrast) <= 0.002f) return;
            s.tonemapping.tonemapper = tm;
            s.basic.postExposure = postExposure;
            s.basic.saturation = saturation;
            s.basic.contrast = contrast;
            p.colorGrading.settings = s; // marks the LUT dirty (rebuilt next frame)
            _writes++;
        }
    }
}
