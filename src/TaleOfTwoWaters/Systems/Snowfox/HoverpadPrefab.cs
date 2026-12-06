using System.Collections.Generic;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Turns BZ's Hoverpad template (meshes, renderers, colliders and animator only; SnowfoxAssets strips BZ's
    /// scripts) into a Subnautica buildable: PrefabIdentifier, TechTag, LargeWorldEntity, SkyApplier,
    /// ConstructableBounds, our HoverpadController and a terminal hand target. The Constructable itself is added
    /// by SnowfoxNautilus (it needs Nautilus' ghost material).
    ///
    /// BZ hierarchy used (hoverpad.prefab, read offline): AnimatedMesh (Animator; the model), AnimatedMesh/AttachPoint
    /// (where the docked bike sits), BikeSpawnPoint, BuildTerminal, exit (where the rider steps off), Collision
    /// (solid boxes incl. ramps). BZ's trigger volumes (BikeTrigger, Unpark*Trigger, BikeShowroomTrigger) are
    /// removed; HoverpadController checks the dock area itself. Without the BZ model a plain stand-in pad is built.
    /// </summary>
    internal static class HoverpadPrefab
    {
        internal static string LastBuild = "";

        internal static GameObject Build(out GameObject model)
        {
            GameObject root;
            bool fromBz = SnowfoxAssets.TryGetTemplate(Snowfox.HoverpadKey, out var template);
            if (fromBz)
            {
                root = Object.Instantiate(template, Snowfox.Holder.transform, false);
            }
            else
            {
                Plugin.Log.LogWarning("Snowfox: no Hoverpad model (" + SnowfoxAssets.Summary + "); building a stand-in pad");
                root = StandIn();
            }
            root.name = Snowfox.HoverpadClassId;
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;

            int solid = 0, removedTriggers = 0;
            foreach (var c in root.GetComponentsInChildren<Collider>(true))
            {
                if (c.isTrigger) { Object.DestroyImmediate(c); removedTriggers++; continue; }
                c.gameObject.layer = 0;
                solid++;
            }

            model = SnowfoxPrefab.FindChild(root.transform, "AnimatedMesh")?.gameObject;
            if (model == null)
            {
                var r = root.GetComponentInChildren<Renderer>(true);
                model = r != null ? r.gameObject : root;
            }

            Ensure(root, "AttachPoint", model.transform, new Vector3(0f, 0.65f, -0.1f));
            Ensure(root, "BikeSpawnPoint", root.transform, new Vector3(0f, 1.46f, 0f));
            Ensure(root, "exit", root.transform, new Vector3(-2.12f, 1.85f, 0f));
            var terminal = Ensure(root, "BuildTerminal", root.transform, new Vector3(0f, 0.17f, 2.52f));

            // Terminal hand target: a trigger box over BZ's terminal screen (GUIHand targets triggers on non-Trigger layers).
            var use = new GameObject("HoverpadTerminalUse");
            use.layer = LayerID.Useable; // SN Targeting accepts triggers only on Useable (fix 2026-12-06: terminal was unclickable)
            use.transform.SetParent(terminal, false);
            use.transform.localPosition = new Vector3(0f, 0.8f, 0f);
            var box = use.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.size = new Vector3(1.4f, 1.6f, 0.9f);
            terminal.gameObject.AddComponent<HoverpadTerminal>();

            var pi = root.AddComponent<PrefabIdentifier>();
            pi.ClassId = Snowfox.HoverpadClassId;
            if (Snowfox.HoverpadTechType != TechType.None) root.AddComponent<TechTag>().type = Snowfox.HoverpadTechType;
            root.AddComponent<LargeWorldEntity>().cellLevel = LargeWorldEntity.CellLevel.Global; // BZ WorldEntityInfo cellLevel 100

            var renderers = root.GetComponentsInChildren<Renderer>(true);
            var sky = root.AddComponent<SkyApplier>();
            sky.renderers = renderers;
            sky.anchorSky = Skies.Auto;

            // Placement bounds from the meshes, in root space (Renderer.bounds is empty while the holder is inactive).
            var b = new Bounds(Vector3.zero, Vector3.zero);
            bool any = false;
            var toRoot = root.transform.worldToLocalMatrix;
            foreach (var r in renderers)
            {
                Mesh mesh = r is SkinnedMeshRenderer smr ? smr.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh;
                if (mesh == null) continue;
                var mb = mesh.bounds;
                var m = toRoot * r.transform.localToWorldMatrix;
                for (int i = 0; i < 8; i++)
                {
                    var corner = mb.center + Vector3.Scale(mb.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    var p = m.MultiplyPoint3x4(corner);
                    if (!any) { b = new Bounds(p, Vector3.zero); any = true; } else b.Encapsulate(p);
                }
            }
            if (!any || b.size.sqrMagnitude < 0.01f) b = new Bounds(new Vector3(0f, 0.5f, 0.5f), new Vector3(3.5f, 1f, 5f));
            var cb = root.AddComponent<ConstructableBounds>();
            cb.bounds = new OrientedBounds(b.center, Quaternion.identity, b.extents * 0.9f);

            root.AddComponent<HoverpadController>();
            LastBuild = $"{(fromBz ? "BZ model" : "stand-in model")}, {renderers.Length} renderers, {solid} colliders ({removedTriggers} BZ triggers removed), " +
                        $"bounds {b.size.ToString("F1")}, model '{model.name}'";
            return root;
        }

        private static Transform Ensure(GameObject root, string name, Transform parent, Vector3 local)
        {
            var t = SnowfoxPrefab.FindChild(root.transform, name);
            if (t != null) return t;
            t = new GameObject(name).transform;
            t.SetParent(parent, false);
            t.localPosition = local;
            return t;
        }

        /// <summary>A flat pad with a terminal post, for when the BZ model can't load.</summary>
        private static GameObject StandIn()
        {
            var root = new GameObject("Hoverpad");
            root.transform.SetParent(Snowfox.Holder.transform, false);
            var model = new GameObject("AnimatedMesh");
            model.transform.SetParent(root.transform, false);
            model.transform.localPosition = new Vector3(0f, 0.19f, 0f);
            var shader = Shader.Find("MarmosetUBER");
            var mat = shader != null ? new Material(shader) : null;
            if (mat != null) mat.color = new Color(0.75f, 0.78f, 0.8f);
            var parts = new List<(PrimitiveType, Vector3, Vector3)>
            {
                (PrimitiveType.Cylinder, new Vector3(0f, 0f, 0f), new Vector3(3.6f, 0.2f, 4.4f)),
                (PrimitiveType.Cube, new Vector3(0f, 0.6f, 2.5f), new Vector3(0.6f, 1.2f, 0.25f)),
            };
            foreach (var (type, pos, scale) in parts)
            {
                var p = GameObject.CreatePrimitive(type);
                p.transform.SetParent(model.transform, false);
                p.transform.localPosition = pos;
                p.transform.localScale = scale;
                var col = p.GetComponent<Collider>();
                if (col != null) Object.DestroyImmediate(col);
                if (mat != null) p.GetComponent<Renderer>().sharedMaterial = mat;
            }
            var collision = new GameObject("Collision");
            collision.transform.SetParent(root.transform, false);
            var box = collision.AddComponent<BoxCollider>();
            box.center = new Vector3(0f, 0.19f, 0f);
            box.size = new Vector3(3.6f, 0.4f, 4.4f);
            return root;
        }
    }
}
