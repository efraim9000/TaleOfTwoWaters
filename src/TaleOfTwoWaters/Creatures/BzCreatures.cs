using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Brings converted Below Zero creatures back to life in Subnautica.
    ///
    /// tools/convert_bz_bundles.py keeps only classes Subnautica has. For BZ creatures that drops the classes that
    /// make them move and sound alive: SwimWalkCreatureController (switches land/water behaviour sets),
    /// LandCreatureGravity (gravity and ground stasis on land; the prefabs ship with Rigidbody.useGravity off and
    /// WorldForces.handleGravity off), the *SfxManager classes (receivers of the clips' animation events), the BZ
    /// creature subclasses' Update (animator "speed"/"on_surface"/"tilt"), MoveOnNavMesh (wander on land) and
    /// CreaturePlayAnimation (idle animations). On top of that SN's Locomotion only pushes a creature below y = 0
    /// unless canMoveAboveWater is set (BZ also pushes when canWalkOnSurface and the creature is on a surface), so
    /// every BZ land walker stands still on land in SN.
    ///
    /// tools/extract_bz_creatures.py writes what was lost to data/bz_creatures/bz_creatures.json (keyed by classId).
    /// A postfix on Creature.Start adds, for creatures listed there:
    ///   BzAmphibious      land/water state, gravity and stasis on land, Locomotion fix, animator walk parameters,
    ///                     wander (SN MoveOnSurface) and idle animations (BzPlayAnimation)
    ///   BzCreatureSounds  animation event receiver + damage/death/attack/area-call sounds, using the prefab's own
    ///                     emitters (BZ event paths resolve through BzAudio)
    /// and fills MeleeAttack.biteDamage when the BZ subclass dealt damage through its own field (SnowStalker 35).
    ///
    /// Stripped BZ creature actions are re-created from "actions" (BzCreatureActions.cs, BzGoToDivePoint.cs,
    /// BzPenguinGroup.cs): GoToDivePoint, AvoidEdges, AvoidObstaclesOnLand, GoToPlayerHoldingFish,
    /// PenguinGroupDefense, PenguinHuddleDuringBlizzard; held creatures (CreatureTool, PlayRandomAnimations) by
    /// BzHeldCreature; BZ CreatureData tables (behaviour and creature types) by BzCreatureData.
    /// BZ dive points (CreatureDivePoint, "divePoints", placed in BZ batch cells, stripped in conversion) are
    /// re-created by BzDivePoint through a postfix on LargeWorldEntity.Start ([BzCreatures] DivePoints).
    ///
    /// Patched: Creature.Start (postfix) and, with dive points in the data, LargeWorldEntity.Start (postfix); both
    /// additive; creatures and entities not in the data are untouched.
    /// SN names checked in decomp/sn: Creature.Start (public virtual), Creature.ScanCreatureActions,
    /// Creature.GetAnimator, Creature.GetBestAction, Creature.leashPosition, Creature.liveMixin, Creature.Aggression,
    /// CreatureAction (Evaluate/StartPerform/Perform/StopPerform with Creature, evaluatePriority, swimBehaviour),
    /// Locomotion.canMoveAboveWater/canWalkOnSurface/freezeHorizontalRotation/forwardRotationSpeed,
    /// OnSurfaceTracker.onSurface/surfaceNormal, WorldForces.handleGravity, WalkBehaviour.onSurfaceTracker,
    /// MoveOnSurface (onSurfaceTracker, walkBehaviour, updateTargetInterval, moveVelocity, moveRadius),
    /// MeleeAttack.biteDamage, AttackLastTarget.swimVelocity, AggressiveWhenSeeTarget.maxRangeScalar,
    /// AnimateByVelocity, LiveMixin.health/IsAlive, Pickupable.attached, WaterParkItem.IsInsideWaterPark,
    /// PrefabIdentifier.ClassId, Ocean.GetOceanLevel, LargeWorldStreamer.main.IsRangeActiveAndBuilt(Bounds),
    /// UWE.Utils.SetIsKinematicAndUpdateInterpolation(Rigidbody, bool, bool) (firstpass).
    /// </summary>
    internal static class BzCreatures
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> Sounds;
        internal static ConfigEntry<bool> LandMovement;
        internal static ConfigEntry<bool> IdleAnimations;
        internal static ConfigEntry<bool> Debug;
        internal static ConfigEntry<bool> Behaviours;
        internal static ConfigEntry<bool> DivePoints;
        internal static ConfigEntry<bool> ShoreFallback;
        internal static ConfigEntry<bool> HeldCreatures;
        internal static ConfigEntry<bool> CreatureDataTables;
        private static readonly Dictionary<string, JObject> DiveById = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        private static JObject _creatureData;
        private static bool _creatureDataApplied;

        private static readonly Dictionary<string, JObject> ById = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, JObject> ByName = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> Failed = new HashSet<string>();
        internal static int Attached, Errors;

        internal static string Status =>
            Enabled == null || !Enabled.Value ? "BzCreatures: off"
                : $"BzCreatures: {ById.Count} creature types loaded, {Attached} creatures set up, {Errors} errors, " +
                  $"{BzAmphibious.Live} amphibious live, {BzCreatureSounds.Played} sounds played, " +
                  $"{BzDivePoint.Count} dive points ({BzDivePoint.Cinematics} dives, {BzDivePoint.Procedural} procedural), " +
                  $"{BzCreatureData.Added} creature data entries added";

        /// <summary>Plugin.Awake: [Systems] BzCreatures switch; reads data/bz_creatures/bz_creatures.json; patches Creature.Start.</summary>
        internal static void Apply(Harmony harmony, ConfigFile cfg, string dataFile)
        {
            Enabled = cfg.Bind("Systems", "BzCreatures", true,
                "Below Zero creature behaviour that converted bundles lose: land/water switching, walking on land, gravity, " +
                "animation parameters, wandering, idle animations and creature sounds (data/bz_creatures from tools/extract_bz_creatures.py).");
            LandMovement = cfg.Bind("BzCreatures", "LandMovement", true, "Land/water state, gravity and walking for BZ amphibious and land creatures.");
            Sounds = cfg.Bind("BzCreatures", "Sounds", true, "Play BZ creature sounds from animation events, damage, death, attacks and area calls.");
            IdleAnimations = cfg.Bind("BzCreatures", "IdleAnimations", true, "Re-create BZ idle animation actions (CreaturePlayAnimation).");
            Debug = cfg.Bind("BzCreatures", "Debug", false, "Log state changes and sounds of BZ creatures.");
            Behaviours = cfg.Bind("BzCreatures", "Behaviours", true,
                "Re-create stripped BZ creature actions: GoToDivePoint (leave and enter water), AvoidEdges, AvoidObstaclesOnLand, " +
                "GoToPlayerHoldingFish, PenguinGroupDefense, PenguinHuddleDuringBlizzard.");
            DivePoints = cfg.Bind("BzCreatures", "DivePoints", true,
                "Bring BZ creature dive points (where penguins, snow stalkers, ... jump into and out of the water) back to life " +
                "(postfix on LargeWorldEntity.Start).");
            ShoreFallback = cfg.Bind("BzCreatures", "ShoreFallback", true,
                "When no BZ dive point is in range, let amphibious creatures look for a low shore and jump out of (or into) the water there.");
            HeldCreatures = cfg.Bind("BzCreatures", "HeldCreatures", true,
                "BZ creatures held in the hand (Pengling): creature and locomotion paused while drawn, held idle animations and sounds.");
            CreatureDataTables = cfg.Bind("BzCreatures", "CreatureData", true,
                "Add BZ CreatureData entries SN lacks (behaviour type, e.g. BZ small fish can be eaten; creature type, e.g. " +
                "PenguinBaby counts as Penguin).");
            if (!Enabled.Value) { Plugin.Log.LogInfo("BzCreatures: off ([Systems] BzCreatures)"); return; }
            try
            {
                if (!File.Exists(dataFile)) { Plugin.Log.LogWarning("BzCreatures: " + dataFile + " missing (run tools/extract_bz_creatures.py); off"); return; }
                var root = JObject.Parse(File.ReadAllText(dataFile));
                foreach (var p in ((JObject)root["creatures"]).Properties())
                {
                    var e = (JObject)p.Value;
                    var id = (string)e["classId"];
                    if (!string.IsNullOrEmpty(id)) ById[id] = e;
                    var name = (string)e["name"];
                    if (!string.IsNullOrEmpty(name) && !ByName.ContainsKey(name)) ByName[name] = e;
                }
                if (root["divePoints"] is JObject dives)
                    foreach (var p in dives.Properties())
                    {
                        var e = (JObject)p.Value;
                        var id = (string)e["classId"];
                        if (!string.IsNullOrEmpty(id)) DiveById[id] = e;
                    }
                _creatureData = root["creatureData"] as JObject;
                var m = AccessTools.Method(typeof(Creature), nameof(Creature.Start));
                if (m == null) { Plugin.Log.LogWarning("BzCreatures: Creature.Start not found; off"); return; }
                harmony.Patch(m, postfix: new HarmonyMethod(typeof(BzCreatures), nameof(StartPostfix)));
                if (DivePoints.Value && DiveById.Count > 0)
                {
                    var lwe = AccessTools.Method(typeof(LargeWorldEntity), nameof(LargeWorldEntity.Start));
                    if (lwe == null) Plugin.Log.LogWarning("BzCreatures: LargeWorldEntity.Start not found; dive points off");
                    else harmony.Patch(lwe, postfix: new HarmonyMethod(typeof(BzCreatures), nameof(EntityStartPostfix)));
                }
                Plugin.Log.LogInfo($"BzCreatures: {ById.Count} creature types, {DiveById.Count} dive point types from {dataFile}");
            }
            catch (Exception e) { Plugin.Log.LogError("BzCreatures: " + e); }
        }

        private static void StartPostfix(Creature __instance)
        {
            string key = null;
            try
            {
                if (__instance == null) return;
                var go = __instance.gameObject;
                var data = Find(go, out key);
                if (data == null || go.GetComponent<BzAmphibious>() != null || go.GetComponentInChildren<BzCreatureSounds>(true) != null) return;
                Setup(__instance, data);
                Attached++;
            }
            catch (Exception e)
            {
                Errors++;
                if (key != null && Failed.Add(key)) Plugin.Log.LogWarning($"BzCreatures: setup of {key} failed: {e}");
            }
        }

        /// <summary>LargeWorldEntity.Start postfix: a BZ dive point prefab (by PrefabIdentifier classId) gets a BzDivePoint.</summary>
        private static void EntityStartPostfix(LargeWorldEntity __instance)
        {
            try
            {
                if (__instance == null) return;
                var pid = __instance.GetComponent<PrefabIdentifier>();
                if (pid == null || string.IsNullOrEmpty(pid.ClassId) || !DiveById.TryGetValue(pid.ClassId, out var d)) return;
                if (__instance.GetComponent<BzDivePoint>() != null) return;
                __instance.gameObject.AddComponent<BzDivePoint>().Init(d);
            }
            catch (Exception e)
            {
                Errors++;
                if (Failed.Add("divepoint")) Plugin.Log.LogWarning("BzCreatures: dive point setup failed: " + e);
            }
        }

        private static JObject Find(GameObject go, out string key)
        {
            key = null;
            var pid = go.GetComponent<PrefabIdentifier>();
            if (pid != null && !string.IsNullOrEmpty(pid.ClassId) && ById.TryGetValue(pid.ClassId, out var e)) { key = pid.ClassId; return e; }
            var name = go.name;
            int i = name.IndexOf("(Clone)", StringComparison.Ordinal);
            if (i >= 0) name = name.Substring(0, i);
            name = name.Trim();
            if (ByName.TryGetValue(name, out e)) { key = name; return e; }
            return null;
        }

        private static void Setup(Creature creature, JObject data)
        {
            var root = creature.transform;
            if (!_creatureDataApplied)
            {
                _creatureDataApplied = true;
                if (CreatureDataTables.Value && _creatureData != null) BzCreatureData.Apply(_creatureData);
            }
            // MeleeAttack subclasses that hit through their own damage field (SnowStalkerMeleeAttack.attackDamage)
            foreach (var m in Arr(data["melee"]))
            {
                var melee = Resolve(root, m["ref"]) as MeleeAttack;
                var dmg = (float?)m["extra"]?["attackDamage"];
                if (melee != null && dmg.HasValue && dmg.Value > 0f && melee.biteDamage <= 0f) melee.biteDamage = dmg.Value;
            }
            BzAmphibious amph = null;
            if (LandMovement.Value && (data["swimWalk"] != null || data["landGravity"] != null))
            {
                amph = creature.gameObject.AddComponent<BzAmphibious>();
                amph.Init(creature, data);
            }
            if (Behaviours.Value && data["actions"] != null) BzCreatureActions.Create(creature, data, amph);
            if (Sounds.Value && data["sounds"] is JObject)
            {
                var anim = creature.GetAnimator();
                var host = anim != null ? anim.gameObject : creature.gameObject;
                var snd = host.AddComponent<BzCreatureSounds>();
                snd.Init(creature, data);
            }
            if (Behaviours.Value && creature.GetComponent<BzGroupAlarm>() == null && BzGroupAlarm.Wanted(data))
                creature.gameObject.AddComponent<BzGroupAlarm>().Init(creature, data);
            if (HeldCreatures.Value) BzHeldCreature.Setup(creature, data);
        }

        /// <summary>AnimationCurve from the extractor's {"curve": [[time, value, inSlope, outSlope], ...]}; null when absent or empty.
        /// Slopes of +-1e38 stand for BZ's infinite (stepped) tangents.</summary>
        internal static AnimationCurve Curve(JToken t)
        {
            try
            {
                if (!(t?["curve"] is JArray keys) || keys.Count == 0) return null;
                var k = new Keyframe[keys.Count];
                for (int i = 0; i < keys.Count; i++)
                {
                    var a = (JArray)keys[i];
                    k[i] = new Keyframe(Inf((float)a[0]), Inf((float)a[1]), Inf((float)a[2]), Inf((float)a[3]));
                }
                return new AnimationCurve(k);
            }
            catch { return null; }
        }

        private static float Inf(float v) => v >= 1e37f ? float.PositiveInfinity : v <= -1e37f ? float.NegativeInfinity : v;

        internal static Vector3 V3(JToken t, Vector3 def)
        {
            try { return t is JArray a && a.Count >= 3 ? new Vector3((float)a[0], (float)a[1], (float)a[2]) : def; }
            catch { return def; }
        }

        /// <summary>Extractor component entry ("components") of a BZ class, or null.</summary>
        internal static JObject Component(JObject d, string cls, string pid = null)
        {
            foreach (var c in Arr(d["components"]))
                if ((string)c["class"] == cls && (pid == null || (string)c["pid"] == pid)) return c as JObject;
            return null;
        }

        internal static IEnumerable<JToken> Arr(JToken t) => t is JArray a ? (IEnumerable<JToken>)a : Array.Empty<JToken>();

        /// <summary>Component named by an extractor ref {path, type, index} below the prefab root; null if stripped/missing.</summary>
        internal static Component Resolve(Transform root, JToken r)
        {
            if (r == null || r.Type != JTokenType.Object || r["stripped"] != null) return null;
            var path = (string)r["path"] ?? "";
            var type = (string)r["type"];
            int index = (int?)r["index"] ?? 0;
            if (string.IsNullOrEmpty(type)) return null;
            var t = path.Length == 0 ? root : root.Find(path);
            if (t == null) return null;
            // built-ins are written as UnityEngine.<Name> (e.g. NavMeshAgent lives in UnityEngine.AI): compare names
            string shortName = type.StartsWith("UnityEngine.", StringComparison.Ordinal) ? type.Substring(type.LastIndexOf('.') + 1) : null;
            int n = 0;
            foreach (var c in t.GetComponents<Component>())
            {
                if (c == null) continue;
                var ct = c.GetType();
                if (ct.FullName == type || (shortName != null && ct.Name == shortName))
                {
                    if (n == index) return c;
                    n++;
                }
            }
            return null;
        }

        internal static float F(JToken o, string name, float def)
        {
            var v = o?[name];
            if (v == null) return def;
            try { return v.Type == JTokenType.Boolean ? ((bool)v ? 1f : 0f) : (float)v; } catch { return def; }
        }

        internal static bool B(JToken o, string name, bool def)
        {
            var v = o?[name];
            if (v == null) return def;
            try { return v.Type == JTokenType.Boolean ? (bool)v : (float)v != 0f; } catch { return def; }
        }
    }
}
