using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// BZ GoToDivePoint (decomp/bz GoToDivePoint), one per state: requiredState Walk (go into the water) or Swim (climb
    /// out). Original code, BZ logic:
    ///  * only in its state; every diveInterval x diveIntervalMultiplier(day scalar) seconds (first time at random),
    ///    search the nearest allowed dive point within searchRange every searchInterval (on land only those
    ///    CreatureSurfaceNavigation can walk to); priority = evaluatePriority x priorityMultiplier(day scalar)
    ///  * electric or hail storm: land creatures go to the water at once (full priority), swimmers stay in; blizzard
    ///    with canSwimInBlizzard off: swimmers come out at once, walkers stay on land
    ///  * performing: claim the point (exclusive access, swim leash there) and SwimTo its target every swimInterval;
    ///    the dive point's trigger starts the dive cinematic (BzDivePoint)
    /// Additions: within reach of the target the dive is started directly (backup for the trigger); with no dive point
    /// in range and [BzCreatures] ShoreFallback, a low shore (BzShore) is used as a virtual dive point and the creature
    /// jumps procedurally (BzAmphibious.StartProceduralDive).
    /// </summary>
    internal sealed class BzGoToDivePoint : BzAction
    {
        private bool _requiredSwim;
        private float _swimVelocity = 5f, _swimInterval = 5f, _diveInterval = 30f, _searchRange = 100f, _searchInterval = 10f;
        private bool _canSwimInBlizzard = true;
        private AnimationCurve _diveMultiplier;
        private BzSurfaceNavigation _nav;
        private float _nextSwim, _nextSearch, _nextDive;
        private BzDivePoint _target;
        private bool _hasShore;
        private Vector3 _shoreLand, _shoreWater;

        public bool active { get; private set; }

        internal override void Configure(Creature c, BzAmphibious amph, JObject f, JObject data)
        {
            base.Configure(c, amph, f, data);
            _requiredSwim = BzCreatures.F(f, "requiredState", 0f) >= 0.5f;   // SwimWalkCreatureController.State: Walk 0, Swim 1
            _swimVelocity = BzCreatures.F(f, "swimVelocity", _swimVelocity);
            _swimInterval = BzCreatures.F(f, "swimInterval", _swimInterval);
            _diveInterval = BzCreatures.F(f, "diveInterval", _diveInterval);
            _canSwimInBlizzard = BzCreatures.B(f, "canSwimInBlizzard", true);
            _diveMultiplier = BzCreatures.Curve(f["diveIntervalMultiplier"]);
            _searchRange = BzCreatures.F(f, "searchRange", _searchRange);
            _searchInterval = Mathf.Max(0.5f, BzCreatures.F(f, "searchInterval", _searchInterval));
            if (!_requiredSwim)
            {
                // the BZ field is a ref to the stripped CreatureSurfaceNavigation ({"stripped", "pid"}) or null
                if (f["surfaceNavigation"] is JObject nav)
                {
                    var pid = (string)nav["pid"];
                    var comp = (pid != null ? BzCreatures.Component(data, "CreatureSurfaceNavigation", pid) : null)
                               ?? BzCreatures.Component(data, "CreatureSurfaceNavigation");
                    _nav = BzSurfaceNavigation.From(c.transform, comp);
                }
            }
            _nextDive = Time.time + Random.value * DiveDelay();
        }

        private float DiveDelay() => DayNightUtils.Evaluate(_diveInterval, _diveMultiplier);

        private bool InState => Amph != null && Amph.Swimming == _requiredSwim;

        protected override float Eval(float time)
        {
            if (!InState || Amph.InCinematic) return 0f;
            var pos = transform.position;
            bool forced = false;
            if (BzCreatureWeather.IsElectricStorm(pos) || BzCreatureWeather.IsHailStorm(pos))
            {
                if (_requiredSwim) return 0f;
                _nextDive = time;
                forced = true;
                if (!HasValidTarget(active)) _nextSearch = time;
            }
            else if (!_canSwimInBlizzard && BzCreatureWeather.IsBlizzard(pos))
            {
                if (!_requiredSwim) return 0f;
                _nextDive = time;
                forced = true;
            }
            if (!active && time < _nextDive) return 0f;
            if (!active && time >= _nextSearch && BzDivePoint.CanCallGetNearest() && BzShore.CanSearch())
            {
                _nextSearch = time + _searchInterval;
                UpdateTarget();
            }
            if (!HasValidTarget(active)) return 0f;
            return forced ? evaluatePriority : Priority();
        }

        private bool HasValidTarget(bool checkAuthorization)
        {
            if (_target != null) return _target.isActiveAndEnabled && _target.IsValidTarget(Amph, checkAuthorization);
            return _hasShore && Amph.CanStartDiveCinematic();
        }

        private void UpdateTarget()
        {
            if (active) Release();
            _hasShore = false;
            _target = BzDivePoint.GetNearest(_searchRange, Amph, false, IsValidDivePoint);
            if (_target == null && BzCreatures.ShoreFallback.Value)
            {
                if (_requiredSwim) _hasShore = BzShore.FindExit(transform.position, _searchRange, Amph, out _shoreWater, out _shoreLand);
                else _hasShore = BzShore.FindEntry(transform.position, _searchRange, Amph, _nav, out _shoreLand, out _shoreWater);
            }
            if (active) Claim();
        }

        private bool IsValidDivePoint(BzDivePoint p) => _requiredSwim || _nav == null || _nav.CanGoTo(p.GetTargetPosition(false));

        private void Claim()
        {
            if (_target != null)
            {
                Amph.SetSwimLeash(_target.Position);
                _target.AcquireExclusiveAccess(Amph);
            }
            else if (_hasShore && _requiredSwim) Amph.SetSwimLeash(_shoreWater);
        }

        private void Release()
        {
            if (_target != null) _target.ReleaseExclusiveAccess(Amph);
            _target = null;
            _hasShore = false;
        }

        protected override void Begin(float time)
        {
            active = true;
            _nextSwim = 0f;
            Claim();
            if (BzCreatures.Debug.Value)
                Plugin.Log.LogInfo($"BzCreatures: {Root.name} goes to {(_target != null ? "dive point " + _target.Position : "shore " + (_requiredSwim ? _shoreWater : _shoreLand))} ({(_requiredSwim ? "out of" : "into")} the water)");
        }

        protected override void End(float time)
        {
            active = false;
            Release();
            if (InState) _nextDive = time + DiveDelay();
        }

        protected override void Run(float time, float deltaTime)
        {
            if (Amph.InCinematic) return;
            var pos = transform.position;
            if (_target != null)
            {
                if (!_target.IsValidTarget(Amph, true)) return;
                var to = _target.GetTargetPosition(_requiredSwim);
                float reach = _target.ReachDistance(_requiredSwim);
                if ((to - pos).sqrMagnitude < reach * reach && _target.TryStart(Amph, !_requiredSwim)) return;
                if (time > _nextSwim && swimBehaviour != null)
                {
                    _nextSwim = time + _swimInterval;
                    swimBehaviour.SwimTo(to, _target.GetTargetDirection(_requiredSwim), _swimVelocity);
                }
                return;
            }
            if (!_hasShore) return;
            if (_requiredSwim)
            {
                // swim to the water point by the shore, then jump onto the land point
                if ((_shoreWater - pos).sqrMagnitude < 2.2f * 2.2f)
                {
                    _hasShore = false;
                    Amph.StartProceduralDive(_shoreLand, false, "jump_to_land", null);
                    return;
                }
                if (time > _nextSwim && swimBehaviour != null)
                {
                    _nextSwim = time + Mathf.Min(_swimInterval, 2f);
                    var dir = _shoreLand - _shoreWater; dir.y = 0f;
                    swimBehaviour.SwimTo(_shoreWater, dir.normalized, _swimVelocity);
                }
            }
            else
            {
                // walk to the edge, then jump into the water
                var d = _shoreLand - pos; d.y = 0f;
                if (d.sqrMagnitude < 1.2f * 1.2f)
                {
                    _hasShore = false;
                    Amph.StartProceduralDive(_shoreWater, true, "jump_into_water", null);
                    return;
                }
                if (time > _nextSwim && swimBehaviour != null)
                {
                    _nextSwim = time + Mathf.Min(_swimInterval, 2f);
                    var dir = _shoreWater - _shoreLand; dir.y = 0f;
                    swimBehaviour.SwimTo(_shoreLand, dir.normalized, _swimVelocity);
                }
            }
        }

        private void OnDisable()
        {
            if (active && _target != null) _target.ReleaseExclusiveAccess(Amph);
            if (active) _target = null;
        }

        /// <summary>BZ SwimWalkCreatureController.stateChangedEvent handler.</summary>
        internal void OnStateChanged(bool swimming)
        {
            if (swimming != _requiredSwim) _nextDive = -1f;
            else if (_nextDive < 0f) _nextDive = Time.time + DiveDelay();
        }

        internal void OnReachedBlockedDivePoint(BzDivePoint p)
        {
            if (active && _target == p) { _target.ReleaseExclusiveAccess(Amph); _target = null; }
        }

        /// <summary>BZ GetTargetPosition (used by AvoidEdges near an active dive target).</summary>
        public Vector3 GetTargetPosition()
        {
            if (!active) return Vector3.zero;
            if (_target != null) return _target.GetTargetPosition(_requiredSwim);
            return _hasShore ? (_requiredSwim ? _shoreWater : _shoreLand) : Vector3.zero;
        }
    }

    /// <summary>
    /// Procedural stand-in for a dive point where the merged world has none (not in BZ). Original code.
    /// Exit: rings around the swimmer (every 4 m up to min(range, 40 m), 12 directions) are probed from above: the first
    /// spot with ground at ocean level -0.3..+2.5 m, slope cos >= 0.8, ground again 1.5 m further inland, and open water
    /// (no ground above ocean level -1.2 m) 2.5 m back towards the swimmer gives the land and water points.
    /// Entry: the first spot within min(range, 25 m) with no ground above ocean level -1.5 m whose nearest ground point
    /// back towards the walker is a low edge (and walkable for CreatureSurfaceNavigation when the creature has one).
    /// At most 2 searches per frame over all creatures.
    /// </summary>
    internal static class BzShore
    {
        private static int _frame, _calls;
        private static readonly RaycastHit[] Hits = new RaycastHit[8];

        internal static bool CanSearch()
        {
            if (_frame != Time.frameCount) { _frame = Time.frameCount; _calls = 0; }
            return _calls < 2;
        }

        private static int Mask => Voxeland.GetTerrainLayerMask() | 1;

        /// <summary>Highest solid hit below (x, top, z) within depth, not part of the creature; NaN when none.</summary>
        private static float Ground(Vector3 p, float top, float depth, Transform self, out Vector3 normal)
        {
            normal = Vector3.up;
            int n = Physics.RaycastNonAlloc(new Vector3(p.x, top, p.z), Vector3.down, Hits, depth, Mask, QueryTriggerInteraction.Ignore);
            float best = float.NaN;
            for (int i = 0; i < n; i++)
            {
                var h = Hits[i];
                if (h.collider == null || (self != null && h.collider.transform.IsChildOf(self))) continue;
                if (h.collider.attachedRigidbody != null && !h.collider.attachedRigidbody.isKinematic) continue;
                if (float.IsNaN(best) || h.point.y > best) { best = h.point.y; normal = h.normal; }
            }
            return best;
        }

        internal static bool FindExit(Vector3 from, float range, BzAmphibious c, out Vector3 water, out Vector3 land)
        {
            water = land = Vector3.zero;
            if (!CanSearch()) return false;
            _calls++;
            float ocean = Ocean.GetOceanLevel();
            float top = ocean + 6f;
            var self = c != null ? c.transform : null;
            float a0 = Random.value * 30f;
            float max = Mathf.Min(range, 40f);
            for (float r = 4f; r <= max; r += 4f)
            {
                for (int k = 0; k < 12; k++)
                {
                    float ang = (a0 + k * 30f) * Mathf.Deg2Rad;
                    var dir = new Vector3(Mathf.Sin(ang), 0f, Mathf.Cos(ang));
                    var p = from + dir * r;
                    float y = Ground(p, top, 12f, self, out var n);
                    if (float.IsNaN(y) || y < ocean - 0.3f || y > ocean + 2.5f || n.y < 0.8f) continue;
                    float y2 = Ground(p + dir * 1.5f, top, 12f, self, out var n2);
                    if (float.IsNaN(y2) || Mathf.Abs(y2 - y) > 1f || n2.y < 0.7f) continue;
                    var w = p - dir * 2.5f;
                    float yw = Ground(w, top, 30f, self, out _);
                    if (!float.IsNaN(yw) && yw > ocean - 1.2f) continue;
                    land = new Vector3(p.x, y + 0.05f, p.z);
                    float depth = 0.6f + (c != null ? c.BodyCenterY : 0.5f);
                    water = new Vector3(w.x, Mathf.Max(ocean - depth, float.IsNaN(yw) ? ocean - depth : yw + 0.5f), w.z);
                    return true;
                }
            }
            return false;
        }

        internal static bool FindEntry(Vector3 from, float range, BzAmphibious c, BzSurfaceNavigation nav, out Vector3 land, out Vector3 water)
        {
            water = land = Vector3.zero;
            if (!CanSearch()) return false;
            _calls++;
            float ocean = Ocean.GetOceanLevel();
            float top = Mathf.Max(from.y, ocean) + 5f;
            var self = c != null ? c.transform : null;
            float a0 = Random.value * 30f;
            float max = Mathf.Min(range, 25f);
            for (float r = 3f; r <= max; r += 3f)
            {
                for (int k = 0; k < 12; k++)
                {
                    float ang = (a0 + k * 30f) * Mathf.Deg2Rad;
                    var dir = new Vector3(Mathf.Sin(ang), 0f, Mathf.Cos(ang));
                    var p = from + dir * r;
                    float yw = Ground(p, top, 40f, self, out _);
                    if (!float.IsNaN(yw) && yw > ocean - 1.5f) continue;
                    // walk back to the edge
                    for (float b = 1f; b <= 3.01f; b += 1f)
                    {
                        var e = p - dir * b;
                        float ye = Ground(e, top, 12f, self, out var ne);
                        if (float.IsNaN(ye) || ye < ocean - 0.3f) continue;
                        if (ye > ocean + 3f || ne.y < 0.7f) break;
                        land = new Vector3(e.x, ye + 0.05f, e.z);
                        if (nav != null && !nav.CanGoTo(land)) break;
                        float depth = 1f + (c != null ? c.BodyCenterY : 0.5f);
                        water = new Vector3(p.x, Mathf.Max(ocean - depth, float.IsNaN(yw) ? ocean - depth : yw + 0.5f), p.z);
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
