using System;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Loads Below Zero's additive scenes with hand-placed scenery (BZ MainGameController.additionalScenes; IceCliffs)
    /// into Subnautica through the BZ catalog registered by BzAddressables, then moves their root objects into the BZ
    /// half of the expanded world (+4160 m z, same shift as terrain and entity cells).
    ///
    /// The scene bundle is refused by SN as shipped (script layout hashes), so a scene is only loaded once its
    /// converted bundle exists in data/bz_aa/bundles (tools/convert_bz_bundles.py).
    /// </summary>
    internal static class BzScenes
    {
        public const float ShiftZ = 4160f;
        private static readonly (string key, string bundlePrefix)[] Scenes =
        {
            ("Assets/Scenes/IceCliffs.unity", "icecliffs.unity_"),
        };
        private static bool _enabled, _started;
        private static int _index = -1;
        private static AsyncOperationHandle<SceneInstance> _op;
        public static string Status { get; private set; } = "BzScenes: off";

        public static void Apply()
        {
            _enabled = true;
            Status = "BzScenes: pending";
        }

        /// <summary>Main thread (Plugin.Update).</summary>
        public static void Tick()
        {
            if (!_enabled) return;
            try
            {
                if (!_started)
                {
                    var lws = LargeWorldStreamer.main;
                    if (lws == null || !lws.IsReady() || Player.main == null) return;
                    _started = true;
                    Next();
                    return;
                }
                if (_index >= 0 && _index < Scenes.Length && _op.IsValid() && _op.IsDone)
                {
                    var key = Scenes[_index].key;
                    if (_op.Status == AsyncOperationStatus.Succeeded)
                    {
                        var scene = _op.Result.Scene;
                        int moved = 0;
                        foreach (var root in scene.GetRootGameObjects())
                        {
                            root.transform.position += new Vector3(0f, 0f, ShiftZ);
                            moved++;
                        }
                        Status += $"; {Path.GetFileNameWithoutExtension(key)} loaded, {moved} roots moved";
                    }
                    else Status += $"; {Path.GetFileNameWithoutExtension(key)} FAILED: {_op.OperationException?.Message}";
                    Plugin.Log.LogInfo(Status);
                    Next();
                }
            }
            catch (Exception e)
            {
                Status += "; error: " + e.Message;
                Plugin.Log.LogError("BzScenes: " + e);
                _enabled = false;
            }
        }

        private static void Next()
        {
            var dir = Path.Combine(Plugin.PluginDir, "data", "bz_aa", "bundles");
            while (++_index < Scenes.Length)
            {
                var (key, prefix) = Scenes[_index];
                bool converted = Directory.Exists(dir) && Directory.GetFiles(dir, prefix + "*.bundle").Any();
                if (!converted) { Status = (Status == "BzScenes: pending" ? "BzScenes:" : Status + ";") + $" {Path.GetFileNameWithoutExtension(key)} skipped (no converted bundle)"; continue; }
                _op = Addressables.LoadSceneAsync(key, LoadSceneMode.Additive);
                return;
            }
            if (Status == "BzScenes: pending") Status = "BzScenes: nothing to load";
        }
    }
}
