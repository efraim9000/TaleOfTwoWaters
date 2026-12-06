using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// BZ creatures that can be held in the hand (Pengling). BZ's CreatureTool (a DropTool) is substituted by SN's
    /// DropTool in conversion, so picking up, drawing and dropping work, but its SetDrawnState is lost: while drawn BZ
    /// turns the Creature and Locomotion off (decomp/bz CreatureTool.SetDrawnState). Also stripped:
    /// PlayRandomAnimations on the view model (Pengling sneezes every 30-40 s in the hand) and
    /// HeldBabyPenguinSfxManager (receives the view model clips' OnSneeze/OnBlink events).
    /// Original code: BzHeldCreature pauses Creature and Locomotion while the creature is the player's held item
    /// (Inventory.GetHeld); BzRandomAnimations re-creates PlayRandomAnimations;
    /// BzHeldSounds receives OnSneeze/OnBlink and plays sneezeAbovewaterSfx/sneezeUnderwaterSfx/blinkSfx through the
    /// creature's BzCreatureSounds.
    /// </summary>
    internal sealed class BzHeldCreature : MonoBehaviour
    {
        private Creature _creature;
        private Locomotion _loc;
        private Pickupable _pickupable;
        private bool _drawn;

        internal static void Setup(Creature creature, JObject d)
        {
            var root = creature.transform;
            var tool = BzCreatures.Component(d, "CreatureTool");
            var pick = creature.GetComponent<Pickupable>();
            if (tool != null && pick != null && creature.GetComponent<BzHeldCreature>() == null)
            {
                var h = creature.gameObject.AddComponent<BzHeldCreature>();
                h._creature = creature;
                h._pickupable = pick;
                h._loc = BzCreatures.Resolve(root, tool["fields"]?["locomotion"]) as Locomotion ?? creature.GetComponent<Locomotion>();
            }
            foreach (var c in BzCreatures.Arr(d["components"]))
            {
                if ((string)c["class"] != "PlayRandomAnimations") continue;
                var f = c["fields"] as JObject;
                var anim = BzCreatures.Resolve(root, f?["animator"]) as Animator;
                if (anim == null) continue;
                var r = anim.gameObject.AddComponent<BzRandomAnimations>();
                r.Configure(anim, f, BzCreatures.B(c, "enabled", true));
            }
            if (d["sounds"]?["sneezeAbovewaterSfx"] != null || d["sounds"]?["blinkSfx"] != null)
            {
                // the view model (FPModel.viewModel) is where BZ's HeldBabyPenguinSfxManager sat
                var fp = creature.GetComponent<FPModel>();
                var vm = fp != null ? fp.viewModel : null;
                if (vm != null && vm.GetComponent<BzHeldSounds>() == null) vm.AddComponent<BzHeldSounds>().Creature = creature;
            }
        }

        private void Update()
        {
            try
            {
                var inv = Inventory.main;
                bool drawn = _pickupable != null && _pickupable.attached && inv != null && inv.GetHeld() == _pickupable
                             && _creature != null && _creature.liveMixin != null && _creature.liveMixin.IsAlive();
                if (drawn == _drawn) return;
                _drawn = drawn;
                if (_creature != null) _creature.enabled = !drawn;
                if (_loc != null) _loc.enabled = !drawn;
                if (BzCreatures.Debug.Value) Plugin.Log.LogInfo($"BzCreatures: {name} {(drawn ? "held in hand" : "released")}");
            }
            catch (System.Exception e) { BzCreatures.Errors++; enabled = false; Plugin.Log.LogWarning("BzCreatures: held creature: " + e.Message); }
        }
    }

    /// <summary>BZ PlayRandomAnimations: a random trigger every minInterval..maxInterval seconds (first after startDelay).</summary>
    internal sealed class BzRandomAnimations : MonoBehaviour
    {
        private Animator _anim;
        private string[] _triggers = new string[0];
        private float _delay, _min = 10f, _max = 15f, _next;

        internal void Configure(Animator anim, JObject f, bool enabledInPrefab)
        {
            _anim = anim;
            var list = new System.Collections.Generic.List<string>();
            foreach (var t in BzCreatures.Arr(f?["animationTriggers"])) { var s = (string)t; if (!string.IsNullOrEmpty(s)) list.Add(s); }
            _triggers = list.ToArray();
            _delay = BzCreatures.F(f, "startDelay", 0f);
            _min = BzCreatures.F(f, "minInterval", _min);
            _max = Mathf.Max(_min, BzCreatures.F(f, "maxInterval", _max));
            enabled = enabledInPrefab && _triggers.Length > 0;
            Schedule(true);
        }

        private void Schedule(bool first)
        {
            float n = Random.Range(_min, _max);
            _next = Time.time + (first ? _delay + Random.value * n : n);
        }

        private void OnEnable() => Schedule(true);

        private void Update()
        {
            if (Time.time <= _next || _anim == null) return;
            Schedule(false);
            try { if (_anim.isActiveAndEnabled) _anim.SetTrigger(_triggers[Random.Range(0, _triggers.Length)]); }
            catch { enabled = false; }
        }
    }

    /// <summary>Animation event receiver of BZ HeldBabyPenguinSfxManager (view model clips).</summary>
    internal sealed class BzHeldSounds : MonoBehaviour
    {
        internal Creature Creature;
        private BzCreatureSounds _sounds;

        private BzCreatureSounds Sounds
        {
            get
            {
                if (_sounds == null && Creature != null) _sounds = Creature.GetComponentInChildren<BzCreatureSounds>(true);
                return _sounds;
            }
        }

        private void OnSneeze()
        {
            var s = Sounds;
            if (s == null) return;
            bool under = Player.main != null && Player.main.IsUnderwater();
            s.Play(under ? "sneezeUnderwaterSfx" : "sneezeAbovewaterSfx", 0.2f);
        }

        private void OnBlink()
        {
            var s = Sounds;
            if (s != null) s.Play("blinkSfx", 0.2f, "depth", transform.position.y);
        }
    }
}
