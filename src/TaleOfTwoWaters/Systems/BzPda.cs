using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Story;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Below Zero's PDA data in Subnautica: log entries (voice logs), databank (encyclopedia) entries, scanner entries
    /// and analysis-tech unlocks from BZ's PDADataV2, so BZ PDAs, data boxes, voice logs and scanning work.
    ///
    /// Why they failed (decomp/sn): StoryHandTarget.OnHandClick → StoryGoal.Execute(key, goalType) → PDALog.Add(key)
    /// ("EntryData for key='…' is not found!" → Invalid entry, no sound) or PDAEncyclopedia.AddAndPlaySound(key) (Add logs
    /// "Entry for key='…' is not found!" and returns null). Both look keys up in mappings built only from SN's
    /// Player.pdaData asset; PDAScanner/KnownTech likewise. The keys are BZ's (e.g. log "OnPickupBuilder", databank
    /// "Research/…" entries), present only in BZ's PDADataV2.
    ///
    /// Hook: prefix on static PDAData.Initialize(PDAData pdaData) (called once from Player.Awake, after
    /// TechData.Initialize). The prefix replaces the argument with an instantiated copy of SN's asset plus the BZ entries
    /// whose keys SN's lists lack; SN's own Initialize code (PDALog, PDAEncyclopedia, PDAScanner, KnownTech) then builds
    /// every mapping as usual, and Nautilus' postfixes (custom entries from other mods, Snowfox, SeatruckPort) still run
    /// after and override. SN's asset is never modified. AnalysisTech entries SN already has for a TechType get BZ's
    /// unlocks of BZ-only TechTypes appended (e.g. scanning a Bladderfish also unlocks BZ recipes).
    /// FMOD: FMODAsset instances are built with id = path. SN plays PDA sounds by asset.id (PDALog.Add →
    /// PDASounds.queue.PlayQueued(sound.id, key); uGUI_EncyclopediaTab.SetAudio keeps audio.id and plays it with
    /// SoundQueue.PlayImmediately) through FMODUWE.GetEvent, which takes paths or "{guid}" strings; PDALog's delay
    /// uses FMODExtensions.GetLength(sound.path). BzAudio resolves the BZ paths. In BZ's own assets path and id
    /// agree for all 763 PDA sound references (checked offline 2026-12-06), so id = path loses nothing.
    /// Voice: BzVoice (applied from here) adds BZ's sound-driven subtitles and journal → spoken-log scheduling; it
    /// reads <see cref="VoicePaths"/>, <see cref="DatabankAudioKey"/> and <see cref="EncyclopediaKeys"/>.
    /// Icons, databank images and popups are not ported yet (null: PDALog falls back to its default icon).
    /// Data: data/bz_items/bz_pda.json and bz_items.json (tools/extract_bz_items.py).
    /// </summary>
    internal static class BzPda
    {
        private static JObject _doc;
        private static HashSet<int> _bzOnly = new HashSet<int>();
        private static string[] _exclude = new string[0];
        private static bool _unlockedAtStart;
        private static PDAData _copy;
        private static readonly Dictionary<string, FMODAsset> Assets = new Dictionary<string, FMODAsset>();

        public static string Status { get; private set; } = "BzPda: off";

        /// <summary>FMOD paths of the voice sounds of BZ entries this module added (log sounds, databank audio). Main thread.</summary>
        internal static readonly HashSet<string> VoicePaths = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Databank audio path → the BZ encyclopedia key it belongs to (first entry wins).</summary>
        internal static readonly Dictionary<string, string> DatabankAudioKey = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>Encyclopedia keys this module added (BZ's, not SN's).</summary>
        internal static readonly HashSet<string> EncyclopediaKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static void Apply(Harmony harmony, ConfigFile config, string pdaJson, string itemsJson)
        {
            if (!config.Bind("Systems", "BzPda", true,
                    "Add Below Zero's PDA log, databank, scanner and blueprint-unlock entries (data/bz_items from " +
                    "tools/extract_bz_items.py). Subnautica's entries and other mods' win.").Value)
                return;
            _unlockedAtStart = config.Bind("BzPda", "UnlockedAtStart", false,
                "Also unlock the BZ databank entries BZ unlocks at the start of a game (off: they unlock when found).").Value;
            _exclude = config.Bind("BzPda", "ExcludeTechTypePrefixes", "Hoverbike,Hoverpad,SeaTruck,Seatruck",
                "BZ TechType name prefixes whose scanner/unlock entries are skipped (systems ported by other modules or mods).")
                .Value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            if (!File.Exists(pdaJson)) { Status = "BzPda: " + pdaJson + " missing (run tools/extract_bz_items.py); off"; Plugin.Log.LogWarning(Status); return; }
            try
            {
                _doc = JObject.Parse(File.ReadAllText(pdaJson));
                foreach (var v in BzText.ReadTechTypes(itemsJson).Values) _bzOnly.Add(v);
            }
            catch (Exception e) { Status = "BzPda: data unreadable: " + e.Message; Plugin.Log.LogError(Status); return; }

            var init = AccessTools.Method(typeof(PDAData), nameof(PDAData.Initialize), new[] { typeof(PDAData) });
            if (init == null) { Status = "BzPda: PDAData.Initialize(PDAData) not found; off"; Plugin.Log.LogWarning(Status); return; }
            harmony.Patch(init, prefix: new HarmonyMethod(typeof(BzPda), nameof(InitializePrefix)),
                postfix: new HarmonyMethod(typeof(BzPda), nameof(InitializePostfix)));
            Status = "BzPda: hooked, waiting for PDAData.Initialize";
            Plugin.Log.LogInfo(Status);
            BzVoice.Apply(harmony, config, Path.Combine(Path.Combine(Path.Combine(Plugin.PluginDir ?? "", "data"), "bz_voice"), "bz_subtitles.json"));
        }

        private static void InitializePrefix(ref PDAData pdaData)
        {
            if (_doc == null || pdaData == null) return;
            try
            {
                var copy = UnityEngine.Object.Instantiate(pdaData);
                int log = AddLog(copy), ency = AddEncyclopedia(copy), scan = AddScanner(copy), analysis = AddAnalysis(copy, out int merged);
                _copy = copy;
                pdaData = copy;
                Status = $"BzPda: +{log} log, +{ency} databank, +{scan} scanner, +{analysis} analysis entries, {merged} SN analysis entries got BZ unlocks";
                Plugin.Log.LogInfo(Status);
            }
            catch (Exception e)
            {
                Status = "BzPda: merge failed, SN data used unchanged: " + e;
                Plugin.Log.LogError(Status);
            }
        }

        private static void InitializePostfix()
        {
            if (_copy != null) { UnityEngine.Object.Destroy(_copy); _copy = null; } // PDAData.Initialize keeps its own copy
        }

        private static FMODAsset Fmod(JToken path)
        {
            var p = (string)path;
            if (string.IsNullOrEmpty(p)) return null;
            if (!Assets.TryGetValue(p, out var a) || a == null)
            {
                a = ScriptableObject.CreateInstance<FMODAsset>();
                a.name = p;
                a.path = p;
                a.id = p;
                a.hideFlags = HideFlags.HideAndDontSave;
                Assets[p] = a;
            }
            return a;
        }

        private static bool Excluded(string techTypeName) => !string.IsNullOrEmpty(techTypeName) &&
            _exclude.Any(x => techTypeName.StartsWith(x, StringComparison.OrdinalIgnoreCase));

        private static int AddLog(PDAData d)
        {
            var have = new HashSet<string>(d.log.Select(e => e.key), StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (JObject e in (JArray)_doc["log"])
            {
                var key = (string)e["key"];
                if (string.IsNullOrEmpty(key) || !have.Add(key)) continue;
                var sound = Fmod(e["sound"]);
                d.log.Add(new PDALog.EntryData { key = key, type = (PDALog.EntryType)(int)e["type"], sound = sound });
                if (sound != null) VoicePaths.Add(sound.id);
                n++;
            }
            return n;
        }

        private static int AddEncyclopedia(PDAData d)
        {
            var have = new HashSet<string>(d.encyclopedia.Select(e => e.key), StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (JObject e in (JArray)_doc["encyclopedia"])
            {
                var key = (string)e["key"];
                if (string.IsNullOrEmpty(key) || !have.Add(key)) continue;
                var audio = Fmod(e["audio"]);
                d.encyclopedia.Add(new PDAEncyclopedia.EntryData
                {
                    key = key,
                    path = (string)e["path"] ?? "",
                    kind = (PDAEncyclopedia.EntryData.Kind)(int)e["kind"],
                    unlocked = _unlockedAtStart && (bool)e["unlocked"],
                    sound = Fmod(e["sound"]),
                    audio = audio,
                });
                EncyclopediaKeys.Add(key);
                if (audio != null)
                {
                    VoicePaths.Add(audio.id);
                    if (!DatabankAudioKey.ContainsKey(audio.id)) DatabankAudioKey[audio.id] = key;
                }
                n++;
            }
            return n;
        }

        private static int AddScanner(PDAData d)
        {
            var have = new HashSet<TechType>(d.scanner.Select(e => e.key));
            int n = 0;
            foreach (JObject e in (JArray)_doc["scanner"])
            {
                var key = (TechType)(int)e["key"];
                if (key == TechType.None || have.Contains(key) || Excluded((string)e["keyName"]) || Excluded((string)e["blueprintName"])) continue;
                have.Add(key);
                d.scanner.Add(new PDAScanner.EntryData
                {
                    key = key,
                    locked = (bool)e["locked"],
                    totalFragments = (int)e["totalFragments"],
                    destroyAfterScan = (bool)e["destroyAfterScan"],
                    encyclopedia = (string)e["encyclopedia"] ?? "",
                    blueprint = (TechType)(int)e["blueprint"],
                    scanTime = (float)e["scanTime"],
                    isFragment = (bool)e["isFragment"],
                });
                n++;
            }
            return n;
        }

        private static int AddAnalysis(PDAData d, out int merged)
        {
            merged = 0;
            var byTech = new Dictionary<TechType, KnownTech.AnalysisTech>();
            foreach (var a in d.analysisTech) if (!byTech.ContainsKey(a.techType)) byTech[a.techType] = a;
            int n = 0;
            foreach (JObject e in (JArray)_doc["analysisTech"])
            {
                var tech = (TechType)(int)e["techType"];
                if (tech == TechType.None || Excluded((string)e["techTypeName"])) continue;
                var names = ((JArray)e["unlockTechTypeNames"]).Select(x => (string)x).ToList();
                var unlocks = ((JArray)e["unlockTechTypes"]).Select(x => (int)x).ToList();
                var keep = new List<TechType>();
                for (int i = 0; i < unlocks.Count; i++)
                    if (!Excluded(i < names.Count ? names[i] : null)) keep.Add((TechType)unlocks[i]);
                if (byTech.TryGetValue(tech, out var sn))
                {
                    // SN's entry stays; only BZ-only unlock targets are appended.
                    if (sn.unlockTechTypes == null) sn.unlockTechTypes = new List<TechType>();
                    int before = sn.unlockTechTypes.Count;
                    foreach (var t in keep)
                        if (_bzOnly.Contains((int)t) && !sn.unlockTechTypes.Contains(t)) sn.unlockTechTypes.Add(t);
                    if (sn.unlockTechTypes.Count > before) merged++;
                    continue;
                }
                var add = new KnownTech.AnalysisTech
                {
                    techType = tech,
                    unlockMessage = (string)e["unlockMessage"] ?? "",
                    unlockSound = Fmod(e["unlockSound"]),
                    unlockTechTypes = keep,
                    storyGoals = new List<StoryGoal>(),
                };
                d.analysisTech.Add(add);
                byTech[tech] = add;
                n++;
            }
            return n;
        }
    }
}
