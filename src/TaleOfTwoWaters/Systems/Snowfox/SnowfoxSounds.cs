using System;
using System.Collections.Generic;
using System.Linq;
using FMOD.Studio;
using FMODUnity;
using UnityEngine;

#pragma warning disable CS0618 // FMODUWE's string-path overloads are marked obsolete but are what we need here

namespace TaleOfTwoWaters.SnowfoxParts
{
    internal enum SnowfoxSound { Engine, Mount, Dismount, Boost, Jump, Land, Impact, Explode }

    /// <summary>
    /// Snowfox sounds through FMOD events that exist in Subnautica. BZ's own events (event:/bz/vehicles/hoverbike/*,
    /// in BZ's HoverBike.bank) are tried first in case another mod loaded that bank; otherwise the Subnautica
    /// candidates below are tried in order, and a sound with no resolvable event is skipped. Resolution is checked
    /// with FMODUWE.GetEvent (silent on a missing path) and reported in Snowfox.Status.
    /// </summary>
    internal static class SnowfoxSounds
    {
        private static readonly Dictionary<SnowfoxSound, string[]> Candidates = new Dictionary<SnowfoxSound, string[]>
        {
            { SnowfoxSound.Engine, new[] { "event:/bz/vehicles/hoverbike/idle", "event:/sub/seamoth/seamoth_loop_rpm", "event:/sub/seamoth/seamoth_loop" } },
            { SnowfoxSound.Mount, new[] { "event:/bz/vehicles/hoverbike/mount", "event:/sub/base/enter_seamoth_left", "event:/sub/seamoth/enter_seamoth" } },
            { SnowfoxSound.Dismount, new[] { "event:/bz/vehicles/hoverbike/dismount", "event:/sub/base/exit_seamoth_left", "event:/sub/seamoth/exit_seamoth" } },
            { SnowfoxSound.Boost, new[] { "event:/bz/vehicles/hoverbike/boost", "event:/sub/seamoth/seamoth_rev_up", "event:/sub/seamoth/torpedo_fire" } },
            { SnowfoxSound.Jump, new[] { "event:/bz/vehicles/hoverbike/jump", "event:/player/jump" } },
            { SnowfoxSound.Land, new[] { "event:/bz/vehicles/hoverbike/land", "event:/player/footstep_metal" } },
            { SnowfoxSound.Impact, new[] { "event:/bz/vehicles/hoverbike/impact", "event:/sub/seamoth/impact_solid_hard", "event:/sub/common/impact_solid_hard" } },
            { SnowfoxSound.Explode, new[] { "event:/bz/vehicles/hoverbike/explode", "event:/sub/seamoth/seamoth_explode", "event:/sub/common/sub_explode" } },
        };

        private static readonly Dictionary<SnowfoxSound, string> Resolved = new Dictionary<SnowfoxSound, string>();

        /// <summary>Null until the first sound is asked for.</summary>
        internal static string Summary { get; private set; }

        internal static string PathFor(SnowfoxSound kind)
        {
            if (Resolved.TryGetValue(kind, out var known)) return known;
            string found = null;
            try
            {
                foreach (var p in Candidates[kind])
                {
                    var inst = FMODUWE.GetEvent(p);
                    if (inst.isValid())
                    {
                        inst.release();
                        found = p;
                        break;
                    }
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Snowfox sound {kind}: {e.Message}"); }
            Resolved[kind] = found;
            Plugin.Log.LogInfo($"Snowfox sound {kind}: " + (found ?? "no event found in SN, skipped"));
            Summary = string.Join(", ", Resolved.Select(kv => kv.Key + (kv.Value == null ? " -" : kv.Value.StartsWith("event:/bz/") ? " bz" : " sn")).ToArray());
            return found;
        }

        internal static void ResolveAll()
        {
            foreach (SnowfoxSound k in Enum.GetValues(typeof(SnowfoxSound))) PathFor(k);
        }

        internal static void Play(SnowfoxSound kind, Vector3 at)
        {
            try
            {
                var p = PathFor(kind);
                if (p != null) FMODUWE.PlayOneShot(p, at);
            }
            catch { }
        }

        /// <summary>A looping event that follows a transform; start/stop with the rider.</summary>
        internal sealed class Loop
        {
            private EventInstance _inst;
            private bool _playing;

            internal void Start(SnowfoxSound kind, Vector3 at)
            {
                if (_playing) return;
                try
                {
                    var p = PathFor(kind);
                    if (p == null) return;
                    _inst = FMODUWE.GetEvent(p);
                    if (!_inst.isValid()) return;
                    _inst.set3DAttributes(at.To3DAttributes());
                    _inst.start();
                    _playing = true;
                }
                catch { _playing = false; }
            }

            internal void Update(Vector3 at, float rpm)
            {
                if (!_playing) return;
                try
                {
                    _inst.set3DAttributes(at.To3DAttributes());
                    _inst.setParameterByName("rpm", rpm);
                }
                catch { }
            }

            internal void Stop()
            {
                if (!_playing) return;
                _playing = false;
                try
                {
                    _inst.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
                    _inst.release();
                }
                catch { }
            }
        }
    }
}
