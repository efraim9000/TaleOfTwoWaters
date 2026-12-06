using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// A BZ creature dive point (BZ CreatureDivePoint + CreatureDiveCinematicController + CreatureDiveEventForward,
    /// all stripped by the bundle conversion; the prefab, e.g. PenguinDivePoint, is placed in BZ batch cells and still
    /// spawns, inert). Original code, behaviour as in decomp/bz:
    ///  * registry of enabled dive points; nearest by range for a creature whose TechType is in allowedTechTypes, at most
    ///    50 / count searches per frame (CanCallGetNearestDivePoint)
    ///  * exclusive access for one creature (30 s), which enables the dive in/out triggers (their OnTouch, kept by the
    ///    conversion, gets a listener; its persistent call to the stripped class is dead)
    ///  * entering a trigger with access starts the cinematic of the creature's type: the cinematic animator
    ///    (e.g. penguin_adult_cin) is rebound, offset, its trigger set (dive animation names from the BZ
    ///    CreatureSimple/RandomDiveAnimation assets), and the creature follows animatedTransform (lerped over
    ///    interpolationDuration); the clip's OnDiveIn/OutAnimationEnd event (BzDiveEventForward) ends it
    ///  * fallbacks (not in BZ): animator without controller or trigger, or a skeleton that does not move within 0.75 s
    ///    -> procedural jump by BzAmphibious to the other target; no end event within 8 s -> ended at the skeleton
    /// </summary>
    internal sealed class BzDivePoint : MonoBehaviour
    {
        private static readonly HashSet<BzDivePoint> Points = new HashSet<BzDivePoint>();
        private static int _maxCallsPerFrame = int.MaxValue, _callsThisFrame, _lastFrame;
        internal static int Count => Points.Count;
        internal static int Cinematics, Procedural;
        internal static void ProceduralStarted() => Procedural++;

        private sealed class Cinematic
        {
            public int CreatureType;
            public Animator Animator;
            public Transform Animated;
            public float Interpolation = 0.5f;
            public List<KeyValuePair<string, float>> DiveIn = new List<KeyValuePair<string, float>>();
            public List<KeyValuePair<string, float>> DiveOut = new List<KeyValuePair<string, float>>();
            public Vector3 InPos, InEuler, OutPos, OutEuler;
        }

        private Transform _diveInTarget, _diveOutTarget;
        private Collider _diveInTrigger, _diveOutTrigger;
        private readonly HashSet<int> _allowed = new HashSet<int>();
        private readonly List<Cinematic> _cinematics = new List<Cinematic>();
        private BzAmphibious _authorized;
        private float _revokeTime = -1f, _nextAuthCheck;
        private bool _ready;

        // active cinematic
        private Cinematic _active;
        private BzAmphibious _attached;
        private string _anim;
        private bool _divingIn;
        private float _startTime;
        private Vector3 _startPos, _animStartPos;
        private Quaternion _startRot;
        private bool _checkedMotion;
        private const float EndTimeout = 8f;

        internal Vector3 Position => transform.position;

        internal void Init(JObject d)
        {
            var root = transform;
            _diveInTarget = BzCreatures.Resolve(root, d["diveInTarget"]) as Transform;
            _diveOutTarget = BzCreatures.Resolve(root, d["diveOutTarget"]) as Transform;
            _diveInTrigger = BzCreatures.Resolve(root, d["diveInTrigger"]) as Collider;
            _diveOutTrigger = BzCreatures.Resolve(root, d["diveOutTrigger"]) as Collider;
            foreach (var t in BzCreatures.Arr(d["allowedTechTypes"])) { try { _allowed.Add((int)t); } catch { } }
            foreach (var c in BzCreatures.Arr(d["cinematics"]))
            {
                var cin = new Cinematic
                {
                    CreatureType = (int?)c["creatureType"] ?? 0,
                    Animator = BzCreatures.Resolve(root, c["animator"]) as Animator,
                    Animated = BzCreatures.Resolve(root, c["animatedTransform"]) as Transform,
                    Interpolation = BzCreatures.F(c, "interpolationDuration", 0.5f),
                    InPos = BzCreatures.V3(c["diveInPositionOffset"], Vector3.zero),
                    InEuler = BzCreatures.V3(c["diveInEulerOffset"], Vector3.zero),
                    OutPos = BzCreatures.V3(c["diveOutPositionOffset"], Vector3.zero),
                    OutEuler = BzCreatures.V3(c["diveOutEulerOffset"], Vector3.zero),
                };
                foreach (var a in BzCreatures.Arr(c["diveIn"])) cin.DiveIn.Add(new KeyValuePair<string, float>((string)a["animation"], BzCreatures.F(a, "chance", 1f)));
                foreach (var a in BzCreatures.Arr(c["diveOut"])) cin.DiveOut.Add(new KeyValuePair<string, float>((string)a["animation"], BzCreatures.F(a, "chance", 1f)));
                _cinematics.Add(cin);
            }
            foreach (var p in BzCreatures.Arr(d["eventReceivers"]))
            {
                var t = root.Find((string)p ?? "");
                if (t != null && t.GetComponent<BzDiveEventForward>() == null) t.gameObject.AddComponent<BzDiveEventForward>().Point = this;
            }
            Listen(_diveInTrigger, true);
            Listen(_diveOutTrigger, false);
            SetTriggers(false);
            _ready = _diveInTarget != null && _diveOutTarget != null;
            if (_ready && isActiveAndEnabled) Add(this);
            if (BzCreatures.Debug.Value)
                Plugin.Log.LogInfo($"BzCreatures: dive point {name} at {transform.position}: ready {_ready}, {_cinematics.Count} cinematics, allowed [{string.Join(",", _allowed)}]");
        }

        private void Listen(Collider c, bool diveIn)
        {
            if (c == null) return;
            var touch = c.GetComponent<OnTouch>();
            if (touch == null) return;
            if (touch.onTouch == null) touch.onTouch = new OnTouch.OnTouchEvent();
            if (diveIn) touch.onTouch.AddListener(OnDiveInTriggerEnter);
            else touch.onTouch.AddListener(OnDiveOutTriggerEnter);
        }

        private void SetTriggers(bool on)
        {
            if (_diveInTrigger != null) _diveInTrigger.enabled = on;
            if (_diveOutTrigger != null) _diveOutTrigger.enabled = on;
        }

        // ------------------------------------------------------------------ registry

        private static void Add(BzDivePoint p) { Points.Add(p); Recalc(); }
        private static void Remove(BzDivePoint p) { Points.Remove(p); Recalc(); }

        private static void Recalc()
        {
            _maxCallsPerFrame = Points.Count > 0 ? Mathf.Max(1, (int)(50f / Points.Count)) : int.MaxValue;
        }

        internal static bool CanCallGetNearest()
        {
            if (_lastFrame != Time.frameCount) { _lastFrame = Time.frameCount; _callsThisFrame = 0; }
            return _callsThisFrame < _maxCallsPerFrame;
        }

        internal static BzDivePoint GetNearest(float maxRange, BzAmphibious creature, bool ignoreAuthorization, System.Func<BzDivePoint, bool> filter = null)
        {
            if (_lastFrame != Time.frameCount) { _lastFrame = Time.frameCount; _callsThisFrame = 0; }
            _callsThisFrame++;
            if (Points.Count == 0 || creature == null) return null;
            Vector3 pos = creature.transform.position;
            int type = creature.TechTypeValue;
            BzDivePoint best = null;
            float bestD = maxRange * maxRange;
            foreach (var p in Points)
            {
                if (p == null || !p._ready) continue;
                if (!ignoreAuthorization && p._authorized != null && p._authorized != creature) continue;
                if (!p._allowed.Contains(type)) continue;
                float d = (pos - p.transform.position).sqrMagnitude;
                if (d > bestD) continue;
                if (filter != null && !filter(p)) continue;
                best = p;
                bestD = d;
            }
            return best;
        }

        private void OnEnable() { if (_ready) Add(this); }

        private void OnDisable()
        {
            Remove(this);
            StopCinematic();
        }

        private void OnDestroy() => Remove(this);

        // ------------------------------------------------------------------ access

        internal void AcquireExclusiveAccess(BzAmphibious c)
        {
            if (_authorized != null && _authorized != c) return;
            _authorized = c;
            _revokeTime = Time.time + 30f;
            SetTriggers(true);
        }

        internal void ReleaseExclusiveAccess(BzAmphibious c)
        {
            if (_authorized == c) ReleaseExclusiveAccess();
        }

        private void ReleaseExclusiveAccess()
        {
            _authorized = null;
            _revokeTime = -1f;
            SetTriggers(false);
        }

        internal bool IsValidTarget(BzAmphibious c, bool checkAuthorization)
        {
            if (c == null || !c.CanStartDiveCinematic()) return false;
            return !checkAuthorization || _authorized == c;
        }

        /// <summary>BZ GetTargetPosition: a walking creature goes to diveInTarget (land side), a swimming one to diveOutTarget.</summary>
        internal Vector3 GetTargetPosition(bool swimming) => (swimming ? _diveOutTarget : _diveInTarget).position;
        internal Vector3 GetTargetDirection(bool swimming) => (swimming ? _diveOutTarget : _diveInTarget).forward;

        /// <summary>Distance at which the creature counts as inside the trigger of its side (backup for OnTouch).</summary>
        internal float ReachDistance(bool swimming)
        {
            var c = (swimming ? _diveOutTrigger : _diveInTrigger) as SphereCollider;
            if (c == null) return 1f;
            var s = c.transform.lossyScale;
            return c.radius * Mathf.Max(s.x, Mathf.Max(s.y, s.z)) + 0.5f;
        }

        private void Update()
        {
            try
            {
                float now = Time.time;
                if (now >= _nextAuthCheck)
                {
                    _nextAuthCheck = now + 1f;
                    if (_revokeTime > 0f && now > _revokeTime && _active == null) ReleaseExclusiveAccess();
                }
                if (_active != null) Follow(now);
            }
            catch (System.Exception e) { BzCreatures.Errors++; StopCinematic(); Plugin.Log.LogWarning("BzCreatures: dive point: " + e.Message); }
        }

        // ------------------------------------------------------------------ triggers and cinematic

        private static BzAmphibious Of(Collider col)
        {
            if (col == null) return null;
            var go = col.attachedRigidbody != null ? col.attachedRigidbody.gameObject : col.gameObject;
            return go.GetComponent<BzAmphibious>();
        }

        private void OnDiveInTriggerEnter(Collider col)
        {
            try { TryStart(Of(col), true); } catch (System.Exception e) { BzCreatures.Errors++; Plugin.Log.LogWarning("BzCreatures: dive in: " + e.Message); }
        }

        private void OnDiveOutTriggerEnter(Collider col)
        {
            try { TryStart(Of(col), false); } catch (System.Exception e) { BzCreatures.Errors++; Plugin.Log.LogWarning("BzCreatures: dive out: " + e.Message); }
        }

        /// <summary>BZ OnDiveIn/OutTriggerEnter. diveIn: land to water. Returns true when a dive started.</summary>
        internal bool TryStart(BzAmphibious c, bool diveIn)
        {
            if (_active != null || c == null) return false;
            // a creature in the dive-in trigger must be walking, in the dive-out trigger swimming (BZ: the triggers sit on
            // the land and water side; the GoToDivePoint of the other state is not active there)
            if (diveIn == c.Swimming) return false;
            if (IsValidTarget(c, true))
            {
                foreach (var cin in _cinematics)
                {
                    if (cin.CreatureType != c.TechTypeValue) continue;
                    BeginDive(cin, c, diveIn);
                    return true;
                }
                // no cinematic for this creature type: jump procedurally
                var to = diveIn ? _diveOutTarget.position : _diveInTarget.position;
                bool ok = c.StartProceduralDive(to, diveIn, diveIn ? "jump_into_water" : "jump_to_land", this);
                if (!ok) ReleaseExclusiveAccess(c);
                return ok;
            }
            foreach (var g in c.GetComponents<BzGoToDivePoint>()) g.OnReachedBlockedDivePoint(this);
            return false;
        }

        private static string Pick(List<KeyValuePair<string, float>> list)
        {
            if (list.Count == 0) return null;
            float total = 0f;
            foreach (var a in list) total += a.Value;
            float r = Random.value * total, acc = 0f;
            foreach (var a in list) { acc += a.Value; if (r < acc) return a.Key; }
            return list[list.Count - 1].Key;
        }

        private static bool HasTrigger(Animator a, string name)
        {
            if (a == null || a.runtimeAnimatorController == null || string.IsNullOrEmpty(name)) return false;
            int h = Animator.StringToHash(name);
            try { foreach (var p in a.parameters) if (p.nameHash == h) return true; } catch { }
            return false;
        }

        private void BeginDive(Cinematic cin, BzAmphibious c, bool diveIn)
        {
            string anim = Pick(diveIn ? cin.DiveIn : cin.DiveOut);
            var to = diveIn ? _diveOutTarget.position : _diveInTarget.position;
            if (cin.Animator == null || cin.Animated == null || !cin.Animator.isActiveAndEnabled || !HasTrigger(cin.Animator, anim))
            {
                if (!c.StartProceduralDive(to, diveIn, anim, this)) ReleaseExclusiveAccess(c);
                return;
            }
            _active = cin;
            _attached = c;
            _anim = anim;
            _divingIn = diveIn;
            _startTime = Time.time;
            _startPos = c.transform.position;
            _startRot = c.transform.rotation;
            _checkedMotion = false;
            var a = cin.Animator;
            a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            a.Rebind();
            a.transform.localPosition = diveIn ? cin.InPos : cin.OutPos;
            a.transform.localRotation = Quaternion.Euler(diveIn ? cin.InEuler : cin.OutEuler);
            a.Update(0f);
            _animStartPos = cin.Animated.position;
            c.OnDiveAnimationStart(anim, this);
            a.SetTrigger(anim);
            Cinematics++;
            if (BzCreatures.Debug.Value) Plugin.Log.LogInfo($"BzCreatures: {c.name} dive {(diveIn ? "in" : "out")} '{anim}' at {name} {transform.position}");
        }

        private void Follow(float now)
        {
            if (_attached == null) { StopCinematic(); return; }
            var t = _attached.transform;
            var a = _active.Animated;
            if (!_checkedMotion && now > _startTime + 0.75f)
            {
                _checkedMotion = true;
                if ((a.position - _animStartPos).sqrMagnitude < 0.0025f)
                {
                    // the skeleton does not move (no clip / culled): finish as a procedural jump
                    var c = _attached;
                    var to = _divingIn ? _diveOutTarget.position : _diveInTarget.position;
                    _active = null; _attached = null;
                    c.ContinueAsProcedural(to, _divingIn);   // ends through OnProceduralEnd
                    return;
                }
            }
            if (now < _startTime + _active.Interpolation)
            {
                float k = Mathf.InverseLerp(_startTime, _startTime + _active.Interpolation, now);
                t.position = Vector3.Lerp(_startPos, a.position, k);
                t.rotation = Quaternion.Slerp(_startRot, a.rotation, k);
            }
            else
            {
                t.position = a.position;
                t.rotation = a.rotation;
            }
            if (now > _startTime + EndTimeout) OnAnimationEnd();
        }

        /// <summary>From the cinematic clip's animation event (BzDiveEventForward) or the timeout.</summary>
        internal void OnAnimationEnd()
        {
            var c = _attached;
            bool toSwim = _divingIn;
            string anim = _anim;
            _active = null;
            _attached = null;
            ReleaseExclusiveAccess();
            if (c != null) c.OnDiveAnimationEnd(anim, toSwim, true);
        }

        /// <summary>Procedural jump of a creature ended (BzAmphibious).</summary>
        internal void OnProceduralEnd(BzAmphibious c) => ReleaseExclusiveAccess(c);

        internal void StopCinematic()
        {
            if (_active != null) OnAnimationEnd();
        }
    }

    /// <summary>Receives the dive cinematic clips' end events (BZ CreatureDiveEventForward, stripped) on the cinematic animator.</summary>
    internal sealed class BzDiveEventForward : MonoBehaviour
    {
        internal BzDivePoint Point;
        private void OnDiveInAnimationEnd() { if (Point != null) Point.OnAnimationEnd(); }
        private void OnDiveOutAnimationEnd() { if (Point != null) Point.OnAnimationEnd(); }
    }
}
