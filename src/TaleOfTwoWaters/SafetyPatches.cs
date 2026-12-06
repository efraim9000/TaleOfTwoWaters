using System;
using HarmonyLib;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Guards against type-confused references in converted Below Zero data. Example: BZ declares
    /// IntermittentInstantiate.onCreateSound as FMODUnity.StudioEventEmitter, SN as FMOD_StudioEventEmitter. A reference
    /// copied as-is gives SN a field holding the wrong class, and Unity does not type-check MonoBehaviour references on
    /// deserialize, so calling into it crashes natively (verified: crash in BehaviourUpdateUtils.Register from
    /// Utils.PlayEnvSound). The `is` checks here test the object's real runtime class and drop the call instead.
    /// Verified hook names (decomp/sn Utils.cs): Utils.PlayEnvSound(FMOD_StudioEventEmitter, Vector3, float),
    /// Utils.PlayEnvSound(FMOD_CustomEmitter, Vector3, float).
    /// </summary>
    internal static class SafetyPatches
    {
        public static int Blocked;
        public static string Status => $"SafetyPatches: {Blocked} type-confused emitter calls blocked; {EggsFixed} eggs given an animator";

        public static void Apply(Harmony harmony)
        {
            Patch(harmony, typeof(FMOD_StudioEventEmitter), nameof(StudioPrefix));
            Patch(harmony, typeof(FMOD_CustomEmitter), nameof(CustomPrefix));
            // BZ eggs (converted bundles) can arrive with CreatureEgg.animator null; SN's Start/OnDisable/
            // OnAddToWaterPark/UpdateProgress dereference it (verified NRE in CreatureEgg.OnDisable).
            foreach (var name in new[] { "Start", "OnDisable", "OnAddToWaterPark", "UpdateProgress" })
            {
                var m = AccessTools.Method(typeof(CreatureEgg), name);
                if (m != null) harmony.Patch(m, prefix: new HarmonyMethod(typeof(SafetyPatches), nameof(EggPrefix)));
            }
        }

        public static int EggsFixed;
        private static readonly AccessTools.FieldRef<CreatureEgg, Animator> EggAnimator =
            AccessTools.FieldRefAccess<CreatureEgg, Animator>("animator");

        private static void EggPrefix(CreatureEgg __instance)
        {
            try
            {
                if (EggAnimator(__instance) != null) return;
                var a = __instance.GetComponentInChildren<Animator>(true);
                if (a == null) { a = __instance.gameObject.AddComponent<Animator>(); a.enabled = false; }
                EggAnimator(__instance) = a;
                EggsFixed++;
            }
            catch { }
        }

        private static void Patch(Harmony harmony, Type emitterType, string prefix)
        {
            var m = AccessTools.Method(typeof(Utils), nameof(Utils.PlayEnvSound), new[] { emitterType, typeof(Vector3), typeof(float) });
            if (m == null) { Plugin.Log.LogWarning("SafetyPatches: Utils.PlayEnvSound(" + emitterType.Name + ") not found"); return; }
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(SafetyPatches), prefix));
        }

        private static bool StudioPrefix(object eventEmitter) => Check(eventEmitter, typeof(FMOD_StudioEventEmitter));
        private static bool CustomPrefix(object eventEmitter) => Check(eventEmitter, typeof(FMOD_CustomEmitter));

        private static bool Check(object emitter, Type expected)
        {
            try
            {
                if (emitter == null || expected.IsInstanceOfType(emitter)) return true;
                Blocked++;
                return false;
            }
            catch { return false; }
        }
    }
}
