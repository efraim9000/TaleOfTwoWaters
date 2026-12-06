using System;
using System.Collections.Generic;
using FMODUnity;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Sounds of a converted BZ creature (see BzCreatures). Sits on the GameObject of the creature's Animator, because
    /// Unity delivers a clip's animation events to the components of that GameObject; BZ put its *SfxManager there,
    /// and those were stripped. Original code.
    ///
    /// Roles are the BZ field names from tools/extract_bz_creatures.py "sounds" (e.g. walkStepSfx, footstepSfx,
    /// roarSfx, agroSfx, callSound) with their FMOD event paths. A role plays through the prefab's own emitter for
    /// that path (FMODUnity.StudioEventEmitter.Event or FMOD_CustomEmitter.asset.path, both kept by the converter),
    /// else as a one-shot at the creature. BZ-only paths resolve through BzAudio.
    ///
    /// Triggers: animation events (method names below, checked against the event names in the BZ clips), damage
    /// (health drop → flinch, land/water variant), death (OnKill), attack start (AttackLastTarget becomes the best
    /// action → roar/threaten once per agroAnimInterval, chase loop while attacking), run loop on land, entering/leaving
    /// water, and BZ's CreatureEnterAreaCall (call when the player comes within maxCallDistance but not closer than
    /// minCallDistance, at most every minCallInterval).
    /// </summary>
    internal sealed class BzCreatureSounds : MonoBehaviour
    {
        internal static int Played;

        private sealed class Role
        {
            public string Event;
            public bool Resolved;
            public StudioEventEmitter Studio;
            public FMOD_CustomEmitter Custom;
            public float Last = -10f;
        }

        private readonly Dictionary<string, Role> _roles = new Dictionary<string, Role>(StringComparer.Ordinal);
        private Creature _creature;
        private Transform _root;
        private Rigidbody _rb;
        private OnSurfaceTracker _tracker;
        private BzAmphibious _amph;
        private float _minStepSpeed, _minSwimSoundSpeed, _slowWalk = 0.75f, _fastWalk = 1.5f, _slowSwim = 2f, _fastSwim = 8f;
        private float _minWaddle = -1f;
        private float _callMin = 40f, _callMax = 70f, _callInterval = 20f, _callUpdate = 4f, _nextCallCheck, _lastCall;
        private bool _wasClose, _attacking, _dead, _running, _waddling;
        private float _agroInterval = 5f, _lastAgro = -100f, _prevHealth = -1f;

        internal void Init(Creature creature, JObject d)
        {
            _creature = creature;
            _root = creature.transform;
            _rb = creature.GetComponent<Rigidbody>();
            _tracker = creature.GetComponent<OnSurfaceTracker>();
            foreach (var p in ((JObject)d["sounds"]).Properties())
            {
                var ev = (string)p.Value["event"];
                if (!string.IsNullOrEmpty(ev)) _roles[p.Name] = new Role { Event = ev };
            }
            var t = d["soundTuning"] as JObject;
            if (t != null)
            {
                foreach (var p in t.Properties())
                {
                    var o = p.Value;
                    if (o["minStepSoundSpeed"] != null) _minStepSpeed = BzCreatures.F(o, "minStepSoundSpeed", 0f);
                    if (o["slowWalkSpeed"] != null) _slowWalk = BzCreatures.F(o, "slowWalkSpeed", _slowWalk);
                    if (o["fastWalkSpeed"] != null) _fastWalk = BzCreatures.F(o, "fastWalkSpeed", _fastWalk);
                    if (o["minWaddleSpeed"] != null) _minWaddle = BzCreatures.F(o, "minWaddleSpeed", -1f);
                    if (p.Name == "CreatureSwimSound")
                    {
                        _minSwimSoundSpeed = BzCreatures.F(o, "minSwimSoundSpeed", 0f);
                        _slowSwim = BzCreatures.F(o, "slowSwimSpeed", _slowSwim);
                        _fastSwim = BzCreatures.F(o, "fastSwimSpeed", _fastSwim);
                    }
                    if (p.Name == "CreatureEnterAreaCall")
                    {
                        _callMin = BzCreatures.F(o, "minCallDistance", _callMin);
                        _callMax = BzCreatures.F(o, "maxCallDistance", _callMax);
                        _callInterval = BzCreatures.F(o, "minCallInterval", _callInterval);
                        _callUpdate = Mathf.Max(0.5f, BzCreatures.F(o, "callUpdateInterval", _callUpdate));
                    }
                }
            }
            foreach (var a in BzCreatures.Arr(d["attack"]))
                _agroInterval = Mathf.Max(1f, BzCreatures.F(a["extra"], "agroAnimInterval", _agroInterval));
            _lastCall = Time.time - _callInterval;
            _nextCallCheck = Time.time + UnityEngine.Random.value * _callUpdate;
            var player = Player.main;
            if (player != null) _wasClose = (player.transform.position - _root.position).sqrMagnitude < _callMax * _callMax;
        }

        private void Start()
        {
            _amph = _creature != null ? _creature.GetComponent<BzAmphibious>() : null;
        }

        // ------------------------------------------------------------------ playback

        internal bool Has(string role) => _roles.ContainsKey(role);

        internal bool Play(string role, float throttle = 0.1f, string param = null, float value = 0f)
        {
            if (!_roles.TryGetValue(role, out var r)) return false;
            float now = Time.time;
            if (now < r.Last + throttle) return false;
            r.Last = now;
            try
            {
                Resolve(r);
                if (r.Studio != null)
                {
                    r.Studio.Play();
                    if (param != null) r.Studio.SetParameter(param, value);
                }
                else if (r.Custom != null)
                {
                    r.Custom.Play();
                    if (param != null) r.Custom.SetParameterValue(param, value);
                }
                else
                {
#pragma warning disable 618
                    FMODUWE.PlayOneShot(r.Event, _root.position, 1f);
#pragma warning restore 618
                }
                Played++;
                if (BzCreatures.Debug.Value) Plugin.Log.LogInfo($"BzCreatures: {_root.name} sound {role} {r.Event}");
                return true;
            }
            catch (Exception e)
            {
                BzCreatures.Errors++;
                _roles.Remove(role);   // stop retrying a role that throws
                Plugin.Log.LogWarning($"BzCreatures: sound {role} ({r.Event}) on {_root.name}: {e.Message}");
                return false;
            }
        }

        private bool PlayFirst(params string[] roles)
        {
            foreach (var r in roles) if (Has(r)) return Play(r);
            return false;
        }

        private void Loop(string role, bool on)
        {
            if (!_roles.TryGetValue(role, out var r)) return;
            try
            {
                Resolve(r);
                if (r.Custom != null)
                {
                    if (on && !r.Custom.playing) r.Custom.Play();
                    else if (!on && r.Custom.playing) r.Custom.Stop();
                }
                else if (r.Studio != null)
                {
                    if (on && !r.Studio.IsPlaying()) r.Studio.Play();
                    else if (!on && r.Studio.IsPlaying()) r.Studio.Stop();
                }
            }
            catch { _roles.Remove(role); BzCreatures.Errors++; }
        }

        private void Resolve(Role r)
        {
            if (r.Resolved) return;
            r.Resolved = true;
            foreach (var e in _root.GetComponentsInChildren<StudioEventEmitter>(true))
                if (string.Equals(e.Event, r.Event, StringComparison.OrdinalIgnoreCase)) { r.Studio = e; return; }
            foreach (var e in _root.GetComponentsInChildren<FMOD_CustomEmitter>(true))
                if (e.asset != null && string.Equals(e.asset.path, r.Event, StringComparison.OrdinalIgnoreCase)) { r.Custom = e; return; }
        }

        private float Speed => _rb != null && !_rb.isKinematic ? _rb.velocity.magnitude : 0f;
        private bool OnSurface => _tracker != null && _tracker.onSurface;
        private bool Swimming => _amph != null ? _amph.Swimming : _root.position.y < Ocean.GetOceanLevel();
        private bool Alive => !_dead && enabled && _creature != null && _creature.liveMixin != null && _creature.liveMixin.IsAlive();

        // ------------------------------------------------------------------ state-driven sounds

        private void Update()
        {
            if (_creature == null || _dead) return;
            try
            {
                var lm = _creature.liveMixin;
                if (lm != null)
                {
                    float h = lm.health;
                    if (_prevHealth >= 0f && h < _prevHealth - 0.5f && lm.IsAlive())
                    {
                        if (Swimming) PlayFirst("flinchWaterSfx", "flinchSfx"); else PlayFirst("flinchLandSfx", "flinchSfx");
                    }
                    _prevHealth = h;
                    if (!lm.IsAlive()) return;
                }
                bool attacking = _creature.GetBestAction() is AttackLastTarget;
                if (attacking != _attacking)
                {
                    _attacking = attacking;
                    if (attacking && Time.time > _lastAgro + _agroInterval)
                    {
                        _lastAgro = Time.time;
                        if (Swimming) PlayFirst("attackStartSound"); else PlayFirst("roarSfx", "threatenSfx", "attackStartSound");
                    }
                    Loop("agroSfx", attacking);
                }
                if (_minWaddle > 0f && Has("waddleLoopSound"))
                {
                    bool w = !Swimming && OnSurface && Speed > _minWaddle;
                    if (w != _waddling) { _waddling = w; Loop("waddleLoopSound", w); }
                }
                if (Has("callSound") && Time.time >= _nextCallCheck)
                {
                    _nextCallCheck = Time.time + _callUpdate;
                    var player = Player.main;
                    if (player != null)
                    {
                        float d2 = (player.transform.position - _root.position).sqrMagnitude;
                        bool close = d2 < _callMax * _callMax;
                        if (close != _wasClose)
                        {
                            _wasClose = close;
                            if (close && Time.time > _lastCall + _callInterval && d2 > _callMin * _callMin && Play("callSound", 1f))
                                _lastCall = Time.time;
                        }
                    }
                }
            }
            catch (Exception e) { BzCreatures.Errors++; enabled = false; Plugin.Log.LogWarning($"BzCreatures: sounds of {_root.name}: {e.Message}"); }
        }

        internal void SetRunning(bool run)
        {
            if (run == _running) return;
            _running = run;
            Loop("runLoop", run);
        }

        internal void OnStateChanged(bool swim)
        {
            if (!Alive) return;
            if (swim) PlayFirst("jumpIntoWaterSfx", "slipIntoWaterSfx");
            else PlayFirst("jumpToLandSfx", "climbToLandSfx");
        }

        /// <summary>LiveMixin broadcasts OnKill to the whole creature.</summary>
        private void OnKill()
        {
            if (_dead) return;
            bool swim = Swimming;
            if (swim) PlayFirst("deathWaterSfx", "deathSfx"); else PlayFirst("deathLandSfx", "deathSfx");
            Loop("agroSfx", false); Loop("runLoop", false); Loop("waddleLoopSound", false);
            _dead = true;
        }

        private void OnDisable()
        {
            Loop("agroSfx", false); Loop("runLoop", false); Loop("waddleLoopSound", false);
            _attacking = _running = _waddling = false;
        }

        // ------------------------------------------------------------------ animation events (names from the BZ clips)

        private void Step(string role, float slow, float fast)
        {
            if (!Alive || !OnSurface) return;
            float v = Speed;
            if (v < _minStepSpeed) return;
            Play(role, 0.1f, "speed", Mathf.InverseLerp(slow, fast, v));
        }

        private void OnWalkStep() => Step("walkStepSfx", _slowWalk, _fastWalk);
        private void OnRunStep() => Step(Has("runStepSfx") ? "runStepSfx" : "walkStepSfx", _slowWalk, _fastWalk);
        private void OnStep() => Step("footstepSfx", _slowWalk, _fastWalk);

        private void OnHop()
        {
            if (Alive && OnSurface) Play("hopSound");
        }

        private void OnPaddle()
        {
            if (!Alive || _root.position.y > 0f) return;
            float v = Speed;
            if (v < _minSwimSoundSpeed) return;
            Play("swimSfx", 0.1f, "swim_speed", Mathf.InverseLerp(_slowSwim, _fastSwim, v));
        }

        private void Anim(string role)
        {
            if (Alive) Play(role, 0.1f);
        }

        private void OnChillAnimation() => Anim("chillSfx");
        private void OnRoarAnimation() => Anim("roarSfx");
        private void OnDryFurAnimation() => Anim("dryFurSfx");
        private void OnThreatenAnimation() => Anim("threatenSfx");
        private void OnBearAttackStart() => Anim("bearAttackSfx");
        private void OnRollAttackRoar() => Anim("rollAttackRoarSfx");
        private void OnJumpAttackStart() => Anim("jumpAttackSfx");
        private void OnBreachAnimation() => Anim("breachSfx");
        private void OnTurnAnimation() => Anim("turnSfx");
        private void OnStandUpStartAnimation() => Anim("standUpStartSfx");
        private void OnStandUpEndAnimation() => Anim("standUpEndSfx");
        private void OnStandUpSniffAnimation() => Anim("standUpSniffSfx");
        private void OnStandUpHowlAnimation() => Anim("standUpHowlSfx");
        private void OnJumpIntoWater() => Anim("jumpIntoWaterSfx");
        private void OnClimbToLand() => Anim("climbToLandSfx");
        private void OnJumpToLand() => Anim("jumpToLandSfx");
        private void OnSqueekAnimation() => Anim("squeekSfx");
        private void OnCallAnimation() => Anim("callSfx");
        private void OnGetUpAnimation() => Anim("getUpSfx");
        private void OnSwimIdle1Animation() => Anim("swimIdle1Sfx");
        private void OnSwimIdle2Animation() => Anim("swimIdle2Sfx");
        private void OnBarrelRollAnimation() => Anim("barrelRollSfx");
        private void OnShudderAnimation() => Anim("shudderSfx");
        private void OnTripAnimation() => Anim("tripSfx");
        private void OnSlipIntoWater() => Anim("slipIntoWaterSfx");
        private void OnFlareReactionAnimation() => Anim("flareReactionSfx");
        private void OnFallAsleepAnimation() => Anim("fallAsleepSfx");
        private void OnSnoreAnimation() => Anim("snoreSfx");
    }
}
