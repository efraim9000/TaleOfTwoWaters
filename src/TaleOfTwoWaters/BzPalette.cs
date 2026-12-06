using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Builds Below Zero's terrain palette inside Subnautica from data/bz_palette (tools/extract_bz_palette.py)
    /// and publishes it as the region palette for the BZ half (<see cref="RegionPalette"/>).
    ///
    /// Every BZ type uses "UWE/Terrain/Triplanar with Capping", which SN ships too; the shader is taken from a live
    /// SN palette material. Slots BZ doesn't define get BZ's default seabed type, so no slot is null (SN's mesher
    /// indexes the array without null checks). Runs on the main thread from the WorldStreamer.Start prefix,
    /// before any terrain cell is meshed.
    ///
    /// Grass: BZ allows several grass entries per block type (VoxelandBlockGrassType[]), SN only one (flat fields on
    /// VoxelandTypeBase/VoxelandBlockType). Each BZ type with grass gets its densest complete entry: a runtime Mesh
    /// from grass/*.t2wmesh (runtime meshes are readable, so RuntimeInit caches its arrays) and a Material on the BZ
    /// shader if SN has a shader of that name, else on an SN grass shader. Without grass data the types stay
    /// grassless, as before. The other complete entries become grass-only "extra layer" types
    /// (<see cref="ExtraGrass"/>), meshed by <see cref="BzGrassLayers"/>.
    /// </summary>
    internal static class BzPalette
    {
        private const string CappingShader = "UWE/Terrain/Triplanar with Capping";
        private const int DefaultTypeId = 1; // ArcticSeabed_Default
        private static readonly bool PickDensestGrass = true; // false: BZ's first entry
        private static readonly string[] GrassFallbackShaders = { "UWE/SIG Terrain Grass", "UWE/SIG", "MarmosetUBER" };
        private static readonly string[] DetailFallbackShaders = { "UWE/SIG", "UWE/SIG Terrain Grass", "MarmosetUBER" };
        private static VoxelandBlockType[] _built;
        private static string _status = "BzPalette: not built";
        public static string Status
        {
            get => _status + (ExtraGrass != null ? "; " + BzGrassLayers.Status : "");
            set => _status = value;
        }

        /// <summary>Extra grass layers per BZ type number (null where a type has at most one complete entry): grass-only
        /// VoxelandBlockTypes (no terrain material), RuntimeInit'd so their grass arrays are cached. Primary = the
        /// densest entry (on the palette type itself), extras = the other complete entries in BZ order.
        /// Read by <see cref="BzGrassLayers"/> on meshing threads; never mutated after Build.</summary>
        public static VoxelandBlockType[][] ExtraGrass;
        /// <summary>The palette <see cref="ExtraGrass"/> belongs to (the array Build returned).</summary>
        public static VoxelandBlockType[] ExtraGrassPalette;

        public static VoxelandBlockType[] Build(VoxelandBlockType[] host, string dir)
        {
            if (_built != null) return _built; // textures and materials survive returning to the menu
            var sw = Stopwatch.StartNew();
            var json = JObject.Parse(File.ReadAllText(Path.Combine(dir, "palette.json")));
            var texInfo = (JObject)json["textures"];

            Shader shader = null;
            foreach (var t in host)
                if (t?.material?.shader != null && t.material.shader.name == CappingShader) { shader = t.material.shader; break; }
            if (shader == null) shader = Shader.Find(CappingShader);
            if (shader == null) throw new Exception("SN has no '" + CappingShader + "' shader loaded");

            var textures = new Dictionary<string, Texture2D>();
            long texBytes = 0;
            var res = new VoxelandBlockType[256];
            var missing = new HashSet<string>();
            int built = 0;
            var grass = new GrassBuilder(host, dir, json, texInfo, textures);
            var extras = new VoxelandBlockType[256][];
            var map = new TerrainMapper();
            var emissionList = new List<EmissionEntry>();

            foreach (JObject t in json["types"])
            {
                int id = (int)t["id"];
                var jm = t["material"] as JObject;
                if (id <= 0 || id > 255 || jm == null) continue;

                var mat = new Material(shader) { name = "BZ_" + (string)jm["name"] };
                ApplyMaterial(mat, jm, dir, texInfo, textures, ref texBytes, missing, false, false);
                var emission = map.Map(mat, jm, (string)t["name"]);

                var bt = new VoxelandBlockType
                {
                    name = "BZ_" + (string)t["name"],
                    layer = (int)t["layer"],
                    filled = (bool)t["filled"],
                    material = mat,
                    hasGrassAbove = false,
                };
                extras[id] = grass.Apply(bt, t["grasses"] as JArray, ref texBytes);
                if (emission != null) { emission.Type = bt; emissionList.Add(emission); }
                res[id] = bt;
                built++;
            }

            var fill = res[DefaultTypeId];
            if (fill == null) foreach (var t in res) if (t != null) { fill = t; break; }
            if (fill == null) throw new Exception("palette.json has no usable types");
            if (res[0] == null) res[0] = new VoxelandBlockType { name = "Empty", filled = false, material = fill.material };
            for (int i = 1; i < 256; i++) if (res[i] == null) res[i] = fill;

            // RuntimeInit builds opaqueMaterial / alphaTestMat and cachedGloss, and caches the grass mesh arrays.
            // Shared fill slots are initialised once.
            var done = new HashSet<VoxelandBlockType>();
            for (int i = 0; i < 256; i++) if (done.Add(res[i])) res[i].RuntimeInit(i);
            int grassReady = 0;
            foreach (var t in done) if (t.hasGrassAbove && t.grassVerts != null) grassReady++;

            // Extra layers: only for slots that really hold the BZ type they were built for (not shared fill slots)
            // and whose primary grass survived RuntimeInit.
            int extraTypes = 0, extraLayers = 0, extraDropped = 0;
            for (int i = 1; i < 256; i++)
            {
                var list = extras[i];
                if (list == null) continue;
                extras[i] = null;
                if (!res[i].hasGrassAbove || res[i].grassVerts == null) { extraDropped += list.Length; continue; }
                var ok = new List<VoxelandBlockType>();
                foreach (var e in list)
                {
                    e.RuntimeInit(i);
                    if (GrassArraysUsable(e)) ok.Add(e); else extraDropped++;
                }
                if (ok.Count == 0) continue;
                extras[i] = ok.ToArray();
                extraTypes++;
                extraLayers += ok.Count;
            }
            ExtraGrass = extraTypes > 0 ? extras : null;
            ExtraGrassPalette = extraTypes > 0 ? res : null;

            // Day/night emission: RuntimeInit copied the material into opaqueMaterial / alphaTestMat, so drive all three.
            foreach (var e in emissionList)
                e.Materials = new[] { e.Type.material, e.Type.opaqueMaterial, e.Type.alphaTestMat }.Where(x => x != null).ToArray();
            _emission = emissionList.ToArray();
            _emissionLight = -1f;

            _built = res;
            foreach (var p in TerrainMapper.Handled) missing.Remove(p);
            var standardLeftovers = missing.Where(p => Array.IndexOf(TerrainMapper.StandardLeftovers, p) >= 0).ToList();
            foreach (var p in standardLeftovers) missing.Remove(p);
            Status = $"BzPalette: {built} BZ types, {textures.Count} textures ({texBytes >> 20} MiB) in {sw.ElapsedMilliseconds} ms; " +
                     grass.Summary(grassReady) +
                     $"; extra grass layers: {extraLayers} on {extraTypes} types ({extraDropped} dropped)" +
                     "; " + map.Summary(_emission.Length) +
                     (standardLeftovers.Count > 0 ? $"; {standardLeftovers.Count} Standard-shader leftovers ignored" : "") +
                     (missing.Count > 0 ? "; terrain properties the shader lacks: " + string.Join(",", missing) : "");
            Plugin.Log.LogInfo(Status);
            foreach (var line in grass.ShaderLog) Plugin.Log.LogInfo("BzPalette grass shader: " + line);
            return res;
        }

        /// <summary>The grass mesher indexes normals/tangents/UVs for every vertex, so all arrays must match.</summary>
        private static bool GrassArraysUsable(VoxelandBlockType t) =>
            t.hasGrassAbove && t.grassMaterial != null && t.grassVerts != null && t.grassVerts.Length > 0 &&
            t.grassTris != null && t.grassTris.Length > 0 &&
            t.grassNormals != null && t.grassNormals.Length >= t.grassVerts.Length &&
            t.grassTangents != null && t.grassTangents.Length >= t.grassVerts.Length &&
            t.grassUVs != null && t.grassUVs.Length >= t.grassVerts.Length;

        /// <summary>Copies the extracted material record (keywords, queue, tags, textures, floats, colors) onto mat.</summary>
        private static void ApplyMaterial(Material mat, JObject jm, string dir, JObject texInfo, Dictionary<string, Texture2D> textures,
            ref long texBytes, HashSet<string> missing, bool grass, bool mapLayered)
        {
            var kw = ((string)jm["keywords"] ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (kw.Length > 0) mat.shaderKeywords = kw;
            if (grass) // terrain materials keep the shader's queue and tags (verified in game that way)
            {
                if (jm["renderQueue"] != null && (int)jm["renderQueue"] >= 0) mat.renderQueue = (int)jm["renderQueue"];
                if (jm["tags"] is JObject tags)
                    foreach (var p in tags.Properties()) mat.SetOverrideTag(p.Name, (string)p.Value);
            }
            foreach (var p in ((JObject)jm["textures"]).Properties())
            {
                var name = Resolve(mat, p.Name, mapLayered);
                if (name == null) { missing.Add(p.Name); continue; }
                var slot = (JObject)p.Value;
                var key = (string)slot["texture"];
                if (key == null && name != p.Name) continue; // don't clear a mapped slot with an empty layer
                mat.SetTexture(name, key == null ? null : LoadTexture(dir, key, texInfo, textures, ref texBytes));
                mat.SetTextureScale(name, ToVec2(slot["scale"]));
                mat.SetTextureOffset(name, ToVec2(slot["offset"]));
            }
            foreach (var p in ((JObject)jm["floats"]).Properties())
                if (mat.HasProperty(p.Name)) mat.SetFloat(p.Name, (float)p.Value); else missing.Add(p.Name);
            foreach (var p in ((JObject)jm["colors"]).Properties())
            {
                var c = (JArray)p.Value;
                if (mat.HasProperty(p.Name)) mat.SetColor(p.Name, new Color((float)c[0], (float)c[1], (float)c[2], (float)c[3]));
                else missing.Add(p.Name);
            }
        }

        /// <summary>Property name on mat; with mapLayered, BZ "UWE/SIG Layered Triplanar" layer A slots
        /// (_MainTexA, _BumpMapA, _SIGMapA) map to the plain slot names of the fallback shader.</summary>
        private static string Resolve(Material mat, string prop, bool mapLayered)
        {
            if (mat.HasProperty(prop)) return prop;
            if (!mapLayered) return null;
            if (prop == "_MainBumpMap" && mat.HasProperty("_BumpMap")) return null; // layer A's normal map wins
            if (prop.Length > 1 && prop[prop.Length - 1] == 'A')
            {
                var plain = prop.Substring(0, prop.Length - 1);
                if (mat.HasProperty(plain)) return plain;
            }
            return null;
        }

        // ---------------- terrain shader mapping ----------------

        private sealed class EmissionEntry
        {
            public VoxelandBlockType Type;
            public Material[] Materials;
            public float CapDay, CapNight, SideDay, SideNight;
        }

        private static EmissionEntry[] _emission;
        private static float _emissionLight = -1f;

        /// <summary>Day/night terrain emission as BZ's capping shader computes it:
        /// scale = lerp(_X_EmissionScale, _X_EmissionScaleNight, 1 - _UweLocalLightScalar). SN's shader only has the day
        /// properties, so they are rewritten when the light scalar moves. Main thread (BzLighting's uSkyLight postfix).</summary>
        public static void UpdateEmission(float localLight)
        {
            var list = _emission;
            if (list == null || list.Length == 0 || Mathf.Abs(localLight - _emissionLight) < 0.002f) return;
            _emissionLight = localLight;
            float night = 1f - Mathf.Clamp01(localLight);
            foreach (var e in list)
            {
                float cap = Mathf.Lerp(e.CapDay, e.CapNight, night), side = Mathf.Lerp(e.SideDay, e.SideNight, night);
                foreach (var m in e.Materials)
                {
                    if (m == null) continue;
                    m.SetFloat(IdCapEmission, cap);
                    m.SetFloat(IdSideEmission, side);
                }
            }
        }

        public static string EmissionStatus =>
            _emission == null ? "terrain emission: palette not built" :
            $"terrain emission: {_emission.Length} BZ types day/night, light scalar {(_emissionLight < 0f ? "n/a" : _emissionLight.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))}";

        private static readonly int IdCapEmission = Shader.PropertyToID("_CapEmissionScale");
        private static readonly int IdSideEmission = Shader.PropertyToID("_SideEmissionScale");

        /// <summary>
        /// Maps BZ "UWE/Terrain/Triplanar with Capping" materials onto SN's shader of the same name. Both shaders were
        /// disassembled (DX11 programs from SN resources.assets and BZ's shader bundle; see docs/FACTS.md "Terrain
        /// shader"): texture slots, cap/side scales, colours and the cap blend
        /// (side weight = saturate((clamp(1 - (n.y + _CapBorderBlendOffset) * _CapBorderBlendAngle - capAlbedo.a, -1, 1)
        /// + _CapBorderBlendRange) / (2 * _CapBorderBlendRange))) are identical, and SIG channels are the same
        /// (R spec, G emission, B gloss). Differences handled here:
        ///  - BZ's shader is capped only with keyword UWE_CAPPED (toggle _EnableCAPPED); without it the material is plain
        ///    triplanar with the side maps. SN's shader is always capped, so uncapped BZ materials showed their stale cap
        ///    texture (often land_dirt_01, or none) on every top. They get the cap blend forced to "all side"
        ///    (offset -2, angle 5, range 0.5 gives a side weight of 1 for any normal) and the side maps copied into the
        ///    cap slots.
        ///  - BZ smoothness = lerp(_CapGloss, _Gloss, sideWeight) * SIG.b. SN has no _CapGloss; its smoothness (and
        ///    GBuffer occlusion) is the vertex gloss = material _Gloss (VoxelandBlockType.cachedGloss). Capped
        ///    materials get _Gloss = mean of the two.
        ///  - Night emission: see <see cref="UpdateEmission"/>.
        ///  - UWE_FARTERRAIN (cap by height above _GlobalSeaLevel instead of by normal) has no SN equivalent; counted only.
        /// </summary>
        private sealed class TerrainMapper
        {
            public static readonly string[] Handled = { "_CapGloss", "_EnableCAPPED", "_EnableFARTERRAIN", "_CapEmissionScaleNight", "_SideEmissionScaleNight" };
            public static readonly string[] StandardLeftovers =
            {
                "_BumpScale", "_Cutoff", "_DetailNormalMapScale", "_DstBlend", "_GlossMapScale", "_Glossiness", "_GlossyReflections",
                "_Metallic", "_Mode", "_OcclusionStrength", "_Parallax", "_SmoothnessTextureChannel", "_SpecularHighlights", "_SrcBlend",
                "_UVSec", "_EmissionColor", "_EnableCapVertexColor", "_EnableSideVertexColor",
            };

            private int _capped, _uncapped, _far, _glossMerged;
            private readonly List<string> _farNames = new List<string>();

            public EmissionEntry Map(Material mat, JObject jm, string typeName)
            {
                var floats = jm["floats"] as JObject ?? new JObject();
                var colors = jm["colors"] as JObject ?? new JObject();
                var kw = " " + ((string)jm["keywords"] ?? "") + " ";
                bool capped = kw.Contains(" UWE_CAPPED ");
                if (kw.Contains(" UWE_FARTERRAIN ")) { _far++; _farNames.Add(typeName); }

                float gloss = Fl(floats, "_Gloss", 0.5f);
                float sideDay = Fl(floats, "_SideEmissionScale", 1f), sideNight = Fl(floats, "_SideEmissionScaleNight", float.NaN);
                float capDay, capNight;
                if (capped)
                {
                    _capped++;
                    capDay = Fl(floats, "_CapEmissionScale", 1f);
                    capNight = Fl(floats, "_CapEmissionScaleNight", float.NaN);
                    float capGloss = Fl(floats, "_CapGloss", float.NaN);
                    if (!float.IsNaN(capGloss) && Mathf.Abs(capGloss - gloss) > 1e-4f && mat.HasProperty("_Gloss"))
                    {
                        mat.SetFloat("_Gloss", 0.5f * (gloss + capGloss));
                        _glossMerged++;
                    }
                }
                else
                {
                    _uncapped++;
                    CopyTex(mat, "_SideTexture", "_CapTexture");
                    CopyTex(mat, "_SideBumpMap", "_CapBumpMap");
                    CopyTex(mat, "_SideSIGMap", "_CapSIGMap");
                    SetF(mat, "_CapScale", Fl(floats, "_SideScale", 0.1f));
                    SetF(mat, "_CapEmissionScale", sideDay);
                    SetC(mat, "_CapColor", colors["_Color"]);
                    SetC(mat, "_CapSpecColor", colors["_SpecColor"]);
                    SetF(mat, "_CapBorderBlendOffset", -2f);
                    SetF(mat, "_CapBorderBlendAngle", 5f);
                    SetF(mat, "_CapBorderBlendRange", 0.5f);
                    capDay = sideDay;
                    capNight = sideNight;
                }
                if (float.IsNaN(capNight)) capNight = capDay;
                if (float.IsNaN(sideNight)) sideNight = sideDay;
                if (Mathf.Abs(capDay - capNight) < 1e-4f && Mathf.Abs(sideDay - sideNight) < 1e-4f) return null;
                return new EmissionEntry { CapDay = capDay, CapNight = capNight, SideDay = sideDay, SideNight = sideNight };
            }

            public string Summary(int emissionTypes) =>
                $"terrain shader map: {_capped} capped, {_uncapped} uncapped -> side-only (cap blend forced to side, side maps copied to cap slots), " +
                $"{_glossMerged} with _CapGloss merged into _Gloss, {emissionTypes} with day/night emission (driven by BzLighting), " +
                $"{_far} far-terrain (height capping not in SN's shader{(_farNames.Count > 0 ? ": " + string.Join(",", _farNames) : "")})";

            private static float Fl(JObject o, string k, float def) => o[k] != null && o[k].Type != JTokenType.Null ? (float)o[k] : def;

            private static void SetF(Material m, string k, float v) { if (m.HasProperty(k)) m.SetFloat(k, v); }

            private static void SetC(Material m, string k, JToken c)
            {
                if (!(c is JArray a) || a.Count < 4 || !m.HasProperty(k)) return;
                m.SetColor(k, new Color((float)a[0], (float)a[1], (float)a[2], (float)a[3]));
            }

            private static void CopyTex(Material m, string from, string to)
            {
                if (!m.HasProperty(from) || !m.HasProperty(to)) return;
                m.SetTexture(to, m.GetTexture(from));
                m.SetTextureScale(to, m.GetTextureScale(from));
                m.SetTextureOffset(to, m.GetTextureOffset(from));
            }
        }

        private sealed class GrassBuilder
        {
            private readonly string _dir;
            private readonly JObject _meshInfo, _matInfo, _texInfo;
            private readonly Dictionary<string, Texture2D> _textures;
            private readonly Dictionary<string, Shader> _snShaders = new Dictionary<string, Shader>();
            private readonly Dictionary<string, Shader> _shaderCache = new Dictionary<string, Shader>();
            private readonly Dictionary<string, Mesh> _meshes = new Dictionary<string, Mesh>();
            private readonly Dictionary<string, Material> _materials = new Dictionary<string, Material>();
            private readonly HashSet<string> _missingProps = new HashSet<string>();
            private Shader[] _loaded;
            public readonly List<string> ShaderLog = new List<string>();
            private int _types, _multi, _failed, _extraFailed, _fallbacks, _native;

            public GrassBuilder(VoxelandBlockType[] host, string dir, JObject json, JObject texInfo, Dictionary<string, Texture2D> textures)
            {
                _dir = dir;
                _meshInfo = json["grassMeshes"] as JObject;
                _matInfo = json["grassMaterials"] as JObject;
                _texInfo = texInfo;
                _textures = textures;
                // SN's own palette grass shaders (live materials, so the shader is certainly loaded).
                foreach (var t in host)
                {
                    var s = t?.grassMaterial?.shader;
                    if (s != null && !_snShaders.ContainsKey(s.name)) _snShaders[s.name] = s;
                    s = t?.material?.shader;
                    if (s != null && !_snShaders.ContainsKey(s.name)) _snShaders[s.name] = s;
                }
            }

            public bool HasData => _meshInfo != null && _matInfo != null;

            /// <summary>Puts the primary (densest complete) entry on bt and returns grass-only types for the other
            /// complete entries (not yet RuntimeInit'd), or null.</summary>
            public VoxelandBlockType[] Apply(VoxelandBlockType bt, JArray grasses, ref long texBytes)
            {
                if (!HasData || grasses == null || grasses.Count == 0) return null;
                var complete = new List<JObject>();
                JObject pick = null;
                foreach (JObject g in grasses)
                {
                    var mr = (string)g["grassMesh"]?["ref"];
                    var tr = (string)g["grassMaterial"]?["ref"];
                    if (mr == null || tr == null || _meshInfo[mr] == null || _matInfo[tr] == null) continue;
                    complete.Add(g);
                    if (pick == null || (PickDensestGrass && (float)g["grassDensity"] > (float)pick["grassDensity"])) pick = g;
                }
                if (pick == null) return null;
                _types++;
                if (complete.Count > 1) _multi++;
                if (!Fill(bt, pick, ref texBytes)) { _failed++; return null; }

                List<VoxelandBlockType> extra = null;
                int layer = 0;
                foreach (var g in complete)
                {
                    if (ReferenceEquals(g, pick)) continue;
                    layer++;
                    var et = new VoxelandBlockType
                    {
                        name = bt.name + "_grass" + layer,
                        layer = bt.layer,
                        filled = false,
                        material = null, // grass only: RuntimeInit then skips the terrain material copies
                        hasGrassAbove = false,
                    };
                    if (!Fill(et, g, ref texBytes)) { _extraFailed++; continue; }
                    (extra ?? (extra = new List<VoxelandBlockType>())).Add(et);
                }
                return extra?.ToArray();
            }

            private bool Fill(VoxelandBlockType bt, JObject g, ref long texBytes)
            {
                try
                {
                    var mesh = GetMesh((string)g["grassMesh"]["ref"]);
                    var mat = GetMaterial((string)g["grassMaterial"]["ref"], ref texBytes);
                    if (mesh == null || mat == null) return false;
                    bt.grassDensity = (float)g["grassDensity"];
                    bt.grassZUp = (bool)g["grassZUp"];
                    bt.grassJitter = (float)g["grassJitter"];
                    bt.grassMinScale = (float)g["grassMinScale"];
                    bt.grassMaxScale = (float)g["grassMaxScale"];
                    bt.grassMinTilt = (int)g["grassMinTilt"];
                    bt.grassMaxTilt = (int)g["grassMaxTilt"];
                    bt.grassRandomSpin = (bool)g["grassRandomSpin"];
                    bt.perlinGrass = (bool)g["perlinGrass"];
                    bt.perlinPeriod = (float)g["perlinPeriod"];
                    bt.grassMesh = mesh;
                    bt.grassMaterial = mat;
                    bt.hasGrassAbove = true;
                    return true;
                }
                catch (Exception e)
                {
                    bt.hasGrassAbove = false;
                    bt.grassMesh = null;
                    bt.grassMaterial = null;
                    Plugin.Log.LogWarning($"BzPalette: grass for {bt.name}: {e.Message}");
                    return false;
                }
            }

            public string Summary(int ready) =>
                !HasData ? "grass: no data (types stay grassless)" :
                $"grass: {_types} types ({ready} ready, {_multi} had several BZ entries; primary = " +
                $"{(PickDensestGrass ? "densest" : "first")}, the rest are extra layers),{_meshes.Count} meshes, {_materials.Count} materials " +
                $"({_native} on the BZ shader name, {_fallbacks} on a fallback shader), {_failed} failed, {_extraFailed} extra entries failed" +
                (_missingProps.Count > 0 ? "; grass properties the shaders lack: " + string.Join(",", _missingProps) : "");

            private Mesh GetMesh(string key)
            {
                if (_meshes.TryGetValue(key, out var hit)) return hit;
                Mesh mesh = null;
                try
                {
                    var info = (JObject)_meshInfo[key];
                    mesh = ReadT2wMesh(Path.Combine(_dir, "grass", (string)info["file"]), "BZ_" + (string)info["name"]);
                }
                catch (Exception e) { Plugin.Log.LogWarning($"BzPalette: grass mesh {key}: {e.Message}"); mesh = null; }
                _meshes[key] = mesh;
                return mesh;
            }

            private Material GetMaterial(string key, ref long texBytes)
            {
                if (_materials.TryGetValue(key, out var hit)) return hit;
                var jm = (JObject)_matInfo[key];
                var want = (string)jm["shader"] ?? "";
                var shader = FindShader(want, out bool native);
                Material mat = null;
                if (shader != null)
                {
                    mat = new Material(shader) { name = "BZ_" + (string)jm["name"] };
                    ApplyMaterial(mat, jm, _dir, _texInfo, _textures, ref texBytes, _missingProps, true, !native);
                    if (native) _native++; else _fallbacks++;
                }
                _materials[key] = mat;
                return mat;
            }

            private Shader FindShader(string want, out bool native)
            {
                native = true;
                var s = FindByName(want);
                if (s != null) return s;
                native = false;
                var list = want.IndexOf("Triplanar", StringComparison.OrdinalIgnoreCase) >= 0 ? DetailFallbackShaders : GrassFallbackShaders;
                foreach (var n in list)
                {
                    s = FindByName(n);
                    if (s != null) { Log(want, n + " (fallback)"); return s; }
                }
                foreach (var kv in _snShaders)
                    if (kv.Value.name != CappingShader && kv.Value.name != "UWE/Terrain/Triplanar") { Log(want, kv.Key + " (last-resort fallback)"); return kv.Value; }
                Log(want, "none: grass skipped");
                return null;
            }

            private Shader FindByName(string name)
            {
                if (string.IsNullOrEmpty(name)) return null;
                if (_shaderCache.TryGetValue(name, out var hit)) return hit;
                string how = null;
                if (_snShaders.TryGetValue(name, out var s)) how = "SN palette material";
                if (s == null) { s = Shader.Find(name); if (s != null) how = "Shader.Find"; }
                if (s == null)
                {
                    if (_loaded == null) _loaded = Resources.FindObjectsOfTypeAll<Shader>();
                    foreach (var x in _loaded) if (x != null && x.name == name) { s = x; how = "loaded shaders"; break; }
                }
                if (s != null && !s.isSupported) { Log(name, "found but not supported"); s = null; }
                else if (s != null) Log(name, "SN has it (" + how + ")");
                _shaderCache[name] = s;
                return s;
            }

            private void Log(string want, string what)
            {
                var line = $"'{want}' -> {what}";
                if (!ShaderLog.Contains(line)) ShaderLog.Add(line);
            }
        }

        /// <summary>'T2WM' | u32 version=1 | u32 n | u32 indexCount | u32 flags | f32[6] bounds |
        /// f32[3n] pos | f32[3n] normal | f32[4n] tangent | f32[2n] uv0 | i32[indexCount] triangles.</summary>
        private static Mesh ReadT2wMesh(string path, string name)
        {
            var raw = File.ReadAllBytes(path);
            if (raw.Length < 44 || raw[0] != 'T' || raw[1] != '2' || raw[2] != 'W' || raw[3] != 'M' || BitConverter.ToUInt32(raw, 4) != 1)
                throw new InvalidDataException("bad t2wmesh header");
            int n = BitConverter.ToInt32(raw, 8), ni = BitConverter.ToInt32(raw, 12);
            if (n <= 0 || ni <= 0 || ni % 3 != 0 || raw.Length != 44 + n * 48 + ni * 4) throw new InvalidDataException("bad t2wmesh size");
            int p = 44;
            var pos = new Vector3[n]; var nrm = new Vector3[n]; var tan = new Vector4[n]; var uv = new Vector2[n];
            for (int i = 0; i < n; i++, p += 12) pos[i] = new Vector3(F(raw, p), F(raw, p + 4), F(raw, p + 8));
            for (int i = 0; i < n; i++, p += 12) nrm[i] = new Vector3(F(raw, p), F(raw, p + 4), F(raw, p + 8));
            for (int i = 0; i < n; i++, p += 16) tan[i] = new Vector4(F(raw, p), F(raw, p + 4), F(raw, p + 8), F(raw, p + 12));
            for (int i = 0; i < n; i++, p += 8) uv[i] = new Vector2(F(raw, p), F(raw, p + 4));
            var tris = new int[ni];
            for (int i = 0; i < ni; i++, p += 4)
            {
                tris[i] = BitConverter.ToInt32(raw, p);
                if ((uint)tris[i] >= (uint)n) throw new InvalidDataException("t2wmesh index out of range");
            }
            var mesh = new Mesh { name = name };
            if (n > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.vertices = pos;
            mesh.normals = nrm;
            mesh.tangents = tan;
            mesh.uv = uv;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh; // kept readable: VoxelandBlockType.RuntimeInit reads its arrays
        }

        private static float F(byte[] b, int p) => BitConverter.ToSingle(b, p);

        private static Texture2D LoadTexture(string dir, string key, JObject texInfo, Dictionary<string, Texture2D> cache, ref long bytes)
        {
            if (cache.TryGetValue(key, out var hit)) return hit;
            Texture2D tex = null;
            try
            {
                if (texInfo[key] is JObject info)
                {
                    var raw = File.ReadAllBytes(Path.Combine(dir, "textures", (string)info["file"]));
                    // 'T2WT' | u32 version | i32 w,h,format,mips,colorSpace | u32 len | data
                    if (raw.Length < 32 || raw[0] != 'T' || raw[1] != '2' || raw[2] != 'W' || raw[3] != 'T' || BitConverter.ToUInt32(raw, 4) != 1)
                        throw new InvalidDataException("bad t2wtex header");
                    int w = BitConverter.ToInt32(raw, 8), h = BitConverter.ToInt32(raw, 12), fmt = BitConverter.ToInt32(raw, 16);
                    int mips = BitConverter.ToInt32(raw, 20), cs = BitConverter.ToInt32(raw, 24), len = BitConverter.ToInt32(raw, 28);
                    var data = new byte[len];
                    Buffer.BlockCopy(raw, 32, data, 0, len);
                    tex = new Texture2D(w, h, (TextureFormat)fmt, mips, cs == 0) { name = "BZ_" + (string)info["name"] };
                    tex.wrapMode = (TextureWrapMode)(int)info["wrap"];
                    tex.filterMode = (FilterMode)(int)info["filter"];
                    tex.anisoLevel = (int)info["aniso"];
                    tex.LoadRawTextureData(data);
                    tex.Apply(false, true);
                    bytes += len;
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"BzPalette: texture {key}: {e.Message}"); tex = null; }
            cache[key] = tex;
            return tex;
        }

        private static Vector2 ToVec2(JToken t) =>
            t is JArray a && a.Count >= 2 ? new Vector2((float)a[0], (float)a[1]) : Vector2.one;
    }
}
