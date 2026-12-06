using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Our own Snowfox behaviour for Subnautica. It follows BZ's Hoverbike model (decomp/bz/Hoverbike.cs:
    /// PhysicsMove, HoverEngines, EnterVehicle/ExitVehicle, UpdateEnergy, KillAsync) with BZ's serialized tuning
    /// read offline from hoverbike.prefab (Bz* constants). Written from scratch on SN's API:
    ///  - 4 hover points ray-cast down (Default + TerrainCollider layers); each pushes up while within the hover
    ///    distance; a constant extra push while ridden; below sea level a buoyancy force, within 3 m of it drive
    ///    force is divided by waterDampening and boost/jump are off (BZ's "overWater").
    ///  - boost (Sprint) and jump (Jump) as decaying forces with cooldowns; custom gravity as velocity change.
    ///  - steering: SN locks the camera to the vehicle in LockedPiloting (MainCameraControl, motorMode Vehicle),
    ///    so all mouse movement turns the bike, as BZ's head-control overflow does at speed; drive force is
    ///    relative to the bike's heading.
    ///  - energy from an EnergyMixin battery while throttling; health via LiveMixin; collision damage via SN's
    ///    DealDamageOnImpact; on death the rider is ejected and BZ's salvage drops (battery, 3 titanium, 2 lubricant).
    ///  - rider: Player.EnterLockedMode on a seat transform, arm IK on BZ's handle targets; exit with the Exit
    ///    button (SpawnNearby, then ExitLockedMode).
    /// </summary>
    public sealed class SnowfoxController : MonoBehaviour, IHandTarget, IOnTakeDamage
    {
        // BZ Hoverbike values (hoverbike.prefab_cd94973c40e63252a13c71bfe344cfa0.bundle, read with tools/unity_layouts.py).
        internal const float BzHoverDist = 2f, BzHoverForce = 1300f, BzForwardBoostForce = 22000f, BzVerticalBoostForce = 4000f,
            BzJumpDecay = 10000f, BzJumpCooldown = 3f, BzBoostDecay = 70000f, BzBoostCooldown = 5f, BzVerticalDampening = 0.0007f,
            BzHorizontalDampening = 0.005f, BzConstantForceDampening = 10f, BzForwardAccel = 4250f, BzSidewaysTorque = 10f,
            BzImpactCompensatorHeight = 3f, BzGravity = 10f, BzWaterDampening = 5f, BzEmptyVehicleHeight = 0.5f,
            BzHoverEngineMicroVariance = 50f, BzWaterLevelOffset = 0f, BzBuoyancy = 10000f, BzStability = 0.75f,
            BzStabilitySpeed = 40f, BzAnimationInterpolationSpeed = 6f, BzTimeBeforePowerDown = 30f, BzTopSpeed = 11f,
            BzEnginePowerConsumption = 1f / 15f, BzMass = 400f, BzDrag = 1f, BzAngularDrag = 3f, BzMaxHealth = 200f;
        private const int GroundMask = 1 | (1 << 30); // BZ HoverEngines: 1073741825 (Default + TerrainCollider)
        private const float PowerUpRadius = 6f;

        private enum Power { Idle, PowerUp, PowerDown, Active }

        private Rigidbody _rb;
        private LiveMixin _live;
        private EnergyMixin _energy;
        private Transform[] _points = new Transform[0];
        private Transform _seat, _leftIk, _rightIk;
        private Animator _animator;
        private HashSet<string> _animParams;
        private GameObject _lights, _powerDownCollider;
        private readonly HashSet<Collider> _own = new HashSet<Collider>();
        private readonly RaycastHit[] _hits = new RaycastHit[16];
        private float[] _dists = new float[0]; // per hover point, reused every physics step
        private readonly SnowfoxSounds.Loop _engine = new SnowfoxSounds.Loop();

        private Power _power = Power.Idle;
        private bool _dead, _tryExit, _overWater, _wasOnGround, _boostReset = true, _jumpReset = true;
        private bool _boostHeld, _jumpHeld, _appliedThrottle, _allHit;
        private float _boostFuel, _jumpFuel, _emptyHoverPower, _boostReadyAt, _jumpReadyAt, _lastNear, _kinematicOverrideUntil;
        private float _tilt, _speedAnim;
        private Vector3 _move;
        private Vector2 _overflow;

        // ---- read by SnowfoxTest / HUD ----
        public static readonly List<SnowfoxController> All = new List<SnowfoxController>();
        public bool Piloting { get; private set; }
        public float GroundClearance { get; private set; } = -1f;
        public float MinPointDistance { get; private set; } = -1f;
        public bool AllPointsGrounded => _allHit;
        public bool OverWater => _overWater;
        public int Boosts { get; private set; }
        public int Jumps { get; private set; }
        public float Charge => _energy != null ? _energy.charge : 0f;
        public float Capacity => _energy != null ? _energy.capacity : 0f;
        public float Health => _live != null ? _live.health : 0f;
        public Rigidbody Body => _rb;
        public bool Dead => _dead;
        /// <summary>The Hoverpad this bike is docked on (HoverpadController drives its pose, charge and health).</summary>
        public HoverpadController DockedPad { get; private set; }

        // ---- AutoTest input override (null = real input) ----
        internal Vector3? TestMove;
        internal bool TestBoost, TestJump;

        private static float HoverDist => Snowfox.HoverHeight.Value;
        private static bool JumpEnabled => Snowfox.JumpWithoutModule.Value;

        private void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            _live = GetComponent<LiveMixin>();
            _energy = GetComponent<EnergyMixin>();
            var pts = SnowfoxPrefab.FindChild(transform, "HoverPoints");
            if (pts != null)
            {
                _points = new Transform[pts.childCount];
                for (int i = 0; i < pts.childCount; i++) _points[i] = pts.GetChild(i);
            }
            _seat = SnowfoxPrefab.FindChild(transform, "SnowfoxSeat");
            _leftIk = SnowfoxPrefab.FindChild(transform, "AttachLeft");
            _rightIk = SnowfoxPrefab.FindChild(transform, "AttachRight");
            _lights = SnowfoxPrefab.FindChild(transform, "Lights")?.gameObject;
            _powerDownCollider = SnowfoxPrefab.FindChild(transform, "PowerDownCollision")?.gameObject;
            _animator = GetComponentInChildren<Animator>(true);
            if (_animator != null)
            {
                _animParams = new HashSet<string>();
                try { foreach (var p in _animator.parameters) _animParams.Add(p.name); } catch { }
            }
            foreach (var c in GetComponentsInChildren<Collider>(true)) _own.Add(c);
            CreateDockedUseTrigger();
            if (_lights != null) _lights.SetActive(false);
            _lastNear = Time.time;
            All.Add(this);
        }

        private void OnDestroy()
        {
            All.Remove(this);
            _engine.Stop();
            if (Piloting) SafeExit();
            if (DockedPad != null) { try { DockedPad.NotifyBikeGone(this); } catch { } }
        }

        // ---------------- hand target ----------------

        public void OnHandHover(GUIHand hand)
        {
            if (_dead || Piloting) return;
            var r = HandReticle.main;
            if (r == null) return;
            if (DockedPad != null && DockedPad.IsConstructing)
            {
                r.SetText(HandReticle.TextType.Hand, $"Constructing Snowfox {DockedPad.ConstructProgress:P0}", false, GameInput.Button.None);
                r.SetText(HandReticle.TextType.HandSubscript, "", false);
                return;
            }
            if (DockedPad != null)
            {
                r.SetText(HandReticle.TextType.Hand, "Ride Snowfox (undock)", false, GameInput.Button.LeftHand);
                r.SetText(HandReticle.TextType.HandSubscript, $"Docked: charging. Power {Percent(Charge, Capacity)}%, health {Percent(Health, BzMaxHealth)}%. Swap battery", false,
                    GameInput.Button.Reload);
                r.SetIcon(HandReticle.IconType.Hand);
                if (_energy != null && GameInput.GetButtonDown(GameInput.Button.Reload)) _energy.InitiateReload();
                return;
            }
            r.SetText(HandReticle.TextType.Hand, AllowedToPilot() ? "Ride Snowfox" : "Snowfox (can't ride underwater)", false,
                AllowedToPilot() ? GameInput.Button.LeftHand : GameInput.Button.None);
            r.SetText(HandReticle.TextType.HandSubscript, $"Power {Percent(Charge, Capacity)}%, health {Percent(Health, BzMaxHealth)}%. Swap battery", false,
                GameInput.Button.Reload);
            r.SetIcon(HandReticle.IconType.Hand);
            if (_energy != null && GameInput.GetButtonDown(GameInput.Button.Reload)) _energy.InitiateReload();
        }

        public void OnHandClick(GUIHand hand)
        {
            if (_dead || Piloting) return;
            if (DockedPad != null) { DockedPad.Undock(true); return; }
            if (!AllowedToPilot()) return;
            EnterVehicle();
        }

        /// <summary>BZ: only above sea level.</summary>
        public bool AllowedToPilot() => transform.position.y >= Ocean.GetOceanLevel() + BzWaterLevelOffset - 0.5f;

        // ---------------- riding ----------------

        public void EnterVehicle()
        {
            var p = Player.main;
            if (p == null || _seat == null) return;
            try
            {
                p.SetCurrentSub(null);
                p.playerController.UpdateController();
                p.armsController.SetWorldIKTarget(_leftIk, _rightIk);
                p.EnterLockedMode(_seat, true);
                p.sitting = true;
                p.playerController.ForceControllerSize();
            }
            catch (Exception e) { Plugin.Log.LogError("Snowfox: entering failed: " + e); return; }
            Piloting = true;
            _power = Power.Active;
            if (_powerDownCollider != null) _powerDownCollider.SetActive(false);
            if (_lights != null) _lights.SetActive(true);
            SetAnimBool("player_in", true);
            SetAnimBool("powered_down", false);
            SnowfoxSounds.Play(SnowfoxSound.Mount, transform.position);
            _engine.Start(SnowfoxSound.Engine, transform.position);
        }

        public void ExitVehicle()
        {
            if (!Piloting) return;
            SafeExit();
            SnowfoxSounds.Play(SnowfoxSound.Dismount, transform.position);
        }

        private void SafeExit()
        {
            Piloting = false;
            _move = Vector3.zero;
            _appliedThrottle = false;
            _power = Power.Idle;
            _lastNear = Time.time;
            _kinematicOverrideUntil = Time.time + 0.15f;
            _engine.Stop();
            if (_lights != null) _lights.SetActive(false);
            if (_powerDownCollider != null) _powerDownCollider.SetActive(true);
            SetAnimBool("player_in", false);
            var p = Player.main;
            if (p == null) return;
            try
            {
                p.armsController.SetWorldIKTarget(null, null);
                if (p.transform.parent == _seat)
                {
                    if (!p.SpawnNearby(2.5f, gameObject))
                    {
                        p.transform.parent = null;
                        p.SetPosition(transform.position + transform.right * 1.8f + Vector3.up * 0.5f);
                    }
                }
                p.ExitLockedMode(false, false);
                p.transform.localScale = Vector3.one;
            }
            catch (Exception e) { Plugin.Log.LogError("Snowfox: exiting failed: " + e); }
        }

        // ---------------- Hoverpad docking ----------------

        /// <summary>HoverpadController: the bike is held on the pad (no physics, solid colliders off as in BZ DockToHoverpad).</summary>
        internal void OnDocked(HoverpadController pad)
        {
            DockedPad = pad;
            _move = Vector3.zero;
            _appliedThrottle = false;
            _boostFuel = _jumpFuel = 0f;
            _boostReset = _jumpReset = true;
            if (_rb != null)
            {
                if (!_rb.isKinematic) { _rb.velocity = Vector3.zero; _rb.angularVelocity = Vector3.zero; }
                _rb.isKinematic = true;
                _rb.interpolation = RigidbodyInterpolation.None;
            }
            SetSolidColliders(false);
        }

        /// <summary>HoverpadController: released (BZ UndockFromHoverpad).</summary>
        internal void OnUndocked()
        {
            DockedPad = null;
            SetSolidColliders(true);
            _kinematicOverrideUntil = 0f;
            _lastNear = Time.time;
            if (_power == Power.PowerDown) _power = Power.PowerUp;
        }

        /// <summary>BZ Hoverbike.HealAndCharge. Charges the battery directly, so it also works where EnergyMixin ignores
        /// charge changes (Creative: GameModeUtils.RequiresPower() is false).</summary>
        internal void HealAndCharge(float heal, float charge, out float healed, out float charged)
        {
            healed = charged = 0f;
            if (_live != null && _live.health < _live.maxHealth) healed = _live.AddHealth(heal);
            IBattery b = null;
            try { b = _energy != null ? _energy.GetBattery() : null; } catch { }
            if (b != null && b.charge < b.capacity)
            {
                float before = b.charge;
                b.charge = Mathf.Min(b.capacity, before + charge);
                charged = b.charge - before;
            }
        }

        /// <summary>AutoTest: set the battery to a fraction of its capacity.</summary>
        internal void SetChargeFraction(float f)
        {
            IBattery b = null;
            try { b = _energy != null ? _energy.GetBattery() : null; } catch { }
            if (b != null) b.charge = Mathf.Clamp01(f) * b.capacity;
        }

        /// <summary>SN Targeting (decomp/sn/Targeting.cs Filter) only accepts trigger colliders on LayerID.Useable. Docked, the
        /// bike's solid colliders are off (BZ DockToHoverpad), so nothing on it could be clicked (user report 2026-12-06).
        /// This trigger box covers the bike's renderers and is enabled only while docked.</summary>
        private void CreateDockedUseTrigger()
        {
            try
            {
                var go = new GameObject("SnowfoxDockedUse");
                go.layer = LayerID.Useable;
                go.transform.SetParent(transform, false);
                var box = go.AddComponent<BoxCollider>();
                box.isTrigger = true;
                var rs = GetComponentsInChildren<Renderer>(true);
                bool any = false; var b = new Bounds();
                foreach (var r in rs)
                {
                    if (r == null || r is ParticleSystemRenderer) continue;
                    var lb = r.bounds; // world AABB; convert corners to bike-local space
                    var c = transform.InverseTransformPoint(lb.center);
                    var e = transform.InverseTransformVector(lb.extents);
                    var local = new Bounds(c, new Vector3(Mathf.Abs(e.x), Mathf.Abs(e.y), Mathf.Abs(e.z)) * 2f);
                    if (!any) { b = local; any = true; } else b.Encapsulate(local);
                }
                if (!any || b.size.sqrMagnitude < 0.25f || b.size.magnitude > 10f) b = new Bounds(new Vector3(0f, 0.6f, 0f), new Vector3(1.6f, 1.2f, 3.2f));
                box.center = b.center; box.size = b.size;
                _dockedUse = box;
                box.enabled = false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("Snowfox: docked use trigger not created: " + e.Message); }
        }

        private BoxCollider _dockedUse;

        private void SetSolidColliders(bool on)
        {
            foreach (var c in _own)
                if (c != null && !c.isTrigger) c.enabled = on;
            if (_dockedUse != null) _dockedUse.enabled = !on;
        }

        private bool RiderSeated()
        {
            var p = Player.main;
            return p != null && p.GetMode() == Player.Mode.LockedPiloting && p.transform.parent == _seat;
        }

        // ---------------- frame logic ----------------

        private void Update()
        {
            if (_dead) return;
            if (_live != null && !_live.IsAlive()) { OnKill(); return; }
            var player = Player.main;
            float dt = Time.deltaTime;

            if (!Piloting && player != null)
            {
                // BZ's PowerUpTrigger: wake up when the player comes close, power down 30 s after they leave.
                if ((player.transform.position - transform.position).sqrMagnitude < PowerUpRadius * PowerUpRadius)
                {
                    _lastNear = Time.time;
                    if (_power == Power.PowerDown) _power = Power.PowerUp;
                }
                else if (_power == Power.Idle && Time.time - _lastNear > BzTimeBeforePowerDown) _power = Power.PowerDown;
            }

            if (Piloting)
            {
                if (!RiderSeated() || player == null || !player.liveMixin.IsAlive()) { ExitVehicle(); return; }
                bool input = AvatarInputHandler.main != null && AvatarInputHandler.main.IsEnabled();
                if (TestMove.HasValue) _move = TestMove.Value;
                else _move = input ? GameInput.GetMoveDirection() : Vector3.zero;
                _move.y = 0f;
                if (input && !TestMove.HasValue)
                {
                    var look = GameInput.GetLookDelta();
                    _overflow += new Vector2(-look.y, look.x);
                }
                _boostHeld = TestBoost || (input && GameInput.GetButtonHeld(GameInput.Button.Sprint));
                _jumpHeld = TestJump || (input && GameInput.GetButtonHeld(GameInput.Button.Jump));
                if (input && GameInput.GetButtonDown(GameInput.Button.Exit)) _tryExit = true;
                if (_energy == null || _energy.IsDepleted()) _move = Vector3.zero;
                _appliedThrottle = _move != Vector3.zero;
                if (_appliedThrottle && _energy != null) _energy.ConsumeEnergy(dt * Snowfox.EnergyPerSecond.Value);

                var r = HandReticle.main;
                if (r != null)
                {
                    r.SetText(HandReticle.TextType.Use, _boostReset ? "Boost" : "Boost (recharging)", false, GameInput.Button.Sprint);
                    r.SetText(HandReticle.TextType.UseSubscript,
                        $"{(JumpEnabled ? "Jump " + GameInput.FormatButton(GameInput.Button.Jump) + "  " : "")}Power {Percent(Charge, Capacity)}%  Health {Percent(Health, BzMaxHealth)}%",
                        false);
                }
            }
            else
            {
                _boostHeld = _jumpHeld = false;
                _move = Vector3.zero;
            }

            // Animator parameters of BZ's controller (Hoverbike.UpdateAnimation); our own values, no player anims.
            float side = Mathf.Clamp(_move.x + (_rb != null ? _rb.angularVelocity.y / 2f : 0f), -1f, 1f);
            _tilt = Mathf.Lerp(_tilt, side, dt * BzAnimationInterpolationSpeed);
            _speedAnim = Mathf.Lerp(_speedAnim, _move.z, dt * BzAnimationInterpolationSpeed);
            SetAnimFloat("tilt", _tilt);
            SetAnimFloat("speed", _speedAnim);
            SetAnimBool("on_land", _allHit);
            _engine.Update(transform.position, _rb != null ? Mathf.Clamp01(_rb.velocity.magnitude / BzTopSpeed) : 0f);
        }

        private void FixedUpdate()
        {
            if (_dead || _rb == null) return;
            if (_tryExit)
            {
                _tryExit = false;
                if (Piloting) ExitVehicle();
            }
            if (!_boostReset && Time.time >= _boostReadyAt) _boostReset = true;
            if (!_jumpReset && Time.time >= _jumpReadyAt) _jumpReset = true;
            if (DockedPad != null || _rb.isKinematic) return;
            PhysicsMove();
            HoverEngines();
        }

        private void PhysicsMove()
        {
            if (!Piloting) return;
            float dt = Time.fixedDeltaTime;
            float horiz = _overWater ? BzHorizontalDampening / BzWaterDampening : BzHorizontalDampening;
            float turn = Snowfox.TurnSpeed.Value;
            var ov = _overflow;
            _overflow = Vector2.zero;
            _rb.AddTorque(transform.right * -ov.x * BzSidewaysTorque * BzVerticalDampening * turn, ForceMode.VelocityChange);
            _rb.AddTorque(transform.up * ov.y * BzSidewaysTorque * horiz * turn, ForceMode.VelocityChange);
            var v = new Vector3(_move.x, 0f, _move.z);
            if (v.sqrMagnitude > 0f)
            {
                v.Normalize();
                var heading = Quaternion.Euler(0f, transform.eulerAngles.y, 0f);
                float accel = _overWater ? Snowfox.ForwardAccel.Value / BzWaterDampening : Snowfox.ForwardAccel.Value;
                _rb.AddForce(heading * v * accel);
            }
        }

        private void HoverEngines()
        {
            float dt = Time.fixedDeltaTime;
            float water = Ocean.GetOceanLevel() + BzWaterLevelOffset;
            float y = transform.position.y;
            if (y < water) _rb.AddForce(Vector3.up * BzBuoyancy);
            _overWater = y < water + 3f;

            bool jump = false, boost = false;
            float jumpForce = Mathf.Max(1f, Snowfox.JumpForce.Value);
            if (Piloting && !_overWater)
            {
                jump = _jumpHeld;
                if (jump && _jumpReset && _wasOnGround && JumpEnabled)
                {
                    _jumpReset = false;
                    _wasOnGround = false;
                    _jumpFuel = jumpForce;
                    _jumpReadyAt = Time.time + BzJumpCooldown;
                    Jumps++;
                    SnowfoxSounds.Play(SnowfoxSound.Jump, transform.position);
                    SetAnimBool("hovercraft_jump", true);
                }
                boost = _boostHeld;
                if (boost && _boostReset)
                {
                    _boostReset = false;
                    _boostFuel = Snowfox.BoostForce.Value;
                    _boostReadyAt = Time.time + BzBoostCooldown;
                    Boosts++;
                    SnowfoxSounds.Play(SnowfoxSound.Boost, transform.position);
                }
            }
            if (boost)
            {
                _rb.AddForce(transform.forward * _boostFuel);
                _boostFuel = Mathf.MoveTowards(_boostFuel, 0f, dt * BzBoostDecay);
            }
            if (jump)
            {
                foreach (var p in _points) _rb.AddForceAtPosition(Vector3.up * _jumpFuel, p.position);
                _jumpFuel = Mathf.MoveTowards(_jumpFuel, 0f, dt * BzJumpDecay);
            }

            float hd = HoverDist;
            float rayLen = jump ? Mathf.Lerp(hd, hd / 2f, _jumpFuel / jumpForce) : (Piloting ? hd : hd / BzEmptyVehicleHeight);
            bool allHit = _points.Length > 0;
            float minDist = float.MaxValue;
            if (_dists.Length != _points.Length) _dists = new float[_points.Length];
            var dists = _dists;
            for (int i = 0; i < _points.Length; i++)
            {
                if (!CastDown(_points[i].position, rayLen, out dists[i], out _)) { allHit = false; break; }
                minDist = Mathf.Min(minDist, dists[i]);
            }
            _allHit = allHit;
            MinPointDistance = allHit ? minDist : -1f;
            if (allHit)
            {
                bool depleted = _energy == null || _energy.IsDepleted();
                float f = depleted ? 0f : BzHoverForce;
                if (_power == Power.PowerDown)
                {
                    _emptyHoverPower = Mathf.MoveTowards(_emptyHoverPower, 0f, dt * 1500f);
                    f = _emptyHoverPower;
                    SetAnimBool("powered_down", true);
                    if (_powerDownCollider != null) _powerDownCollider.SetActive(true);
                }
                else
                {
                    if (_power == Power.PowerUp) { SetAnimBool("powered_down", false); _power = Power.Idle; }
                    if (_power == Power.Idle)
                    {
                        _emptyHoverPower = Mathf.MoveTowards(_emptyHoverPower, BzHoverForce, dt * 2500f);
                        f = _emptyHoverPower;
                    }
                    f += Mathf.Sin(Time.time) * BzHoverEngineMicroVariance;
                }
                bool compensate = false;
                for (int i = 0; i < _points.Length; i++)
                {
                    if (dists[i] < BzImpactCompensatorHeight) compensate = true;
                    float fi = Mathf.Max(f / BzConstantForceDampening, f * Mathf.Clamp01(1f - dists[i] / rayLen));
                    _rb.AddForceAtPosition(Vector3.up * fi, _points[i].position);
                }
                if (Piloting && compensate) _rb.AddForce(Vector3.up * BzHoverForce * 4f);
                SetAnimBool("hovercraft_jump", false);
                if (!_wasOnGround) SnowfoxSounds.Play(SnowfoxSound.Land, transform.position);
                _wasOnGround = true;
            }

            // Ground clearance under the bike's center (also the stabilizer's surface normal).
            Vector3 normal = Vector3.up;
            GroundClearance = CastDown(transform.position, 50f, out var clearance, out var n) ? clearance : -1f;
            if (GroundClearance >= 0f && GroundClearance <= 15f) normal = n;
            bool depletedNow = _energy == null || _energy.IsDepleted();
            if (!depletedNow && _power != Power.PowerDown)
            {
                float dot = Vector3.Dot(transform.up, normal);
                var axis = Vector3.Cross(transform.up, normal);
                if (!jump && ((allHit && dot < BzStability) || !allHit))
                    _rb.AddTorque(axis * BzStabilitySpeed * BzStabilitySpeed);
            }
            _rb.AddForce(new Vector3(0f, -BzGravity * dt, 0f), ForceMode.VelocityChange);
        }

        private bool CastDown(Vector3 origin, float length, out float distance, out Vector3 normal)
        {
            distance = 0f;
            normal = Vector3.up;
            int n = Physics.RaycastNonAlloc(origin, Vector3.down, _hits, length, GroundMask, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                var h = _hits[i];
                if (h.collider == null || _own.Contains(h.collider)) continue;
                if (h.distance < best) { best = h.distance; normal = h.normal; }
            }
            if (best == float.MaxValue) return false;
            distance = best;
            return true;
        }

        private void LateUpdate()
        {
            if (_dead || _rb == null || DockedPad != null || Time.time < _kinematicOverrideUntil) return;
            bool built;
            try { built = LargeWorldStreamer.main == null || LargeWorldStreamer.main.IsRangeActiveAndBuilt(new Bounds(transform.position, Vector3.zero)); }
            catch { built = true; }
            bool kinematic = !built;
            if (_rb.isKinematic != kinematic)
            {
                _rb.isKinematic = kinematic;
                _rb.interpolation = kinematic ? RigidbodyInterpolation.None : RigidbodyInterpolation.Interpolate;
            }
        }

        // ---------------- damage ----------------

        public void OnTakeDamage(DamageInfo damageInfo)
        {
            if (damageInfo != null && damageInfo.damage > 0f) SnowfoxSounds.Play(SnowfoxSound.Impact, transform.position);
        }

        /// <summary>LiveMixin broadcasts OnKill on death (SN LiveMixin.Kill).</summary>
        public void OnKill()
        {
            if (_dead) return;
            _dead = true;
            if (Piloting) ExitVehicle();
            Snowfox.StartRoutine(KillAsync(transform.position));
        }

        private IEnumerator KillAsync(Vector3 at)
        {
            SnowfoxSounds.Play(SnowfoxSound.Explode, at);
            Destroy(gameObject);
            // BZ Hoverbike.KillAsync salvage.
            foreach (var (tech, count) in new[] { (TechType.Battery, 1), (TechType.Titanium, 3), (TechType.Lubricant, 2) })
            {
                var task = CraftData.GetPrefabForTechTypeAsync(tech, false);
                yield return task;
                var prefab = task.GetResult();
                if (prefab == null) continue;
                for (int i = 0; i < count; i++)
                {
                    var go = Instantiate(prefab, at + UnityEngine.Random.insideUnitSphere * 2f, UnityEngine.Random.rotation);
                    var rb = go.GetComponent<Rigidbody>();
                    if (rb != null) rb.isKinematic = false;
                }
            }
        }

        // ---------------- helpers ----------------

        private void SetAnimBool(string name, bool v)
        {
            if (_animator != null && _animParams != null && _animParams.Contains(name)) _animator.SetBool(name, v);
        }

        private void SetAnimFloat(string name, float v)
        {
            if (_animator != null && _animParams != null && _animParams.Contains(name)) _animator.SetFloat(name, v);
        }

        private static int Percent(float a, float b) => b > 0f ? Mathf.RoundToInt(100f * Mathf.Clamp01(a / b)) : 0;
    }
}
