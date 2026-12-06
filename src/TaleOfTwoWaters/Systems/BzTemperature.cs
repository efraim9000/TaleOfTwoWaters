using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's body-heat / cold mechanic, re-implemented for Subnautica as a stand-alone module.
    ///
    /// No Harmony patches: a hidden runner object polls the player every frame, so the module is purely additive and
    /// switching [Systems] BzTemperature off removes it completely.
    ///
    /// Model (BZ tuning read from BZ's Main scene BodyTemperature and Essentials WaterTemperatureSimulation, see
    /// docs/FACTS.md "Climate"):
    ///  * cold meter 0..100 (body heat = 100 - cold). Exposed: the meter rises by a linear curve of the effective
    ///    ambient temperature, 3/s at -40 °C to 1/s at -15 °C and above. Sheltered: it falls, 6/s at 0 °C and below to
    ///    25/s at 20 °C and above. Equipment cold resistance (sum, /100, clamped to 1) scales the exposed rise.
    ///  * exposed unless: moving below the ocean surface or swimming, piloting, inside a base/sub/lifepod/vehicle,
    ///    inside a heat volume, or near a heat source.
    ///  * ambient: water temperature when swimming or below the surface, the interior temperature inside, otherwise
    ///    the feels-like air temperature (BZ wind-chill formula). A heat volume can raise it, heat sources add to it.
    ///    The effective value moves towards it at 10 °C/s (colder) and 20 °C/s (warmer).
    ///  * body heat 0: an 8 s fade to white, then LiveMixin.Kill(DamageType.Cold); 4 s recovery once warm again.
    ///    Hypothermia warning below 20 body heat.
    ///
    /// Active only in the Below Zero region (world z >= RegionMinZ) and only in modes with survival
    /// (GameModeUtils.RequiresSurvival). Elsewhere the meter only recovers, so the Subnautica half plays as vanilla.
    /// </summary>
    public static class BzTemperature
    {
        // ---------------- public hooks for other modules (weather, ported BZ prefabs) ----------------

        /// <summary>Outdoor air temperature (°C, before wind chill) at a position. Return NaN for "no opinion".</summary>
        public static Func<Vector3, float> AirTemperatureOverride;

        /// <summary>Wind speed at a position, same unit as BZ's WeatherParameters.windSpeed. NaN = no opinion.</summary>
        public static Func<Vector3, float> WindSpeedOverride;

        /// <summary>Extra predicate for "is this position in the cold region". Null = world z >= RegionMinZ.</summary>
        public static Func<Vector3, bool> RegionOverride;

        /// <summary>Register a BZ-style heat source (linear falloff between inner and outer radius).</summary>
        public static void RegisterHeatSource(Transform t, float innerRadius, float outerRadius, float heatImpact)
        {
            if (t == null) return;
            HeatSources.RemoveAll(h => h.T == t);
            HeatSources.Add(new HeatSourceEntry { T = t, Inner = innerRadius, Outer = Mathf.Max(outerRadius, innerRadius + 0.01f), Impact = heatImpact });
        }

        public static void UnregisterHeatSource(Transform t) => HeatSources.RemoveAll(h => h.T == t);

        /// <summary>Register a BZ-style heat volume: a collider whose inside is at least <paramref name="temperature"/>.</summary>
        public static void RegisterHeatVolume(Collider c, float temperature)
        {
            if (c == null) return;
            HeatVolumes.RemoveAll(h => h.C == c);
            HeatVolumes.Add(new HeatVolumeEntry { C = c, Temperature = temperature });
        }

        public static void UnregisterHeatVolume(Collider c) => HeatVolumes.RemoveAll(h => h.C == c);

        public static float BodyHeat => ColdMax - _cold;
        public static bool IsActive => _active;
        public static bool InRegion => _inRegion;
        public static float ColdMeter => _cold;
        public static bool IsExposed => _exposed;
        public static float EffectiveTemperature => _effective;

        public static string Status
        {
            get
            {
                if (!_applied) return "BzTemperature: not applied";
                if (_runner == null) return "BzTemperature: runner missing";
                return string.Format(CultureInfo.InvariantCulture,
                    "BzTemperature: active={0} region={1} biome='{2}' bodyHeat={3:F1} cold={4:F1} exposed={5} rate={6:F2}/s " +
                    "effective={7:F1}C ambient={8:F1}C air={9:F1}C wind={10:F1} feelsLike={11:F1}C water={12:F1}C source={13} " +
                    "heatImpact={14:F1} coldResist={15:F2} fade={16:F2} warnings={17} deaths={18} errors={19}",
                    _active, _inRegion, _biome ?? "", BodyHeat, _cold, _exposed, _rate, _effective, _ambient, _air, _wind,
                    _feelsLike, _water, _source, _heatImpact, _resist, _fade, _warnings, _deaths, _errors);
            }
        }

        // ---------------- BZ tuning (facts) ----------------

        private const float ColdMax = 100f;                 // BodyTemperature.coldMeterMaxValue
        private const float FreezeInterp = 10f;             // freezeInterpDegreesPerSecond (Main scene value)
        private const float WarmInterp = 20f;               // warmUpInterpDegreesPerSecond
        private const float FadeToWhiteDeathTime = 8f;      // Main scene value (class default 15)
        private const float FadeToWhiteRecoveryTime = 4f;
        private const float WarningThreshold = 20f;         // fadeToWhiteWarningThreshold (Main scene, class default 25)
        private const float LifepodTemperature = 20f;       // LifepodDrop.GetInsideTemperature
        private const float VehicleTemperature = 20f;       // SeaMoth / SeaTruckSegment.GetInsideTemperature
        private const float HeatedBaseTemperature = 22f;    // SubRoot.heatedIndoorTargetTemperature, FixedBase.insideTemperature
        private const float WaterFloor = 0.33f;             // minimumTemperatureAtDepth (BZ only) at depth >= 0

        // exposedColdMeterImpactPerSecond: (-40, 3) -> (-15, 1), linear, clamped
        private static float ExposedRate(float t) => Lerp(t, -40f, 3f, -15f, 1f);
        // shelteredColdMeterImpactPerSecond: (0, -6) -> (20, -25), linear, clamped
        private static float ShelteredRate(float t) => Lerp(t, 0f, -6f, 20f, -25f);

        private static float Lerp(float t, float t0, float v0, float t1, float v1)
        {
            if (t <= t0) return v0;
            if (t >= t1) return v1;
            return v0 + (v1 - v0) * (t - t0) / (t1 - t0);
        }

        // BZ WaterTemperatureSimulation.dayNightModifier keys (dayScalar -> °C), reused for the air model.
        private static readonly float[] DayKeysT = { 0f, 0.2f, 0.6f, 0.7f, 1f };
        private static readonly float[] DayKeysV = { -1f, -1f, 2f, 2f, -1f };

        private static float DayNightCurve(float s)
        {
            for (int i = 1; i < DayKeysT.Length; i++)
                if (s <= DayKeysT[i]) return Lerp(s, DayKeysT[i - 1], DayKeysV[i - 1], DayKeysT[i], DayKeysV[i]);
            return DayKeysV[DayKeysV.Length - 1];
        }

        // ---------------- config ----------------

        private static ConfigEntry<float> _regionMinZ, _coldMul, _warmMul, _comfort, _snAir, _dayNight, _damagePerSecond;
        private static ConfigEntry<bool> _lethal, _withoutSurvival, _hud, _warn;
        private static ConfigEntry<string> _airTable, _resistItems;

        // ---------------- state ----------------

        private static bool _applied;
        private static Runner _runner;
        private static float _cold, _effective = 20f, _ambient, _air, _wind, _feelsLike, _water, _heatImpact, _resist, _rate;
        private static float _fade; // 0 = clear, 1 = white
        private static bool _exposed, _inRegion, _active, _warned, _effectiveInit;
        private static string _biome, _source = "none";
        private static int _warnings, _deaths, _errors;
        private static float _nextSample, _nextScan;
        private static float _envTarget;

        private struct AirEntry { public string Prefix; public float Temp, Wind; }
        private static readonly List<AirEntry> AirTable = new List<AirEntry>();
        private static AirEntry _airDefault = new AirEntry { Prefix = "default", Temp = 0f, Wind = 8.7f };
        private static readonly List<KeyValuePair<TechType, int>> ResistItems = new List<KeyValuePair<TechType, int>>();

        private struct HeatSourceEntry { public Transform T; public float Inner, Outer, Impact; }
        private struct HeatVolumeEntry { public Collider C; public float Temperature; }
        private static readonly List<HeatSourceEntry> HeatSources = new List<HeatSourceEntry>();
        private static readonly List<HeatVolumeEntry> HeatVolumes = new List<HeatVolumeEntry>();

        // Components from other assemblies named like BZ's (none exist in SN's Assembly-CSharp).
        private static Type _foreignHeatSource, _foreignHeatVolume;
        private static readonly List<Component> ForeignSources = new List<Component>();
        private static readonly List<Component> ForeignVolumes = new List<Component>();

        public static void Apply(ConfigFile cfg)
        {
            try
            {
                Bind(cfg);
                ParseAirTable(_airTable.Value);
                ParseResistItems(_resistItems.Value);
                _foreignHeatSource = FindForeignType("HeatSource");
                _foreignHeatVolume = FindForeignType("HeatVolume");
                var go = new GameObject("TaleOfTwoWaters.BzTemperature");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                _runner = go.AddComponent<Runner>();
                _applied = true;
                Plugin.Log.LogInfo($"BzTemperature: on (region z >= {_regionMinZ.Value}, {AirTable.Count} air table entries, " +
                                   $"{ResistItems.Count} cold-resist items, foreign HeatSource={_foreignHeatSource != null}, HeatVolume={_foreignHeatVolume != null})");
            }
            catch (Exception e) { Plugin.Log.LogError("BzTemperature: setup failed, module off: " + e); }
        }

        private static void Bind(ConfigFile cfg)
        {
            const string s = "BzTemperature";
            _regionMinZ = cfg.Bind(s, "RegionMinZ", 2112f, "Cold applies where world z >= this (the Below Zero half of the expanded world).");
            _coldMul = cfg.Bind(s, "ColdRateMultiplier", 1f, "Multiplier on how fast body heat drops while exposed (BZ = 1).");
            _warmMul = cfg.Bind(s, "WarmRateMultiplier", 1f, "Multiplier on how fast body heat recovers while sheltered (BZ = 1).");
            _comfort = cfg.Bind(s, "ComfortTemperature", 15f,
                "Effective temperature (°C) at or above which being exposed no longer chills (BZ has no such cut-off: its exposed " +
                "curve stays at 1/s however warm; BZ air never gets warmer than 15 °C).");
            _snAir = cfg.Bind(s, "OutsideRegionAirTemperature", 25f, "Air temperature (°C) assumed outside the cold region, where the meter only recovers.");
            _dayNight = cfg.Bind(s, "AirDayNightScale", 1.5f,
                "Scale of the day/night air offset (BZ water day/night curve: -1 at night, +2 in the afternoon). 0 = none.");
            _airTable = cfg.Bind(s, "AirTable", "default=0/8.7;arcticSpires=-5/2;glacialBasin=-10/15;glacier=-10/15;glacialBay=-2/10",
                "Biome-prefix=airTemperature/windSpeed list for the BZ region (used when no weather module overrides it). " +
                "default = BZ's calm weather set (Calm -5/8, LightSnow -5/8, ClearSkies 10/10).");
            _resistItems = cfg.Bind(s, "ColdResistItems", "ColdSuit=50;ColdSuitGloves=10;ColdSuitHelmet=20;Flare=10;ReinforcedDiveSuit=0",
                "TechType=resistance (%) for equipped or held items (BZ TechData coldResistance). Names SN lacks are ignored unless a mod adds them.");
            _lethal = cfg.Bind(s, "LethalCold", true, "Body heat 0 fades to white and kills the player (BZ behaviour).");
            _damagePerSecond = cfg.Bind(s, "HypothermiaDamagePerSecond", 0f,
                "If > 0: instead of BZ's fade-and-kill, deal this much cold damage per second while body heat is 0.");
            _withoutSurvival = cfg.Bind(s, "ActiveWithoutSurvival", false, "Also run in modes without survival (Freedom, Creative).");
            _hud = cfg.Bind(s, "ShowGauge", true, "Show the body heat gauge while in the cold region or while cold.");
            _warn = cfg.Bind(s, "HypothermiaWarning", true, "Show a message when body heat drops below 20.");
        }

        private static void ParseAirTable(string spec)
        {
            AirTable.Clear();
            foreach (var part in (spec ?? "").Split(';'))
            {
                var kv = part.Split('=');
                if (kv.Length != 2) continue;
                var tw = kv[1].Split('/');
                if (!float.TryParse(tw[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) continue;
                float w = 0f;
                if (tw.Length > 1) float.TryParse(tw[1], NumberStyles.Float, CultureInfo.InvariantCulture, out w);
                var e = new AirEntry { Prefix = kv[0].Trim(), Temp = t, Wind = w };
                if (e.Prefix.Equals("default", StringComparison.OrdinalIgnoreCase)) _airDefault = e; else AirTable.Add(e);
            }
            AirTable.Sort((a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length)); // longest prefix wins
        }

        private static void ParseResistItems(string spec)
        {
            ResistItems.Clear();
            foreach (var part in (spec ?? "").Split(';'))
            {
                var kv = part.Split('=');
                if (kv.Length != 2 || !int.TryParse(kv[1].Trim(), out var v) || v == 0) continue;
                if (TechTypeExtensions.FromString(kv[0].Trim(), out var tt, true) && tt != TechType.None)
                    ResistItems.Add(new KeyValuePair<TechType, int>(tt, v));
            }
        }

        private static Type FindForeignType(string name)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = asm.GetType(name, false);
                    if (t != null && typeof(Component).IsAssignableFrom(t)) return t;
                }
            }
            catch { }
            return null;
        }

        // ---------------- simulation ----------------

        private static void Tick()
        {
            var player = Player.main;
            if (player == null || player.liveMixin == null || LargeWorld.main == null) { _active = false; return; }

            if (!player.liveMixin.IsAlive()) { ResetTemperature(); _active = false; return; }

            float dt = Time.deltaTime;
            float now = Time.time;
            var pos = player.transform.position;
            _inRegion = RegionOverride != null ? RegionOverride(pos) : pos.z >= _regionMinZ.Value;
            _active = _withoutSurvival.Value || GameModeUtils.RequiresSurvival();

            if (now >= _nextScan) { _nextScan = now + 5f; ScanForeignHeat(); }
            if (now >= _nextSample || !_effectiveInit) { _nextSample = now + 0.25f; Sample(player, pos); }

            if (!_effectiveInit) { _effective = _envTarget; _effectiveInit = true; }
            else if (_envTarget < _effective) _effective = Mathf.Max(_effective - FreezeInterp * dt, _envTarget);
            else _effective = Mathf.Min(_effective + WarmInterp * dt, _envTarget);

            bool chill = _active && _inRegion;
            bool exposed = chill && _exposed;
            float rate;
            if (exposed && _effective < _comfort.Value)
            {
                rate = ExposedRate(_effective);
                if (_resist >= 1f || uGUI.isIntro) rate = Mathf.Min(rate, 0f);
                if (rate > 0f) rate -= rate * _resist;
                rate *= _coldMul.Value;
            }
            else rate = ShelteredRate(_effective) * _warmMul.Value;
            _rate = rate;

            if (!player.IsFrozenStats()) _cold = Mathf.Clamp(_cold + rate * dt, 0f, ColdMax);

            UpdateHypothermia(player, dt, chill);
        }

        private static void Sample(Player player, Vector3 pos)
        {
            _biome = SafeBiome(pos);
            _water = SampleWater(pos);
            _air = SampleAir(pos, out _wind);
            _feelsLike = WindChill(_air, _wind);
            _resist = Mathf.Clamp01(ColdResistance() / 100f);
            _heatImpact = HeatImpact(pos);
            float volumeTemp = HeatVolumeTemperature(pos, out bool inVolume);

            bool moving = player.movementSpeed > Mathf.Epsilon || player.cinematicModeActive;
            float ocean = Ocean.GetOceanLevel();
            bool belowSurface = pos.y < ocean;
            bool swimming = player.IsUnderwaterForSwimming();
            var sub = player.currentSub;
            var pod = player.currentEscapePod;
            var vehicle = player.GetVehicle();
            bool piloting = player.IsPiloting() && player.transform.parent != null;

            float interior = float.NaN;
            string source;
            if (sub != null)
            {
                bool powered = sub.powerRelay != null && sub.powerRelay.GetPowerStatus() != PowerSystem.Status.Offline;
                interior = powered ? HeatedBaseTemperature : Outdoor(pos, ocean);
                source = (sub.isBase ? "base" : sub.isCyclops ? "cyclops" : "sub") + (powered ? " (powered)" : " (unpowered)");
            }
            else if (pod != null) { interior = LifepodTemperature; source = "lifepod"; }
            else if (vehicle is SeaMoth) { interior = VehicleTemperature; source = "seamoth"; }
            else if (vehicle != null) source = "vehicle " + vehicle.GetType().Name;
            else if (swimming || belowSurface) source = moving ? "water (moving)" : "water (idle)";
            else source = "air";

            float ambient;
            if (swimming) ambient = _water;
            else if (!float.IsNaN(interior)) ambient = interior;
            else if (belowSurface) ambient = _water;
            else ambient = _feelsLike;
            if (inVolume && volumeTemp > ambient) { ambient = volumeTemp; source += " +heat volume"; }
            if (_heatImpact > 0f) source += " +heat source";
            _ambient = ambient;
            _source = source;
            _envTarget = ambient + _heatImpact;

            _exposed = !((belowSurface && moving) || (swimming && moving) || piloting || sub != null || pod != null
                         || vehicle != null || inVolume || _heatImpact > 0f);
        }

        private static float Outdoor(Vector3 pos, float ocean) => pos.y < ocean ? _water : _air;

        private static string SafeBiome(Vector3 pos)
        {
            try { return LargeWorld.main != null ? LargeWorld.main.GetBiome(pos) : null; }
            catch { return null; }
        }

        private static float SampleWater(Vector3 pos)
        {
            try
            {
                var sim = WaterTemperatureSimulation.main;
                float t = sim != null ? sim.GetTemperature(pos) : 20f;
                // BZ clamps water to minimumTemperatureAtDepth (~0.33 °C below the surface); SN's simulation lacks it.
                if (_inRegion && pos.y < Ocean.GetOceanLevel()) t = Mathf.Max(t, WaterFloor);
                return t;
            }
            catch { _errors++; return 20f; }
        }

        private static float SampleAir(Vector3 pos, out float wind)
        {
            wind = 0f;
            if (!_inRegion) return _snAir.Value;
            AirEntry e = _airDefault;
            if (!string.IsNullOrEmpty(_biome))
                foreach (var a in AirTable)
                    if (_biome.StartsWith(a.Prefix, StringComparison.OrdinalIgnoreCase)) { e = a; break; }
            float t = e.Temp;
            wind = e.Wind;
            try
            {
                var dn = DayNightCycle.main;
                if (dn != null && _dayNight.Value != 0f) t += DayNightCurve(dn.GetDayScalar()) * _dayNight.Value;
            }
            catch { _errors++; }
            try
            {
                if (AirTemperatureOverride != null) { float o = AirTemperatureOverride(pos); if (!float.IsNaN(o)) t = o; }
                if (WindSpeedOverride != null) { float o = WindSpeedOverride(pos); if (!float.IsNaN(o)) wind = o; }
            }
            catch { _errors++; }
            return t;
        }

        // BZ WeatherManager.GetFeelsLikeTemperature: the standard wind-chill index.
        private static float WindChill(float t, float wind)
        {
            if (wind <= 0f) return t;
            float p = Mathf.Pow(wind, 0.16f);
            return 13.12f + 0.6215f * t - 11.37f * p + 0.3965f * t * p;
        }

        private static float ColdResistance()
        {
            int sum = 0;
            try
            {
                var inv = Inventory.main;
                if (inv == null) return 0f;
                var held = inv.GetHeld();
                var heldType = held != null ? held.GetTechType() : TechType.None;
                foreach (var kv in ResistItems)
                {
                    if (inv.equipment != null) sum += inv.equipment.GetCount(kv.Key) * kv.Value;
                    if (heldType == kv.Key) sum += kv.Value;
                }
            }
            catch { _errors++; }
            return sum;
        }

        private static float HeatImpact(Vector3 pos)
        {
            float total = 0f;
            for (int i = HeatSources.Count - 1; i >= 0; i--)
            {
                var h = HeatSources[i];
                if (h.T == null) { HeatSources.RemoveAt(i); continue; }
                if (!h.T.gameObject.activeInHierarchy) continue;
                total += Falloff((h.T.position - pos).magnitude, h.Inner, h.Outer, h.Impact);
            }
            for (int i = ForeignSources.Count - 1; i >= 0; i--)
            {
                var c = ForeignSources[i];
                if (c == null) { ForeignSources.RemoveAt(i); continue; }
                if (!c.gameObject.activeInHierarchy) continue;
                float inner = ReadFloat(c, "falloffInnerRadius", 1f), outer = ReadFloat(c, "falloffOuterRadius", 2f);
                total += Falloff((c.transform.position - pos).magnitude, inner, Mathf.Max(outer, inner + 0.01f), ReadFloat(c, "ambientHeatImpact", 10f));
            }
            return total;
        }

        // HeatSource.GetHeatAtDistance: full impact inside the inner radius, linear to 0 at the outer radius.
        private static float Falloff(float d, float inner, float outer, float impact)
        {
            if (d >= outer) return 0f;
            if (d < inner) return impact;
            return impact * (outer - d) / (outer - inner);
        }

        private static float HeatVolumeTemperature(Vector3 pos, out bool inside)
        {
            inside = false;
            float best = float.NegativeInfinity;
            for (int i = HeatVolumes.Count - 1; i >= 0; i--)
            {
                var v = HeatVolumes[i];
                if (v.C == null) { HeatVolumes.RemoveAt(i); continue; }
                if (!v.C.enabled || !v.C.gameObject.activeInHierarchy || !Contains(v.C, pos)) continue;
                inside = true;
                best = Mathf.Max(best, v.Temperature);
            }
            for (int i = ForeignVolumes.Count - 1; i >= 0; i--)
            {
                var c = ForeignVolumes[i];
                if (c == null) { ForeignVolumes.RemoveAt(i); continue; }
                var col = c.GetComponent<Collider>();
                if (col == null || !col.enabled || !c.gameObject.activeInHierarchy || !Contains(col, pos)) continue;
                inside = true;
                best = Mathf.Max(best, ReadFloat(c, "temperatureOverride", 0f));
            }
            return best;
        }

        private static bool Contains(Collider c, Vector3 pos)
        {
            // Point inside a convex-ish trigger: ClosestPoint returns the point itself when it is inside.
            return (c.ClosestPoint(pos) - pos).sqrMagnitude < 1e-4f;
        }

        private static readonly Dictionary<(Type, string), FieldInfo> FieldCache = new Dictionary<(Type, string), FieldInfo>();

        private static float ReadFloat(Component c, string field, float fallback)
        {
            try
            {
                var key = (c.GetType(), field); // no per-call string concat (called 4x/s per foreign heat source)
                if (!FieldCache.TryGetValue(key, out var f)) FieldCache[key] = f = AccessTools.Field(key.Item1, field);
                return f != null && f.FieldType == typeof(float) ? (float)f.GetValue(c) : fallback;
            }
            catch { return fallback; }
        }

        private static void ScanForeignHeat()
        {
            try
            {
                if (_foreignHeatSource != null)
                {
                    ForeignSources.Clear();
                    foreach (var o in UnityEngine.Object.FindObjectsOfType(_foreignHeatSource)) ForeignSources.Add((Component)o);
                }
                if (_foreignHeatVolume != null)
                {
                    ForeignVolumes.Clear();
                    foreach (var o in UnityEngine.Object.FindObjectsOfType(_foreignHeatVolume)) ForeignVolumes.Add((Component)o);
                }
            }
            catch { _errors++; }
        }

        private static void UpdateHypothermia(Player player, float dt, bool chill)
        {
            bool hypothermic = _cold >= ColdMax && chill;
            if (_warn.Value)
            {
                if (_warned && BodyHeat > WarningThreshold) _warned = false;
                else if (!_warned && BodyHeat < WarningThreshold && chill)
                {
                    _warned = true;
                    _warnings++;
                    ErrorMessage.AddMessage("Hypothermia warning: body heat critical. Find shelter or a heat source.");
                }
            }

            if (hypothermic && _damagePerSecond.Value > 0f)
            {
                _fade = 0f;
                player.liveMixin.TakeDamage(_damagePerSecond.Value * dt, player.transform.position, DamageType.Cold);
                return;
            }
            if (!_lethal.Value) { _fade = 0f; return; }
            if (hypothermic)
            {
                _fade = Mathf.Min(1f, _fade + dt / FadeToWhiteDeathTime);
                if (_fade >= 1f)
                {
                    _deaths++;
                    player.liveMixin.Kill(DamageType.Cold);
                    ResetTemperature();
                }
            }
            else _fade = Mathf.Max(0f, _fade - dt / FadeToWhiteRecoveryTime);
        }

        private static void ResetTemperature()
        {
            _cold = 0f;
            _fade = 0f;
            _warned = false;
            _effectiveInit = false;
        }

        // ---------------- HUD (IMGUI through reflection: the project does not reference UnityEngine.IMGUIModule) ----------------

        private static class Gui
        {
            public static Action<Rect, string> Box, Label;
            public static Action<Rect, Texture> DrawTexture;
            public static Action<Color> SetColor;
            public static Func<Color> GetColor;
            public static bool Ok;

            public static void Init()
            {
                try
                {
                    var gui = AccessTools.TypeByName("UnityEngine.GUI");
                    if (gui == null) return;
                    Box = (Action<Rect, string>)Delegate.CreateDelegate(typeof(Action<Rect, string>),
                        gui.GetMethod("Box", new[] { typeof(Rect), typeof(string) }));
                    Label = (Action<Rect, string>)Delegate.CreateDelegate(typeof(Action<Rect, string>),
                        gui.GetMethod("Label", new[] { typeof(Rect), typeof(string) }));
                    DrawTexture = (Action<Rect, Texture>)Delegate.CreateDelegate(typeof(Action<Rect, Texture>),
                        gui.GetMethod("DrawTexture", new[] { typeof(Rect), typeof(Texture) }));
                    var color = gui.GetProperty("color", BindingFlags.Public | BindingFlags.Static);
                    SetColor = (Action<Color>)Delegate.CreateDelegate(typeof(Action<Color>), color.GetSetMethod());
                    GetColor = (Func<Color>)Delegate.CreateDelegate(typeof(Func<Color>), color.GetGetMethod());
                    Ok = true;
                }
                catch (Exception e) { Plugin.Log.LogWarning("BzTemperature: IMGUI not available, no gauge: " + e.Message); }
            }
        }

        private static void DrawGui()
        {
            if (!Gui.Ok || !_active || Player.main == null) return;
            if (_fade > 0f)
            {
                var c = Gui.GetColor();
                Gui.SetColor(new Color(1f, 1f, 1f, _fade));
                Gui.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), Texture2D.whiteTexture);
                Gui.SetColor(c);
            }
            if (!_hud.Value || BzTemperatureHud.Active || (!_inRegion && _cold <= 0.01f)) return;

            float w = 220f, h = 54f, x = 16f, y = Screen.height - h - Screen.height * 0.30f; // above SN's survival HUD (bottom-left)
            Gui.Box(new Rect(x, y, w, h), "");
            float heat = Mathf.Clamp01(BodyHeat / ColdMax);
            var old = Gui.GetColor();
            Gui.SetColor(new Color(0.15f, 0.15f, 0.15f, 0.9f));
            Gui.DrawTexture(new Rect(x + 8, y + 8, w - 16, 10), Texture2D.whiteTexture);
            Gui.SetColor(Color.Lerp(new Color(0.55f, 0.8f, 1f), new Color(1f, 0.6f, 0.2f), heat));
            Gui.DrawTexture(new Rect(x + 8, y + 8, (w - 16) * heat, 10), Texture2D.whiteTexture);
            Gui.SetColor(old);
            string trend = _rate > 0.01f ? "cooling" : _rate < -0.01f ? "warming" : "stable";
            Gui.Label(new Rect(x + 8, y + 20, w - 16, 32), string.Format(CultureInfo.InvariantCulture,
                "Body heat {0:F0}%  ({1})\n{2:F0} °C  {3}", heat * 100f, trend, _effective, _exposed && _inRegion ? "exposed" : "sheltered"));
        }

        private sealed class Runner : MonoBehaviour
        {
            private void Start() => Gui.Init();

            private void Update()
            {
                try { Tick(); }
                catch (Exception e)
                {
                    if (_errors++ < 5) Plugin.Log.LogError("BzTemperature tick: " + e);
                }
            }

            private void OnGUI()
            {
                try { DrawGui(); }
                catch (Exception e)
                {
                    if (_errors++ < 5) Plugin.Log.LogError("BzTemperature gui: " + e);
                }
            }
        }
    }
}
