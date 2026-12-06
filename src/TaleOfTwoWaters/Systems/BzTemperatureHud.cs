using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's body-heat meter on Subnautica's survival HUD, driven by <see cref="BzTemperature"/>.
    ///
    /// BZ's meter (uGUI.prefab BarsPanel/TemperatureBar, class uGUI_BodyHeatMeter) is a fifth circular bar with the
    /// same hierarchy as SN's water bar (Bar = uGUI_CircularBar, Icon/Icon = Image, Icon/Text = TextMeshProUGUI,
    /// PulseHalo, an Animation with the "IconPulse" clip, identical in both games). BZ's uGUI bundle cannot be loaded in
    /// SN (same CAB name as SN's, BZ-only scripts), so tools/extract_bz_heat_hud.py reads its tuning, layout and images
    /// (thermometer bar texture, snowflake overlay, "Temperature" icon, five-socket background) from the user's BZ
    /// install into data/bz_heat_hud. At runtime SN's own water bar is cloned (its script removed), re-skinned with those
    /// images and driven like BZ's meter: damped value, overlay scrolling and frost alpha below 50 % body heat, pulse
    /// below 20 %, coin flip to the number while the PDA is open. Like BZ's uGUI_SceneHUD it trades places with the
    /// oxygen bar on land (3.5 s delay, 0.25 s ease) and grows to the big size (BZ clip "IconMaximize").
    ///
    /// No Harmony patches: a hidden runner polls in LateUpdate. Nothing of SN's HUD is changed while the meter is
    /// hidden; the oxygen bar and background are put back exactly as found. Shown only while BzTemperature is active
    /// (survival) and the player is in the cold region or still cold, the same rule as the old placeholder gauge.
    /// UnityEngine.UI / TextMeshPro members are reached through reflection (the project does not reference them).
    /// </summary>
    public static class BzTemperatureHud
    {
        /// <summary>True while the BZ meter has been built and is shown; the placeholder gauge should stay hidden.</summary>
        public static bool Active { get; private set; }

        /// <summary>True once the meter exists on SN's HUD (shown or not).</summary>
        public static bool Built => _meter != null;

        public static string Status => _status;

        private static ConfigEntry<bool> _swap, _background;
        private static string _status = "BzTemperatureHud: off";
        private static int _errors;

        // ---------------- data from data/bz_heat_hud/bz_heat_hud.json ----------------

        private static Texture2D _barTex, _overlayTex;
        private static Sprite _iconSprite, _bgSprite;
        private static Vector2 _bgPos = new Vector2(22f, 0.5f), _bgSize = new Vector2(265.5f, 223.5f);
        private static Vector2 _homePos = new Vector2(116.5f, -41f);
        private static Color _borderColor = new Color(0.337f, 1f, 0.961f, 1f), _colorFull = Color.white, _colorEmpty = Color.white;
        private static Vector4 _overlay1ST = new Vector4(1.5f, 1.5f, 0f, 0f), _overlay2ST = new Vector4(2f, 2f, 0f, 0f);
        private static Vector2 _overlayShift = new Vector2(-0.3f, -0.07f);
        private static float _dampSpeed = 0.1f, _ov1Speed = -0.25f, _ov2Speed = -0.7f, _ov1Alpha = 0.75f, _ov2Alpha = 0.5f;
        private static float _pulseRef = 100f, _spring = 240f, _springDamp = 0.8f, _springMax = -1f, _springRandom = 1000f;
        private static AnimationCurve _pulseDelay, _pulseTime;

        // small (t = 0) and big (t = 1) values of BZ's IconMaximize clip
        private static float _size0 = 52f, _size1 = 115f, _width0 = 20f, _width1 = 34f, _edge0 = 0.15f, _edge1 = 0.1f, _bw0 = 0.4f, _bw1 = 0.2f;
        private static float _iconScale0 = 0.5f, _iconScale1 = 0.7f, _iconY1 = 17.5f, _textScale0 = 1f, _textScale1 = 1.662f, _textY1 = -17.5f;

        // BZ uGUI_SceneHUD.barSwapDelay / barSwapDuration (prefab defaults)
        private const float SwapDelay = 3.5f, SwapDuration = 0.25f;

        // ---------------- runtime ----------------

        private static Type _circularType, _imageType, _tmpType;
        private static Func<bool> _tempActive, _tempInRegion;
        private static GameObject _meter;
        private static Meter _meterComp;
        private static uGUI_SceneHUD _hud;
        private static float _nextBuildTry;

        // swap state (BZ DelayedTransition semantics, own implementation)
        private static bool _swapCurrent;
        private static float _swapPendingSince = -1f, _swapValue;
        private static bool _hudTouched;
        private static float _lastSwapEase;

        // SN originals, restored when the meter hides
        private static Vector2 _oxyPos, _bgOrigPos, _bgOrigSize;
        private static Sprite _bgOrigSprite;
        private static BarState _oxyOrig;
        private static bool _oxyCullOrig;

        public static void Apply(ConfigFile cfg)
        {
            try
            {
                const string s = "BzTemperatureHud";
                if (!cfg.Bind(s, "Enabled", true,
                        "Below Zero's body heat meter on the survival HUD (images and tuning read from the BZ install by " +
                        "tools/extract_bz_heat_hud.py into data/bz_heat_hud). Off = BzTemperature's placeholder gauge.").Value)
                {
                    _status = "BzTemperatureHud: disabled in config";
                    return;
                }
                _swap = cfg.Bind(s, "SwapWithOxygen", true,
                    "On land the body heat meter grows and trades places with the oxygen bar after 3.5 s, as in Below Zero.");
                _background = cfg.Bind(s, "FiveSocketBackground", false,
                    "While the meter is shown, use Below Zero's survival HUD background (with the fifth socket).");

                _circularType = AccessTools.TypeByName("uGUI_CircularBar");
                _imageType = AccessTools.TypeByName("UnityEngine.UI.Image");
                _tmpType = AccessTools.TypeByName("TMPro.TextMeshProUGUI");
                if (_circularType == null || _imageType == null || _tmpType == null)
                {
                    _status = "BzTemperatureHud: UI types not found (uGUI_CircularBar / Image / TextMeshProUGUI); off";
                    Plugin.Log.LogWarning(_status);
                    return;
                }
                _tempActive = StateReader("IsActive", "_active");
                _tempInRegion = StateReader("InRegion", "_inRegion");
                if (_tempActive == null || _tempInRegion == null)
                {
                    _status = "BzTemperatureHud: BzTemperature state not readable; off";
                    Plugin.Log.LogWarning(_status);
                    return;
                }

                var dir = Path.Combine(Plugin.PluginDir, "data", "bz_heat_hud");
                if (!LoadData(dir, out var why))
                {
                    _status = "BzTemperatureHud: " + why + "; off (run: python tools/extract_bz_heat_hud.py --bz <BZ> --out " +
                              "<SN>/BepInEx/plugins/TaleOfTwoWaters/data/bz_heat_hud)";
                    Plugin.Log.LogWarning(_status);
                    return;
                }

                var go = new GameObject("TaleOfTwoWaters.BzTemperatureHud");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                go.AddComponent<Runner>();
                _status = "BzTemperatureHud: on, waiting for the HUD";
                Plugin.Log.LogInfo(_status);
            }
            catch (Exception e)
            {
                _status = "BzTemperatureHud: setup failed, off: " + e.Message;
                Plugin.Log.LogError("BzTemperatureHud: setup failed, module off: " + e);
            }
        }

        /// <summary>BzTemperature state: a public static property if present, else its private field.</summary>
        private static Func<bool> StateReader(string property, string field)
        {
            var p = AccessTools.Property(typeof(BzTemperature), property);
            if (p != null && p.PropertyType == typeof(bool) && p.GetGetMethod(true) != null && p.GetGetMethod(true).IsStatic)
                return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), p.GetGetMethod(true));
            var f = AccessTools.Field(typeof(BzTemperature), field);
            if (f != null && f.IsStatic && f.FieldType == typeof(bool)) return () => (bool)f.GetValue(null);
            return null;
        }

        // ---------------- data ----------------

        private static bool LoadData(string dir, out string why)
        {
            why = null;
            var file = Path.Combine(dir, "bz_heat_hud.json");
            if (!File.Exists(file)) { why = "data/bz_heat_hud/bz_heat_hud.json missing"; return false; }
            var j = JObject.Parse(File.ReadAllText(file));
            if ((string)j["format"] != "t2w-bz-heat-hud/1") { why = "unknown data format " + (string)j["format"]; return false; }

            var tex = new Dictionary<string, Texture2D>();
            foreach (var p in ((JObject)j["textures"]).Properties())
            {
                var t = LoadTexture(dir, (JObject)p.Value, out var e);
                if (t == null) { why = "texture " + p.Name + ": " + e; return false; }
                tex[p.Name] = t;
            }
            if (!tex.TryGetValue("bar", out _barTex)) { why = "bar texture missing"; return false; }
            tex.TryGetValue("overlay", out _overlayTex);
            _iconSprite = MakeSprite((JObject)j["sprites"]?["icon"], tex);
            if (_iconSprite == null) { why = "icon sprite missing"; return false; }
            _bgSprite = MakeSprite((JObject)j["sprites"]?["background"], tex);

            var m = (JObject)j["meter"];
            if (m != null)
            {
                _dampSpeed = F(m["dampSpeed"], _dampSpeed);
                _ov1Speed = F(m["overlay1Speed"], _ov1Speed);
                _ov2Speed = F(m["overlay2Speed"], _ov2Speed);
                _ov1Alpha = F(m["overlay1Alpha"], _ov1Alpha);
                _ov2Alpha = F(m["overlay2Alpha"], _ov2Alpha);
                _colorFull = C(m["heatBarColorFull"], _colorFull);
                _colorEmpty = C(m["heatBarColorEmpty"], _colorEmpty);
                _pulseRef = F(m["pulseReferenceCapacity"], _pulseRef);
                _pulseDelay = Curve(m["pulseDelayCurve"]);
                _pulseTime = Curve(m["pulseTimeCurve"]);
                _spring = F(m["rotationSpringCoef"], _spring);
                _springDamp = F(m["rotationVelocityDamp"], _springDamp);
                _springMax = F(m["rotationVelocityMax"], _springMax);
                _springRandom = F(m["rotationRandomVelocity"], _springRandom);
            }
            var b = (JObject)j["bar"];
            if (b != null)
            {
                _borderColor = C(b["_borderColor"], _borderColor);
                _overlay1ST = V4(b["_overlay1ST"], _overlay1ST);
                _overlay2ST = V4(b["_overlay2ST"], _overlay2ST);
                _overlayShift = new Vector2(F(b["_overlayShift"]?["x"], _overlayShift.x), F(b["_overlayShift"]?["y"], _overlayShift.y));
                _size0 = F(b["_size"], _size0);
                _width0 = F(b["_width"], _width0);
                _edge0 = F(b["_edgeWidth"], _edge0);
                _bw0 = F(b["_borderWidth"], _bw0);
            }
            var lay = (JObject)j["layout"];
            if (lay != null)
            {
                _homePos = V2(lay["TemperatureBar"]?["anchoredPosition"], _homePos);
                _bgPos = V2(lay["BackgroundQuad"]?["anchoredPosition"], _bgPos);
                _bgSize = V2(lay["BackgroundQuad"]?["sizeDelta"], _bgSize);
                foreach (var n in new[] { "OxygenBar", "HealthBar", "FoodBar", "WaterBar" })
                    if (lay[n]?["anchoredPosition"] is JArray) _bzBarPos[n] = V2(lay[n]["anchoredPosition"], Vector2.zero);
            }
            var clip = j["clips"]?["IconMaximize"]?["curves"] as JArray;
            if (clip != null)
                foreach (JObject c in clip)
                {
                    string path = (string)c["path"], kind = (string)c["kind"], attr = (string)c["attribute"];
                    if (kind == "float" && path == "Bar")
                    {
                        float v1 = F(c["last"]?[1], float.NaN);
                        if (float.IsNaN(v1)) continue;
                        if (attr == "_size") _size1 = v1;
                        else if (attr == "_width") _width1 = v1;
                        else if (attr == "_edgeWidth") _edge1 = v1;
                        else if (attr == "_borderWidth") _bw1 = v1;
                    }
                    else if (kind == "float" && attr == "m_AnchoredPosition.y")
                    {
                        if (path == "Icon/Icon") _iconY1 = F(c["last"]?[1], _iconY1);
                        else if (path == "Icon/Text") _textY1 = F(c["last"]?[1], _textY1);
                    }
                    else if (kind == "scale")
                    {
                        float s0 = F(c["first"]?[1]?[0], float.NaN), s1 = F(c["last"]?[1]?[0], float.NaN);
                        if (float.IsNaN(s0) || float.IsNaN(s1)) continue;
                        if (path == "Icon/Icon") { _iconScale0 = s0; _iconScale1 = s1; }
                        else if (path == "Icon/Text") { _textScale0 = s0; _textScale1 = s1; }
                    }
                }
            return true;
        }

        private static Texture2D LoadTexture(string dir, JObject t, out string why)
        {
            why = null;
            int w = (int)t["width"], h = (int)t["height"], fmt = (int)t["format"], mips = (int)t["mipCount"];
            var path = Path.Combine(dir, (string)t["file"]);
            if (!File.Exists(path)) { why = "file missing"; return null; }
            var data = File.ReadAllBytes(path);
            if (data.Length != (int)t["completeSize"]) { why = "size " + data.Length + " != " + (int)t["completeSize"]; return null; }
            if (!Enum.IsDefined(typeof(TextureFormat), fmt)) { why = "format " + fmt; return null; }
            // Unity's stored colour space 0 = linear (sRGB off), as for SN's own HUD textures.
            var tex = new Texture2D(w, h, (TextureFormat)fmt, mips > 1, (int)t["colorSpace"] == 0)
            {
                name = "T2W_BZ_" + (string)t["name"],
                wrapMode = (int)t["wrapU"] == 0 ? TextureWrapMode.Repeat : TextureWrapMode.Clamp,
                filterMode = (FilterMode)Mathf.Clamp((int)t["filterMode"], 0, 2),
                hideFlags = HideFlags.HideAndDontSave
            };
            tex.LoadRawTextureData(data);
            tex.Apply(false, true);
            return tex;
        }

        private static Sprite MakeSprite(JObject s, Dictionary<string, Texture2D> tex)
        {
            if (s == null || !tex.TryGetValue((string)s["textureLabel"] ?? "", out var t)) return null;
            var r = (JArray)s["rect"];
            var rect = new Rect(F(r[0], 0), F(r[1], 0), F(r[2], t.width), F(r[3], t.height));
            var pv = (JArray)s["pivot"];
            var bd = (JArray)s["border"];
            var sp = Sprite.Create(t, rect, new Vector2(F(pv[0], 0.5f), F(pv[1], 0.5f)), F(s["pixelsPerUnit"], 100f), 0,
                SpriteMeshType.FullRect, new Vector4(F(bd[0], 0), F(bd[1], 0), F(bd[2], 0), F(bd[3], 0)));
            sp.name = "T2W_BZ_" + (string)s["name"];
            sp.hideFlags = HideFlags.HideAndDontSave;
            return sp;
        }

        private static float F(JToken t, float fallback)
        {
            if (t == null) return fallback;
            if (t.Type == JTokenType.Float || t.Type == JTokenType.Integer) return (float)t;
            if (t.Type == JTokenType.String)
            {
                var s = (string)t;
                if (s == "inf") return float.PositiveInfinity;
                if (s == "-inf") return float.NegativeInfinity;
                if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return v;
            }
            return fallback;
        }

        private static Color C(JToken t, Color d) =>
            t == null ? d : new Color(F(t["r"], d.r), F(t["g"], d.g), F(t["b"], d.b), F(t["a"], d.a));

        private static Vector4 V4(JToken t, Vector4 d) =>
            t == null ? d : new Vector4(F(t["x"], d.x), F(t["y"], d.y), F(t["z"], d.z), F(t["w"], d.w));

        private static Vector2 V2(JToken t, Vector2 d) => t is JArray a && a.Count >= 2 ? new Vector2(F(a[0], d.x), F(a[1], d.y)) : d;

        private static AnimationCurve Curve(JToken t)
        {
            var keys = t?["m_Curve"] as JArray;
            if (keys == null) return null;
            var list = new List<Keyframe>();
            foreach (JObject k in keys)
                list.Add(new Keyframe(F(k["time"], 0), F(k["value"], 0), F(k["inSlope"], 0), F(k["outSlope"], 0)));
            return new AnimationCurve(list.ToArray());
        }

        // ---------------- reflection helpers for UnityEngine.UI / TMPro members ----------------

        private static Action<T> Setter<T>(object target, string name)
        {
            var p = target?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            var m = p?.GetSetMethod();
            if (m == null || p.PropertyType != typeof(T)) return null;
            return (Action<T>)Delegate.CreateDelegate(typeof(Action<T>), target, m);
        }

        private static Func<T> Getter<T>(object target, string name)
        {
            var p = target?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            var m = p?.GetGetMethod();
            if (m == null || p.PropertyType != typeof(T)) return null;
            return (Func<T>)Delegate.CreateDelegate(typeof(Func<T>), target, m);
        }

        // SetProp/GetProp run every frame while the oxygen bar is swapped or the BZ background is shown: cache the lookups.
        private static readonly Dictionary<(Type, string), PropertyInfo> _propCache = new Dictionary<(Type, string), PropertyInfo>();

        private static PropertyInfo Prop(object target, string name)
        {
            if (target == null) return null;
            var key = (target.GetType(), name);
            if (!_propCache.TryGetValue(key, out var p))
                _propCache[key] = p = key.Item1.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            return p;
        }

        private static void SetProp(object target, string name, object value)
        {
            var p = Prop(target, name);
            if (p != null && p.CanWrite) p.SetValue(target, value, null);
        }

        private static object GetProp(object target, string name) => Prop(target, name)?.GetValue(target, null);

        private static Component Comp(Transform root, string path, Type type)
        {
            var t = string.IsNullOrEmpty(path) ? root : root.Find(path);
            return t != null ? t.GetComponent(type) : null;
        }

        /// <summary>The parts of a SN/BZ circular survival bar that the maximize clip animates.</summary>
        private sealed class BarState
        {
            public Component Bar, Text;
            public RectTransform IconImage, TextRect;
            public float Size, Width, Edge, BorderWidth;
            public Vector3 IconScale, TextScale;
            public Vector2 IconPos, TextPos;
            public Quaternion TextRot;

            public static BarState Capture(Transform root)
            {
                var s = new BarState
                {
                    Bar = Comp(root, "Bar", _circularType),
                    Text = Comp(root, "Icon/Text", _tmpType),
                    IconImage = root.Find("Icon/Icon") as RectTransform,
                    TextRect = root.Find("Icon/Text") as RectTransform
                };
                if (s.Bar == null || s.IconImage == null || s.TextRect == null) return null;
                s.Size = (float)GetProp(s.Bar, "size");
                s.Width = (float)GetProp(s.Bar, "width");
                s.Edge = (float)GetProp(s.Bar, "edgeWidth");
                s.BorderWidth = (float)GetProp(s.Bar, "borderWidth");
                s.IconScale = s.IconImage.localScale;
                s.IconPos = s.IconImage.anchoredPosition;
                s.TextScale = s.TextRect.localScale;
                s.TextPos = s.TextRect.anchoredPosition;
                s.TextRot = s.TextRect.localRotation;
                return s;
            }

            public void Restore()
            {
                SetProp(Bar, "size", Size);
                SetProp(Bar, "width", Width);
                SetProp(Bar, "edgeWidth", Edge);
                SetProp(Bar, "borderWidth", BorderWidth);
                IconImage.localScale = IconScale;
                IconImage.anchoredPosition = IconPos;
                TextRect.localScale = TextScale;
                TextRect.anchoredPosition = TextPos;
                TextRect.localRotation = TextRot;
                MarkTextScaleDirty(Text);
            }
        }

        private static Type _scaleDirtyType;
        private static MethodInfo _scaleDirty;

        private static void MarkTextScaleDirty(Component text)
        {
            try
            {
                if (text == null) return;
                var t = text.GetType();
                if (t != _scaleDirtyType)
                {
                    _scaleDirty = t.GetMethod("SetScaleDirty", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    _scaleDirtyType = t;
                }
                _scaleDirty?.Invoke(text, null);
            }
            catch { }
        }

        // ---------------- building the meter ----------------

        private static void TryBuild()
        {
            if (Time.unscaledTime < _nextBuildTry) return;
            _nextBuildTry = Time.unscaledTime + 1f;
            if (Player.main == null) return;          // uGUI.main logs an error when read before the HUD exists
            var ui = uGUI.main;
            var hud = ui != null ? ui.hud : null;
            if (hud == null || hud.barWater == null || hud.barOxygen == null) return;

            var src = hud.barWater;
            var holder = new GameObject("T2W_BzHeatMeterBuild");
            holder.SetActive(false);
            try
            {
                var clone = UnityEngine.Object.Instantiate(src, holder.transform, false);
                clone.name = "BzBodyHeatBar";
                // SN's uGUI_WaterBar must never run on the copy: removed before the copy is ever active.
                var water = clone.GetComponent<uGUI_WaterBar>();
                if (water != null) UnityEngine.Object.DestroyImmediate(water);
                var meter = clone.AddComponent<Meter>();
                if (!meter.Init(clone.transform))
                {
                    _status = "BzTemperatureHud: SN water bar has an unexpected layout (Bar, Icon/Icon, Icon/Text); off";
                    Plugin.Log.LogWarning(_status);
                    _nextBuildTry = float.PositiveInfinity;
                    return;
                }
                clone.SetActive(false);
                clone.transform.SetParent(src.transform.parent, false);
                clone.transform.SetSiblingIndex(src.transform.GetSiblingIndex() + 1);
                AlignToSn(hud);
                ((RectTransform)clone.transform).anchoredPosition = _homePos;
                _meter = clone;
                _meterComp = meter;
                _hud = hud;
                _hudTouched = false;
                _swapCurrent = false;
                _swapValue = 0f;
                _swapPendingSince = -1f;
                _status = "BzTemperatureHud: meter built on " + src.transform.parent.name;
                Plugin.Log.LogInfo(_status);
            }
            finally { UnityEngine.Object.Destroy(holder); }
        }

        // ---------------- per frame ----------------

        private static void Tick()
        {
            if (_meter == null)
            {
                if (_hudTouched) _hudTouched = false; // HUD destroyed with the meter (scene change): nothing to restore
                Active = false;
                TryBuild();
                if (_meter == null) return;
            }
            var hud = _hud;
            if (hud == null) { UnityEngine.Object.Destroy(_meter); _meter = null; return; }

            bool show = hud.active && _tempActive() && (_tempInRegion() || BzTemperature.ColdMeter > 0.01f)
                        && Player.main != null;
            if (_meter.activeSelf != show) _meter.SetActive(show);
            Active = show;

            // ---- oxygen swap (BZ uGUI_SceneHUD.Update: CanBreathe && showCold && showOxygen)
            bool oxygenShown = hud.barOxygen != null && hud.barOxygen.activeSelf;
            bool target = show && oxygenShown && _swap.Value && Player.main != null && Player.main.CanBreathe();
            float now = PDA.time;
            if (!show) { _swapCurrent = false; _swapPendingSince = -1f; _swapValue = 0f; }
            else if (target != _swapCurrent)
            {
                if (_swapPendingSince < 0f) _swapPendingSince = now;
                else if (now - _swapPendingSince > SwapDelay) { _swapCurrent = target; _swapPendingSince = -1f; }
            }
            else _swapPendingSince = -1f;
            float step = SwapDuration > 0f ? PDA.deltaTime / SwapDuration : 1f;
            _swapValue = Mathf.MoveTowards(_swapValue, _swapCurrent ? 1f : 0f, step);

            bool needTouch = show && (_swapValue > 0f || (_background.Value && hud.backgroundBarsQuad != null && hud.backgroundBarsQuad.activeSelf));
            if (needTouch && !_hudTouched) CaptureHud(hud);
            if (!_hudTouched) { _meterComp.SetSize(0f, _homePos); return; }

            float e = MathExtensions.EaseInOutSine(_swapValue);
            var oxyRt = (RectTransform)hud.barOxygen.transform;
            // BZ: mode 2 (all four survival bars) swaps with the meter's own slot, mode 1 (oxygen + health) with the food slot
            Vector2 otherSlot = hud.backgroundBarsQuad == null || hud.backgroundBarsQuad.activeSelf || hud.barFood == null
                ? _homePos
                : ((RectTransform)hud.barFood.transform).anchoredPosition;
            _meterComp.SetSize(e, Vector2.Lerp(otherSlot, _oxyPos, e));
            if (_oxyOrig != null && (e > 0f || _lastSwapEase > 0f))
            {
                oxyRt.anchoredPosition = Vector2.Lerp(_oxyPos, otherSlot, e);
                ApplyOxygenSize(1f - e);
            }
            _lastSwapEase = e;
            if (_background.Value && _bgSprite != null) ApplyBackground(show);

            if (!show && _swapValue <= 0f) RestoreHud(hud);
        }

        private static readonly System.Collections.Generic.Dictionary<string, Vector2> _bzBarPos = new System.Collections.Generic.Dictionary<string, Vector2>();
        private static bool _aligned;

        /// <summary>BZ's TemperatureBar slot and BackgroundQuad are in BZ's HUD coordinates; SN's bars sit elsewhere in their
        /// parent (user screenshot 2026-12-06: meter and background circles offset). Shift both by the mean offset between
        /// SN's and BZ's oxygen/health/food/water positions.</summary>
        private static void AlignToSn(uGUI_SceneHUD hud)
        {
            if (_aligned) return;
            try
            {
                var sn = new System.Collections.Generic.Dictionary<string, GameObject>
                    { { "OxygenBar", hud.barOxygen }, { "HealthBar", hud.barHealth }, { "FoodBar", hud.barFood }, { "WaterBar", hud.barWater } };
                Vector2 sum = Vector2.zero; int n = 0;
                foreach (var kv in sn)
                {
                    if (kv.Value == null || !_bzBarPos.TryGetValue(kv.Key, out var bz)) continue;
                    sum += ((RectTransform)kv.Value.transform).anchoredPosition - bz; n++;
                }
                if (n == 0) return;
                var off = sum / n;
                float resid = 0f;
                foreach (var kv in sn)
                    if (kv.Value != null && _bzBarPos.TryGetValue(kv.Key, out var bz))
                        resid = Mathf.Max(resid, (((RectTransform)kv.Value.transform).anchoredPosition - bz - off).magnitude);
                _homePos += off;
                _bgPos += off;
                _aligned = true;
                Plugin.Log.LogInfo($"BzTemperatureHud: aligned BZ layout to SN bars, offset {off}, max residual {resid:F1}");
            }
            catch (Exception e) { Plugin.Log.LogWarning("BzTemperatureHud: align failed: " + e.Message); }
        }

        private static void CaptureHud(uGUI_SceneHUD hud)
        {
            var oxyRt = (RectTransform)hud.barOxygen.transform;
            _oxyPos = oxyRt.anchoredPosition;
            _oxyOrig = BarState.Capture(oxyRt);
            if (_oxyOrig?.Text != null && GetProp(_oxyOrig.Text, "enableCulling") is bool cull) _oxyCullOrig = cull;
            if (_oxyOrig?.Text != null) SetProp(_oxyOrig.Text, "enableCulling", true); // back-facing number hidden, as on BZ's bars
            _bgOrigSprite = null;
            if (hud.backgroundBarsQuad != null)
            {
                var img = hud.backgroundBarsQuad.GetComponent(_imageType);
                _bgOrigSprite = GetProp(img, "sprite") as Sprite;
                var rt = (RectTransform)hud.backgroundBarsQuad.transform;
                _bgOrigPos = rt.anchoredPosition;
                _bgOrigSize = rt.sizeDelta;
            }
            _hudTouched = true;
            _lastSwapEase = 0f;
        }

        private static void RestoreHud(uGUI_SceneHUD hud)
        {
            if (!_hudTouched) return;
            _hudTouched = false;
            if (hud == null) return;
            if (hud.barOxygen != null)
            {
                ((RectTransform)hud.barOxygen.transform).anchoredPosition = _oxyPos;
                if (_oxyOrig != null)
                {
                    _oxyOrig.Restore();
                    if (_oxyOrig.Text != null) SetProp(_oxyOrig.Text, "enableCulling", _oxyCullOrig);
                }
            }
            if (hud.backgroundBarsQuad != null && _bgOrigSprite != null)
            {
                SetProp(hud.backgroundBarsQuad.GetComponent(_imageType), "sprite", _bgOrigSprite);
                var rt = (RectTransform)hud.backgroundBarsQuad.transform;
                rt.anchoredPosition = _bgOrigPos;
                rt.sizeDelta = _bgOrigSize;
            }
            _oxyOrig = null;
        }

        /// <summary>SN's oxygen bar from its own (big) look at t = 1 to BZ's small look at t = 0.</summary>
        private static void ApplyOxygenSize(float t)
        {
            var o = _oxyOrig;
            SetProp(o.Bar, "size", Mathf.Lerp(_size0, o.Size, t));
            SetProp(o.Bar, "width", Mathf.Lerp(_width0, o.Width, t));
            SetProp(o.Bar, "edgeWidth", Mathf.Lerp(_edge0, o.Edge, t));
            SetProp(o.Bar, "borderWidth", Mathf.Lerp(_bw0, o.BorderWidth, t));
            o.IconImage.localScale = Vector3.Lerp(Vector3.one * _iconScale0, o.IconScale, t);
            o.IconImage.anchoredPosition = Vector2.Lerp(new Vector2(o.IconPos.x, 0f), o.IconPos, t);
            o.TextRect.localScale = Vector3.Lerp(Vector3.one * _textScale0, o.TextScale, t);
            o.TextRect.anchoredPosition = Vector2.Lerp(new Vector2(o.TextPos.x, 0f), o.TextPos, t);
            o.TextRect.localRotation = Quaternion.Euler(0f, -180f * (1f + t), 0f) * o.TextRot; // t = 1: SN's own rotation
            MarkTextScaleDirty(o.Text);
        }

        private static void ApplyBackground(bool show)
        {
            var bg = _hud.backgroundBarsQuad;
            if (bg == null || _bgOrigSprite == null) return;
            var img = bg.GetComponent(_imageType);
            var rt = (RectTransform)bg.transform;
            if (show)
            {
                if (!ReferenceEquals(GetProp(img, "sprite"), _bgSprite)) SetProp(img, "sprite", _bgSprite);
                rt.anchoredPosition = _bgPos;
                rt.sizeDelta = _bgSize;
            }
        }

        // ---------------- the meter component (on the cloned bar) ----------------

        private sealed class Meter : MonoBehaviour
        {
            private Component _bar, _text;
            private RectTransform _rt, _icon, _iconImage, _textRect;
            private Animation _anim;
            private AnimationState _pulse;
            private Action<float> _setValue, _setOv1Alpha, _setOv2Alpha, _setSize, _setWidth, _setEdge, _setBorderWidth;
            private Action<Color> _setColor;
            private Action<Vector4> _setOv1ST, _setOv2ST;
            private Action<string> _setText;
            private float _curr, _vel, _size = -1f;
            private float _pulseDuration, _pulsePhase, _pulseDelayNow, _pulseTimeNow;
            private float _rot, _rotVel, _lastRotTime;
            private bool _showNumbers;
            private int _shown = int.MinValue;

            public bool Init(Transform root)
            {
                _rt = root as RectTransform;
                _bar = Comp(root, "Bar", _circularType);
                _icon = root.Find("Icon") as RectTransform;
                _iconImage = root.Find("Icon/Icon") as RectTransform;
                _textRect = root.Find("Icon/Text") as RectTransform;
                _text = Comp(root, "Icon/Text", _tmpType);
                var image = Comp(root, "Icon/Icon", _imageType);
                _anim = root.GetComponent<Animation>();
                if (_rt == null || _bar == null || _icon == null || _iconImage == null || _textRect == null || _text == null || image == null)
                    return false;

                SetProp(image, "sprite", _iconSprite);
                SetProp(_bar, "texture", _barTex);
                if (_overlayTex != null) SetProp(_bar, "overlay", _overlayTex);
                SetProp(_bar, "overlay1ST", _overlay1ST);
                SetProp(_bar, "overlay2ST", _overlay2ST);
                SetProp(_bar, "overlay1Shift", _overlayShift.x);
                SetProp(_bar, "overlay2Shift", _overlayShift.y);
                SetProp(_bar, "borderColor", _borderColor);
                SetProp(_bar, "border", true);
                SetProp(_bar, "roundCorners", true);
                SetProp(_text, "enableCulling", true);

                _setValue = Setter<float>(_bar, "value");
                _setColor = Setter<Color>(_bar, "color");
                _setOv1ST = Setter<Vector4>(_bar, "overlay1ST");
                _setOv2ST = Setter<Vector4>(_bar, "overlay2ST");
                _setOv1Alpha = Setter<float>(_bar, "overlay1Alpha");
                _setOv2Alpha = Setter<float>(_bar, "overlay2Alpha");
                _setSize = Setter<float>(_bar, "size");
                _setWidth = Setter<float>(_bar, "width");
                _setEdge = Setter<float>(_bar, "edgeWidth");
                _setBorderWidth = Setter<float>(_bar, "borderWidth");
                _setText = Setter<string>(_text, "text");
                if (_setValue == null || _setColor == null || _setOv1ST == null || _setOv2ST == null || _setOv1Alpha == null ||
                    _setOv2Alpha == null || _setSize == null || _setWidth == null || _setEdge == null || _setBorderWidth == null)
                    return false;
                _curr = Mathf.Clamp01(BzTemperature.BodyHeat / 100f);
                ApplySize(0f);
                return true;
            }

            private void OnEnable()
            {
                try
                {
                    _lastRotTime = PDA.time;
                    if (_anim != null && _pulse == null)
                    {
                        _anim.Stop();
                        _pulse = _anim.GetState(0); // AnimationExtensions (SN): the first state, "IconPulse"
                        if (_pulse != null)
                        {
                            _pulse.wrapMode = WrapMode.Loop;
                            _pulse.blendMode = AnimationBlendMode.Blend;
                            _pulse.weight = 1f;
                            _pulse.layer = 0;
                            _pulse.speed = 0f;
                        }
                    }
                    if (_pulse != null) _pulse.enabled = true;
                }
                catch (Exception e) { if (_errors++ < 5) Plugin.Log.LogError("BzTemperatureHud enable: " + e); }
            }

            /// <summary>t: 0 = small (own slot), 1 = big (oxygen slot); BZ uGUI_BodyHeatMeter.SetSize + IconMaximize.</summary>
            public void SetSize(float t, Vector2 position)
            {
                if (_rt.anchoredPosition != position) _rt.anchoredPosition = position;
                if (!Mathf.Approximately(_size, t)) ApplySize(t);
            }

            private void ApplySize(float t)
            {
                _size = t;
                _setSize(Mathf.Lerp(_size0, _size1, t));
                _setWidth(Mathf.Lerp(_width0, _width1, t));
                _setEdge(Mathf.Lerp(_edge0, _edge1, t));
                _setBorderWidth(Mathf.Lerp(_bw0, _bw1, t));
                _iconImage.localScale = Vector3.one * Mathf.Lerp(_iconScale0, _iconScale1, t);
                _iconImage.anchoredPosition = new Vector2(_iconImage.anchoredPosition.x, Mathf.Lerp(0f, _iconY1, t));
                _textRect.localScale = Vector3.one * Mathf.Lerp(_textScale0, _textScale1, t);
                _textRect.anchoredPosition = new Vector2(_textRect.anchoredPosition.x, Mathf.Lerp(0f, _textY1, t));
                _textRect.localRotation = Quaternion.Euler(0f, -180f * (1f + t), 0f); // back side when small, front when big
                MarkTextScaleDirty(_text);
            }

            private void LateUpdate()
            {
                try { Step(); }
                catch (Exception e) { if (_errors++ < 5) Plugin.Log.LogError("BzTemperatureHud meter: " + e); }
            }

            private void Step()
            {
                bool wasShowing = _showNumbers;
                _showNumbers = false;
                const float capacity = 100f;
                float heat = Mathf.Clamp(BzTemperature.BodyHeat, 0f, capacity);

                // value (damped as BZ, on the PDA clock)
                _curr = Mathf.SmoothDamp(_curr, heat / capacity, ref _vel, _dampSpeed, float.PositiveInfinity, PDA.deltaTime);
                _setValue(_curr);
                _setColor(Color.Lerp(_colorEmpty, _colorFull, _curr));
                int shown = Mathf.CeilToInt(_curr * capacity);
                if (shown != _shown && _setText != null) { _shown = shown; _setText(IntStringCache.GetStringForInt(shown)); }

                // pulse: delay + length from BZ's curves over (1 - heat / reference)
                float x = 1f - Mathf.Clamp01(heat / _pulseRef);
                _pulseDelayNow = _pulseDelay != null ? Mathf.Max(0f, _pulseDelay.Evaluate(x)) : 0f;
                _pulseTimeNow = _pulseTime != null ? Mathf.Max(0f, _pulseTime.Evaluate(x)) : 0f;
                _pulseDuration = _pulseDelayNow + _pulseTimeNow;
                if (_pulse != null)
                {
                    if (_pulseDuration > 0f && _pulseTimeNow > 0f)
                    {
                        _pulsePhase = Mathf.Repeat(_pulsePhase + Time.deltaTime / _pulseDuration, 1f);
                        _pulse.normalizedTime = Mathf.Clamp01((_pulseDuration * _pulsePhase - _pulseDelayNow) / _pulseTimeNow);
                    }
                    else { _pulsePhase = 0f; _pulse.normalizedTime = 0f; }
                }

                // snowflake overlay: scrolls, fades in below 50 % body heat (BZ: line (0.5, 1) -> (1, 0))
                var st1 = _overlay1ST; st1.w = -Time.time * _ov1Speed;
                var st2 = _overlay2ST; st2.w = -Time.time * _ov2Speed;
                _setOv1ST(st1);
                _setOv2ST(st2);
                float frost = Mathf.Clamp01(MathExtensions.EvaluateLine(0.5f, 1f, 1f, 0f, heat / capacity));
                _setOv1Alpha(frost * _ov1Alpha);
                _setOv2Alpha(frost * _ov2Alpha);

                // coin flip to the number while the PDA is open (not when big: the number is shown anyway)
                var pda = Player.main != null ? Player.main.GetPDA() : null;
                if (pda != null && pda.isInUse) _showNumbers = true;
                if (_size > 0.5f) _showNumbers = false;
                if (wasShowing != _showNumbers) _rotVel += UnityEngine.Random.Range(-_springRandom, _springRandom);
                if (MathExtensions.CoinRotation(ref _rot, _showNumbers ? 180f : 0f, ref _lastRotTime, PDA.time, ref _rotVel,
                        _spring, _springDamp, _springMax))
                    _icon.localRotation = Quaternion.Euler(0f, _rot, 0f);
            }
        }

        private sealed class Runner : MonoBehaviour
        {
            private void LateUpdate()
            {
                try { Tick(); }
                catch (Exception e)
                {
                    if (_errors++ < 5) Plugin.Log.LogError("BzTemperatureHud: " + e);
                }
            }
        }
    }
}
