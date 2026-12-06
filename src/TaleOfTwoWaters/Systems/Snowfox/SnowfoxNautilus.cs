using System.Collections;
using System.Runtime.CompilerServices;
using UnityEngine;
#if HAS_NAUTILUS
using Nautilus.Assets;
using Nautilus.Assets.Gadgets;
using Nautilus.Crafting;
using Nautilus.Handlers;
using Nautilus.Utility;
#endif

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Every Nautilus call of the Snowfox module. Only reached when Nautilus is loaded (Snowfox.Apply checks the
    /// chainloader first), so the plugin still loads without it.
    ///
    /// Recipes (BZ resources.assets TextAsset "TechData"): Hoverbike (2006) Magnetite x2, Battery, Lubricant,
    /// Titanium; Hoverpad (8025, buildable) Titanium x2, Wiring Kit. All exist in SN.
    /// Unlocks (BZ PDADataV2): HoverbikeFragment (1158) x3 -> Hoverbike, scan 3 s, destroyed after scan;
    /// HoverpadFragment (1157) x1 -> Hoverpad, scan 4 s, kept. The BZ fragment prefabs carry these raw TechTag
    /// values, so the scanner entries are keyed by them.
    /// </summary>
    internal static class SnowfoxNautilus
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static TechType Register(bool unlockAtStart, bool atVehicleBay)
        {
#if HAS_NAUTILUS
            var info = PrefabInfo.WithTechType(Snowfox.ClassId, "Snowfox",
                "Below Zero's hoverbike. Hovers about two meters over land and water, boosts (sprint) and jumps (jump). Runs on a battery. " +
                "Built at a Hoverpad, which also docks and charges it.",
                "English", unlockAtStart);
            var prefab = new CustomPrefab(info);
            prefab.SetGameObject(new System.Func<IOut<GameObject>, IEnumerator>(Factory));
            var recipe = new RecipeData(
                new Ingredient(TechType.Magnetite, 2),
                new Ingredient(TechType.Battery, 1),
                new Ingredient(TechType.Lubricant, 1),
                new Ingredient(TechType.Titanium, 1));
            var crafting = prefab.SetRecipe(recipe).WithCraftingTime(10f);
            if (atVehicleBay) crafting.WithFabricatorType(CraftTree.Type.Constructor).WithStepsToFabricatorTab("Vehicles");
            prefab.SetPdaGroupCategory(TechGroup.Constructor, TechCategory.Constructor);
            if (!unlockAtStart) prefab.SetUnlock(SnowfoxFragments.HoverbikeFragment, SnowfoxFragments.HoverbikeFragmentsTotal);
            prefab.Register();

            PDAHandler.AddCustomScannerEntry(SnowfoxFragments.HoverbikeFragment, info.TechType, true,
                SnowfoxFragments.HoverbikeFragmentsTotal, SnowfoxFragments.HoverbikeScanTime, SnowfoxFragments.HoverbikeDestroyAfterScan);
            LanguageHandler.SetLanguageLine(SnowfoxFragments.BzHoverbikeFragment.ToString(), "Snowfox Fragment");
            LanguageHandler.SetLanguageLine("Tooltip_" + SnowfoxFragments.BzHoverbikeFragment, "Below Zero Snowfox fragment. Scan 3 to unlock the Snowfox.");
            return info.TechType;
#else
            throw new System.NotSupportedException("built without Nautilus.dll (HAS_NAUTILUS not defined)");
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static TechType RegisterHoverpad(bool unlockAtStart)
        {
#if HAS_NAUTILUS
            var info = PrefabInfo.WithTechType(Snowfox.HoverpadClassId, "Hoverpad",
                "Below Zero's Snowfox dock. Fabricates the Snowfox at its terminal, docks a Snowfox driven slowly onto it, and repairs and recharges it. Build on land.",
                "English", unlockAtStart);
            var prefab = new CustomPrefab(info);
            prefab.SetGameObject(new System.Func<IOut<GameObject>, IEnumerator>(HoverpadFactory));
            prefab.SetRecipe(new RecipeData(new Ingredient(TechType.Titanium, 2), new Ingredient(TechType.WiringKit, 1)));
            prefab.SetPdaGroupCategory(TechGroup.ExteriorModules, TechCategory.ExteriorModule);
            if (!unlockAtStart) prefab.SetUnlock(SnowfoxFragments.HoverpadFragment, SnowfoxFragments.HoverpadFragmentsTotal);
            prefab.Register();

            PDAHandler.AddCustomScannerEntry(SnowfoxFragments.HoverpadFragment, info.TechType, true,
                SnowfoxFragments.HoverpadFragmentsTotal, SnowfoxFragments.HoverpadScanTime, SnowfoxFragments.HoverpadDestroyAfterScan);
            LanguageHandler.SetLanguageLine(SnowfoxFragments.BzHoverpadFragment.ToString(), "Hoverpad Fragment");
            LanguageHandler.SetLanguageLine("Tooltip_" + SnowfoxFragments.BzHoverpadFragment, "Below Zero Hoverpad fragment. Scan it to unlock the Hoverpad.");
            return info.TechType;
#else
            throw new System.NotSupportedException("built without Nautilus.dll (HAS_NAUTILUS not defined)");
#endif
        }

        private static IEnumerator Factory(IOut<GameObject> result)
        {
            yield return SnowfoxAssets.EnsureLoaded();
            result.Set(SnowfoxPrefab.Build());
        }

        private static IEnumerator HoverpadFactory(IOut<GameObject> result)
        {
            yield return SnowfoxAssets.EnsureLoaded();
            var go = HoverpadPrefab.Build(out var model);
#if HAS_NAUTILUS
            AddConstructable(go, model);
#endif
            result.Set(go);
        }

#if HAS_NAUTILUS
        /// <summary>BZ Hoverpad Constructable values (hoverpad.prefab, read offline): outside only, on the ground, not
        /// underwater, kept upright, rotatable, placed 10..20 m away (default 15).</summary>
        private static void AddConstructable(GameObject go, GameObject model)
        {
            var c = PrefabUtils.AddConstructable(go, Snowfox.HoverpadTechType, ConstructableFlags.Outside | ConstructableFlags.Ground | ConstructableFlags.Rotatable, model);
            if (c == null) return;
            c.allowedUnderwater = false;
            c.allowedInBase = false;
            c.allowedInSub = false;
            c.allowedOnConstructables = false;
            c.forceUpright = true;
            c.alignWithSurface = false;
            c.deconstructionAllowed = true;
            c.placeMinDistance = HoverpadController.BzPlaceMinDistance;
            c.placeMaxDistance = HoverpadController.BzPlaceMaxDistance;
            c.placeDefaultDistance = HoverpadController.BzPlaceDefaultDistance;
        }
#endif
    }
}
