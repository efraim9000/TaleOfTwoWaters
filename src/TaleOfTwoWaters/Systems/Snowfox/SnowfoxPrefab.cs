using System.Collections.Generic;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Turns the clean BZ model template into a Subnautica object: SN components (Rigidbody, LiveMixin,
    /// EnergyMixin with a battery slot, DealDamageOnImpact, SkyApplier, PrefabIdentifier, TechTag,
    /// LargeWorldEntity) plus our SnowfoxController. Values are BZ's (hoverbike.prefab, read offline):
    /// Rigidbody mass 400 / drag 1 / angular drag 3 / no gravity; LiveMixinData maxHealth 200, weldable;
    /// EnergyMixin default Battery, compatible Battery + Ion Battery; DealDamageOnImpact as BZ's.
    /// </summary>
    internal static class SnowfoxPrefab
    {
        internal static string LastBuild = "";

        /// <summary>A new prefab object under the inactive holder (Awake has not run). Null if the model is missing.</summary>
        internal static GameObject Build()
        {
            if (!SnowfoxAssets.TryGetTemplate(Snowfox.HoverbikeKey, out var template))
            {
                Plugin.Log.LogWarning("Snowfox: no model (" + SnowfoxAssets.Summary + ")");
                return null;
            }
            var root = Object.Instantiate(template, Snowfox.Holder.transform, false);
            root.name = Snowfox.ClassId;
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;
            var notes = new List<string>();

            // Collision objects to Default so they collide with terrain (layer 30) and the player; our hover
            // rays skip the bike's own colliders.
            int colliders = 0;
            foreach (var c in root.GetComponentsInChildren<Collider>(true))
            {
                c.gameObject.layer = 0;
                c.isTrigger = false;
                colliders++;
            }

            var rb = root.AddComponent<Rigidbody>();
            rb.mass = SnowfoxController.BzMass;
            rb.drag = SnowfoxController.BzDrag;
            rb.angularDrag = SnowfoxController.BzAngularDrag;
            rb.useGravity = false;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            rb.isKinematic = true; // LateUpdate releases it once the terrain around it is built

            var pi = root.AddComponent<PrefabIdentifier>();
            pi.ClassId = Snowfox.ClassId;
            if (Snowfox.TechType != TechType.None) root.AddComponent<TechTag>().type = Snowfox.TechType;
            root.AddComponent<LargeWorldEntity>().cellLevel = LargeWorldEntity.CellLevel.Global;

            var renderers = root.GetComponentsInChildren<Renderer>(true);
            var sky = root.AddComponent<SkyApplier>();
            sky.renderers = renderers;
            sky.anchorSky = Skies.Auto;

            var data = ScriptableObject.CreateInstance<LiveMixinData>();
            data.name = "SnowfoxLiveMixinData";
            data.maxHealth = SnowfoxController.BzMaxHealth;
            data.weldable = true;
            data.knifeable = true;
            data.destroyOnDeath = false;
            var live = root.AddComponent<LiveMixin>();
            live.data = data;
            live.health = SnowfoxController.BzMaxHealth;

            var slot = FindChild(root.transform, "BatterySlot");
            if (slot == null)
            {
                slot = new GameObject("BatterySlot").transform;
                slot.SetParent(root.transform, false);
            }
            var slotId = slot.gameObject.GetComponent<ChildObjectIdentifier>();
            if (slotId == null) slotId = slot.gameObject.AddComponent<ChildObjectIdentifier>();
            var energy = root.AddComponent<EnergyMixin>();
            energy.storageRoot = slotId;
            energy.defaultBattery = TechType.Battery;
            energy.defaultBatteryCharge = 1f;
            energy.compatibleBatteries = new List<TechType> { TechType.Battery, TechType.PrecursorIonBattery };
            energy.allowBatteryReplacement = true;
            energy.batteryModels = new EnergyMixin.BatteryModels[0];

            var impact = root.AddComponent<DealDamageOnImpact>();
            impact.damageBases = true;
            impact.speedMinimumForSelfDamage = 8f;
            impact.speedMinimumForDamage = 2f;
            impact.affectsEcosystem = true;
            impact.minimumMassForDamage = 5f;
            impact.allowDamageToPlayer = false;
            impact.mirroredSelfDamage = true;
            impact.mirroredSelfDamageFraction = 0.12f;
            impact.capMirrorDamage = -1f;

            // Rider position: BZ parents the player to Attach_Head (a bone). Use a plain child of the root at the
            // bone's bind-pose spot instead, so the animation cannot shake the camera.
            var head = FindChild(root.transform, "Attach_Head");
            var seat = new GameObject("SnowfoxSeat").transform;
            seat.SetParent(root.transform, false);
            Vector3 seatPos = head != null ? root.transform.InverseTransformPoint(head.position) : new Vector3(0f, 0.4f, -0.35f);
            seat.localPosition = seatPos + new Vector3(0f, Snowfox.SeatHeight.Value, -Snowfox.SeatBack.Value);
            seat.localRotation = Quaternion.identity;

            // Hand target volume for clicking the bike (GUIHand targets triggers on non-Trigger layers).
            var use = new GameObject("SnowfoxUse");
            use.transform.SetParent(root.transform, false);
            use.transform.localPosition = new Vector3(0f, 0f, 0f);
            var box = use.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.size = new Vector3(1.2f, 1.0f, 2.2f);

            root.AddComponent<SnowfoxController>();

            var points = FindChild(root.transform, "HoverPoints");
            LastBuild = $"{renderers.Length} renderers, {colliders} colliders, hover points {(points != null ? points.childCount : 0)}, " +
                        $"seat {seat.localPosition.ToString("F2")}{(head == null ? " (Attach_Head missing)" : "")}";
            return root;
        }

        /// <summary>Spawns a working Snowfox in the world (no Nautilus needed). Gives it a full battery.</summary>
        internal static GameObject Spawn(Vector3 position, Quaternion rotation)
        {
            var prefab = Build();
            if (prefab == null) return null;
            var go = Object.Instantiate(prefab, position, rotation);
            go.name = Snowfox.ClassId;
            Object.Destroy(prefab);
            go.SetActive(true);
            try { LargeWorldEntity.Register(go); } catch { }
            var energy = go.GetComponent<EnergyMixin>();
            if (energy != null && !energy.HasItem()) energy.OnCraftEnd(TechType.None); // spawns the default battery
            return go;
        }

        internal static Transform FindChild(Transform root, string name)
        {
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                if (t.name == name) return t;
            return null;
        }
    }
}
