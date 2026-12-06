using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace TaleOfTwoWaters
{
    public enum RedirectMode
    {
        /// <summary>No redirection. Probe and IO trace still work.</summary>
        Off,
        /// <summary>Subnautica reads ALL terrain from Below Zero's CompiledOctreesCache. Format smoke test.</summary>
        Swap,
        /// <summary>Subnautica reads terrain from the overlay folder where a file exists, otherwise its own.</summary>
        Overlay,
    }

    public enum BzPaletteMode { Off, Fallback, BelowZero }

    public enum HostGame { Unknown, Subnautica, BelowZero }

    /// <summary>
    /// Proof of concept #1: stream Below Zero terrain inside Subnautica (the base game).
    /// The same DLL also loads in Below Zero, where only the probe (F9) is active,
    /// so batch coordinates can be read in both games.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency(Snowfox.NautilusGuid, BepInDependency.DependencyFlags.SoftDependency)] // Snowfox TechType/recipe
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "taleoftwowaters.core";
        public const string Name = "Tale of Two Waters";
        public const string Version = "0.1.1";

        internal static ManualLogSource Log;
        internal static string PluginDir;
        internal static HostGame Host;

        internal static ConfigEntry<RedirectMode> Mode;
        internal static ConfigEntry<string> BelowZeroPath;
        internal static ConfigEntry<string> OverlayDir;
        internal static ConfigEntry<bool> ExpandedWorld;
        /// <summary>ExpandedWorld is on and its data is present (set in Awake).</summary>
        internal static bool WorldOn;
        internal static ConfigEntry<float> AutoTestTimeout;
        internal static ConfigEntry<BzPaletteMode> BzPaletteSetting;
        internal static ConfigEntry<bool> BzWaterBiomes;
        internal static ConfigEntry<bool> BzPrefabs;
        internal static ConfigEntry<bool> BzLootSetting;
        internal static ConfigEntry<bool> TransitionZoneSetting;
        internal static ConfigEntry<bool> BzScenesSetting;
        internal static ConfigEntry<StartArea> StartAreaSetting;
        internal static ConfigEntry<bool> AutoTestQuit;
        internal static ConfigEntry<bool> BzTemperatureSetting;
        internal static ConfigEntry<bool> BzWeatherSetting;
        internal static ConfigEntry<bool> BzSkySetting;
        internal static ConfigEntry<string> WorldDir;
        internal static ConfigEntry<bool> TraceIo;
        internal static ConfigEntry<int> TraceLimit;
        internal static ConfigEntry<string> ExtraPatchTargets;
        internal static ConfigEntry<KeyboardShortcut> ProbeKey;
        internal static ConfigEntry<KeyboardShortcut> WarpKey;
        internal static ConfigEntry<float> WarpHeightOffset;

        private void Awake()
        {
            Log = Logger;
            PluginDir = Path.GetDirectoryName(Info.Location);
            Host = DetectHost();
            BindConfig();
            MigrateConfig();
            Log.LogInfo($"{Name} {Version} on {Host} (Unity {Application.unityVersion})");

            var harmony = new Harmony(Guid);

            if (Host != HostGame.Subnautica)
            {
                Log.LogInfo("Not Subnautica: probe-only mode (press " + ProbeKey.Value + " in game).");
                AutoTest.TryBegin(harmony); // reference capture in BZ; idle without autotest.request
                return;
            }

            var installs = GameInstalls.Detect(BelowZeroPath.Value);
            if (!installs.BelowZeroFound)
            {
                // Same model as Tale of Two Wastelands: content comes from the user's own copy.
                Log.LogError("Below Zero install not found. Tale of Two Waters needs both games installed. " +
                             "Set [General] BelowZeroPath in BepInEx/config/" + Guid + ".cfg. Redirection disabled.");
            }

            IoTrace.Init(TraceIo.Value, TraceLimit.Value, installs.HostStreamingAssets);
            OctreeRedirect.Init(installs.BelowZeroFound ? Mode.Value : RedirectMode.Off, installs, ResolveOverlayDir(),
                ExpandedWorld.Value ? ResolveDir(WorldDir.Value) : null);
            // The expanded world (and everything that builds on it) runs only when its data exists: a player who presses
            // Play before the launcher's 'Build mod data' gets the vanilla world instead of BZ systems without their files.
            WorldOn = ExpandedWorld.Value && OctreeRedirect.MirrorActive;
            if (ExpandedWorld.Value && !WorldOn)
                Log.LogWarning("Tale of Two Waters: the mod data is not built (or incomplete), so the Below Zero world is off this session. " +
                               "Open the launcher and press 'Build mod data'.");
            FileIoPatches.Apply(harmony);
            ExtraPathPatches.Apply(harmony, ExtraPatchTargets.Value);
            if (WorldOn && BzPaletteSetting.Value != BzPaletteMode.Off)
            {
                RegionPalette.Apply(harmony);
                if (BzPaletteSetting.Value == BzPaletteMode.BelowZero) BzGrassLayers.Apply(harmony, Config); // [World] BzGrassLayers
                var bzPaletteDir = Path.Combine(PluginDir, "data", "bz_palette");
                RegionPalette.OnHostPalette = host =>
                {
                    if (BzPaletteSetting.Value == BzPaletteMode.BelowZero)
                    {
                        try { RegionPalette.Publish(BzPalette.Build(host, bzPaletteDir)); return; }
                        catch (System.Exception e) { Log.LogError("BzPalette failed, using the fallback palette: " + e); }
                    }
                    RegionPalette.Publish(RegionPalette.BuildFallback(host));
                    Log.LogInfo($"RegionPalette: published fallback palette (host {host.Length} slots)");
                };
            }
            if (WorldOn && BzWaterBiomes.Value && installs.BelowZeroFound)
            {
                string[] bzBiomes = new string[0];
                try
                {
                    var csv = Path.Combine(installs.BzStreamingAssets, "SNUnmanagedData", "Expansion", "biomes.csv");
                    bzBiomes = File.ReadAllLines(csv).Skip(1).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
                }
                catch (System.Exception e) { Log.LogWarning("BZ biomes.csv: " + e.Message); }
                BzWater.Apply(harmony, Path.Combine(PluginDir, "data", "bz_atmosphere", "bz_water_biomes.json"), bzBiomes,
                    TransitionData("transition_water.json"));
            }
            if (WorldOn && BzPrefabs.Value && installs.BelowZeroFound)
                { BzAddressables.Apply(harmony, installs); SafetyPatches.Apply(harmony); }
            if (WorldOn && BzLootSetting.Value && installs.BelowZeroFound)
                BzLoot.Apply(harmony, Path.Combine(PluginDir, "data", "bz_loot", "bz_loot.json"), TransitionData("transition_loot.json"));
            if (WorldOn)
                EcoRegionGrid.Apply(harmony, Config, -2048f + 260 * 32f); // world grid z: 260 trees x 32 blocks (build_world_grid.py)
            if (WorldOn && StartAreaSetting.Value == StartArea.BelowZero)
                StartLocation.Apply(harmony);
            if (WorldOn && BzPrefabs.Value && BzScenesSetting.Value && installs.BelowZeroFound)
                BzScenes.Apply();
            if (Config.Bind("World", "FarVisibility", true, "Long view distance: main camera far plane and LOD cull distance of BZ scenery (tuning in [FarVisibility]).").Value)
                FarVisibility.Apply(Config);
            if (BzTemperatureSetting.Value)
            {
                BzTemperature.Apply(Config);
                BzTemperatureHud.Apply(Config);
            }
            if (Config.Bind("Systems", "BzIndoors", true, "Shelter detection for BZ weather (BZ weather-free volumes, interiors, caves). Tuning in [BzIndoors].").Value)
                BzIndoors.Apply(Config);
            if (WorldOn && BzPrefabs.Value && Config.Bind("Systems", "BzLadders", true, "Below Zero timeline ladders/cinematics (no more getting stuck). Tuning in [BzLadders].").Value)
                BzLadders.Apply(harmony, Config);
            if (BzWeatherSetting.Value || BzSkySetting.Value)
                BzWeather.Apply(harmony, Config, Path.Combine(PluginDir, "data", "bz_weather", "bz_weather.json"),
                    BzWeatherSetting.Value, BzSkySetting.Value);
            if (Config.Bind("World", "BzLighting", true, "Below Zero's sun intensity, ambient light and day/night terrain emission in the BZ half " +
                    "(after BzWeather; tuning in [BzLighting]).").Value)
                BzLighting.Apply(harmony, Config, Path.Combine(PluginDir, "data", "bz_weather", "bz_weather.json"));
            if (Config.Bind("World", "BzGrading", true, "Below Zero's camera post-processing in the BZ half (ACES grading +1.15 EV, saturation 1.1, " +
                    "eye adaptation, bloom 0.08; data/bz_grading from tools/extract_bz_grading.py; tuning in [BzGrading]).").Value)
                BzGrading.Apply(harmony, Config, Path.Combine(PluginDir, "data", "bz_grading", "bz_grading.json"));
            Snowfox.Apply(Config, installs); // [Systems] Snowfox; no Harmony patches
            BzAudio.Apply(harmony, Config, installs); // [Systems] BzAudio: BZ banks + BZ path fallback
            if (WorldOn && BzPrefabs.Value && installs.BelowZeroFound)
                BzCreatures.Apply(harmony, Config, Path.Combine(PluginDir, "data", "bz_creatures", "bz_creatures.json"));
            if (WorldOn && BzPrefabs.Value && installs.BelowZeroFound)
            {
                var bzItemsDir = Path.Combine(PluginDir, "data", "bz_items");
                var bzItemsJson = Path.Combine(bzItemsDir, "bz_items.json");
                BzText.Apply(harmony, Config, installs, bzItemsJson);
                BzPda.Apply(harmony, Config, Path.Combine(bzItemsDir, "bz_pda.json"), bzItemsJson);
                BzItems.Apply(harmony, Config, bzItemsJson, Path.Combine(bzItemsDir, "bz_atlases.bundle"));
                BzCraftTree.Apply(Config, Path.Combine(bzItemsDir, "bz_crafttree.json")); // [Systems] BzCraftTree, needs Nautilus
            }
            if (installs.BelowZeroFound)
                BzMusic.Apply(harmony, Config, Path.Combine(PluginDir, "data", "bz_music", "bz_music.json")); // [Systems] BzMusic
            AutoTest.TryBegin(harmony);
        }

        private void Update()
        {
            IoTrace.Flush();
            BzAddressables.Tick();
            BzScenes.Tick();
            FarVisibility.Tick();
            Snowfox.Tick();
            if (ProbeKey.Value.IsDown()) WorldProbe.Probe();
            if (WarpKey.Value.IsDown() && Host == HostGame.Subnautica) WorldProbe.WarpToOverlay(ResolveOverlayDir());
        }

        /// <summary>Extra data file of the transition band, or none when [World] TransitionZone is off or the file is absent.</summary>
        private static string[] TransitionData(string name)
        {
            var f = Path.Combine(PluginDir, "data", "transition", name);
            return TransitionZoneSetting.Value && File.Exists(f) ? new[] { f } : new string[0];
        }

        /// <summary>One-time fixes for config files written by older versions. BepInEx keeps saved values over new defaults,
        /// so a changed default only reaches existing installs through here. [General] ConfigVersion records what ran.
        ///  1 (0.1.1): ExpandedWorld default became true; 0.1.0 shipped false, so the mod did nearly nothing.</summary>
        private void MigrateConfig()
        {
            const int Current = 1;
            var version = Config.Bind("General", "ConfigVersion", 0, "Settings format version (managed by the mod; do not edit).");
            if (version.Value >= Current) return;
            if (version.Value < 1) ExpandedWorld.Value = true;
            version.Value = Current;
            Config.Save();
            Log.LogInfo($"Config upgraded to version {Current} (ExpandedWorld on).");
        }

        private void BindConfig()
        {
            Mode = Config.Bind("General", "Mode", RedirectMode.Off,
                "Off = vanilla (trace/probe only). Swap = all terrain from Below Zero (format test). " +
                "Overlay = terrain from the overlay folder where present. Start a NEW game after changing this.");
            BelowZeroPath = Config.Bind("General", "BelowZeroPath", "",
                "Subnautica: Below Zero install folder. Leave empty to auto-detect (sibling Steam folder, Steam libraries, Epic default).");
            OverlayDir = Config.Bind("General", "OverlayDir", "overlay",
                "Folder built by tools/build_terrain_overlay.py. Relative paths are relative to this plugin's folder.");
            ExpandedWorld = Config.Bind("World", "ExpandedWorld", true,
                "Serve the expanded world (bigger batch grid, Below Zero placed north) from WorldDir. " +
                "Build it with tools/build_world_grid.py. NEW games only; off = vanilla world.");
            WorldDir = Config.Bind("World", "WorldDir", "world",
                "Folder built by tools/build_world_grid.py, mirroring Subnautica's world data folder. Relative to this plugin's folder.");
            BzPaletteSetting = Config.Bind("World", "BzPalette", BzPaletteMode.BelowZero,
                "Palette for terrain in the Below Zero half. BelowZero = BZ block types from data/bz_palette (tools/extract_bz_palette.py). Fallback = Subnautica materials with no empty slots " +
                "(shape test). Off = no region palette (BZ terrain can stall meshing).");
            BzWaterBiomes = Config.Bind("World", "BzWaterBiomes", true,
                "Add Below Zero's per-biome water settings (color, fog, temperature) for the BZ half " +
                "(data/bz_atmosphere/bz_water_biomes.json from tools/extract_bz_atmosphere.py).");
            BzPrefabs = Config.Bind("World", "BzPrefabs", true,
                "Load Below Zero prefabs from the BZ install (data/bz_aa from tools/prepare_bz_aa.py). Keys both games have stay Subnautica's.");
            StartAreaSetting = Config.Bind("World", "StartArea", StartArea.Subnautica,
                "Where a NEW game starts: Subnautica (vanilla random start) or BelowZero (escape pod at Below Zero's drop-pod spot). Needs ExpandedWorld.");
            BzScenesSetting = Config.Bind("World", "BzScenes", true,
                "Load Below Zero's additive scenery scenes (IceCliffs) into the BZ half once their converted bundles exist (tools/convert_bz_bundles.py).");
            BzLootSetting = Config.Bind("World", "BzLoot", true,
                "Add Below Zero's loot distribution (what entity slots spawn per biome) and world entity infos " +
                "(data/bz_loot/bz_loot.json from tools/extract_bz_loot.py). Subnautica's entries win on conflict.");
            TransitionZoneSetting = Config.Bind("World", "TransitionZone", true,
                "Water settings and loot for the SN-to-BZ transition band (data/transition/ from tools/build_transition_zone.py). " +
                "The band's terrain and biome map live in the world files; off only drops its water colours/temperatures and spawns.");
            BzTemperatureSetting = Config.Bind("Systems", "BzTemperature", true,
                "Below Zero's body heat / cold system in the BZ region (survival modes only). Tuning in [BzTemperature].");
            BzWeatherSetting = Config.Bind("Systems", "BzWeather", true,
                "Below Zero's weather in the BZ region: profiles by trigger volume, event timeline, fog, wind, snow/rain/hail, " +
                "lightning (data/bz_weather from tools/extract_bz_weather.py). Tuning in [BzWeather].");
            BzSkySetting = Config.Bind("Systems", "BzSky", true,
                "Below Zero's sky look in the BZ region (uSkyManager/uSkyLight values blended across the transition band).");
            AutoTestTimeout = Config.Bind("Diagnostics", "AutoTestTimeout", 900f,
                "Seconds before an unattended test (tools/run_autotest.py) gives up.");
            AutoTestQuit = Config.Bind("Diagnostics", "AutoTestQuit", true, "Quit the game when an unattended test ends.");
            TraceIo = Config.Bind("Diagnostics", "TraceIo", false,
                "Log every distinct file the game opens under StreamingAssets (up to TraceLimit).");
            TraceLimit = Config.Bind("Diagnostics", "TraceLimit", 400, "Max distinct paths to log per session.");
            ExtraPatchTargets = Config.Bind("Diagnostics", "ExtraPatchTargets", "SNUtils:InsideUnmanaged",
                "Comma-separated Type:Method list of string-returning methods whose result is passed through the " +
                "redirect. Fallback in case terrain is not read through FileStream. Verify names against the decompiled game.");
            ProbeKey = Config.Bind("Keys", "Probe", new KeyboardShortcut(KeyCode.F9),
                "Log player position, batch coordinates and a world-streamer dump.");
            WarpKey = Config.Bind("Keys", "WarpToOverlay", KeyboardShortcut.Empty,
                "Teleport to the center of the overlay (reads overlay/warp_target.txt).");
            WarpHeightOffset = Config.Bind("Keys", "WarpHeightOffset", 0f,
                "Meters added to the warp target's Y, in case the batch center is inside rock.");
        }

        private string ResolveOverlayDir() => ResolveDir(OverlayDir.Value);

        internal static string ResolveDir(string dir) => Path.IsPathRooted(dir) ? dir : Path.Combine(PluginDir, dir);

        private static HostGame DetectHost()
        {
            var data = Path.GetFileName(Application.dataPath.TrimEnd('/', '\\'));
            if (data.StartsWith("SubnauticaZero")) return HostGame.BelowZero;
            if (data.StartsWith("Subnautica")) return HostGame.Subnautica;
            var product = Application.productName ?? "";
            if (product.Contains("Below Zero") || product.Contains("Zero")) return HostGame.BelowZero;
            return product.Contains("Subnautica") ? HostGame.Subnautica : HostGame.Unknown;
        }
    }
}
