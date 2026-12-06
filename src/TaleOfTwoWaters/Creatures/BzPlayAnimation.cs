using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Idle animation action for converted BZ creatures, standing in for BZ's stripped CreaturePlayAnimation (values
    /// from tools/extract_bz_creatures.py "playAnimations"). Original code. Every actionInterval seconds (first time at
    /// a random point inside it) while the creature's aggression is at most maxAggression, it wins with
    /// evaluatePriority, fires one random animator parameter (trigger, or a short bool pulse), optionally idles the
    /// swim behaviour, and holds finishAnimationPriority for animationDuration seconds. Interrupted early, it fires
    /// stopAnimationTrigger. Sounds come from the clips' animation events (BzCreatureSounds).
    /// Added at run time with AddComponent, so no bundle ever references this class.
    /// </summary>
    internal sealed class BzPlayAnimation : CreatureAction
    {
        private string[] _params = new string[0];
        private bool _useBool, _idleOnPlay, _needFriend;
        private float _interval = 5f, _duration, _maxAggression = 1f, _finishPriority = 0.9f, _maxFriendDistance;
        private string _stopTrigger;
        private float _next = -1f, _startTime;
        private bool _playing;
        private string _current;

        internal void Configure(JToken w, HashSet<int> animatorParams)
        {
            var list = new List<string>();
            foreach (var p in BzCreatures.Arr(w["animationParams"]))
            {
                var s = (string)p;
                if (!string.IsNullOrEmpty(s) && (animatorParams.Count == 0 || animatorParams.Contains(Animator.StringToHash(s)))) list.Add(s);
            }
            _params = list.ToArray();
            evaluatePriority = BzCreatures.F(w, "evaluatePriority", 0.5f);
            _interval = Mathf.Max(1f, BzCreatures.F(w, "actionInterval", 5f));
            _duration = BzCreatures.F(w, "animationDuration", 0f);
            _maxAggression = BzCreatures.F(w, "maxAggression", 1f);
            _maxFriendDistance = BzCreatures.F(w, "maxDistanceToFriend", 0f);
            _needFriend = _maxFriendDistance > 0f;
            _useBool = BzCreatures.B(w, "useBoolParams", true);
            _idleOnPlay = BzCreatures.B(w, "idleOnPlay", false);
            _finishPriority = BzCreatures.F(w, "finishAnimationPriority", 0.9f);
            _stopTrigger = (string)w["stopAnimationTrigger"];
            if (!string.IsNullOrEmpty(_stopTrigger) && animatorParams.Count > 0 && !animatorParams.Contains(Animator.StringToHash(_stopTrigger)))
                _stopTrigger = null;
        }

        private bool CanPlay(Creature c)
        {
            if (_params.Length == 0 || c == null) return false;
            if (c.Aggression.Value > _maxAggression) return false;
            if (_needFriend)
            {
                var friend = c.GetFriend();
                if (friend == null || (friend.transform.position - transform.position).sqrMagnitude > _maxFriendDistance * _maxFriendDistance) return false;
            }
            return true;
        }

        public override float Evaluate(Creature creature, float time)
        {
            if (_next < 0f) _next = time + Random.value * _interval;
            if (_playing && time < _startTime + _duration) return _finishPriority;
            if (time > _next + 5f) _next = time + _interval * (0.75f + 0.5f * Random.value);
            if (!_playing && time > _next && CanPlay(creature)) return GetEvaluatePriority();
            return 0f;
        }

        public override void StartPerform(Creature creature, float time)
        {
            _playing = true;
            _startTime = time;
            _current = _params[Random.Range(0, _params.Length)];
            var anim = creature.GetAnimator();
            if (anim != null)
            {
                if (!string.IsNullOrEmpty(_stopTrigger)) anim.ResetTrigger(_stopTrigger);
                if (_useBool) anim.SetBool(_current, true); else anim.SetTrigger(_current);
            }
            if (_idleOnPlay && swimBehaviour != null) swimBehaviour.Idle();
        }

        public override void Perform(Creature creature, float time, float deltaTime)
        {
            if (_useBool && !string.IsNullOrEmpty(_current) && time > _startTime + 0.2f)
            {
                var anim = creature.GetAnimator();
                if (anim != null) anim.SetBool(_current, false);
                _current = null;
            }
        }

        public override void StopPerform(Creature creature, float time)
        {
            _playing = false;
            _next = time + _interval * (0.75f + 0.5f * Random.value);
            var anim = creature.GetAnimator();
            if (anim == null) return;
            if (!string.IsNullOrEmpty(_current))
            {
                if (_useBool) anim.SetBool(_current, false); else anim.ResetTrigger(_current);
            }
            if (time < _startTime + _duration && !string.IsNullOrEmpty(_stopTrigger)) anim.SetTrigger(_stopTrigger);
            _current = null;
        }
    }
}
