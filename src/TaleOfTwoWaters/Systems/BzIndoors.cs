using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// "Is this position sheltered from the weather?" for the Below Zero half, used by BzWeather to keep snow, rain,
    /// hail, mist, fog and wind out of interiors.
    ///
    /// How BZ does it (decomp/bz, docs/FACTS.md "BZ indoor weather"): `Player.IsInWeatherFreeVolume()` is true while the
    /// player is inside a `HeatVolume` with `disableOutsideWeatherEffects`; `Player.IsInside()` is true while
    /// `currentInterior` (IInteriorSpace: SubRoot, FixedBase, ResearchBase, LifepodDrop, SeaTruckSegment, ...) is set or
    /// the player drives a vehicle. WeatherManager blends fog, fog height, hail, smokiness to 0 and caps meteors at 0.84
    /// over `weatherFreeBlendDuration` (10 s) inside weather-free volumes; VFXWeatherManager zeroes the wind sound's
    /// strength when either is true.
    ///
    /// What SN lacks: `HeatVolume`, `FixedBase` and `ResearchBase` do not exist in SN, so tools/convert_bz_bundles.py strips
    /// them; their GameObjects and trigger colliders remain (same names). SN's Player.IsInside() only knows SN subs,
    /// the escape pod and vehicles.
    ///
    /// Detection here (main thread only):
    ///  1. SN's own interiors near the player: Player.IsInside() (sub/base, escape pod, vehicle), currentSub, currentEscapePod.
    ///  2. Reconstructed BZ weather-free volumes: trigger colliders at the position whose GameObject (or prefab root +
    ///     child) names are BZ's HeatVolume objects with disableOutsideWeatherEffects (table below, read offline from
    ///     the BZ bundles). The same table gives every BZ HeatVolume's temperature, registered with BzTemperature.
    ///  3. Enclosure probe (BZ structures without a volume, caves, the player's own builds): a static roof above and
    ///     static walls in most horizontal directions.
    /// No Harmony patches.
    /// </summary>
    public static class BzIndoors
    {
        // ---------------- public API ----------------

        /// <summary>True when <paramref name="pos"/> is indoors / under cover. Cached briefly per position.</summary>
        public static bool IsSheltered(Vector3 pos) => IsSheltered(pos, out _);

        public static bool IsSheltered(Vector3 pos, out string reason)
        {
            reason = "off";
            if (!_on) return false;
            try { return Query(pos, out reason); }
            catch (Exception e) { Fail("query", e); reason = "error"; return false; }
        }

        /// <summary>BZ Player.IsInWeatherFreeVolume equivalent: inside a reconstructed BZ weather-free volume.</summary>
        public static bool InWeatherFreeVolume(Vector3 pos)
        {
            if (!_on) return false;
            try { return VolumeAt(pos, out _); }
            catch (Exception e) { Fail("volume", e); return false; }
        }

        /// <summary>Camera / player shelter state, refreshed every frame before BzWeather's LateUpdate.</summary>
        public static bool CameraSheltered { get; private set; }
        public static bool PlayerSheltered { get; private set; }

        /// <summary>0..1, moves towards CameraSheltered over [BzIndoors] FogFadeSeconds (BZ weatherFreeBlendDuration = 10 s).
        /// Use for fog / fog height / hail / smokiness / meteor lerps as BZ's WeatherManager.UpdateVFXWeatherManager does.</summary>
        public static float CameraShelter01 { get; private set; }

        /// <summary>0..1, fast (0.4 s) version of CameraShelter01 for sounds and particles that must not pop.</summary>
        public static float CameraShelterFast01 { get; private set; }

        /// <summary>Volume multiplier for outdoor weather loops (wind excluded: BZ sets its strength to 0 indoors).</summary>
        public static float OutdoorSoundScale => Mathf.Lerp(1f, Mathf.Clamp01(_indoorSound != null ? _indoorSound.Value : 0.35f), CameraShelterFast01);

        public static string CameraReason { get; private set; } = "";

        public static string Status =>
            !_on ? "BzIndoors: off" :
            $"BzIndoors: camera {(CameraSheltered ? "sheltered" : "outside")} ({CameraReason}), shelter {CameraShelter01:F2}/{CameraShelterFast01:F2}, " +
            $"player {(PlayerSheltered ? "sheltered" : "outside")}; probe {_probe.Value}; volumes seen {_volumesSeen} " +
            $"(weather-free {_wfSeen}, heat registered {_heatRegistered}); errors {_errors}{(_lastError.Length > 0 ? " (" + _lastError + ")" : "")}";

        // ---------------- configuration ----------------

        private enum ProbeMode { Off, BzStructures, Everywhere }

        private static bool _on;
        private static ConfigEntry<ProbeMode> _probe;
        private static ConfigEntry<float> _roof, _wall, _fade, _indoorSound;
        private static ConfigEntry<int> _minWalls;
        private static ConfigEntry<bool> _volumes, _heat;
        private static int _errors, _volumesSeen, _wfSeen, _heatRegistered;
        private static string _lastError = "";

        internal static void Apply(ConfigFile cfg)
        {
            const string S = "BzIndoors";
            _volumes = cfg.Bind(S, "WeatherFreeVolumes", true, "Use Below Zero's weather-free volumes (BZ HeatVolume objects with " +
                "disableOutsideWeatherEffects: ice caves, icebergs, bunkers, Marguerit's greenhouse, research base), found by name.");
            _heat = cfg.Bind(S, "RegisterHeatVolumes", true, "Register every BZ HeatVolume object (caves -5 °C, hot springs 30 °C, ...) " +
                "with BzTemperature when the player is inside it.");
            _probe = cfg.Bind(S, "EnclosureProbe", ProbeMode.Everywhere, "Raycast test for interiors without a BZ volume: a roof above " +
                "and walls around. BzStructures: only under BZ fixed bases (FixedBase prefabs). Everywhere: also caves and your own builds.");
            _roof = cfg.Bind(S, "RoofDistance", 30f, "Enclosure probe: the roof must be within this many metres above.");
            _wall = cfg.Bind(S, "WallDistance", 25f, "Enclosure probe: horizontal rays (8 directions) count a wall within this distance.");
            _minWalls = cfg.Bind(S, "MinWalls", 6, "Enclosure probe: walls needed out of 8 directions.");
            _fade = cfg.Bind(S, "FogFadeSeconds", 10f, "Seconds for fog/hail/smokiness to fade out indoors (BZ weatherFreeBlendDuration = 10).");
            _indoorSound = cfg.Bind(S, "IndoorWeatherVolume", 0.35f, "Volume of outdoor weather loops (hail, meteors, whiteout) heard " +
                "indoors (OutdoorSoundScale).");
            _on = true;
            var go = new GameObject("T2W_BzIndoors");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Runner>();
            Plugin.Log.LogInfo($"BzIndoors: on ({Standalone.Count + Child.Count} BZ heat volume names, probe {_probe.Value}).");
        }

        private static void Fail(string where, Exception e)
        {
            _errors++;
            _lastError = where + ": " + e.Message;
            if (_errors <= 5) Plugin.Log.LogError("BzIndoors " + where + ": " + e);
        }

        private sealed class Runner : MonoBehaviour
        {
            private void Update()
            {
                if (!_on) return;
                try
                {
                    var cam = MainCamera.camera;
                    var pl = Player.main;
                    if (cam == null && pl == null) return;
                    var cp = cam != null ? cam.transform.position : pl.transform.position;
                    CameraSheltered = Query(cp, out var why);
                    CameraReason = why;
                    PlayerSheltered = pl != null && ((cam != null && (pl.transform.position - cp).sqrMagnitude < 9f)
                        ? CameraSheltered : Query(pl.transform.position, out _));
                    float dt = Time.deltaTime, target = CameraSheltered ? 1f : 0f;
                    CameraShelter01 = Mathf.MoveTowards(CameraShelter01, target, dt / Mathf.Max(0.01f, _fade.Value));
                    CameraShelterFast01 = Mathf.MoveTowards(CameraShelterFast01, target, dt / 0.4f);
                }
                catch (Exception e) { Fail("update", e); }
            }
        }

        // ---------------- query ----------------

        private struct CacheEntry { public Vector3 Pos; public float Time; public bool Result; public string Reason; }
        private static readonly CacheEntry[] Cache = new CacheEntry[4];
        private static int _cacheNext;

        private static bool Query(Vector3 pos, out string reason)
        {
            float now = Time.time;
            for (int i = 0; i < Cache.Length; i++)
            {
                var e = Cache[i];
                if (e.Reason != null && now - e.Time < 0.2f && now >= e.Time && (e.Pos - pos).sqrMagnitude < 0.25f)
                { reason = e.Reason; return e.Result; }
            }
            bool r = Compute(pos, out reason);
            Cache[_cacheNext] = new CacheEntry { Pos = pos, Time = now, Result = r, Reason = reason };
            _cacheNext = (_cacheNext + 1) % Cache.Length;
            return r;
        }

        private static bool Compute(Vector3 pos, out string reason)
        {
            // 1. SN's own interiors (the player's base, Cyclops, escape pod, vehicles), for positions at the player
            var pl = Player.main;
            if (pl != null && (pl.transform.position - pos).sqrMagnitude < 16f)
            {
                if (pl.currentEscapePod != null) { reason = "escape pod"; return true; }
                if (pl.currentSub != null) { reason = "sub/base " + pl.currentSub.name; return true; }
                if (pl.IsInside()) { reason = "vehicle"; return true; }
            }
            // 2. BZ weather-free volumes
            if (_volumes.Value && VolumeAt(pos, out var vol)) { reason = "volume " + vol; return true; }
            // 3. roof + walls
            var mode = _probe.Value;
            if (mode != ProbeMode.Off && Enclosed(pos, mode == ProbeMode.BzStructures, out var roof))
            { reason = "enclosed (roof " + roof + ")"; return true; }
            reason = "outside";
            return false;
        }

        // ---------------- reconstructed BZ HeatVolumes ----------------

        private sealed class VolumeInfo { public string Name; public bool WeatherFree; public float Temperature; public bool Known; }

        private static readonly Collider[] OverlapBuf = new Collider[64];
        private static readonly Dictionary<int, VolumeInfo> Classified = new Dictionary<int, VolumeInfo>();
        private static readonly HashSet<int> HeatRegistered = new HashSet<int>();

        private static bool VolumeAt(Vector3 pos, out string name)
        {
            name = null;
            int n = Physics.OverlapSphereNonAlloc(pos, 0.05f, OverlapBuf, ~0, QueryTriggerInteraction.Collide);
            bool found = false;
            for (int i = 0; i < n; i++)
            {
                var c = OverlapBuf[i];
                OverlapBuf[i] = null;
                if (c == null || !c.isTrigger) continue;
                var info = Classify(c);
                if (!info.Known) continue;
                if (!UWE.Utils.IsInsideCollider(c, pos)) continue;
                if (_heat.Value && HeatRegistered.Add(c.GetInstanceID()))
                {
                    BzTemperature.RegisterHeatVolume(c, info.Temperature);
                    _heatRegistered++;
                }
                if (info.WeatherFree && !found) { found = true; name = info.Name; }
            }
            return found;
        }

        private static VolumeInfo Classify(Collider c)
        {
            int id = c.GetInstanceID();
            if (Classified.TryGetValue(id, out var info)) return info;
            if (Classified.Count > 8192) { Classified.Clear(); HeatRegistered.Clear(); }
            info = new VolumeInfo();
            string goName = Clean(c.gameObject.name);
            if (Standalone.TryGetValue(goName, out var v))
            {
                info.Known = true; info.Name = goName; info.WeatherFree = v.WeatherFree; info.Temperature = v.Temperature;
            }
            else
            {
                var root = c.GetComponentInParent<PrefabIdentifier>();
                string rootName = root != null ? Clean(root.gameObject.name) : null;
                if (rootName != null && Child.TryGetValue(rootName + "/" + goName, out v))
                {
                    info.Known = true; info.Name = rootName + "/" + goName; info.WeatherFree = v.WeatherFree; info.Temperature = v.Temperature;
                }
            }
            if (info.Known) { _volumesSeen++; if (info.WeatherFree) _wfSeen++; }
            Classified[id] = info;
            return info;
        }

        private static string Clean(string n)
        {
            if (string.IsNullOrEmpty(n)) return "";
            int k = n.IndexOf("(Clone)", StringComparison.Ordinal);
            if (k >= 0) n = n.Substring(0, k);
            return n.Trim();
        }

        private struct Vol { public bool WeatherFree; public float Temperature; public Vol(bool wf, float t) { WeatherFree = wf; Temperature = t; } }

        // BZ HeatVolume objects in the BZ Addressables bundles (all BoxCollider/SphereCollider triggers on layer 0), with
        // disableOutsideWeatherEffects and temperatureOverride. Read offline from the BZ bundles (docs/FACTS.md
        // "BZ indoor weather"). Standalone prefabs: the volume is the prefab root itself.
        private static readonly Dictionary<string, Vol> Standalone = new Dictionary<string, Vol>(StringComparer.OrdinalIgnoreCase)
        {
            { "ArcticSpires_Cache_AtmoVolume", new Vol(true, -5f) },
            { "ArcticSpires_IceTunnel_AtmoVolume", new Vol(true, -5f) },
            { "EastArctic_Iceberg_Cave_Dark", new Vol(true, -5f) },
            { "EastArctic_Iceberg_Cave_Light", new Vol(true, -5f) },
            { "EastArctic_Iceberg_CaveSealed_Dark", new Vol(true, -5f) },
            { "EastArctic_Iceberg_CaveSealed_Light", new Vol(true, -5f) },
            { "EastArctic_Iceberg_CaveSurface_Dark", new Vol(true, -5f) },
            { "EastArctic_Iceberg_CaveSurface_Light", new Vol(true, -5f) },
            { "EastArctic_Iceberg_Exterior", new Vol(true, -5f) },
            { "GlacialBasin_BlueIceCave", new Vol(true, -5f) },
            { "GlacialBasin_Bunker", new Vol(true, -5f) },
            { "GlacialBasin_CreatureCave", new Vol(true, -5f) },
            { "GlacialBasin_DarkCave", new Vol(true, -5f) },
            { "GlacialBasin_EntryCave", new Vol(true, 0f) },
            { "GlacialBasin_GlacialCave", new Vol(true, -5f) },
            { "GlacialBasin_HoverBikeBase", new Vol(true, -5f) },
            { "GlacialBasin_LargeIceCave", new Vol(true, -5f) },
            { "IntroArea_IceCave", new Vol(true, -5f) },
            { "RocketArea_RockCave", new Vol(true, 2f) },
            { "RocketArea_RockCave_Entrance", new Vol(true, -2f) },
            { "WestArctic", new Vol(true, -5f) },
            { "WestArctic_Iceberg_Cave_Dark", new Vol(true, -5f) },
            { "WestArctic_Iceberg_Cave_Dark_Sphere", new Vol(true, -5f) },
            { "WestArctic_Iceberg_Cave_Light", new Vol(true, -5f) },
            { "WestArctic_Iceberg_CaveSealed_Dark", new Vol(true, -5f) },
            { "WestArctic_Iceberg_CaveSealed_Light", new Vol(true, -5f) },
            { "WestArctic_Iceberg_CaveSurface_Dark", new Vol(true, -5f) },
            { "WestArctic_Iceberg_CaveSurface_Light", new Vol(true, -5f) },
            { "WestArctic_Iceberg_Exterior", new Vol(true, -5f) },
            { "WestArctic_Iceberg_SpyPenglingCave", new Vol(true, -5f) },
            // heat only (weather stays)
            { "ArcticKelp_CaveInner", new Vol(false, -5f) },
            { "ArcticKelp_CaveOuter", new Vol(false, -8f) },
            { "ArcticKelp_CaveOuter_Entrance", new Vol(false, -8f) },
            { "GlacialBasin_IceCaveEntrance", new Vol(false, 0f) },
            { "GlacialBasin_IceLakeSurface", new Vol(false, -5f) },
            { "GlacialBasin_Overhang", new Vol(false, -5f) },
            { "RocketArea_IceCave", new Vol(false, -5f) },
            { "RocketArea_IceCave_Entrance", new Vol(false, -8f) },
        };

        // Volumes that are children of a larger prefab: "<prefab root>/<child GameObject>".
        private static readonly Dictionary<string, Vol> Child = new Dictionary<string, Vol>(StringComparer.OrdinalIgnoreCase)
        {
            { "Base_ResearchBase_03/CombinedCollider", new Vol(true, 2f) },
            { "Base_ResearchBase_03/GameObject", new Vol(true, 2f) },
            { "Base_ResearchBase_03/GameObject (1)", new Vol(true, 2f) },
            { "Marguerite_GreenHouse/WeatherBlocker (1)", new Vol(true, -5f) },
            { "Arctic_Mountains_HotSprings_01_a/HeatTrigger", new Vol(false, 30f) },
            { "Arctic_Mountains_HotSprings_01_b/HeatTrigger", new Vol(false, 30f) },
            { "Arctic_Mountains_HotSprings_02_DoNotUse/HeatTrigger", new Vol(false, 30f) },
            { "Base_RocketBase_TechSite_01/HeatingCollision", new Vol(false, -8f) },
            { "ExchangerRocketBase/HeatingCollision", new Vol(false, -8f) },
            { "ExchangerRocketBase/HeatingCollision (1)", new Vol(false, -8f) },
            { "IceWormPhantomManager_Arena01/CombinedCollider (1)", new Vol(false, -5f) },
        };

        // BZ FixedBase (IInteriorSpace) prefab roots, for EnclosureProbe = BzStructures.
        private static readonly HashSet<string> FixedBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Alterra_TechSite_TwistyBridge_02", "Base_ResearchBase_03", "Base_RocketBase", "Base_RocketBase_Emmanuel",
            "Base_RocketBase_Observation", "endgamepowerroom", "Marguerit_Base", "Marguerite_GreenHouse",
            "Precursor_CrystalCastle_Forcefield", "PrecursorCacheDeepLilyPads_Expansion", "PrecursorFabricatorBase",
            "PrecursorSanctuary_Facade", "PrecursorSanctuary_WaterForceField", "LifepodDrop",
        };

        // ---------------- enclosure probe ----------------

        private static readonly RaycastHit[] HitBuf = new RaycastHit[16];
        private static int _mask;

        private static int Mask()
        {
            if (_mask != 0) return _mask;
            int m = ~0;
            foreach (var l in new[] { LayerID.Player, LayerID.Trigger, LayerID.UI })
                if (l >= 0 && l < 32) m &= ~(1 << l);
            _mask = m;
            return m;
        }

        private static bool Enclosed(Vector3 pos, bool bzOnly, out string roofName)
        {
            roofName = null;
            try { if (pos.y < Ocean.GetOceanLevel() - 1f) return false; } catch { }   // under water: weather does not matter
            var roof = StaticHit(pos, Vector3.up, Mathf.Max(1f, _roof.Value));
            if (roof == null) return false;
            if (bzOnly)
            {
                var root = roof.GetComponentInParent<PrefabIdentifier>();
                if (root == null || !FixedBases.Contains(Clean(root.gameObject.name))) return false;
            }
            float wall = Mathf.Max(1f, _wall.Value);
            int need = Mathf.Clamp(_minWalls.Value, 1, 8), walls = 0;
            for (int i = 0; i < 8; i++)
            {
                float a = i * Mathf.PI * 0.25f;
                if (StaticHit(pos, new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)), wall) != null) walls++;
                if (walls >= need) { roofName = Clean(roof.gameObject.name); return true; }
                if (walls + (7 - i) < need) return false;
            }
            return false;
        }

        /// <summary>Nearest collider along the ray that is part of the world (no creatures, vehicles, loose items, the player).</summary>
        private static Collider StaticHit(Vector3 origin, Vector3 dir, float dist)
        {
            int n = Physics.RaycastNonAlloc(origin, dir, HitBuf, dist, Mask(), QueryTriggerInteraction.Ignore);
            Collider best = null;
            float bestD = float.MaxValue;
            var pl = Player.main;
            for (int i = 0; i < n; i++)
            {
                var h = HitBuf[i];
                var c = h.collider;
                if (c == null || h.distance >= bestD) continue;
                var rb = c.attachedRigidbody;
                if (rb != null && !rb.isKinematic) continue;
                if (pl != null && c.transform.IsChildOf(pl.transform)) continue;
                best = c;
                bestD = h.distance;
            }
            return best;
        }
    }
}
