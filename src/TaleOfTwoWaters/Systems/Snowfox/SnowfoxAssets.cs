using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TaleOfTwoWaters.SnowfoxParts.Bundles;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Loads Below Zero's Hoverbike model (and optionally the Hoverpad) from the user's BZ install, the way
    /// SeatruckPort loads the Seatruck: open the prefab's bundles, strip BZ's scripts in memory from bundles SN
    /// refuses, load the GameObject, copy it under an inactive holder keeping only meshes, renderers, colliders,
    /// animators and lights, switch materials to SN's shaders of the same name, then close the bundles again
    /// (Unload(false): the copied meshes, materials and textures stay alive).
    ///
    /// Runs as a coroutine on the main thread; catalog parsing and stripping run on worker threads.
    /// </summary>
    internal static class SnowfoxAssets
    {
        internal enum State { NotStarted, Running, Done, Failed }

        internal static State Current { get; private set; } = State.NotStarted;
        internal static string Summary { get; private set; } = "not loaded";
        internal static readonly List<string> Notes = new List<string>();
        private static readonly Dictionary<string, GameObject> Templates = new Dictionary<string, GameObject>(StringComparer.Ordinal);

        internal static bool TryGetTemplate(string key, out GameObject template)
        {
            return Templates.TryGetValue(key, out template) && template != null;
        }

        /// <summary>Yield on this from any coroutine; it starts the load once and waits for it.</summary>
        internal static IEnumerator EnsureLoaded()
        {
            if (Current == State.NotStarted)
            {
                Current = State.Running;
                Summary = "loading";
                yield return Guarded(Run());
                if (Current == State.Running) Current = Templates.ContainsKey(Snowfox.HoverbikeKey) ? State.Done : State.Failed;
            }
            else
            {
                while (Current == State.Running) yield return null;
            }
        }

        private static IEnumerator Guarded(IEnumerator body)
        {
            while (true)
            {
                object cur;
                try
                {
                    if (!body.MoveNext()) yield break;
                    cur = body.Current;
                }
                catch (Exception e)
                {
                    Current = State.Failed;
                    Summary = "crashed: " + e.Message;
                    Plugin.Log.LogError("Snowfox: loading the Below Zero model failed: " + e);
                    yield break;
                }
                yield return cur;
            }
        }

        private static IEnumerator Run()
        {
            float t0 = Time.realtimeSinceStartup;
            Notes.Clear();
            var keys = new List<string> { Snowfox.HoverbikeKey };
            if (Snowfox.WantPadModel) keys.Add(Snowfox.HoverpadKey);

            var installs = Snowfox.Installs;
            if (installs == null || !installs.BelowZeroFound)
            {
                Fail("Below Zero install not found");
                yield break;
            }
            string data = Path.Combine(Plugin.PluginDir, "data", "bz_aa");

            // 0. Preferred: BzAddressables has BZ's catalog (with converted bundles from tools/convert_bz_bundles.py).
            //    The ResourceManager refcounts bundles, so nothing clashes with SN's or BZ's own loads. The handle
            //    is kept for the session: releasing it unloads the bundles with Unload(true), which would destroy
            //    the meshes and textures the templates use.
            var viaAa = new List<string>();
            foreach (var key in keys)
            {
                if (!HasAddressablesKey(key)) continue;
                var handle = UnityEngine.AddressableAssets.Addressables.LoadAssetAsync<GameObject>(key);
                float until = Time.realtimeSinceStartup + 120f;
                while (!handle.IsDone && Time.realtimeSinceStartup < until) yield return null;
                GameObject prefab = null;
                try { prefab = handle.IsDone ? handle.Result : null; } catch { }
                if (prefab == null)
                {
                    Notes.Add(key + ": Addressables load failed (" + (handle.IsDone ? handle.OperationException?.Message ?? "no result" : "timeout") + "); trying the bundles directly");
                    continue;
                }
                KeptHandles.Add(handle);
                var report = new List<string> { "via Addressables (BzAddressables)" };
                var clean = BuildCleanCopy(prefab, SnapshotShaders(), report);
                clean.name = "Template " + Path.GetFileNameWithoutExtension(key);
                Templates[key] = clean;
                Notes.Add(key + ": " + string.Join("; ", report.ToArray()));
                viaAa.Add(key);
                yield return null;
            }
            keys.RemoveAll(viaAa.Contains);
            if (keys.Count == 0)
            {
                Finish(t0, viaAa.Count);
                yield break;
            }

            string catalogGz = Path.Combine(data, "bz_catalog.json.gz");
            if (!File.Exists(catalogGz))
            {
                Fail("data/bz_aa/bz_catalog.json.gz missing (run tools/prepare_bz_aa.py)");
                yield break;
            }
            string bzDir = Path.Combine(installs.BzStreamingAssets, "aa", "StandaloneWindows64");
            string snDir = Path.Combine(Application.streamingAssetsPath, "aa", "StandaloneWindows64");
            string convDir = Path.Combine(data, "bundles");

            // 1. catalog (worker thread)
            var catJob = Task.Run(() => SnowfoxCatalog.Load(catalogGz, Path.Combine(data, "bundle_map.json"), bzDir, snDir, convDir, keys));
            while (!catJob.IsCompleted) yield return null;
            if (catJob.IsFaulted)
            {
                Fail("reading the BZ catalog failed: " + (catJob.Exception?.InnerException ?? catJob.Exception)?.Message);
                yield break;
            }
            var catalog = catJob.Result;
            Notes.AddRange(catalog.Notes);

            // 2. SN shaders by name, for the material switch
            var shaders = SnapshotShaders();
            Notes.Add($"SN shaders in memory: {shaders.Count}, MarmosetUBER {(shaders.ContainsKey("MarmosetUBER") ? "found" : "NOT found")}");

            // 3. open the bundles
            var files = new List<SnowfoxCatalog.Bundle>();
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in catalog.Entries.Values)
                foreach (var b in e.Bundles)
                    if (seenFiles.Add(b.Path)) files.Add(b);
            var opened = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
            var refusals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int missing = 0, alreadyOpen = 0, stripped = 0, failedOpen = 0;
            Application.LogCallback capture = (msg, stack, type) =>
            {
                try
                {
                    if (type == LogType.Log || msg == null) return;
                    int i = msg.IndexOf("AssetBundle '", StringComparison.Ordinal);
                    if (i < 0) return;
                    int s = i + "AssetBundle '".Length, end = msg.IndexOf('\'', s);
                    if (end <= s) return;
                    var path = msg.Substring(s, end - s);
                    var name = path.Substring(path.LastIndexOfAny(new[] { '/', '\\' }) + 1);
                    lock (refusals) refusals[name] = msg;
                }
                catch { }
            };

            // Bundles SN is known to refuse get their scripts stripped first, so Unity never logs the refusal.
            var direct = new List<KeyValuePair<SnowfoxCatalog.Bundle, AssetBundleCreateRequest>>();
            var strip = new List<SnowfoxCatalog.Bundle>();
            Application.logMessageReceivedThreaded += capture;
            try
            {
                foreach (var b in files)
                {
                    if (!File.Exists(b.Path)) { missing++; Notes.Add(b.Name + ": file missing (" + b.Path + ")"); continue; }
                    if (b.KnownRefused && b.Source == "bz") { strip.Add(b); continue; }
                    direct.Add(new KeyValuePair<SnowfoxCatalog.Bundle, AssetBundleCreateRequest>(b, AssetBundle.LoadFromFileAsync(b.Path)));
                }
                foreach (var kv in direct)
                {
                    if (!kv.Value.isDone) yield return kv.Value;
                    var ab = kv.Value.assetBundle;
                    if (ab != null) { opened[kv.Key.Path] = ab; continue; }
                    string why;
                    lock (refusals) refusals.TryGetValue(Path.GetFileName(kv.Key.Path), out why);
                    if (why != null && why.IndexOf("same files is already loaded", StringComparison.OrdinalIgnoreCase) >= 0) alreadyOpen++;
                    else if (why != null && why.IndexOf("not compatible", StringComparison.OrdinalIgnoreCase) >= 0) strip.Add(kv.Key);
                    else { failedOpen++; Notes.Add(kv.Key.Name + ": not opened (" + (why ?? "no reason captured") + ")"); }
                }
            }
            finally { Application.logMessageReceivedThreaded -= capture; }

            foreach (var b in strip)
            {
                var job = Task.Run(() => BundleScriptStripper.Strip(b.Path));
                while (!job.IsCompleted) yield return null;
                if (job.IsFaulted || job.Result == null)
                {
                    failedOpen++;
                    Notes.Add(b.Name + ": stripping scripts failed: " + (job.Exception?.InnerException ?? job.Exception)?.Message);
                    continue;
                }
                if (job.Result.Bundle == null)
                {
                    // Nothing to strip: open the file as it is.
                    var plain = AssetBundle.LoadFromFileAsync(b.Path);
                    yield return plain;
                    if (plain.assetBundle != null) opened[b.Path] = plain.assetBundle;
                    else { failedOpen++; Notes.Add(b.Name + ": no scripts to strip and Unity refused it: " + job.Result.Report); }
                    continue;
                }
                var mem = AssetBundle.LoadFromMemoryAsync(job.Result.Bundle);
                yield return mem;
                if (mem.assetBundle != null)
                {
                    opened[b.Path] = mem.assetBundle;
                    stripped++;
                    Notes.Add(b.Name + ": opened a copy without BZ scripts (" + job.Result.Report + ")");
                }
                else { failedOpen++; Notes.Add(b.Name + ": Unity refused the stripped copy too (" + job.Result.Report + ")"); }
            }
            Notes.Add($"bundles: {files.Count} needed, {opened.Count} opened ({stripped} stripped), {alreadyOpen} already open elsewhere, " +
                      $"{missing} missing, {failedOpen} failed; sources: " +
                      string.Join(", ", files.GroupBy(f => f.Source).Select(g => g.Key + " " + g.Count()).ToArray()));

            // 4. load each prefab and build its clean template
            try
            {
                foreach (var e in catalog.Entries.Values)
                {
                    AssetBundle host = null;
                    string assetName = e.AssetInternalId;
                    foreach (var b in e.Bundles)
                    {
                        if (!opened.TryGetValue(b.Path, out var ab) || ab.isStreamedSceneAssetBundle) continue;
                        if (ab.Contains(assetName)) { host = ab; break; }
                    }
                    if (host == null)
                    {
                        var tail = "/" + Path.GetFileName(assetName).ToLowerInvariant();
                        foreach (var ab in opened.Values)
                        {
                            if (ab.isStreamedSceneAssetBundle) continue;
                            var hit = ab.GetAllAssetNames().FirstOrDefault(n => n.EndsWith(tail, StringComparison.Ordinal));
                            if (hit != null) { host = ab; assetName = hit; break; }
                        }
                    }
                    if (host == null) { Notes.Add(e.Key + ": FAILED, no opened bundle contains " + e.AssetInternalId); continue; }
                    var req = host.LoadAssetAsync<GameObject>(assetName);
                    yield return req;
                    var prefab = req.asset as GameObject;
                    if (prefab == null) { Notes.Add(e.Key + ": FAILED, did not load as a GameObject"); continue; }
                    var report = new List<string>();
                    var clean = BuildCleanCopy(prefab, shaders, report);
                    clean.name = "Template " + Path.GetFileNameWithoutExtension(assetName);
                    Templates[e.Key] = clean;
                    Notes.Add(e.Key + ": " + string.Join("; ", report.ToArray()));
                    yield return null;
                }
            }
            finally
            {
                foreach (var ab in opened.Values)
                {
                    try { if (ab != null) ab.Unload(false); } catch (Exception ex) { Notes.Add("closing a bundle failed: " + ex.Message); }
                }
            }

            Finish(t0, keys.Count + viaAa.Count);
        }

        private static readonly List<UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle<GameObject>> KeptHandles =
            new List<UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle<GameObject>>();

        private static bool HasAddressablesKey(string key)
        {
            try
            {
                foreach (var l in UnityEngine.AddressableAssets.Addressables.ResourceLocators)
                    if (l.Locate(key, typeof(GameObject), out var locs) && locs != null && locs.Count > 0) return true;
            }
            catch { }
            return false;
        }

        private static void Finish(float t0, int wanted)
        {
            float dt = Time.realtimeSinceStartup - t0;
            bool ok = Templates.ContainsKey(Snowfox.HoverbikeKey);
            Current = ok ? State.Done : State.Failed;
            Summary = (ok ? "model loaded" : "model FAILED") + $" ({Templates.Count}/{wanted} prefabs, {dt:F1} s" +
                      (Snowfox.WantPadModel ? ", Hoverpad model " + (Templates.ContainsKey(Snowfox.HoverpadKey) ? "loaded" : "MISSING (stand-in pad)") : "") + ")";
            Plugin.Log.LogInfo("Snowfox: " + Summary);
            foreach (var n in Notes) Plugin.Log.LogInfo("  Snowfox: " + n);
        }

        private static void Fail(string why)
        {
            Current = State.Failed;
            Summary = "model FAILED: " + why;
            Plugin.Log.LogWarning("Snowfox: " + Summary);
        }

        // ---------- clean copy ----------

        /// <summary>Children of BZ's Hoverbike that only BZ scripts used (remote, storage, HUD canvases, triggers, FX).</summary>
        private static readonly HashSet<string> DropNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Equipped", "Storage", "HUD", "NamePlate", "FX", "HoloEmitters", "UpgradeConsole", "PickupableTrigger",
            "PowerUpTrigger", "EnterTrigger", "EngineRpmSFX", "ToggleLights", "UpgradeModuleRoot", "x_FakeVolumletricLight",
            "GameObject",
        };

        private static GameObject BuildCleanCopy(GameObject source, Dictionary<string, Shader> shaders, List<string> report)
        {
            var copy = UnityEngine.Object.Instantiate(source, Snowfox.Holder.transform, false);
            copy.name = source.name;
            copy.transform.localPosition = Vector3.zero;
            copy.transform.localRotation = Quaternion.identity;
            copy.transform.localScale = Vector3.one;

            int droppedObjects = 0;
            foreach (var t in copy.GetComponentsInChildren<Transform>(true).ToArray())
            {
                // None of these names is used by a bone of BZ's rig (checked offline against the prefab).
                if (t == null || t == copy.transform || !DropNames.Contains(t.name)) continue;
                UnityEngine.Object.DestroyImmediate(t.gameObject);
                droppedObjects++;
            }

            var dropped = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var kept = new SortedDictionary<string, int>(StringComparer.Ordinal);
            int missingScripts = 0;
            // Remove components nothing else still needs first ([RequireComponent] on a remaining component of
            // the same GameObject), so Unity never refuses a removal. Converted bundles keep SN scripts
            // (LiveMixin, EnergyMixin, FMOD emitters...): they go too, since the copy sits under the inactive
            // holder their Awake never ran.
            var pending = copy.GetComponentsInChildren<Component>(true).Where(c => c != null && !Keep(c)).ToList();
            for (int pass = 0; pass < 8 && pending.Count > 0; pass++)
            {
                var next = new List<Component>();
                foreach (var c in pending)
                {
                    if (c == null) continue;
                    if (IsRequiredByOther(c)) { next.Add(c); continue; }
                    var n = c.GetType().Name;
                    try { UnityEngine.Object.DestroyImmediate(c); } catch { }
                    Bump(dropped, n);
                }
                if (next.Count == pending.Count) break;
                pending = next;
            }
            var converted = new Dictionary<Material, Material>();
            var decisions = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var c in copy.GetComponentsInChildren<Component>(true))
            {
                if (c == null) { missingScripts++; continue; }
                if (c is Transform) continue;
                Bump(kept, c.GetType().Name);
                if (c is Renderer r) r.sharedMaterials = r.sharedMaterials.Select(m => Convert(m, shaders, converted, decisions)).ToArray();
                if (c is Animator a) a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }
            report.Add($"{copy.GetComponentsInChildren<Transform>(true).Length} objects ({droppedObjects} helper objects dropped)");
            report.Add("kept " + Join(kept));
            report.Add("dropped " + Join(dropped));
            if (missingScripts > 0) report.Add($"{missingScripts} missing scripts");
            report.Add("materials: " + converted.Count + " (" + string.Join(", ", decisions.Select(kv => kv.Key + " -> " + kv.Value).ToArray()) + ")");
            return copy;
        }

        private static bool IsRequiredByOther(Component c)
        {
            var type = c.GetType();
            foreach (var other in c.GetComponents<Component>())
            {
                if (other == null || other == c) continue;
                foreach (RequireComponent rq in other.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                {
                    if ((rq.m_Type0 != null && rq.m_Type0.IsAssignableFrom(type)) ||
                        (rq.m_Type1 != null && rq.m_Type1.IsAssignableFrom(type)) ||
                        (rq.m_Type2 != null && rq.m_Type2.IsAssignableFrom(type)))
                        return true;
                }
            }
            return false;
        }

        private static bool Keep(Component c)
        {
            return c is Transform || c is MeshFilter || c is MeshRenderer || c is SkinnedMeshRenderer || c is BoxCollider ||
                   c is SphereCollider || c is CapsuleCollider || c is MeshCollider || c is Animator || c is Light || c is LODGroup;
        }

        private static Dictionary<string, Shader> SnapshotShaders()
        {
            var d = new Dictionary<string, Shader>(StringComparer.Ordinal);
            var uber = Shader.Find("MarmosetUBER");
            if (uber != null) d["MarmosetUBER"] = uber;
            foreach (var s in Resources.FindObjectsOfTypeAll<Shader>())
                if (s != null && !string.IsNullOrEmpty(s.name) && !d.ContainsKey(s.name)) d[s.name] = s;
            return d;
        }

        /// <summary>Copy of the material on SN's shader of the same name; MarmosetUBER when the shader is missing.</summary>
        private static Material Convert(Material source, Dictionary<string, Shader> shaders, Dictionary<Material, Material> done,
            SortedDictionary<string, string> decisions)
        {
            if (source == null) return null;
            if (done.TryGetValue(source, out var m)) return m;
            var sh = source.shader;
            string name = sh != null ? sh.name : "<no shader>";
            bool broken = sh == null || name == "Hidden/InternalErrorShader";
            Shader target = null;
            if (!broken && shaders.TryGetValue(name, out var snShader)) { target = snShader; decisions[name] = "SN copy"; }
            else if (broken) { shaders.TryGetValue("MarmosetUBER", out target); decisions[name] = target != null ? "MarmosetUBER" : "no fallback"; }
            else decisions[name] = "kept BZ's";
            var copy = new Material(source) { name = source.name };
            if (target != null && target != sh)
            {
                int queue = source.renderQueue;
                copy.shader = target;
                copy.renderQueue = queue;
            }
            done[source] = copy;
            return copy;
        }

        private static void Bump(SortedDictionary<string, int> d, string k) { d.TryGetValue(k, out var n); d[k] = n + 1; }

        private static string Join(SortedDictionary<string, int> d) =>
            d.Count == 0 ? "nothing" : string.Join(", ", d.Select(kv => kv.Value == 1 ? kv.Key : kv.Key + " x" + kv.Value).ToArray());
    }
}
