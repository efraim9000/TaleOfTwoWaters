using System;
using System.Collections;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using TaleOfTwoWaters.SnowfoxParts;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>Where the Snowfox can be fabricated ([Snowfox] BuildAt).</summary>
    public enum SnowfoxBuildAt { Hoverpad, MobileVehicleBay, Both }

    /// <summary>
    /// Below Zero's Snowfox (internal name Hoverbike) as a Subnautica vehicle, with BZ's Hoverpad and fragments.
    ///
    /// Model: BZ's own Hoverbike and Hoverpad prefabs, read from the user's BZ install (SnowfoxAssets). Behaviour: our
    /// own controllers (SnowfoxController, HoverpadController) with BZ's tuning (read offline from BZ's prefabs).
    /// TechTypes "Snowfox" and "Hoverpad", recipes, the Habitat Builder entry and the fragment scanner entries go
    /// through Nautilus when it is installed (SnowfoxNautilus, soft dependency). No Harmony patches: nothing in the
    /// game is changed, so other mods are unaffected and [Systems] Snowfox = false removes it completely.
    /// </summary>
    public static class Snowfox
    {
        public const string ClassId = "Snowfox";
        public const string HoverpadClassId = "Hoverpad";
        public const string HoverbikeKey = "WorldEntities/Tools/Hoverbike.prefab";
        public const string HoverpadKey = "WorldEntities/Expansion/Hoverpad.prefab";
        public const string NautilusGuid = "com.snmodding.nautilus";

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> LoadPad;
        internal static ConfigEntry<bool> UnlockAtStart;
        internal static ConfigEntry<SnowfoxBuildAt> BuildAt;
        internal static ConfigEntry<bool> Preload;
        internal static ConfigEntry<bool> JumpWithoutModule;
        internal static ConfigEntry<float> HoverHeight;
        internal static ConfigEntry<float> ForwardAccel;
        internal static ConfigEntry<float> BoostForce;
        internal static ConfigEntry<float> JumpForce;
        internal static ConfigEntry<float> EnergyPerSecond;
        internal static ConfigEntry<float> TurnSpeed;
        internal static ConfigEntry<float> SeatHeight;
        internal static ConfigEntry<float> SeatBack;

        internal static GameInstalls Installs;
        internal static TechType TechType = TechType.None;
        internal static TechType HoverpadTechType = TechType.None;
        internal static string Registration = "not registered";
        internal static string HoverpadRegistration = "not registered";
        internal static string LastTest = "";
        private static bool _applied, _preloadStarted;
        private static GameObject _holder;
        private static Runner _runner;
        private static float _nextPreloadCheck;

        internal static bool BuildAtHoverpad => BuildAt != null && BuildAt.Value != SnowfoxBuildAt.MobileVehicleBay;
        internal static bool BuildAtVehicleBay => BuildAt != null && BuildAt.Value != SnowfoxBuildAt.Hoverpad;
        /// <summary>The Hoverpad model is loaded with the bike when the Hoverpad is registered (or [Snowfox] LoadHoverpadModel).</summary>
        internal static bool WantPadModel => HoverpadTechType != TechType.None || (LoadPad != null && LoadPad.Value);

        /// <summary>One line for AutoTest and logs.</summary>
        public static string Status
        {
            get
            {
                if (Enabled == null || !Enabled.Value) return "Snowfox: off";
                var s = $"Snowfox: {Registration}; {SnowfoxAssets.Summary}";
                if (SnowfoxSounds.Summary != null) s += "; sounds " + SnowfoxSounds.Summary;
                s += "; hoverpad " + HoverpadRegistration + $" (pads in world {HoverpadController.All.Count})";
                s += $"; fragments Snowfox {SnowfoxFragments.Progress(SnowfoxFragments.HoverbikeFragment, SnowfoxFragments.HoverbikeFragmentsTotal)}" +
                     $" (entry {(SnowfoxFragments.EntryRegistered(SnowfoxFragments.HoverbikeFragment) ? "registered" : "MISSING")})" +
                     $", Hoverpad {SnowfoxFragments.Progress(SnowfoxFragments.HoverpadFragment, SnowfoxFragments.HoverpadFragmentsTotal)}" +
                     $" (entry {(SnowfoxFragments.EntryRegistered(SnowfoxFragments.HoverpadFragment) ? "registered" : "MISSING")})";
                s += $"; blueprints Snowfox {SnowfoxFragments.Known(TechType)}, Hoverpad {SnowfoxFragments.Known(HoverpadTechType)}";
                if (!string.IsNullOrEmpty(LastTest)) s += "; test " + LastTest;
                if (!string.IsNullOrEmpty(HoverpadTest.Last)) s += "; hoverpad test " + HoverpadTest.Last;
                return s;
            }
        }

        /// <summary>Inactive, never destroyed parent for templates and prefab copies.</summary>
        internal static GameObject Holder
        {
            get
            {
                if (_holder == null)
                {
                    _holder = new GameObject("TaleOfTwoWaters.Snowfox.Holder");
                    _holder.SetActive(false);
                    UnityEngine.Object.DontDestroyOnLoad(_holder);
                }
                return _holder;
            }
        }

        internal static Coroutine StartRoutine(IEnumerator routine)
        {
            if (_runner == null)
            {
                var go = new GameObject("TaleOfTwoWaters.Snowfox.Runner");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                _runner = go.AddComponent<Runner>();
            }
            return _runner.StartCoroutine(routine);
        }

        private sealed class Runner : MonoBehaviour { }

        /// <summary>Plugin.Awake. Binds config; registers the TechTypes when Nautilus is present.</summary>
        internal static void Apply(ConfigFile cfg, GameInstalls installs)
        {
            BindConfig(cfg);
            Installs = installs;
            if (!Enabled.Value) { Plugin.Log.LogInfo("Snowfox: off ([Systems] Snowfox)"); return; }
            if (installs == null || !installs.BelowZeroFound)
            {
                Registration = "disabled, Below Zero not found";
                Plugin.Log.LogWarning("Snowfox: " + Registration);
                return;
            }
            _applied = true;
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(NautilusGuid))
            {
                try { RegisterWithNautilus(); }
                catch (Exception e)
                {
                    Registration = "Nautilus registration FAILED: " + e.Message;
                    Plugin.Log.LogError("Snowfox: " + e);
                }
            }
            else
            {
                Registration = "Nautilus not installed: no TechType/blueprint/Hoverpad (AutoTest spawn still works)";
                HoverpadRegistration = "not registered (needs Nautilus)";
                Plugin.Log.LogWarning("Snowfox: " + Registration);
            }
            try { SnowfoxConsole.Register(); }
            catch (Exception e) { Plugin.Log.LogWarning("Snowfox: console command not registered: " + e.Message); }
        }

        // Kept out of Apply so the JIT only touches Nautilus types when Nautilus is loaded.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RegisterWithNautilus()
        {
            bool atStart = UnlockAtStart.Value;
            try
            {
                HoverpadTechType = SnowfoxNautilus.RegisterHoverpad(atStart);
                HoverpadRegistration = $"TechType {HoverpadClassId} ({(int)HoverpadTechType}), Habitat Builder > Exterior modules, " +
                                       (atStart ? "unlocked at start" : $"locked until {SnowfoxFragments.HoverpadFragmentsTotal} Hoverpad fragment is scanned");
                Plugin.Log.LogInfo("Snowfox: Hoverpad " + HoverpadRegistration);
            }
            catch (Exception e)
            {
                HoverpadRegistration = "FAILED: " + e.Message;
                Plugin.Log.LogError("Snowfox: Hoverpad registration failed: " + e);
            }
            TechType = SnowfoxNautilus.Register(atStart, BuildAtVehicleBay);
            string where = BuildAt.Value == SnowfoxBuildAt.Both ? "Hoverpad + Mobile Vehicle Bay > Vehicles"
                : BuildAt.Value == SnowfoxBuildAt.MobileVehicleBay ? "Mobile Vehicle Bay > Vehicles" : "Hoverpad terminal";
            Registration = $"TechType {ClassId} ({(int)TechType}), built at {where}, " +
                           (atStart ? "unlocked at start" : $"locked until {SnowfoxFragments.HoverbikeFragmentsTotal} Snowfox fragments are scanned");
            Plugin.Log.LogInfo("Snowfox: " + Registration);
        }

        /// <summary>Plugin.Update: preload the model once the player is in a settled world.</summary>
        public static void Tick()
        {
            if (!_applied || _preloadStarted || !Preload.Value) return;
            if (Time.realtimeSinceStartup < _nextPreloadCheck) return;
            _nextPreloadCheck = Time.realtimeSinceStartup + 2f;
            try
            {
                if (Player.main == null || LargeWorldStreamer.main == null || !LargeWorldStreamer.main.IsWorldSettled()) return;
            }
            catch { return; }
            _preloadStarted = true;
            StartRoutine(SnowfoxAssets.EnsureLoaded());
        }

        private static void BindConfig(ConfigFile cfg)
        {
            Enabled = cfg.Bind("Systems", "Snowfox", true,
                "Below Zero's Snowfox (hoverbike) and Hoverpad: models from your BZ install, needs Nautilus for blueprints. Tuning in [Snowfox].");
            UnlockAtStart = cfg.Bind("Snowfox", "UnlockAtStart", false,
                "Snowfox and Hoverpad blueprints known from the start. Off (as in Below Zero) = locked until scanned: " +
                "3 Snowfox fragments (Glacial Basin crash sites) and 1 Hoverpad fragment (Glacial Basin hoverbike base).");
            BuildAt = cfg.Bind("Snowfox", "BuildAt", SnowfoxBuildAt.Hoverpad,
                "Where the Snowfox is fabricated: Hoverpad (as in Below Zero, at the pad's terminal), MobileVehicleBay, or Both. " +
                "The Hoverpad (dock and charger) is buildable in every case.");
            Preload = cfg.Bind("Snowfox", "PreloadModel", true,
                "Load the BZ models (~110 MB bike + ~70 MB pad of BZ bundles, read and closed again) once the world has settled, instead of on first use.");
            LoadPad = cfg.Bind("Snowfox", "LoadHoverpadModel", false, "Load BZ's Hoverpad model even without Nautilus (testing only).");
            JumpWithoutModule = cfg.Bind("Snowfox", "JumpWithoutModule", true,
                "Allow jumping without BZ's Snowfox Jump Module (upgrade modules are not ported yet).");
            HoverHeight = cfg.Bind("Snowfox", "HoverHeight", SnowfoxController.BzHoverDist, "Hover ray length in meters (BZ hoverDist 2).");
            ForwardAccel = cfg.Bind("Snowfox", "ForwardForce", SnowfoxController.BzForwardAccel, "Drive force in newtons (BZ forwardAccel 4250, mass 400 kg, drag 1).");
            BoostForce = cfg.Bind("Snowfox", "BoostForce", SnowfoxController.BzForwardBoostForce, "Initial boost force (BZ forwardBoostForce 22000, decays at 70000/s, 5 s cooldown).");
            JumpForce = cfg.Bind("Snowfox", "JumpForce", SnowfoxController.BzVerticalBoostForce, "Initial jump force per hover point (BZ verticalBoostForce 4000, decays at 10000/s, 3 s cooldown).");
            EnergyPerSecond = cfg.Bind("Snowfox", "EnergyPerSecond", SnowfoxController.BzEnginePowerConsumption,
                "Battery energy used per second of throttle (BZ enginePowerConsumption 1/15: a 100-charge battery lasts 25 min of driving).");
            TurnSpeed = cfg.Bind("Snowfox", "TurnSpeed", 1f, "Multiplier on mouse steering (BZ sidewaysTorque 10 x horizontalDampening 0.005).");
            SeatHeight = cfg.Bind("Snowfox", "SeatHeight", 0f, "Meters added to the rider's position above BZ's seat point (Attach_Head), if the view sits too low or high.");
            SeatBack = cfg.Bind("Snowfox", "SeatBack", 0f, "Meters the rider sits further back than BZ's seat point.");
        }
    }
}
