using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Our own Hoverpad behaviour for Subnautica, following BZ's Hoverpad / HoverpadConstructor / GUI_HoverpadTerminal
    /// (decomp/bz) with the values serialized in BZ's hoverpad.prefab (read offline):
    ///  - fabricate: the terminal consumes the Snowfox recipe (CrafterLogic.ConsumeResources), spawns the bike at
    ///    BikeSpawnPoint, docks it and keeps it docked for timeToConstruct (15 s) while the pad's "fabricate"
    ///    animation runs. Needs the Snowfox blueprint (BZ: KnownTech.Contains(Hoverbike)) and [Snowfox] BuildAt.
    ///  - dock: polled every 0.1 s (BZ PollApplicableBikesForDocking). A Snowfox inside the pad area moving slower than
    ///    maxDockSpeed (7 m/s) docks: with a rider it glides to AttachPoint over dockDuration (0.5 s), then the
    ///    rider steps off at "exit"; without one it snaps.
    ///  - charge: every 1 s while docked, +healAmountPerTick (5) health and +rechargeAmountPerTick (1) energy.
    ///  - undock: click the docked bike (or the terminal): the rider mounts and drives off; the pad ignores that
    ///    bike until it has left the pad area (BZ allowUndock).
    ///  - cannot be deconstructed while a bike is docked or being built (BZ CanDeconstruct, "HoverbikeObstacle").
    /// The docked bike stays a root object (not parented to the pad, unlike BZ) so SN saves it on its own; after a
    /// load the pad finds it on the pad again and re-docks it.
    /// </summary>
    public sealed class HoverpadController : MonoBehaviour, IConstructable
    {
        internal const float BzMaxDockSpeed = 7f, BzHealPerTick = 5f, BzRechargePerTick = 1f, BzDockDuration = 0.5f,
            BzTimeToConstruct = 15f, BzPlaceMinDistance = 10f, BzPlaceMaxDistance = 20f, BzPlaceDefaultDistance = 15f;
        private const float PollInterval = 0.1f, TickInterval = 1f;

        public static readonly List<HoverpadController> All = new List<HoverpadController>();

        private Transform _attach, _spawn, _exit;
        private Animator _animator;
        private HashSet<string> _animParams;
        private Constructable _constructable;
        private SnowfoxController _ignore;
        private bool _lerping, _riderOnDock, _spawning;
        private float _lerpStart, _nextPoll, _nextTick, _constructEnd = -1f, _constructStart;
        private Vector3 _lerpFromPos;
        private Quaternion _lerpFromRot;
        private Renderer[] _hidden;

        // ---- read by HoverpadTest / status ----
        public SnowfoxController Docked { get; private set; }
        public bool IsConstructing => _constructEnd >= 0f;
        public float ConstructProgress => IsConstructing ? Mathf.Clamp01((Time.time - _constructStart) / (_constructEnd - _constructStart)) : 0f;
        public int Docks { get; private set; }
        public int Builds { get; private set; }
        public float EnergyGiven { get; private set; }
        public float HealthGiven { get; private set; }
        public bool Constructed => _constructable == null || _constructable.constructed;
        public Transform AttachPoint => _attach;
        public string LastMessage { get; private set; } = "";

        private void Awake()
        {
            _attach = SnowfoxPrefab.FindChild(transform, "AttachPoint") ?? transform;
            _spawn = SnowfoxPrefab.FindChild(transform, "BikeSpawnPoint") ?? _attach;
            _exit = SnowfoxPrefab.FindChild(transform, "exit");
            _constructable = GetComponent<Constructable>();
            _animator = GetComponentInChildren<Animator>(true);
            if (_animator != null)
            {
                _animParams = new HashSet<string>();
                try { foreach (var p in _animator.parameters) _animParams.Add(p.name); } catch { }
                _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }
            All.Add(this);
        }

        private void OnDestroy()
        {
            All.Remove(this);
            if (Docked != null) { var b = Docked; Docked = null; try { b.OnUndocked(); } catch { } }
        }

        // ---------------- IConstructable ----------------

        public void OnConstructedChanged(bool constructed) { }

        public bool IsDeconstructionObstacle() => true;

        public bool CanDeconstruct(out string reason)
        {
            if (Docked != null || IsConstructing || BikeOnPad(null))
            {
                reason = "Remove the Snowfox from the Hoverpad first";
                return false;
            }
            reason = null;
            return true;
        }

        // ---------------- frame logic ----------------

        private void Update()
        {
            if (!Constructed) return;
            float now = Time.time;
            if (Docked == null && !_spawning && (_lerping || IsConstructing)) { _lerping = false; EndConstruction(); }

            if (now >= _nextPoll)
            {
                _nextPoll = now + PollInterval;
                Poll();
            }

            if (Docked != null)
            {
                if (_lerping)
                {
                    float t = Mathf.Clamp01((now - _lerpStart) / BzDockDuration);
                    Docked.transform.SetPositionAndRotation(Vector3.Lerp(_lerpFromPos, _attach.position, t), Quaternion.Slerp(_lerpFromRot, _attach.rotation, t));
                    if (t >= 1f) FinishDock();
                }
                else Docked.transform.SetPositionAndRotation(_attach.position, _attach.rotation);

                if (IsConstructing && now >= _constructEnd) EndConstruction();
                if (!_lerping && !IsConstructing && now >= _nextTick)
                {
                    _nextTick = now + TickInterval;
                    Docked.HealAndCharge(BzHealPerTick, BzRechargePerTick, out var healed, out var charged);
                    HealthGiven += healed;
                    EnergyGiven += charged;
                }
            }
        }

        private void Poll()
        {
            if (_ignore != null && (_ignore.DockedPad != null || !InDockArea(_ignore, 1.5f))) _ignore = null;
            if (Docked != null || IsConstructing) return;
            foreach (var c in SnowfoxController.All)
            {
                if (c == null || c == _ignore || c.DockedPad != null || c.Dead) continue;
                if (!InDockArea(c, 0f)) continue;
                var rb = c.Body;
                if (rb != null && !rb.isKinematic && rb.velocity.magnitude >= BzMaxDockSpeed) continue;
                BeginDock(c);
                break;
            }
        }

        /// <summary>Inside the pad's dock box (around AttachPoint), grown by margin.</summary>
        private bool InDockArea(SnowfoxController c, float margin)
        {
            var local = _attach.InverseTransformPoint(c.transform.position);
            return Mathf.Abs(local.x) < 1.6f + margin && Mathf.Abs(local.z) < 2.0f + margin && local.y > -1.0f - margin && local.y < 2.5f + margin;
        }

        private bool BikeOnPad(SnowfoxController except)
        {
            foreach (var c in SnowfoxController.All)
                if (c != null && c != except && InDockArea(c, 0.5f)) return true;
            return false;
        }

        private void BeginDock(SnowfoxController c)
        {
            Docked = c;
            _riderOnDock = c.Piloting;
            c.OnDocked(this);
            _lerping = _riderOnDock;
            _lerpStart = Time.time;
            _lerpFromPos = c.transform.position;
            _lerpFromRot = c.transform.rotation;
            _nextTick = Time.time + TickInterval;
            if (!_riderOnDock) FinishDock();
            SnowfoxSounds.Play(SnowfoxSound.Land, transform.position);
        }

        private void FinishDock()
        {
            _lerping = false;
            var c = Docked;
            if (c == null) return;
            c.transform.SetPositionAndRotation(_attach.position, _attach.rotation);
            if (c.Piloting)
            {
                c.ExitVehicle();
                var p = Player.main;
                if (p != null && _exit != null) { try { p.SetPosition(_exit.position); } catch { } }
            }
            SetAnimBool("dockWithoutPlayer", !_riderOnDock);
            Docks++;
            LastMessage = "docked";
        }

        /// <summary>Releases the docked bike; with mount, the player rides it off (BZ EndBikeUndockSequence).</summary>
        internal bool Undock(bool mount)
        {
            var c = Docked;
            if (c == null || IsConstructing || _lerping) return false;
            Docked = null;
            _ignore = c;
            SetAnimBool("dockWithoutPlayer", false);
            c.OnUndocked();
            if (mount && c.AllowedToPilot()) c.EnterVehicle();
            LastMessage = "undocked";
            return true;
        }

        internal void NotifyBikeGone(SnowfoxController c)
        {
            if (Docked == c) { Docked = null; _lerping = false; EndConstruction(); }
            if (_ignore == c) _ignore = null;
        }

        // ---------------- fabricate ----------------

        /// <summary>Why the terminal can't build right now, or null.</summary>
        internal string CannotBuildReason(bool free)
        {
            if (!Constructed) return "Hoverpad not finished";
            if (!Snowfox.BuildAtHoverpad) return "Snowfox is built at the Mobile Vehicle Bay ([Snowfox] BuildAt)";
            if (Snowfox.TechType == TechType.None) return "Snowfox not registered (Nautilus missing)";
            if (IsConstructing) return "Constructing Snowfox";
            if (Docked != null || BikeOnPad(null)) return "Pad occupied";
            if (!free && !BlueprintKnown()) return "Snowfox blueprint unknown: scan Snowfox fragments";
            return null;
        }

        internal static bool BlueprintKnown()
        {
            try { return !GameModeUtils.RequiresBlueprints() || KnownTech.Contains(Snowfox.TechType); }
            catch { return false; }
        }

        /// <summary>BZ HoverpadConstructor.TryStartConstructBike. free = skip blueprint and ingredient checks (AutoTest).</summary>
        internal bool TryStartConstruct(bool free)
        {
            var why = CannotBuildReason(free);
            if (why != null) { LastMessage = why; return false; }
            if (!free && !CrafterLogic.ConsumeResources(Snowfox.TechType)) { LastMessage = "missing ingredients"; return false; }
            float duration = BzTimeToConstruct;
            _constructStart = Time.time;
            _constructEnd = Time.time + duration;
            Builds++;
            LastMessage = "constructing";
            SetAnimBool("fabricate", true);
            SnowfoxSounds.Play(SnowfoxSound.Mount, transform.position);
            _spawning = true;
            Snowfox.StartRoutine(SpawnBikeGuarded());
            return true;
        }

        private IEnumerator SpawnBikeGuarded()
        {
            var body = SpawnBike();
            while (true)
            {
                object cur;
                try
                {
                    if (!body.MoveNext()) break;
                    cur = body.Current;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Snowfox: Hoverpad build failed: " + e);
                    LastMessage = "build failed: " + e.Message;
                    if (this != null) { _constructEnd = -1f; SetAnimBool("fabricate", false); }
                    break;
                }
                yield return cur;
            }
            if (this != null) _spawning = false;
        }

        private IEnumerator SpawnBike()
        {
            var tech = Snowfox.TechType;
            var result = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(tech, result);
            var go = result.Get();
            if (this == null) { if (go != null) Destroy(go); yield break; }
            if (go == null)
            {
                LastMessage = "Couldn't spawn the Snowfox";
                Plugin.Log.LogError("Snowfox: Hoverpad couldn't spawn the Snowfox");
                _constructEnd = -1f;
                SetAnimBool("fabricate", false);
                yield break;
            }
            go.transform.SetPositionAndRotation(_spawn.position, _spawn.rotation);
            go.SetActive(true);
            try { LargeWorldEntity.Register(go); } catch { }
            try { CrafterLogic.NotifyCraftEnd(go, tech); } catch (Exception e) { Plugin.Log.LogWarning("Snowfox: NotifyCraftEnd: " + e.Message); }
            var c = go.GetComponent<SnowfoxController>();
            if (c == null) { LastMessage = "spawned object has no SnowfoxController"; _constructEnd = -1f; yield break; }
            Docked = c;
            _riderOnDock = false;
            c.OnDocked(this);
            c.transform.SetPositionAndRotation(_attach.position, _attach.rotation);
            // Hidden while "fabricated" (BZ shows VFXConstructing); renderer state is not saved, a reload shows it.
            _hidden = go.GetComponentsInChildren<Renderer>(true);
            foreach (var r in _hidden) if (r != null) r.enabled = false;
            _nextTick = _constructEnd;
        }

        private void EndConstruction()
        {
            if (!IsConstructing) return;
            _constructEnd = -1f;
            SetAnimBool("fabricate", false);
            if (_hidden != null) foreach (var r in _hidden) if (r != null) r.enabled = true;
            _hidden = null;
            if (Docked != null) { LastMessage = "Snowfox ready"; SnowfoxSounds.Play(SnowfoxSound.Dismount, transform.position); }
        }

        private void SetAnimBool(string name, bool v)
        {
            if (_animator != null && _animParams != null && _animParams.Contains(name)) { try { _animator.SetBool(name, v); } catch { } }
        }

        internal string Describe()
        {
            return $"constructed {Constructed}, docked {(Docked != null ? "yes" : "no")}, constructing {(IsConstructing ? $"{ConstructProgress:P0}" : "no")}, " +
                   $"docks {Docks}, builds {Builds}, energy given {EnergyGiven:F1}, health given {HealthGiven:F1}, last '{LastMessage}', " +
                   $"animator {(_animator != null ? (_animParams != null ? string.Join("/", new List<string>(_animParams).ToArray()) : "?") : "none")}";
        }
    }

    /// <summary>The pad's terminal (BZ GUI_HoverpadTerminal + HoverpadConstructor button) as a hand target.</summary>
    public sealed class HoverpadTerminal : MonoBehaviour, IHandTarget
    {
        private HoverpadController _pad;

        private HoverpadController Pad => _pad != null ? _pad : (_pad = GetComponentInParent<HoverpadController>());

        public void OnHandHover(GUIHand hand)
        {
            var pad = Pad;
            var r = HandReticle.main;
            if (pad == null || r == null || !pad.Constructed) return;
            if (pad.Docked != null)
            {
                var c = pad.Docked;
                r.SetText(HandReticle.TextType.Hand, pad.IsConstructing ? $"Constructing Snowfox {pad.ConstructProgress:P0}" : "Ride Snowfox", false,
                    pad.IsConstructing ? GameInput.Button.None : GameInput.Button.LeftHand);
                r.SetText(HandReticle.TextType.HandSubscript, $"Docked. Power {Pct(c.Charge, c.Capacity)}%, health {Pct(c.Health, SnowfoxController.BzMaxHealth)}%", false);
            }
            else
            {
                var why = pad.CannotBuildReason(false);
                r.SetText(HandReticle.TextType.Hand, why == null ? "Build Snowfox" : "Hoverpad", false, why == null ? GameInput.Button.LeftHand : GameInput.Button.None);
                r.SetText(HandReticle.TextType.HandSubscript, why ?? "Magnetite x2, Battery, Lubricant, Titanium", false);
            }
            r.SetIcon(HandReticle.IconType.Hand);
        }

        public void OnHandClick(GUIHand hand)
        {
            var pad = Pad;
            if (pad == null || !pad.Constructed) return;
            if (pad.Docked != null) pad.Undock(true);
            else pad.TryStartConstruct(false);
        }

        private static int Pct(float a, float b) => b > 0f ? Mathf.RoundToInt(100f * Mathf.Clamp01(a / b)) : 0;
    }
}
