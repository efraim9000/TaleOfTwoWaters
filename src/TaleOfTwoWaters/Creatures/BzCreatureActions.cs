using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Base of the re-created BZ creature actions. Original code. BZ's CreatureAction.Evaluate(float) and friends map to
    /// SN's Evaluate(Creature, float); the priority curve and check interval live here (SN keeps its own private).
    /// Values come from tools/extract_bz_creatures.py "actions" (field names = the BZ class's serialized fields).
    /// Every override catches its own exceptions: SN calls these from Creature.ScheduledUpdate.
    /// </summary>
    internal abstract class BzAction : CreatureAction
    {
        protected BzAmphibious Amph;
        protected Transform Root;
        private AnimationCurve _priorityCurve;
        private float _minCheck = -1f;
        private bool _failed;

        /// <summary>BZ pid of this action in the prefab (links {"stripped", "pid"} refs between actions).</summary>
        internal string Pid;

        internal virtual void Configure(Creature c, BzAmphibious amph, JObject f, JObject data)
        {
            Amph = amph;
            Root = c.transform;
            if (creature == null) creature = c;
            evaluatePriority = BzCreatures.F(f, "evaluatePriority", evaluatePriority);
            _priorityCurve = BzCreatures.Curve(f["priorityMultiplier"]);
            _minCheck = BzCreatures.F(f, "minActionCheckInterval", -1f);
        }

        protected float Priority() => DayNightUtils.Evaluate(evaluatePriority, _priorityCurve);

        public override bool NeedsToBeChecked(float time) => _minCheck > 0f && time > timeLastChecked + _minCheck;

        public sealed override float Evaluate(Creature c, float time)
        {
            if (_failed) return 0f;
            try { return Eval(time); }
            catch (Exception e) { Fail(e); return 0f; }
        }

        public sealed override void StartPerform(Creature c, float time)
        {
            if (_failed) return;
            try { Begin(time); } catch (Exception e) { Fail(e); }
        }

        public sealed override void StopPerform(Creature c, float time)
        {
            if (_failed) return;
            try { End(time); } catch (Exception e) { Fail(e); }
        }

        public sealed override void Perform(Creature c, float time, float deltaTime)
        {
            if (_failed) return;
            try { Run(time, deltaTime); } catch (Exception e) { Fail(e); }
        }

        protected abstract float Eval(float time);
        protected virtual void Begin(float time) { }
        protected virtual void End(float time) { }
        protected virtual void Run(float time, float deltaTime) { }

        protected Component Ref(JToken r) => BzCreatures.Resolve(Root, r);

        protected void Fail(Exception e)
        {
            BzCreatures.Errors++;
            if (_failed) return;
            _failed = true;
            Plugin.Log.LogWarning($"BzCreatures: {GetType().Name} on {(Root != null ? Root.name : name)} failed, action off: {e}");
        }
    }

    /// <summary>Creates the re-created actions of a creature from the extractor's "actions" list.</summary>
    internal static class BzCreatureActions
    {
        internal static int Created;

        /// <summary>BZ class -> action type. Unknown classes are skipped (listed in the data for later ports).</summary>
        private static readonly Dictionary<string, Type> Types = new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            { "GoToDivePoint", typeof(BzGoToDivePoint) },
            { "AvoidEdges", typeof(BzAvoidEdges) },
            { "AvoidObstaclesOnLand", typeof(BzAvoidObstaclesOnLand) },
            { "GoToPlayerHoldingFish", typeof(BzGoToPlayerHoldingFish) },
            { "PenguinGroupDefense", typeof(BzGroupDefense) },
            { "PenguinHuddleDuringBlizzard", typeof(BzHuddleDuringBlizzard) },
        };

        internal static void Create(Creature c, JObject data, BzAmphibious amph)
        {
            var made = new List<BzAction>();
            foreach (var a in BzCreatures.Arr(data["actions"]))
            {
                var cls = (string)a["class"];
                if (cls == null || !Types.TryGetValue(cls, out var t)) continue;
                var f = a["fields"] as JObject ?? new JObject();
                // GoToDivePoint needs the land/water state; without BzAmphibious there is no state to require
                if (t == typeof(BzGoToDivePoint) && amph == null) continue;
                var act = (BzAction)c.gameObject.AddComponent(t);
                act.Pid = (string)a["pid"];
                act.Configure(c, amph, f, data);
                string list = (string)a["list"];
                bool enabledInPrefab = BzCreatures.B(a, "enabled", true);
                if (amph != null) amph.Place(act, list, enabledInPrefab);
                else act.enabled = list != null || enabledInPrefab;   // walk/swim list without a controller: always on
                made.Add(act);
                Created++;
            }
            foreach (var m in made) if (m is BzHuddleDuringBlizzard h) h.Link(made);
        }
    }

    /// <summary>
    /// BZ AvoidEdges (decomp/bz AvoidEdges): every scanInterval while on a surface, a ray from scanOffset (creature
    /// space) along scanDirection (y along the surface normal, z along the facing or velocity) must hit something within
    /// scanDistance; if not, there is a drop ahead and the creature walks avoidanceDistance back for avoidanceDuration.
    /// BZ uses Physics.Raycast with the default mask; here triggers are ignored (SN volumes are triggers).
    /// </summary>
    internal sealed class BzAvoidEdges : BzAction
    {
        private OnSurfaceTracker _tracker;
        private WalkBehaviour _walk;
        private Rigidbody _rb;
        private Vector3 _scanOffset = new Vector3(0f, 2f, 0f), _scanDir = new Vector3(0f, -2f, 5f);
        private bool _useForward;
        private float _scanDistance = 15f, _scanInterval = 1f, _duration = 2f, _distance = 5f, _velocity = 10f, _diveClose = 5f;
        private float _startAvoid = -100f, _nextScan;
        private Vector3 _avoidPos;

        internal override void Configure(Creature c, BzAmphibious amph, JObject f, JObject data)
        {
            base.Configure(c, amph, f, data);
            _tracker = Ref(f["onSurfaceTracker"]) as OnSurfaceTracker ?? GetComponent<OnSurfaceTracker>();
            _walk = Ref(f["walkBehaviour"]) as WalkBehaviour ?? GetComponent<WalkBehaviour>();
            _rb = Ref(f["rgbody"]) as Rigidbody ?? GetComponent<Rigidbody>();
            _scanOffset = BzCreatures.V3(f["scanOffset"], _scanOffset);
            _scanDir = BzCreatures.V3(f["scanDirection"], _scanDir);
            _useForward = BzCreatures.B(f, "useTransformForward", false);
            _scanDistance = BzCreatures.F(f, "scanDistance", _scanDistance);
            _scanInterval = BzCreatures.F(f, "scanInterval", _scanInterval);
            _duration = BzCreatures.F(f, "avoidanceDuration", _duration);
            _distance = BzCreatures.F(f, "avoidanceDistance", _distance);
            _velocity = BzCreatures.F(f, "moveVelocity", _velocity);
            _diveClose = BzCreatures.F(f, "divePointCloseDistance", _diveClose);
        }

        protected override float Eval(float time)
        {
            if (time < _startAvoid + _duration) return Priority();
            if (_tracker == null || !_tracker.onSurface || time < _nextScan) return 0f;
            // BZ only skips the scan near an active dive point when its goToDivePoint field is set (it is null on the
            // BZ prefabs); here any active GoToDivePoint of the creature counts, so the procedural shore jump is not undone.
            foreach (var g in GetComponents<BzGoToDivePoint>())
                if (g.active && (g.GetTargetPosition() - transform.position).sqrMagnitude < _diveClose * _diveClose) return 0f;
            _nextScan = time + _scanInterval;
            Vector3 origin = transform.TransformPoint(_scanOffset);
            Vector3 n = _tracker.surfaceNormal;
            Vector3 fwd = _useForward || _rb == null ? transform.forward : _rb.velocity;
            fwd = Vector3.ProjectOnPlane(fwd, n).normalized;
            if (fwd.sqrMagnitude < 0.01f) return 0f;
            Vector3 dir = _scanDir.y * n + _scanDir.z * fwd;
            if (Physics.Raycast(origin, dir, _scanDistance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) return 0f;
            _avoidPos = transform.position - fwd * _distance;
            return Priority();
        }

        protected override void Begin(float time)
        {
            _startAvoid = time;
            if (_walk != null) _walk.WalkTo(_avoidPos, _velocity);
        }
    }

    /// <summary>
    /// BZ AvoidObstaclesOnLand: a ray ahead (scanDistance, from positionOffset) that hits a surface steeper than
    /// maxSurfaceAngle (not the current target, not a creature when ignoreCreatures) is an obstacle; the creature
    /// walks to a free random direction (avoidanceIterations tries, avoidanceDistance) for avoidanceDuration.
    /// </summary>
    internal sealed class BzAvoidObstaclesOnLand : BzAction
    {
        private LastTarget _lastTarget;
        private float _iterations = 10f, _distance = 5f, _duration = 2f, _scanInterval = 1f, _scanDistance = 2f, _velocity = 3f,
            _moveInterval = 1f, _minCos = 0.5f;
        private bool _ignoreCreatures;
        private Vector3 _offset;
        private Vector3 _avoidPos;
        private float _startAvoid, _nextScan, _nextMove;
        private bool _found;

        internal override void Configure(Creature c, BzAmphibious amph, JObject f, JObject data)
        {
            base.Configure(c, amph, f, data);
            _lastTarget = Ref(f["lastTarget"]) as LastTarget ?? GetComponent<LastTarget>();
            _iterations = BzCreatures.F(f, "avoidanceIterations", _iterations);
            _distance = BzCreatures.F(f, "avoidanceDistance", _distance);
            _duration = BzCreatures.F(f, "avoidanceDuration", _duration);
            _scanInterval = BzCreatures.F(f, "scanInterval", _scanInterval);
            _scanDistance = BzCreatures.F(f, "scanDistance", _scanDistance);
            _velocity = BzCreatures.F(f, "moveVelocity", _velocity);
            _moveInterval = BzCreatures.F(f, "moveInterval", _moveInterval);
            _ignoreCreatures = BzCreatures.B(f, "ignoreCreatures", false);
            _offset = BzCreatures.V3(f["positionOffset"], Vector3.zero);
            // BZ stores minSurfaceCos (OnValidate of maxSurfaceAngle); fall back to the angle
            _minCos = f["minSurfaceCos"] != null ? BzCreatures.F(f, "minSurfaceCos", 0.5f)
                : Mathf.Cos(Mathf.Deg2Rad * BzCreatures.F(f, "maxSurfaceAngle", 60f));
        }

        protected override float Eval(float time)
        {
            if (time < _startAvoid + _duration) return Priority();
            if (time > _nextScan)
            {
                _nextScan = time + _scanInterval;
                var t = Root;
                if (Physics.Raycast(t.TransformPoint(_offset), t.forward, out var hit, _scanDistance, -5, QueryTriggerInteraction.Ignore) && IsObstacle(hit))
                {
                    _found = false;
                    return Priority();
                }
            }
            return 0f;
        }

        protected override void End(float time) => _startAvoid = 0f;

        protected override void Run(float time, float deltaTime)
        {
            if (time <= _nextMove) return;
            if (!_found) FindMoveDirection();
            _nextMove = time + _moveInterval;
            if (swimBehaviour != null) swimBehaviour.SwimTo(_avoidPos, _velocity);
        }

        private void FindMoveDirection()
        {
            Vector3 from = _avoidPos = Root.TransformPoint(_offset);
            _startAvoid = Time.time;
            _found = false;
            for (int i = 0; i < _iterations; i++)
            {
                var c = UnityEngine.Random.insideUnitCircle;
                var dir = new Vector3(c.x, 0f, c.y).normalized;
                if (!Physics.Raycast(from, dir, out var hit, _distance, -5, QueryTriggerInteraction.Ignore) || !IsObstacle(hit))
                {
                    _avoidPos = from + dir * _distance;
                    _found = true;
                    return;
                }
            }
            _startAvoid = 0f;
        }

        private bool IsObstacle(RaycastHit hit)
        {
            if (hit.normal.y >= _minCos) return false;
            var target = _lastTarget != null ? _lastTarget.target : null;
            if (target != null || _ignoreCreatures)
            {
                var rb = hit.collider.attachedRigidbody;
                var go = rb != null ? rb.gameObject : hit.collider.gameObject;
                if (target != null && target == go) return false;
                if (_ignoreCreatures && go.GetComponent<Creature>() != null) return false;
            }
            return !hit.collider.transform.IsChildOf(Root);
        }
    }

    /// <summary>
    /// BZ GoToPlayerHoldingFish: within maxRange of a player who can be attacked and holds a creature (not of the same
    /// creature type when ignoreSameKind), above/below water as allowed, move to the player facing the camera. SN's
    /// MeleeAttack.OnTouch then eats the held fish (canBeFed) as for SN creatures.
    /// </summary>
    internal sealed class BzGoToPlayerHoldingFish : BzAction
    {
        private float _velocity = 5f, _interval = 1f, _range = 10f, _next;
        private bool _ignoreSameKind = true, _above = true, _below = true;

        internal override void Configure(Creature c, BzAmphibious amph, JObject f, JObject data)
        {
            base.Configure(c, amph, f, data);
            _velocity = BzCreatures.F(f, "moveVelocity", _velocity);
            _interval = BzCreatures.F(f, "moveInterval", _interval);
            _range = BzCreatures.F(f, "maxRange", _range);
            _ignoreSameKind = BzCreatures.B(f, "ignoreSameKind", true);
            _above = BzCreatures.B(f, "applyAboveWater", true);
            _below = BzCreatures.B(f, "applyBelowWater", true);
        }

        protected override float Eval(float time)
        {
            var p = Player.main;
            if (p == null || !p.CanBeAttacked() || (p.transform.position - transform.position).sqrMagnitude > _range * _range) return 0f;
            bool under = p.IsUnderwaterForSwimming();
            if ((!_below && under) || (!_above && !under)) return 0f;
            var inv = Inventory.main;
            var held = inv != null ? inv.GetHeld() : null;
            if (held == null || held.GetComponent<Creature>() == null) return 0f;
            if (_ignoreSameKind && CreatureData.GetCreatureType(held.gameObject) == CreatureData.GetCreatureType(gameObject)) return 0f;
            return Priority();
        }

        protected override void Run(float time, float deltaTime)
        {
            if (time <= _next || swimBehaviour == null) return;
            _next = time + _interval;
            var p = Player.main;
            var cam = MainCamera.camera;
            if (p == null) return;
            Vector3 dir = cam != null ? -cam.transform.forward : -p.transform.forward;
            swimBehaviour.Attack(p.transform.position, dir, _velocity);
        }
    }

    /// <summary>
    /// BZ CreatureSurfaceNavigation.CanGoTo: straight line from the feet (+creatureSurfaceOffset) to the target is free
    /// of static geometry, and every checkSurfaceStep along it there is ground within scanDownDistance, no step higher
    /// than maxHeightDifference, no slope below minSurfaceCos. Built from the extractor's "components" entry.
    /// </summary>
    internal sealed class BzSurfaceNavigation
    {
        private Transform _root, _feet;
        private OnSurfaceTracker _tracker;
        private float _offset = 1.6f, _step = 2.5f, _down = 5f, _maxDy = 1f, _minCos = 0.94f;

        internal static BzSurfaceNavigation From(Transform root, JObject comp)
        {
            if (comp == null) return null;
            var f = comp["fields"] as JObject;
            if (f == null) return null;
            var n = new BzSurfaceNavigation
            {
                _root = BzCreatures.Resolve(root, f["rootTransform"]) as Transform ?? root,
                _feet = BzCreatures.Resolve(root, f["feetPosition"]) as Transform ?? root,
                _tracker = BzCreatures.Resolve(root, f["onSurfaceTracker"]) as OnSurfaceTracker ?? root.GetComponent<OnSurfaceTracker>(),
                _offset = BzCreatures.F(f, "creatureSurfaceOffset", 1.6f),
                _step = Mathf.Max(0.25f, BzCreatures.F(f, "checkSurfaceStep", 2.5f)),
                _down = BzCreatures.F(f, "scanDownDistance", 5f),
                _maxDy = BzCreatures.F(f, "maxHeightDifference", 1f),
                _minCos = BzCreatures.F(f, "minSurfaceCos", 0.94f),
            };
            return n._tracker != null ? n : null;
        }

        private static bool Static(RaycastHit h) => h.collider.attachedRigidbody == null;

        internal bool CanGoTo(Vector3 target)
        {
            float off = _offset * _root.localScale.y;
            Vector3 start = _feet.position + off * Vector3.up;
            Vector3 d = target - start;
            if (Physics.Raycast(start, d.normalized, out var hit, d.magnitude, -5, QueryTriggerInteraction.Ignore) && Static(hit)) return false;
            d.y = 0f;
            int steps = Mathf.Min(64, Mathf.FloorToInt(d.magnitude / _step));
            Vector3 dir = d.normalized;
            Vector3 a = start, b = a + dir * _step;
            float y = _tracker.lastSurfacePoint.y;
            for (int i = 0; i < steps; i++)
            {
                if (Physics.Raycast(a, dir, out hit, _step, -5, QueryTriggerInteraction.Ignore) && Static(hit)) return false;
                if (!Physics.Raycast(b, Vector3.down, out hit, _down, -5, QueryTriggerInteraction.Ignore)) return false;
                if (Mathf.Abs(hit.point.y - y) > _maxDy || hit.normal.y < _minCos) return false;
                y = hit.point.y;
                a = hit.point + off * Vector3.up;
                b = a + dir * _step;
            }
            return true;
        }
    }

    /// <summary>
    /// BZ weather tests used by creature actions (GoToDivePoint, PenguinHuddleDuringBlizzard), read from the BzWeather
    /// module's current parameters (private field, read by reflection: no change to BzWeather). In the SN half
    /// (BzWeather.RegionBlend below 0.5) there is no BZ weather. Fails soft to "no storm".
    ///   electric storm: lightningIntensity > 0.2; hail storm: hailIntensity > 0.4; blizzard: snowIntensity > 0.4 and
    ///   windSpeed > 40 (BZ GoToDivePoint.IsElectricStorm/IsHailStorm/IsBlizzard).
    /// </summary>
    internal static class BzCreatureWeather
    {
        private const int WindSpeed = 1, Snow = 7, Hail = 9, Lightning = 10;
        private static FieldInfo _cur, _on, _loaded;
        private static bool _resolved, _broken;
        // Called from creature action Evaluate (every creature, often): the reflected reads are done once per frame,
        // not per call. BzWeather._cur is a static readonly array, so its reference is read once.
        private static float[] _curArr;
        private static int _flagsFrame = -1;
        private static bool _flagsOn;

        private static float[] Params(Vector3 pos)
        {
            if (_broken) return null;
            try
            {
                if (!_resolved)
                {
                    _resolved = true;
                    _cur = AccessTools.Field(typeof(BzWeather), "_cur");
                    _on = AccessTools.Field(typeof(BzWeather), "_weatherOn");
                    _loaded = AccessTools.Field(typeof(BzWeather), "_loaded");
                    if (_cur == null) { _broken = true; return null; }
                }
                int frame = Time.frameCount;
                if (frame != _flagsFrame)
                {
                    _flagsOn = (_on == null || (bool)_on.GetValue(null)) && (_loaded == null || (bool)_loaded.GetValue(null));
                    _flagsFrame = frame;
                }
                if (!_flagsOn) return null;
                if (BzWeather.RegionBlend(pos) < 0.5f) return null;
                var p = _curArr ?? (_curArr = _cur.GetValue(null) as float[]);
                return p != null && p.Length > Lightning ? p : null;
            }
            catch { _broken = true; return null; }
        }

        internal static bool IsElectricStorm(Vector3 pos) { var p = Params(pos); return p != null && p[Lightning] > 0.2f; }
        internal static bool IsHailStorm(Vector3 pos) { var p = Params(pos); return p != null && p[Hail] > 0.4f; }
        internal static bool IsBlizzard(Vector3 pos) { var p = Params(pos); return p != null && p[Snow] > 0.4f && p[WindSpeed] > 40f; }
    }
}
