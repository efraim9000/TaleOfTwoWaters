using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Land/water life of a converted BZ creature (see BzCreatures). Original code; behaviour modelled on what BZ's
    /// SwimWalkCreatureController, LandCreatureGravity and the SnowStalker/Penguin Update do, with the values that
    /// tools/extract_bz_creatures.py read from the BZ prefab:
    ///  * state: Walk while the body centre is above the ocean level (+ enterWaterOffset); back to Walk from Swim when
    ///    above it (+ exitWaterOffset) and, if canBreach, touching a surface. Each state enables its behaviour list and
    ///    collider list and disables the other's, rescans the creature's actions, sets animator bool "in_water",
    ///    enables AnimateByVelocity only in water, and freezes horizontal rotation on land.
    ///  * land physics: WorldForces gravity is off on land; this adds gravity (aboveWater/underWaterGravity) while not
    ///    on a surface and a downforce along the surface normal while on one. Stasis: the rigidbody is kept kinematic
    ///    while the terrain under it is not streamed in (LargeWorldStreamer.IsRangeActiveAndBuilt), so it cannot fall
    ///    through the world.
    ///  * Locomotion: SN applies the steering force only below y = 0 or with canMoveAboveWater; BZ also when
    ///    canWalkOnSurface and on a surface. canMoveAboveWater is set to that condition on land.
    ///  * animator on land: float "speed" (planar local velocity, × animationSpeedMultiplier or / animationMaxSpeed),
    ///    bool "on_surface", float "tilt" (yaw rate / animationMaxTilt); bool "dead" on kill. Parameters the
    ///    controller lacks are skipped.
    ///  * leash: on land the land leash, in water a swim leash at least minSwimDepth deep.
    ///  * extras when the BZ subclass had them: walk/swim aggression range on its AggressiveWhenSeeTarget, walk/run/swim
    ///    rotation speeds, AttackLastTarget velocity on land (walkSpeed), alive/dead colliders on kill.
    ///  * NavMeshAgents are switched off (SN has no BZ navmesh; BZ drove them through the stripped NavMeshFollowing).
    ///  * dives (BZ SwimWalkCreatureController.OnDiveIn/OutAnimationStart/End, CreatureDivePoint cinematics): while a
    ///    dive runs the creature is kinematic, its creature updates are paused (and for 2 s after, as BZ Penguin.Update's
    ///    AllowCreatureUpdates), the animator bool of the dive animation is set, and at the end the state switches and the
    ///    creature walks/swims 5 m on. StartProceduralDive (not in BZ) jumps along an arc when no cinematic can play.
    ///  * swim leash (BZ SetSwimLeashPostition): nearest dive point within 100 m at start, else the leash, at least
    ///    minSwimDepth deep; set by GoToDivePoint when it claims a point and by a dive into the water. On land the leash
    ///    keeps the creature's own height (BZ Penguin.GetLeashPosition).
    ///  * re-created actions (BzCreatureActions) are placed in the walk/swim lists like BZ's.
    /// Missing pieces (stripped refs) are skipped; nothing here throws out of Unity messages.
    /// </summary>
    internal sealed class BzAmphibious : MonoBehaviour
    {
        internal static int Live;
        private const float RunSpeed = 2.9f;

        private Creature _creature;
        private Rigidbody _rb;
        private Locomotion _loc;
        private OnSurfaceTracker _tracker;
        private WorldForces _wf;
        private Animator _anim;
        private Behaviour _animateByVelocity;
        private Pickupable _pickupable;
        private WaterParkItem _waterPark;
        private AggressiveWhenSeeTarget _aggression;
        private AttackLastTarget _attack;
        private Collider _aliveCollider, _deadCollider;
        private readonly List<Behaviour> _walk = new List<Behaviour>();
        private readonly List<Behaviour> _swim = new List<Behaviour>();
        private readonly List<Collider> _walkCols = new List<Collider>();
        private readonly List<Collider> _swimCols = new List<Collider>();
        private readonly HashSet<int> _params = new HashSet<int>();
        private BzCreatureSounds _sounds;

        private bool _hasSwimWalk, _origMoveAboveWater, _swimming, _started, _dead, _frozenByUs, _running;
        private float _enterOffset, _exitOffset, _minSwimDepth = 10f, _bodyCenterY;
        private bool _canBreach = true;
        private float _gAbove = 9.81f, _gBelow = 2.7f, _downforce = 10f;
        private bool _downforceUnderwater, _stasisUnderwater = true;
        private float _speedMul = 1f, _speedMax = -1f, _maxTilt = 30f;
        private float _swimRange = -1f, _walkRange = -1f, _swimRot = -1f, _walkRot = -1f, _runRot = -1f;
        private float _attackWalkSpeed = -1f, _attackSwimSpeed = -1f;
        private Vector3 _landLeash;
        private bool _haveLandLeash;
        private float _prevYaw, _nextStasisCheck, _lastTransition = -10f;
        private int _techType;
        private float _swimVelocity = 3f, _walkVelocity = 2f;
        private Vector3 _swimLeash;
        private bool _haveSwimLeash;
        private readonly List<BzGoToDivePoint> _goTos = new List<BzGoToDivePoint>();

        // dives
        private bool _cinematic, _updatesBlocked, _procedural;
        private float _endCinematicTime = -10f;
        private string _cinAnim;
        private BzDivePoint _cinPoint;
        private Vector3 _procFrom, _procTo;
        private Quaternion _procRot;
        private float _procStart, _procDuration, _procHeight;
        private bool _procToSwim, _diveSoundFromClip;
        private static System.Reflection.MethodInfo _allowUpdates;

        private static readonly int HSpeed = Animator.StringToHash("speed");
        private static readonly int HOnSurface = Animator.StringToHash("on_surface");
        private static readonly int HTilt = Animator.StringToHash("tilt");
        private static readonly int HInWater = Animator.StringToHash("in_water");
        private static readonly int HDead = Animator.StringToHash("dead");

        internal bool Swimming => _swimming;
        internal bool OnSurface => _tracker != null && _tracker.onSurface;
        internal Rigidbody Body => _rb;
        internal bool InCinematic => _cinematic;
        internal float BodyCenterY => _bodyCenterY * transform.localScale.x;

        /// <summary>BZ TechType value of this creature (data "techType"; else the runtime TechType), for dive points.</summary>
        internal int TechTypeValue
        {
            get
            {
                if (_techType == 0) { try { _techType = (int)CraftData.GetTechType(gameObject); } catch { } }
                return _techType;
            }
        }

        internal void Init(Creature creature, JObject d)
        {
            _creature = creature;
            var root = creature.transform;
            var sw = d["swimWalk"] as JObject;
            var lg = d["landGravity"] as JObject;
            var cx = d["creature"] as JObject;
            _hasSwimWalk = sw != null;
            _rb = (sw != null ? BzCreatures.Resolve(root, sw["useRigidbody"]) as Rigidbody : null) ?? GetComponent<Rigidbody>();
            _loc = (sw != null ? BzCreatures.Resolve(root, sw["locomotion"]) as Locomotion : null) ?? GetComponent<Locomotion>();
            _tracker = (sw != null ? BzCreatures.Resolve(root, sw["onSurfaceTracker"]) as OnSurfaceTracker : null) ?? GetComponent<OnSurfaceTracker>();
            _wf = GetComponent<WorldForces>();
            _anim = creature.GetAnimator();
            _pickupable = GetComponent<Pickupable>();
            _waterPark = GetComponent<WaterParkItem>();
            if (_loc != null) _origMoveAboveWater = _loc.canMoveAboveWater;
            if (sw != null)
            {
                _animateByVelocity = BzCreatures.Resolve(root, sw["animateByVelocity"]) as Behaviour;
                foreach (var r in BzCreatures.Arr(sw["walkBehaviours"])) Add(_walk, BzCreatures.Resolve(root, r) as Behaviour);
                foreach (var r in BzCreatures.Arr(sw["swimBehaviours"])) Add(_swim, BzCreatures.Resolve(root, r) as Behaviour);
                foreach (var r in BzCreatures.Arr(sw["walkColliders"])) { if (BzCreatures.Resolve(root, r) is Collider c) _walkCols.Add(c); }
                foreach (var r in BzCreatures.Arr(sw["swimColliders"])) { if (BzCreatures.Resolve(root, r) is Collider c) _swimCols.Add(c); }
                _enterOffset = BzCreatures.F(sw, "enterWaterOffset", 0f);
                _exitOffset = BzCreatures.F(sw, "exitWaterOffset", 0f);
                _minSwimDepth = BzCreatures.F(sw, "minSwimDepth", 10f);
                _canBreach = BzCreatures.B(sw, "canBreach", true);
                _swimVelocity = BzCreatures.F(sw, "swimVelocity", _swimVelocity);
                _walkVelocity = BzCreatures.F(sw, "walkVelocity", _walkVelocity);
            }
            _techType = (int?)d["techType"] ?? 0;
            if (lg != null)
            {
                _gAbove = BzCreatures.F(lg, "aboveWaterGravity", 9.81f);
                _gBelow = BzCreatures.F(lg, "underWaterGravity", 2.7f);
                _downforce = BzCreatures.F(lg, "downforce", 10f);
                _downforceUnderwater = BzCreatures.B(lg, "applyDownforceUnderwater", false);
                _stasisUnderwater = BzCreatures.B(lg, "canGoInStasisUnderwater", true);
                var bc = lg["bodyCenter"] as JArray;
                if (bc != null && bc.Count == 3) _bodyCenterY = (float)bc[1];
            }
            if (cx != null)
            {
                _speedMul = BzCreatures.F(cx, "animationSpeedMultiplier", 1f);
                _speedMax = BzCreatures.F(cx, "animationMaxSpeed", -1f);
                _maxTilt = BzCreatures.F(cx, "animationMaxTilt", 30f);
                _swimRange = BzCreatures.F(cx, "swimAggressionRange", -1f);
                _walkRange = BzCreatures.F(cx, "walkAggressionRange", -1f);
                _swimRot = BzCreatures.F(cx, "swimForwardRotationSpeed", -1f);
                _walkRot = BzCreatures.F(cx, "walkForwardRotationSpeed", -1f);
                _runRot = BzCreatures.F(cx, "runForwardRotationSpeed", -1f);
                _aggression = BzCreatures.Resolve(root, cx["aggressionToPlayer"]) as AggressiveWhenSeeTarget;
                _aliveCollider = BzCreatures.Resolve(root, cx["aliveCollider"]) as Collider;
                _deadCollider = BzCreatures.Resolve(root, cx["landDeadCollider"]) as Collider;
            }
            foreach (var a in BzCreatures.Arr(d["attack"]))
            {
                _attack = BzCreatures.Resolve(root, a["ref"]) as AttackLastTarget;
                if (_attack != null)
                {
                    _attackSwimSpeed = _attack.swimVelocity;
                    _attackWalkSpeed = BzCreatures.F(a["extra"], "walkSpeed", -1f);
                    break;
                }
            }
            if (_anim != null)
            {
                try { foreach (var p in _anim.parameters) _params.Add(p.nameHash); } catch { }
            }
            AddWander(d);
            if (BzCreatures.IdleAnimations.Value) AddIdleAnimations(d);
            // SN has no BZ navmesh and nothing drives these agents any more
            // (by name: the plugin does not reference UnityEngine.AIModule)
            foreach (var b in GetComponentsInChildren<Behaviour>(true)) if (IsNavAgent(b)) b.enabled = false;
            _walk.RemoveAll(IsNavAgent);
            _swim.RemoveAll(IsNavAgent);
            Live++;
        }

        private static bool IsNavAgent(Behaviour b) => b != null && b.GetType().Name == "NavMeshAgent";

        private static void Add(List<Behaviour> list, Behaviour b)
        {
            if (b != null && !list.Contains(b)) list.Add(b);
        }

        /// <summary>BZ walkers wander with MoveOnNavMesh (stripped): SN's MoveOnSurface with the same velocity and radius.</summary>
        private void AddWander(JObject d)
        {
            var walkBehaviour = GetComponent<WalkBehaviour>();
            if (walkBehaviour == null || _tracker == null) return;
            foreach (var w in BzCreatures.Arr(d["wander"]))
            {
                var mos = gameObject.AddComponent<MoveOnSurface>();
                mos.onSurfaceTracker = _tracker;
                mos.walkBehaviour = walkBehaviour;
                mos.evaluatePriority = BzCreatures.F(w, "evaluatePriority", 0.4f);
                mos.moveVelocity = BzCreatures.F(w, "moveVelocity", 1f);
                mos.moveRadius = BzCreatures.F(w, "maxMoveRadius", 7f);
                // SN adds 0..6 s to updateTargetInterval; BZ draws between min and max
                mos.updateTargetInterval = Mathf.Max(1f, BzCreatures.F(w, "minUpdateTargetInterval", 5f));
                Place(mos, (string)w["list"], BzCreatures.B(w, "enabled", true));
            }
        }

        private void AddIdleAnimations(JObject d)
        {
            if (_anim == null) return;
            foreach (var w in BzCreatures.Arr(d["playAnimations"]))
            {
                var pa = gameObject.AddComponent<BzPlayAnimation>();
                pa.Configure(w, _params);
                Place(pa, (string)w["list"], BzCreatures.B(w, "enabled", true));
            }
        }

        internal void Place(Behaviour b, string list, bool enabledInPrefab)
        {
            if (b is BzGoToDivePoint g) _goTos.Add(g);
            if (list == "walk") _walk.Add(b);
            else if (list == "swim") _swim.Add(b);
            else b.enabled = enabledInPrefab;
        }

        private void Start()
        {
            try
            {
                if (_creature == null) { enabled = false; return; }
                var p = transform.position;
                bool walk = !_hasSwimWalk || p.y > 0f || (p.y > -1f && OnSurface);
                if (InWaterPark()) walk = false;
                _sounds = GetComponentInChildren<BzCreatureSounds>(true);
                if (_hasSwimWalk)
                {
                    // BZ SwimWalkCreatureController.Start: swim leash at the nearest dive point within 100 m, else the leash
                    BzDivePoint dp = BzDivePoint.CanCallGetNearest() ? BzDivePoint.GetNearest(100f, this, true) : null;
                    SetSwimLeash(dp != null ? dp.Position : _creature.leashPosition);
                }
                SetState(!walk, true);
                _prevYaw = transform.eulerAngles.y;
                _started = true;
            }
            catch (System.Exception e) { Fail(e); }
        }

        private void OnDestroy()
        {
            if (_started) Live--;
        }

        private bool InWaterPark() => _waterPark != null && _waterPark.IsInsideWaterPark();

        private bool Inactive() => _dead || (_pickupable != null && _pickupable.attached) || _creature == null || !_creature.liveMixin.IsAlive();

        internal bool IsUnderwater(float offset)
        {
            float scale = transform.localScale.x;
            return transform.position.y + _bodyCenterY * scale < Ocean.GetOceanLevel() + offset;
        }

        private void Update()
        {
            if (!_started) return;
            try
            {
                if (Inactive()) { if (!_dead && _creature != null && !_creature.liveMixin.IsAlive()) OnKill(); return; }
                if (_cinematic)
                {
                    if (_procedural) UpdateProcedural();
                    return;
                }
                if (_updatesBlocked && Time.time - _endCinematicTime > 2f) { _updatesBlocked = false; AllowCreatureUpdates(true); }
                if (_hasSwimWalk)
                {
                    bool walk;
                    if (InWaterPark()) walk = false;
                    else if (!_swimming) walk = !IsUnderwater(_enterOffset);
                    else walk = !IsUnderwater(_exitOffset) && (!_canBreach || OnSurface);
                    if (walk == _swimming) SetState(!walk, false);
                }
                if (_loc != null)
                    _loc.canMoveAboveWater = _origMoveAboveWater || (!_swimming && _loc.canWalkOnSurface && OnSurface);
                if (!_swimming)
                {
                    // BZ Penguin.GetLeashPosition on land: the leash at the creature's own height
                    if (_hasSwimWalk) _creature.leashPosition = new Vector3(_landLeash.x, transform.position.y, _landLeash.z);
                    UpdateWalkAnimation();
                    if (Time.time >= _nextStasisCheck) { _nextStasisCheck = Time.time + 0.5f; UpdateStasis(); }
                }
                if (!_swimming && Time.time >= _nextLandBite) { _nextLandBite = Time.time + 0.25f; LandBite(); }
                if (Time.time >= _nextAiLog && BzCreatures.Debug != null && BzCreatures.Debug.Value) { _nextAiLog = Time.time + 5f; LogAi(); }
            }
            catch (System.Exception e) { Fail(e); }
        }

        private void FixedUpdate()
        {
            if (!_started || _swimming || _dead || _cinematic || _rb == null || _rb.isKinematic) return;
            try
            {
                if (_pickupable != null && _pickupable.attached) return;
                bool under = IsUnderwater(0f);
                if (OnSurface && (!under || _downforceUnderwater))
                    _rb.AddForce(-_tracker.surfaceNormal * _downforce, ForceMode.Force);
                else
                    _rb.AddForce(Vector3.down * (under ? _gBelow : _gAbove), ForceMode.Acceleration);
            }
            catch (System.Exception e) { Fail(e); }
        }

        private void UpdateWalkAnimation()
        {
            if (_anim == null || !_anim.isActiveAndEnabled) return;
            float dt = Time.deltaTime;
            Vector3 v = _rb != null && !_rb.isKinematic ? _rb.velocity : Vector3.zero;
            Vector3 local = transform.InverseTransformVector(v);
            float planar = Mathf.Sqrt(local.x * local.x + local.z * local.z);
            float speed = _speedMax > 0f ? Mathf.Clamp01(planar / _speedMax) : planar * _speedMul;
            bool onSurface = OnSurface;
            if (_params.Contains(HSpeed)) _anim.SetFloat(HSpeed, speed, 0.5f, dt);
            if (_params.Contains(HOnSurface)) _anim.SetBool(HOnSurface, onSurface);
            float yaw = transform.eulerAngles.y;
            if (_params.Contains(HTilt) && dt > 0f)
            {
                float rate = onSurface ? Mathf.Clamp(Mathf.DeltaAngle(_prevYaw, yaw) / dt / Mathf.Max(1f, _maxTilt), -1f, 1f) : 0f;
                _anim.SetFloat(HTilt, rate, Mathf.Lerp(0.7f, 0.1f, Mathf.Abs(rate)), dt);
            }
            _prevYaw = yaw;
            bool run = onSurface && planar * _speedMul > RunSpeed && _runRot > 0f;
            if (run != _running)
            {
                _running = run;
                if (_loc != null && _walkRot > 0f) _loc.forwardRotationSpeed = run ? _runRot : _walkRot;
                if (_sounds != null) _sounds.SetRunning(run);
            }
        }

        /// <summary>SN's terrain mask (Voxeland.GetTerrainLayerMask, as SN creatures use) + Default (BZ ice and props).</summary>
        private static int _groundMask;
        private static int GroundMask => _groundMask != 0 ? _groundMask : (_groundMask = Voxeland.GetTerrainLayerMask() | 1);
        private static readonly RaycastHit[] _hits = new RaycastHit[8];
        private const float StasisPlayerRange = 40f;

        /// <summary>Kinematic while the ground under the creature is not streamed in (BZ: LandCreatureGravity stasis).</summary>
        private void UpdateStasis()
        {
            if (_rb == null || _cinematic) return;
            // SN's LargeWorldStreamer.IsRangeActiveAndBuilt also waits for Medium/Far/VeryFar entity cells, which kept BZ land
            // creatures frozen for good in the merged world (61 of 62 never left stasis in the 2026-12-06 run). What matters
            // here is only that there is ground to stand on: freeze while no terrain/collider is below within 60 m.
            // The clipmap's own IsRangeActiveAndBuilt is no better: it stayed false under penguins standing on ice floes at the
            // BZ start (empty water cells never count as loaded). Rule that held in game: never frozen with ground below, and
            // never within StasisPlayerRange of the player (terrain around the player is built); otherwise frozen, so a
            // creature far away cannot fall through terrain that has not streamed in. Glacial Basin penguins over the ice
            // lake (only a trigger, GlacialBasin_IceLakeSurface, layer 21) then drop in and swim near the player, as in BZ.
            bool stasis = false;
            if (_stasisUnderwater || !IsUnderwater(0f))
            {
                var pos = transform.position;
                var pl = Player.main;
                bool nearPlayer = pl != null && (pl.transform.position - pos).sqrMagnitude < StasisPlayerRange * StasisPlayerRange;
                if (!nearPlayer)
                {
                    stasis = true;
                    int n = Physics.RaycastNonAlloc(pos + Vector3.up, Vector3.down, _hits, 60f, GroundMask, QueryTriggerInteraction.Ignore);
                    for (int i = 0; i < n; i++)
                        if (_hits[i].collider != null && !_hits[i].collider.transform.IsChildOf(transform)) { stasis = false; break; }
                }
            }
            SetStasis(stasis);
        }

        /// <summary>Debug: what an all-layer ray finds below (name/layer/trigger), and the mask in use.</summary>
        private string DescribeBelow()
        {
            try
            {
                var p = transform.position + Vector3.up;
                int n = Physics.RaycastNonAlloc(p, Vector3.down, _hits, 60f, ~0, QueryTriggerInteraction.Collide);
                var sb = new System.Text.StringBuilder($" (mask 0x{GroundMask:X}; all-layer hits {n}:");
                for (int i = 0; i < n; i++)
                {
                    var c = _hits[i].collider;
                    if (c == null) continue;
                    sb.Append($" {c.name}/L{c.gameObject.layer}{(c.isTrigger ? "/trig" : "")}{(c.transform.IsChildOf(transform) ? "/self" : "")}@{_hits[i].distance:F1}");
                }
                return sb.Append(")").ToString();
            }
            catch { return ""; }
        }

        private void SetStasis(bool on)
        {
            if (_rb == null) return;
            if (on && !_rb.isKinematic)
            {
                UWE.Utils.SetIsKinematicAndUpdateInterpolation(_rb, true, false);
                _frozenByUs = true;
                // DescribeBelow raycasts and builds a string: only when the debug log will show it
                if (BzCreatures.Debug != null && BzCreatures.Debug.Value) Log("stasis on" + DescribeBelow());
            }
            else if (!on && _frozenByUs)
            {
                UWE.Utils.SetIsKinematicAndUpdateInterpolation(_rb, false, false);
                _frozenByUs = false;
                Log("stasis off");
            }
        }

        private void SetState(bool swim, bool initial)
        {
            bool changed = initial || swim != _swimming;
            _swimming = swim;
            foreach (var b in _walk) if (b != null) b.enabled = !swim;
            foreach (var b in _swim) if (b != null) b.enabled = swim;
            foreach (var c in _walkCols) if (c != null) c.enabled = !swim;
            foreach (var c in _swimCols) if (c != null) c.enabled = swim;
            if (_hasSwimWalk) _creature.ScanCreatureActions();
            if (_loc != null)
            {
                _loc.freezeHorizontalRotation = !swim;
                _loc.canMoveAboveWater = _origMoveAboveWater;
                if (swim && _swimRot > 0f) _loc.forwardRotationSpeed = _swimRot;
                else if (!swim && _walkRot > 0f) _loc.forwardRotationSpeed = _walkRot;
            }
            if (_anim != null && _params.Contains(HInWater)) _anim.SetBool(HInWater, swim);
            if (_animateByVelocity != null) _animateByVelocity.enabled = swim;
            if (_wf != null) _wf.handleGravity = swim;
            if (swim) SetStasis(false);
            if (_aggression != null)
            {
                if (swim && _swimRange > 0f) _aggression.maxRangeScalar = _swimRange;
                else if (!swim && _walkRange > 0f) _aggression.maxRangeScalar = _walkRange;
            }
            if (_attack != null)
                _attack.swimVelocity = !swim && _attackWalkSpeed > 0f ? _attackWalkSpeed : _attackSwimSpeed;
            _running = false;
            // leash: land leash on land (BZ Creature.leashPosition, at the creature's height), the swim leash in water
            // (BZ SwimWalkCreatureController.GetSwimLeashPostition: dive point or start, at least minSwimDepth deep)
            if (_hasSwimWalk && changed)
            {
                var p = transform.position;
                if (swim)
                {
                    if (!initial) { _landLeash = _creature.leashPosition; _haveLandLeash = true; }
                    if (!_haveSwimLeash || (new Vector3(_swimLeash.x - p.x, 0f, _swimLeash.z - p.z)).sqrMagnitude > 100f * 100f) SetSwimLeash(p);
                    _creature.leashPosition = _swimLeash;
                }
                else
                {
                    if (initial) { _landLeash = _creature.leashPosition; _haveLandLeash = true; }
                    else
                    {
                        _landLeash = _haveLandLeash && (_landLeash - p).sqrMagnitude < 100f * 100f && _landLeash.y > -1f ? _landLeash : p;
                        _haveLandLeash = true;
                    }
                    _creature.leashPosition = new Vector3(_landLeash.x, p.y, _landLeash.z);
                }
            }
            foreach (var g in _goTos) if (g != null) g.OnStateChanged(swim);
            if (!initial && !_cinematic && !_diveSoundFromClip && _sounds != null && Time.time > _lastTransition + 2f)
                _sounds.OnStateChanged(swim);
            _lastTransition = Time.time;
            Log(swim ? "state Swim" : "state Walk");
        }

        // ------------------------------------------------------------------ dives

        /// <summary>BZ SetSwimLeashPostition: x/z of the position, at least minSwimDepth deep.</summary>
        internal void SetSwimLeash(Vector3 p)
        {
            _swimLeash = new Vector3(p.x, Mathf.Min(p.y, -_minSwimDepth), p.z);
            _haveSwimLeash = true;
            if (_swimming && _creature != null) _creature.leashPosition = _swimLeash;
        }

        /// <summary>BZ CanStartDiveCinematic (+ alive, not held, not in an aquarium).</summary>
        internal bool CanStartDiveCinematic() => _started && enabled && _hasSwimWalk && !_cinematic && !Inactive() && !InWaterPark()
                                                  && (_rb == null || !_rb.isKinematic || _frozenByUs);

        private void AllowCreatureUpdates(bool allowed)
        {
            try
            {
                if (_allowUpdates == null) _allowUpdates = HarmonyLib.AccessTools.Method(typeof(Creature), "AllowCreatureUpdates", new[] { typeof(bool) });
                if (_allowUpdates != null && _creature != null) _allowUpdates.Invoke(_creature, new object[] { allowed });
            }
            catch (System.Exception e) { Fail(e); }
        }

        private void SetAnimBool(string anim, bool on)
        {
            if (_anim == null || string.IsNullOrEmpty(anim)) return;
            int h = Animator.StringToHash(anim);
            if (_params.Contains(h)) _anim.SetBool(h, on);
        }

        /// <summary>BZ OnDiveIn/OutAnimationStart: kinematic, gravity off, creature updates paused, dive animation bool on.</summary>
        internal void OnDiveAnimationStart(string anim, BzDivePoint point)
        {
            _cinematic = true;
            _cinAnim = anim;
            _cinPoint = point;
            if (_frozenByUs) _frozenByUs = false;
            if (_rb != null) UWE.Utils.SetIsKinematicAndUpdateInterpolation(_rb, true, false);
            if (_creature != null) { AllowCreatureUpdates(false); _updatesBlocked = true; }
            SetAnimBool(anim, true);
            Log("dive start " + anim);
        }

        /// <summary>BZ OnDiveIn/OutAnimationEnd: physics back, state switched, a few metres on in the new element.</summary>
        internal void OnDiveAnimationEnd(string anim, bool toSwim, bool moveOn)
        {
            if (!_cinematic) return;
            _cinematic = false;
            _procedural = false;
            _endCinematicTime = Time.time;
            if (_rb != null) UWE.Utils.SetIsKinematicAndUpdateInterpolation(_rb, false, false);
            // the creature's dive clip (animator bool) carries its own sound events (OnJumpIntoWater/OnJumpToLand)
            _diveSoundFromClip = _anim != null && !string.IsNullOrEmpty(anim) && _params.Contains(Animator.StringToHash(anim));
            try { SetState(toSwim, false); } finally { _diveSoundFromClip = false; }
            SetAnimBool(anim, false);
            var wb = _creature != null ? _creature.GetComponent<WalkBehaviour>() : null;
            var fwd = transform.forward; fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            fwd.Normalize();
            if (moveOn && wb != null)
            {
                if (toSwim) wb.SwimTo(transform.position + fwd * 5f, _swimVelocity);
                else wb.WalkTo(transform.position + fwd * 5f, _walkVelocity);
            }
            if (toSwim) SetSwimLeash(transform.position);
            Log("dive end " + anim + (toSwim ? " (swim)" : " (walk)"));
        }

        /// <summary>
        /// Not in BZ: jump along an arc to <paramref name="to"/> (a dive point's other target or a BzShore point) when no
        /// dive cinematic can play. The dive animation bool is set as in the cinematic. Returns false when not possible.
        /// </summary>
        internal bool StartProceduralDive(Vector3 to, bool toSwim, string anim, BzDivePoint point)
        {
            if (!CanStartDiveCinematic()) return false;
            var flat = to - transform.position; flat.y = 0f;
            if (flat.sqrMagnitude > 15f * 15f) return false;
            OnDiveAnimationStart(anim, point);
            BeginArc(to, toSwim);
            return true;
        }

        /// <summary>A dive cinematic whose skeleton does not move continues as a procedural jump (BzDivePoint).</summary>
        internal void ContinueAsProcedural(Vector3 to, bool toSwim)
        {
            if (!_cinematic) return;
            BeginArc(to, toSwim);
        }

        private void BeginArc(Vector3 to, bool toSwim)
        {
            var from = transform.position;
            var flat = to - from; flat.y = 0f;
            _procedural = true;
            _procFrom = from;
            _procTo = to;
            _procToSwim = toSwim;
            _procStart = Time.time;
            float dist = flat.magnitude;
            _procDuration = Mathf.Clamp(0.45f + dist * 0.12f, 0.6f, 1.6f);
            _procHeight = Mathf.Max(0.6f, (to.y - from.y) + 0.6f, dist * 0.15f);
            _procRot = flat.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(flat.normalized, Vector3.up) : transform.rotation;
            BzDivePoint.ProceduralStarted();
            Log($"procedural dive to {to} ({(toSwim ? "water" : "land")}, {dist:F1} m)");
        }

        private void UpdateProcedural()
        {
            float t = _procDuration > 0f ? Mathf.Clamp01((Time.time - _procStart) / _procDuration) : 1f;
            var p = Vector3.Lerp(_procFrom, _procTo, t);
            // arc above the straight line from start to end
            p.y = Mathf.Lerp(_procFrom.y, _procTo.y, t) + _procHeight * 4f * t * (1f - t);
            transform.position = p;
            var pitch = _procToSwim ? Mathf.Lerp(-20f, 50f, t) : Mathf.Lerp(-40f, 0f, t);
            transform.rotation = Quaternion.Slerp(transform.rotation, _procRot * Quaternion.Euler(pitch, 0f, 0f), Mathf.Min(1f, Time.deltaTime * 10f));
            if (t < 1f) return;
            if (!_procToSwim) transform.rotation = _procRot;
            var point = _cinPoint;
            OnDiveAnimationEnd(_cinAnim, _procToSwim, true);
            if (point != null) point.OnProceduralEnd(this);
        }

        /// <summary>Pickupable.Drop sends OnDrop (BZ SwimWalkCreatureController.OnDrop): walk above water, swim below or in an aquarium.</summary>
        private void OnDrop()
        {
            try
            {
                if (!_started || !_hasSwimWalk || _creature == null || !_creature.liveMixin.IsAlive()) return;
                bool swim = !(transform.position.y > 0f) || InWaterPark();
                if (swim != _swimming) SetState(swim, false);
            }
            catch (System.Exception e) { Fail(e); }
        }

        private void OnDisable()
        {
            if (!_cinematic) return;
            // BZ OnDisable: stop the cinematic
            try
            {
                var point = _cinPoint;
                bool proc = _procedural;
                OnDiveAnimationEnd(_cinAnim, _procedural ? _procToSwim : _swimming, false);
                if (point != null) { if (proc) point.OnProceduralEnd(this); else point.StopCinematic(); }
            }
            catch (System.Exception e) { Fail(e); }
        }

        /// <summary>LiveMixin broadcasts OnKill to the creature's hierarchy.</summary>
        private void OnKill()
        {
            if (_dead) return;
            _dead = true;
            try
            {
                if (_cinematic)
                {
                    var point = _cinPoint;
                    bool proc = _procedural;
                    OnDiveAnimationEnd(_cinAnim, proc ? _procToSwim : _swimming, false);
                    if (point != null) { if (proc) point.OnProceduralEnd(this); else point.StopCinematic(); }
                }
                if (_anim != null && _params.Contains(HDead)) _anim.SetBool(HDead, true);
                if (!_swimming && _aliveCollider != null && _deadCollider != null)
                {
                    _aliveCollider.enabled = false;
                    _deadCollider.enabled = true;
                    _deadCollider.isTrigger = false;
                }
                if (_loc != null) _loc.canMoveAboveWater = _origMoveAboveWater;
                if (_wf != null) _wf.handleGravity = true;
                SetStasis(false);
            }
            catch (System.Exception e) { Fail(e); }
        }

        private float _nextAiLog, _nextLandBite;
        private MeleeAttack[] _melee;
        private const float LandBiteReach = 2.6f;

        /// <summary>
        /// BZ land attackers reach the player with a lunge (SnowStalkerMeleeAttack + attack animation), which SN lacks: the
        /// stalker parked about 2 m from the player with its mouth trigger never overlapping (2026-12-06 run, CanBite true,
        /// health unchanged). On land, while AttackLastTarget is the best action and the target is within reach, hand the
        /// target's collider to SN's own MeleeAttack.OnTouch, so bite interval, damage and aggression rules stay SN's.
        /// </summary>
        private void LandBite()
        {
            var best = _creature != null ? _creature.GetBestAction() : null;
            if (!(best is AttackLastTarget) && !(best is BzGroupDefense)) return;
            if (_melee == null) _melee = GetComponentsInChildren<MeleeAttack>(true);
            if (_melee.Length == 0) return;
            var lt = GetComponent<LastTarget>();
            var target = lt != null ? lt.target : null;
            if (target == null) return;
            var col = target.GetComponentInChildren<Collider>();
            if (col == null) return;
            foreach (var m in _melee)
            {
                if (m == null || !m.enabled || !m.gameObject.activeInHierarchy) continue;
                var from = m.mouth != null ? m.mouth.transform.position : transform.position;
                if ((col.ClosestPoint(from) - from).sqrMagnitude > LandBiteReach * LandBiteReach) continue;
                if (!m.CanBite(target)) continue;
                m.OnTouch(col);
                break;
            }
        }

        /// <summary>Debug: aggression, hunger, current action, player distance and whether the aggression scanner accepts the player.</summary>
        private void LogAi()
        {
            var pl = Player.main;
            if (pl == null) return;
            float d = Vector3.Distance(pl.transform.position, transform.position);
            if (d > 60f) return;
            var aw = GetComponent<AggressiveWhenSeeTarget>();
            var lt = GetComponent<LastTarget>();
            var best = _creature.GetBestAction();
            string aws = aw == null ? "none" :
                $"enabled {aw.enabled} type {aw.targetType} range {aw.maxRangeScalar:F0} hungerThr {aw.hungerThreshold:F2} perSec {aw.aggressionPerSecond:F2} sameKind {aw.ignoreSameKind}";
            Log($"ai: dist {d:F1} aggr {_creature.Aggression.Value:F2} hunger {_creature.Hunger.Value:F2} best {(best != null ? best.GetType().Name : "-")} " +
                $"canSee {_creature.GetCanSeeObject(pl.gameObject)} canBeAttacked {pl.CanBeAttacked()} lastTarget {(lt != null && lt.target != null ? lt.target.name : "-")} " +
                $"myType {CraftData.GetTechType(gameObject)} playerType {CreatureData.GetCreatureType(pl.gameObject)}; aggressive: {aws}; " +
                $"player health {(pl.liveMixin != null ? pl.liveMixin.health : -1f):F0}; melee: {DescribeMelee()}");
        }

        private string DescribeMelee()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var m in GetComponentsInChildren<MeleeAttack>(true))
            {
                var touch = m.mouth != null ? m.mouth.GetComponent<OnTouch>() : null;
                var col = m.mouth != null ? m.mouth.GetComponent<Collider>() : null;
                sb.Append($"[{m.GetType().Name} en {m.enabled} dmg {m.biteDamage:F0} thr {m.biteAggressionThreshold:F2} player {m.canBitePlayer} " +
                          $"mouth {(m.mouth != null ? m.mouth.name : "null")} onTouch {(touch != null ? touch.enabled.ToString() : "none")} " +
                          $"col {(col != null ? (col.isTrigger ? "trigger" : "solid") + (col.enabled ? "" : " off") : "none")} canBite {m.CanBite(Player.main.gameObject)}]");
            }
            return sb.Length > 0 ? sb.ToString() : "none";
        }

        private void Log(string what)
        {
            if (BzCreatures.Debug != null && BzCreatures.Debug.Value)
                Plugin.Log.LogInfo($"BzCreatures: {name} {what} at {transform.position}");
        }

        private bool _failed;
        private void Fail(System.Exception e)
        {
            BzCreatures.Errors++;
            if (_failed) return;
            _failed = true;
            Plugin.Log.LogWarning($"BzCreatures: {name}: {e}");
        }
    }
}
