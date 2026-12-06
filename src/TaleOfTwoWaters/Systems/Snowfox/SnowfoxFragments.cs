using System;
using UnityEngine;

namespace TaleOfTwoWaters.SnowfoxParts
{
    /// <summary>
    /// Below Zero's Snowfox and Hoverpad fragments in the merged world.
    ///
    /// The fragment prefabs come from BZ (BzAddressables) and keep BZ's TechTag values, which Subnautica's TechType
    /// enum does not define: HoverpadFragment = 1157, HoverbikeFragment = 1158. PDAScanner keys its entries by the
    /// TechType value, so scanner entries keyed by these raw values make the BZ fragments scannable without touching
    /// the prefabs. Counts and scan times are BZ's (PDADataV2 in BZ's Main scene, the asset GameDataV2 uses).
    ///
    /// Where they are (served BZ entity cells, offline census 2026-12-06): see docs/FACTS.md "Hoverpad, Snowfox fragments and unlocks".
    /// </summary>
    internal static class SnowfoxFragments
    {
        internal const int BzHoverpadFragment = 1157, BzHoverbikeFragment = 1158;
        internal static TechType HoverpadFragment => (TechType)BzHoverpadFragment;
        internal static TechType HoverbikeFragment => (TechType)BzHoverbikeFragment;

        // BZ PDADataV2 scanner entries.
        internal const int HoverbikeFragmentsTotal = 3, HoverpadFragmentsTotal = 1;
        internal const float HoverbikeScanTime = 3f, HoverpadScanTime = 4f;
        internal const bool HoverbikeDestroyAfterScan = true, HoverpadDestroyAfterScan = false;

        /// <summary>BZ prefabs.db classIds (BZ-only, no variant ids needed).</summary>
        internal static readonly string[][] ClassIds =
        {
            new[] { "03f2110a-0a68-4b1f-bb96-894ce861061f", "HoverBike_Fragment" },
            new[] { "2f1f44ca-5a02-4052-ad01-e2f7ba93670e", "HoverBike_Fragment_01" },
            new[] { "29318a77-f259-4bad-ad69-e8f3ca99c001", "HoverBike_Fragment_02" },
            new[] { "cefc1498-0a4a-41d6-97f9-fd1a3f699b7f", "HoverBike_Fragment_03" },
            new[] { "2168257e-2533-403f-8b3a-a3bef63adaf9", "Hoverpad_Fragmment" },
            new[] { "3a4de01c-de30-4721-884d-289927a60f7e", "Alterra_GlacialBasin_CrashSite_01 (holds HoverBike_Fragment_03)" },
            new[] { "8b20736d-0184-454c-b555-3584422521ea", "Alterra_GlacialBasin_CrashSite_02 (holds HoverBike_Fragment_02)" },
            new[] { "bcdce682-1dbd-413f-85a3-0db01cde20c8", "Alterra_GlacialBasin_CrashSite_03 (holds HoverBike_Fragment_01)" },
        };

        /// <summary>Fragments placed directly in the served BZ cells (SN-world coordinates, z already shifted).</summary>
        internal static readonly (string what, Vector3 pos)[] Placed =
        {
            ("Hoverpad fragment", new Vector3(-1194.5f, 16.2f, 3448.7f)),
            ("Hoverpad fragment", new Vector3(-1194.3f, 16.2f, 3482.8f)),
            ("Snowfox fragment (HoverBike_Fragment_02)", new Vector3(-1162.8f, 17.6f, 3445.0f)),
        };

        /// <summary>BZ loot biome GlacialBasin_BikeCrashSite (4509): 46 slots in the served cells, x -1495..-983,
        /// z 3017..3585. Each slot rolls one crash site (CrashSite_01 15 %, _02 30 %, _03 30 %), each with one
        /// Snowfox fragment.</summary>
        internal const int CrashSiteBiome = 4509, CrashSiteSlots = 46;
        internal static readonly Vector3 CrashSiteExample = new Vector3(-1170.6f, 6.2f, 3082.0f);
        internal static readonly Vector3 HoverbikeBase = new Vector3(-1180.6f, 18.1f, 3441.7f);

        /// <summary>"k/n" progress of a fragment entry ("n/n (complete)" once its blueprint is unlocked by scanning).</summary>
        internal static string Progress(TechType key, int total)
        {
            try
            {
                if (PDAScanner.ContainsCompleteEntry(key)) return $"{total}/{total} complete";
                if (PDAScanner.GetPartialEntryByKey(key, out var e) && e != null) return $"{e.unlocked}/{total}";
                return $"0/{total}";
            }
            catch (Exception) { return "?/" + total; }
        }

        internal static bool EntryRegistered(TechType key)
        {
            try { return PDAScanner.GetEntryData(key) != null; }
            catch (Exception) { return false; }
        }

        internal static string Known(TechType t)
        {
            if (t == TechType.None) return "n/a";
            try { return KnownTech.Contains(t) ? "unlocked" : "locked"; }
            catch (Exception) { return "?"; }
        }

        /// <summary>Count of TechTag objects of both fragment types within range (world census).</summary>
        internal static void Census(Vector3 around, float range, out int bike, out int pad, out float nearest)
        {
            bike = pad = 0;
            nearest = float.MaxValue;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<TechTag>())
            {
                if (t == null) continue;
                int v = (int)t.type;
                if (v != BzHoverbikeFragment && v != BzHoverpadFragment) continue;
                float d = Vector3.Distance(t.transform.position, around);
                if (d > range) continue;
                if (v == BzHoverbikeFragment) bike++; else pad++;
                nearest = Mathf.Min(nearest, d);
            }
        }
    }
}
