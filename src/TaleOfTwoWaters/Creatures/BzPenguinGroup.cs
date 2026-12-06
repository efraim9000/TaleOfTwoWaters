using System;
using System.Collections.Generic;
using FMODUnity;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// BZ PenguinGroupDefense (decomp/bz): a registry of defenders; damage to a penguin or picking up a Pengling raises
    /// the defenders' aggression towards the dealer (player or other non-creature) within range. A defender with
    /// aggression left, target alive, above water (y >= 0), attackable and within maxDistance locks it as LastTarget,
    /// turns off feeding and walks at it at walkVelocity x aggressionVelocityMultiplier(level); bites use
    /// biteDamage x aggressionDamageMultiplier(level) (BZ PenguinMeleeAttack.GetBiteDamage; here the MeleeAttack's
    /// biteDamage is scaled while the action runs). On land SN's mouth trigger rarely meets the target, so
    /// BzAmphibious.LandBite also bites for this action. Original code.
    /// </summary>
    internal sealed class BzGroupDefense : BzAction
    {
        private static readonly HashSet<BzGroupDefense> Defenders = new HashSet<BzGroupDefense>();

        private MeleeAttack _melee;
        private LastTarget _lastTarget;
        private float _walkVelocity = 2f, _moveInterval = 0.8f, _maxDistance = 15f;
        private AnimationCurve _velocityMul, _damageMul;
        private bool _active, _canBeFed;
        private GameObject _target;
        private float _level, _expire, _nextMove, _baseDamage = -1f;

        internal override void Configure(Creature c, BzAmphibious amph, JObject f, JObject data)
        {
            base.Configure(c, amph, f, data);
            _melee = Ref(f["meleeAttack"]) as MeleeAttack ?? GetComponentInChildren<MeleeAttack>();
            _lastTarget = Ref(f["lastTarget"]) as LastTarget ?? GetComponent<LastTarget>();
            _walkVelocity = BzCreatures.F(f, "walkVelocity", _walkVelocity);
            _moveInterval = BzCreatures.F(f, "moveInterval", _moveInterval);
            _maxDistance = BzCreatures.F(f, "maxDistance", _maxDistance);
            _velocityMul = BzCreatures.Curve(f["aggressionVelocityMultiplier"]);
            _damageMul = BzCreatures.Curve(f["aggressionDamageMultiplier"]);
            Defenders.Add(this);
        }

        private void OnDestroy() => Defenders.Remove(this);

        internal static void AddAggressionToTarget(GameObject target, float aggression, float maxTime, float maxRange, bool ignoreFriendly)
        {
            var player = Player.main != null ? Player.main.gameObject : null;
            if (aggression <= 0f || target == null || (target != player && target.GetComponent<Creature>() != null)) return;
            Vector3 pos = target.transform.position;
            foreach (var d in Defenders)
            {
                if (d == null || d.creature == null) continue;
                if (ignoreFriendly && d.creature.IsFriendlyTo(target)) continue;
                if ((d.transform.position - pos).sqrMagnitude < maxRange * maxRange) d.AddAggression(target, aggression, maxTime);
            }
        }

        internal static void DecreaseAggressionToTarget(GameObject target, float decrement)
        {
            if (decrement <= 0f) return;
            foreach (var d in Defenders) if (d != null && target == d._target) d._level = Mathf.Max(d._level - decrement, 0f);
        }

        private void AddAggression(GameObject target, float aggression, float maxTime)
        {
            float time = Time.time;
            if (time >= _expire) _level = 0f;
            if (target == _target)
            {
                _level += aggression;
                _expire = Mathf.Max(_expire, time + maxTime * UnityEngine.Random.Range(0.9f, 1.1f));
            }
            else if (aggression > _level)
            {
                _target = target;
                _level = aggression;
                _expire = time + maxTime * UnityEngine.Random.Range(0.9f, 1.1f);
            }
        }

        private bool CanAttack()
        {
            if (!enabled || Time.time > _expire || _level <= 0f || _target == null) return false;
            if (_target.transform.position.y < 0f) return false;
            var lm = _target.GetComponent<LiveMixin>();
            if (lm == null || !lm.IsAlive()) return false;
            var p = Player.main;
            if (p != null && _target == p.gameObject && !p.CanBeAttacked()) return false;
            return (transform.position - _target.transform.position).sqrMagnitude <= _maxDistance * _maxDistance;
        }

        protected override float Eval(float time) => CanAttack() ? Priority() : 0f;

        protected override void Begin(float time)
        {
            _active = true;
            if (_lastTarget != null) _lastTarget.SetLockedTarget(_target);
            if (_melee != null)
            {
                _canBeFed = _melee.canBeFed;
                _melee.canBeFed = false;
                _baseDamage = _melee.biteDamage;
            }
            if (BzCreatures.Debug.Value) Plugin.Log.LogInfo($"BzCreatures: {Root.name} defends the group against {(_target != null ? _target.name : "-")} (level {_level:F2})");
        }

        protected override void End(float time)
        {
            _active = false;
            if (_lastTarget != null) { _lastTarget.UnlockTarget(); _lastTarget.SetTarget(null); }
            if (_melee != null)
            {
                _melee.canBeFed = _canBeFed;
                if (_baseDamage >= 0f) _melee.biteDamage = _baseDamage;
            }
            _baseDamage = -1f;
        }

        protected override void Run(float time, float deltaTime)
        {
            if (_melee != null && _baseDamage >= 0f)
                _melee.biteDamage = _damageMul != null ? _baseDamage * _damageMul.Evaluate(_level) : _baseDamage;
            if (time <= _nextMove || !CanAttack()) return;
            _nextMove = time + _moveInterval;
            creature.Aggression.Value = 1f;   // BZ CreatureTrait.FullOn
            Vector3 p = _target.transform.position;
            float v = _walkVelocity * (_velocityMul != null ? _velocityMul.Evaluate(_level) : 1f);
            if (swimBehaviour != null) swimBehaviour.Attack(p, (p - transform.position).normalized, v);
        }

        private void OnDisable()
        {
            if (_active && _melee != null && _baseDamage >= 0f) _melee.biteDamage = _baseDamage;
        }
    }

    /// <summary>
    /// BZ PenguinHuddleDuringBlizzard: in a blizzard (BzCreatureWeather) walkers gather round the biggest penguin within
    /// maxDistanceToTaget that is on land and not heading for the water; the others walk to penguinSize + its size from it
    /// (BZ also walks the biggest one to the middle of its IceSheet-tagged ice sheet; not possible in SN); standing still they
    /// play a random idle trigger every idleAnimationInterval; bumping into a huddling neighbour pauses walking for
    /// onTouchWalkPause. Original code.
    /// </summary>
    internal sealed class BzHuddleDuringBlizzard : BzAction
    {
        private static readonly HashSet<BzHuddleDuringBlizzard> Penguins = new HashSet<BzHuddleDuringBlizzard>();

        private OnSurfaceTracker _tracker;
        private LiveMixin _live;
        private BzGoToDivePoint _goToWater;
        private string _goToWaterPid;
        private float _velocity = 1.5f, _moveInterval = 1f, _searchInterval = 2f, _size = 2f, _maxDistance = 15f,
            _animInterval = 5f, _touchPause = 3f;
        private string[] _idle = new string[0];
        private string _stopIdle;
        private readonly List<StudioEventEmitter> _sounds = new List<StudioEventEmitter>();
        private float _nextMove, _nextSearch, _nextAnim;
        private BzHuddleDuringBlizzard _target;
        private HashSet<int> _params;

        public bool active { get; private set; }

        internal override void Configure(Creature c, BzAmphibious amph, JObject f, JObject data)
        {
            base.Configure(c, amph, f, data);
            _tracker = Ref(f["onSurfaceTracker"]) as OnSurfaceTracker ?? GetComponent<OnSurfaceTracker>();
            _live = Ref(f["liveMixin"]) as LiveMixin ?? GetComponent<LiveMixin>();
            _goToWaterPid = f["goToWater"] is JObject gw ? (string)gw["pid"] : null;
            _velocity = BzCreatures.F(f, "moveVelocity", _velocity);
            _moveInterval = BzCreatures.F(f, "moveInterval", _moveInterval);
            _searchInterval = BzCreatures.F(f, "searchInterval", _searchInterval);
            _size = BzCreatures.F(f, "penguinSize", _size);
            _maxDistance = BzCreatures.F(f, "maxDistanceToTaget", _maxDistance);
            _animInterval = BzCreatures.F(f, "idleAnimationInterval", _animInterval);
            _touchPause = BzCreatures.F(f, "onTouchWalkPause", _touchPause);
            _stopIdle = (string)f["stopIdleAnimation"];
            var anim = c.GetAnimator();
            _params = new HashSet<int>();
            if (anim != null) { try { foreach (var p in anim.parameters) _params.Add(p.nameHash); } catch { } }
            var idle = new List<string>();
            foreach (var s in BzCreatures.Arr(f["idleAnimations"]))
            {
                var n = (string)s;
                if (!string.IsNullOrEmpty(n) && (_params.Count == 0 || _params.Contains(Animator.StringToHash(n)))) idle.Add(n);
            }
            _idle = idle.ToArray();
            if (_stopIdle != null && _params.Count > 0 && !_params.Contains(Animator.StringToHash(_stopIdle))) _stopIdle = null;
            foreach (var r in BzCreatures.Arr(f["animationSounds"])) if (Ref(r) is StudioEventEmitter e) _sounds.Add(e);
        }

        /// <summary>Find the GoToDivePoint the BZ field pointed at (by pid), else the creature's walk-state one.</summary>
        internal void Link(List<BzAction> made)
        {
            foreach (var m in made)
                if (m is BzGoToDivePoint g && (_goToWaterPid == null || m.Pid == _goToWaterPid)) { _goToWater = g; return; }
        }

        public override void OnEnable()
        {
            base.OnEnable();
            if (_live == null || _live.IsAlive()) Penguins.Add(this);
        }

        private void OnDisable() => Penguins.Remove(this);
        private void OnKill() => Penguins.Remove(this);
        private void OnDestroy() => Penguins.Remove(this);

        internal float GetSize() => _size * transform.localScale.x;

        private bool IsTargetValid(BzHuddleDuringBlizzard t)
        {
            if (t == null) return false;
            if ((t.Amph != null && t.Amph.Swimming) || (t._goToWater != null && t._goToWater.active)) return false;
            return (t.transform.position - transform.position).sqrMagnitude <= _maxDistance * _maxDistance;
        }

        protected override float Eval(float time)
        {
            if (!BzCreatureWeather.IsBlizzard(transform.position)) return 0f;
            if (time > _nextSearch)
            {
                BzHuddleDuringBlizzard best = null;
                float size = 0f;
                foreach (var p in Penguins)
                {
                    if (p == null) continue;
                    float s = p.GetSize();
                    if (s > size && IsTargetValid(p)) { size = s; best = p; }
                }
                _target = best;
                _nextSearch = time + _searchInterval;
            }
            return _target != null ? Priority() : 0f;
        }

        protected override void Begin(float time)
        {
            active = true;
            var a = creature.GetAnimator();
            if (a != null && _stopIdle != null) a.ResetTrigger(_stopIdle);
            _nextAnim = time + _animInterval * UnityEngine.Random.Range(0.9f, 1.1f);
        }

        protected override void End(float time)
        {
            active = false;
            foreach (var e in _sounds) { try { if (e != null && e.IsPlaying()) e.Stop(); } catch { } }
        }

        protected override void Run(float time, float deltaTime)
        {
            if (time <= _nextMove || swimBehaviour == null) return;
            _nextMove = time + _moveInterval;
            bool moving = false;
            if (_target != null && IsTargetValid(_target))
            {
                if (_target == this)
                {
                    // BZ walks the biggest penguin to the middle of its ice sheet (OnSurfaceTracker.surfaceCollider tagged
                    // "IceSheet"); SN's OnSurfaceTracker has no surfaceCollider and SN has no IceSheet tag: it stays put
                }
                else
                {
                    var tp = _target.transform.position;
                    var v = tp - transform.position;
                    float n = GetSize() + _target.GetSize();
                    if (v.sqrMagnitude > n * n) { swimBehaviour.SwimTo(tp - v.normalized * n, _velocity); moving = true; }
                }
            }
            if (!moving)
            {
                swimBehaviour.Idle();
                if (time > _nextAnim && _idle.Length > 0)
                {
                    var a = creature.GetAnimator();
                    if (a != null) a.SetTrigger(_idle[UnityEngine.Random.Range(0, _idle.Length)]);
                    _nextAnim = time + _animInterval * UnityEngine.Random.Range(0.9f, 1.1f);
                }
            }
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (!active) return;
            try
            {
                var rb = collision.collider != null ? collision.collider.attachedRigidbody : null;
                var other = rb != null ? rb.GetComponent<BzHuddleDuringBlizzard>() : null;
                if (other != null && other.active && other._target == _target)
                {
                    float time = Time.time;
                    if (swimBehaviour != null) swimBehaviour.Idle();
                    _nextMove = time + _touchPause;
                    if (time > _nextAnim) _nextAnim = time + UnityEngine.Random.Range(0f, 2f);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// The IOnTakeDamage / pickup / drop side of BZ Penguin and PenguinBaby (decomp/bz Penguin.OnTakeDamage,
    /// PenguinBaby.OnTakeDamage/OnPickedUp/OnDrop): damage raises group aggression against the dealer (hitAggression,
    /// hitAggressionDuration, hitAggressionRange); picking the creature up raises it against whoever holds it
    /// (pickupAggression..., friendly holders ignored); dropping it lowers it against the player
    /// (dropAggressionDecrement); a dead creature dropped on land gets its land dead collider (water collider in water).
    /// Present when the BZ creature subclass had hitAggression or pickupAggression. Original code.
    /// SN LiveMixin collects IOnTakeDamage receivers in its Start (private damageReceivers); a receiver added after
    /// that is appended to the array.
    /// </summary>
    internal sealed class BzGroupAlarm : MonoBehaviour, IOnTakeDamage
    {
        private Creature _creature;
        private Pickupable _pickupable;
        private float _hit, _hitTime = 8f, _hitRange = 15f, _pick, _pickTime = 8f, _pickRange = 15f, _drop;
        private Collider _waterCol, _landAlive, _landDead;

        internal static bool Wanted(JObject d)
        {
            var c = d["creature"];
            return c != null && (c["hitAggression"] != null || c["pickupAggression"] != null);
        }

        internal void Init(Creature creature, JObject d)
        {
            _creature = creature;
            var c = d["creature"] as JObject;
            var root = creature.transform;
            _hit = BzCreatures.F(c, "hitAggression", 0f);
            _hitTime = BzCreatures.F(c, "hitAggressionDuration", _hitTime);
            _hitRange = BzCreatures.F(c, "hitAggressionRange", _hitRange);
            _pick = BzCreatures.F(c, "pickupAggression", 0f);
            _pickTime = BzCreatures.F(c, "pickupAggressionDuration", _pickTime);
            _pickRange = BzCreatures.F(c, "pickupAggressionRange", _pickRange);
            _drop = BzCreatures.F(c, "dropAggressionDecrement", 0f);
            _waterCol = BzCreatures.Resolve(root, c?["waterCollider"]) as Collider;
            _landAlive = BzCreatures.Resolve(root, c?["landAliveCollider"]) as Collider;
            _landDead = BzCreatures.Resolve(root, c?["landDeadCollider"]) as Collider;
            _pickupable = (BzCreatures.Resolve(root, c?["pickupable"]) as Pickupable) ?? GetComponent<Pickupable>();
            if (_pickupable != null && _pick > 0f) _pickupable.pickedUpEvent.AddHandler(this, OnPickedUp);
            Register();
        }

        private void Start() => Register();

        private static AccessTools.FieldRef<LiveMixin, IOnTakeDamage[]> _receivers;
        private static bool _receiversBroken;

        private void Register()
        {
            try
            {
                var lm = _creature != null ? _creature.liveMixin : GetComponent<LiveMixin>();
                if (lm == null || _receiversBroken) return;
                if (_receivers == null) _receivers = AccessTools.FieldRefAccess<LiveMixin, IOnTakeDamage[]>("damageReceivers");
                var arr = _receivers(lm) ?? new IOnTakeDamage[0];
                if (Array.IndexOf(arr, this) >= 0) return;
                var n = new IOnTakeDamage[arr.Length + 1];
                arr.CopyTo(n, 0);
                n[arr.Length] = this;
                _receivers(lm) = n;
            }
            catch (Exception e)
            {
                _receiversBroken = true;
                Plugin.Log.LogWarning("BzCreatures: LiveMixin.damageReceivers not accessible, penguin group alarm on damage off: " + e.Message);
            }
        }

        public void OnTakeDamage(DamageInfo info)
        {
            try
            {
                if (_hit > 0f && info != null && info.dealer != null)
                    BzGroupDefense.AddAggressionToTarget(info.dealer, _hit, _hitTime, _hitRange, false);
            }
            catch (Exception e) { BzCreatures.Errors++; Plugin.Log.LogWarning("BzCreatures: group alarm: " + e.Message); }
        }

        private void OnPickedUp(Pickupable p)
        {
            if (isActiveAndEnabled) Invoke(nameof(OnPickedUpDelayed), 0f);
            else OnPickedUpDelayed();
        }

        private void OnPickedUpDelayed()
        {
            try
            {
                if (_pickupable == null || !_pickupable.attached) return;
                Transform t = transform;
                bool found = false;
                while (!found && t != null)
                {
                    t = t.parent;
                    found = t != null && (t.GetComponent<PrefabIdentifier>() != null || t.GetComponent<Player>() != null);
                }
                // picked straight into the inventory: the item sits under the inventory container, not the player
                GameObject holder = found ? t.gameObject : (Player.main != null ? Player.main.gameObject : null);
                if (holder != null) BzGroupDefense.AddAggressionToTarget(holder, _pick, _pickTime, _pickRange, true);
            }
            catch (Exception e) { BzCreatures.Errors++; Plugin.Log.LogWarning("BzCreatures: pickup alarm: " + e.Message); }
        }

        /// <summary>Pickupable.Drop sends OnDrop to the creature.</summary>
        private void OnDrop()
        {
            try
            {
                if (_drop > 0f && Player.main != null) BzGroupDefense.DecreaseAggressionToTarget(Player.main.gameObject, _drop);
                if (_creature != null && _creature.liveMixin != null && !_creature.liveMixin.IsAlive() && _landDead != null)
                {
                    bool water = transform.position.y < 0f;
                    if (_waterCol != null) _waterCol.enabled = water;
                    _landDead.enabled = !water;
                    _landDead.isTrigger = false;
                    if (_landAlive != null) _landAlive.enabled = false;
                }
            }
            catch (Exception e) { BzCreatures.Errors++; Plugin.Log.LogWarning("BzCreatures: drop: " + e.Message); }
        }
    }
}
