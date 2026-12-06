using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Long-distance visibility in the merged world.
    ///
    /// 1. Camera far plane. Subnautica's MainCamera (main.unity) is serialized with farClipPlane 1700 m; Below Zero's
    ///    with 7500 m. Nothing in SN code changes it except the "farplane" console command (SNCameraRoot.SetFarPlaneDistance).
    ///    The Aurora (SN aurora.unity, model_LODs at about (988, 126, -186)) and BZ's IceCliffs scenery (z 3100-4200
    ///    after the +4160 shift) are 3-5 km apart, so with 1700 m each half vanishes from the other. Only the main camera
    ///    is raised (never lowered); the UI cameras keep their own planes.
    ///
    /// 2. Scenery LOD cull distance. BZ's IceCliffs LODGroups were tuned for BZ's lodBias (High 1.0); SN's is 10 on High
    ///    but 1.0 on Medium and 0.66 on Low, where the glacier cliffs (lowest LOD at 4.6% screen height) drop out at about
    ///    2-2.7 km. For LODGroups in the listed additive scenes whose world size is at least MinSize, the last LOD's
    ///    transition height is lowered (never raised) so the lowest-detail mesh stays drawn up to SceneryMinCullDistance
    ///    at the current lodBias and camera FOV. Only the last threshold changes; higher LODs keep BZ's values.
    ///
    /// Main thread only (Plugin.Update). No Harmony patches.
    /// </summary>
    internal static class FarVisibility
    {
        private static ConfigEntry<float> _farClip, _sceneryMinCull, _sceneryMinSize;
        private static ConfigEntry<string> _scenes;
        private static bool _enabled;
        private static Camera _cam;
        private static float _nextCheck;
        private static readonly HashSet<string> _doneScenes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static string Status { get; private set; } = "FarVisibility: off";

        internal static void Apply(ConfigFile cfg)
        {
            const string S = "FarVisibility";
            _farClip = cfg.Bind(S, "FarClipDistance", 7500f,
                "Main camera far plane in metres (Subnautica ships 1700, Below Zero 7500). 0 = leave the game's value.");
            _sceneryMinCull = cfg.Bind(S, "SceneryMinCullDistance", 6000f,
                "Keep the lowest LOD of large Below Zero scenery (IceCliffs: ice walls, rock walls, FroLoMountain) drawn at least " +
                "this far, at the current quality's LOD bias. 0 = keep BZ's LOD settings.");
            _sceneryMinSize = cfg.Bind(S, "SceneryMinSize", 40f,
                "Only LODGroups at least this big (world size in metres) get the longer cull distance.");
            _scenes = cfg.Bind(S, "SceneryScenes", "IceCliffs",
                "Comma-separated additive scene names whose LODGroups get SceneryMinCullDistance.");
            _enabled = true;
            Status = "FarVisibility: pending";
        }

        /// <summary>Main thread (Plugin.Update).</summary>
        internal static void Tick()
        {
            if (!_enabled) return;
            try
            {
                float now = Time.unscaledTime;
                if (now < _nextCheck) return;
                _nextCheck = now + 1f;
                UpdateCamera();
                UpdateScenery();
            }
            catch (Exception e)
            {
                _enabled = false;
                Status = "FarVisibility: error " + e.Message;
                Plugin.Log.LogError("FarVisibility disabled: " + e);
            }
        }

        private static void UpdateCamera()
        {
            float want = _farClip.Value;
            if (want <= 0f) return;
            var cam = MainCamera.camera;
            if (cam == null) return;
            if (cam.farClipPlane < want - 0.5f)
            {
                float was = cam.farClipPlane;
                cam.farClipPlane = want;
                if (cam != _cam) Plugin.Log.LogInfo($"FarVisibility: main camera far plane {was:F0} -> {want:F0} m");
            }
            _cam = cam;
        }

        private static void UpdateScenery()
        {
            float minDist = _sceneryMinCull.Value;
            if (minDist <= 0f || string.IsNullOrEmpty(_scenes.Value)) return;
            var cam = _cam;
            if (cam == null) return;
            foreach (var raw in _scenes.Value.Split(','))
            {
                var name = raw.Trim();
                if (name.Length == 0 || _doneScenes.Contains(name)) continue;
                var scene = SceneManager.GetSceneByName(name);
                if (!scene.IsValid() || !scene.isLoaded) continue;
                _doneScenes.Add(name);
                int groups = 0, changed = 0;
                float tan2 = 2f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
                float bias = Mathf.Max(0.01f, QualitySettings.lodBias);
                foreach (var root in scene.GetRootGameObjects())
                {
                    foreach (var lg in root.GetComponentsInChildren<LODGroup>(true))
                    {
                        groups++;
                        if (ExtendLastLod(lg, minDist, tan2, bias)) changed++;
                    }
                }
                Status = $"FarVisibility: far plane {(_farClip.Value > 0f ? _farClip.Value.ToString("F0") : "game")}; " +
                         $"{name}: {changed}/{groups} LODGroups kept to {minDist:F0} m (lodBias {bias:F2})";
                Plugin.Log.LogInfo(Status);
            }
        }

        private static bool ExtendLastLod(LODGroup lg, float minDist, float tan2, float bias)
        {
            if (lg == null) return false;
            var s = lg.transform.lossyScale;
            float size = lg.size * Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z)));
            if (size < _sceneryMinSize.Value) return false;
            var lods = lg.GetLODs();
            if (lods == null || lods.Length == 0) return false;
            int last = lods.Length - 1;
            // Unity: relative height = size * lodBias / (2 * distance * tan(fov/2)); culled below the last threshold.
            float target = size * bias / (tan2 * minDist);
            float cur = lods[last].screenRelativeTransitionHeight;
            if (target >= cur) return false;
            target = Mathf.Max(target, 1e-5f);
            if (last > 0 && target >= lods[last - 1].screenRelativeTransitionHeight) return false;
            lods[last].screenRelativeTransitionHeight = target;
            lg.SetLODs(lods);
            return true;
        }
    }
}
