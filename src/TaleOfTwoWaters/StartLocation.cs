using System;
using HarmonyLib;
using UnityEngine;

namespace TaleOfTwoWaters
{
    public enum StartArea { Subnautica, BelowZero }

    /// <summary>
    /// New games only: starts the escape pod in the Below Zero half, at BZ's drop-pod spot (BZ (-250, -160), open water over Twisty Bridges shallows (seabed about -36 m), shifted
    /// +4160 m z). Verified in decomp/sn: EscapePod.ChooseRandomStart -> RandomStart.GetRandomStartPoint() ->
    /// EscapePod.StartAtPosition(point) (pod moved, player respawned in it). A postfix replaces the returned point;
    /// loading a save never calls it.
    /// </summary>
    internal static class StartLocation
    {
        public static readonly Vector3 BzStart = new Vector3(-250f, 0f, 4000f);
        public static string Status = "StartLocation: Subnautica (vanilla)";

        public static void Apply(Harmony harmony)
        {
            var m = AccessTools.Method(typeof(RandomStart), nameof(RandomStart.GetRandomStartPoint));
            if (m == null) { Status = "StartLocation: RandomStart.GetRandomStartPoint not found"; Plugin.Log.LogWarning(Status); return; }
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(StartLocation), nameof(Postfix)));
            Status = "StartLocation: BelowZero (waiting for a new game)";
        }

        private static void Postfix(ref Vector3 __result)
        {
            try
            {
                __result = BzStart;
                Status = $"StartLocation: BelowZero, pod placed at {BzStart}";
                Plugin.Log.LogInfo(Status);
            }
            catch (Exception) { }
        }
    }
}
