# Handoff: Tale of Two Waters (2026-12-06)

**Status: paused.** The project is being restarted with **Subnautica (SN) as the base game** and Below Zero (BZ) content brought into it, instead of the reverse. This note sums up what we learned with BZ as the base, what carries over, and what to watch for after the switch. Detailed, verified facts (class/method names, numbers) are in `docs/FACTS.md`. Read it next.

## 1. What was achieved on the BZ base

All of it is in `src/TaleOfTwoWaters/` behind config switches (`BepInEx/config/taleoftwowaters.core.cfg`). With every feature on, starting in the SN Safe Shallows inside BZ gave:

| Feature | Class | Result |
|---|---|---|
| SN terrain shape | `OctreeRedirect`, `FileIoPatches` | SN `.optoctrees` load unchanged (identical format) |
| SN terrain materials | `SnPalette` + `tools/extract_sn_palette.py` | 229 SN block types injected, no pink. BZ lacks SN's plain triplanar shader, so about half use the capping shader |
| SN lifepod start | `LifepodStart`, `SnStartExport` | BZ supply-drop pod lands at an SN random start point |
| BZ objects hidden | `WorldDataFilter`, `SceneryFilter` | BZ batch objects, entity cells, IceCliffs scenery and story leftovers removed |
| SN biome map | `WorldDataFilter` | `biomeMap.bin` swap: biome reads `safeShallows` |
| SN entity cells | `WorldDataFilter.InitEntityCells` | SN `CellsCache` loads unchanged |
| SN loot and entity infos | `SnLoot` + `tools/extract_sn_loot.py` | SN fish, flora and resources spawn |
| No ice weather / cold | `WeatherOverride` | meteors and snow off, air feels-like at least 25 °C |
| SN Addressables | `SnAddressables` | SN catalog usable in BZ; SN-only wreck spawns with correct materials |
| Automated testing | `AutoTest` + `tools/run_autotest.py` | unattended run, census, screenshots and report in about 85 s |

**Unsolved on the BZ base (the reason to switch):** 865 SN bundles are refused by Unity because their scripts' data layouts differ in BZ (see §3). That covers peepers, reefbacks, hoverfish, brain coral, many corals, Aurora debris and wreck panels. Also open: SN water color and fog (per-biome `WaterBiomeManager` settings live in the scene), and the cold meter still rising underwater.

## 2. Facts that make the SN-base version easier

Both games are the same engine and share most systems. Nearly everything above works the other way round.

- **Same engine version:** Unity 2019.4.36f1 in both. Plugin: BepInEx 5 + HarmonyX, net472.
- **Same world grid:** `index.txt` `4096 3200 4096` / `128 100 128`, land origin (-2048, -3040, -2048), 160-block batches, 26×20×26 batches. **Both worlds occupy the same coordinates.** A merged world must move one of them (see §4).
- **Same terrain file format:** `WorldStreaming/Octree.cs` and `BatchOctrees.cs` are identical. Octree files load in either game unchanged; only the block-type byte means different things (each game's own palette).
- **Same palette size limit:** the block-type byte allows 255 types. SN terrain uses 209 types and BZ terrain 111, so a combined palette needs about 320. BZ terrain in SN needs a reduced or merged type set, or a per-region palette. `Voxeland.CreateTypeConversionTable(from, to)` exists in both games (unused) and may help with remapping.
- **Same palette loading:** SN loads its palette from `Resources` (`resources.assets`), BZ from Addressables. Going the other way, BZ palette prefabs must be read from BZ bundles.
- **Same entity cells:** `CellManager` / `BatchCells` / `EntityCell` are identical, and files are protobuf header version 9, so BZ cells load in SN unchanged. Note: `CellsCache` folder magic differs (BZ `04080a10`, SN `05080910`), yet the files still loaded.
- **Same ids:** `BiomeType` values are identical (BZ keeps all 495 SN names). `TechType`: 791 of SN's 793 names have the same values, and 2 were renamed with unchanged values. BZ adds its own on top. **2547 SN classIds also exist in BZ's `prefabs.db`**, so many prefabs are shared.
- **Same loot/entity databases:** `LootDistributionData.Load("Balance/EntityDistributions")` (JSON TextAsset) and `WorldEntityDatabase` (`Resources/WorldEntities/WorldEntityData`) have the same format in both. `SnLoot` and `extract_sn_loot.py` can be mirrored to add BZ entries.
- **Same biome map format:** `BiomeMapData` is identical in both games.
- **Same file-loading path:** both games read world data with `File.Exists` / `File.OpenRead` / `FileStream`, so `FileIoPatches` path redirection works the same in SN.
- **Same catalog code:** `SerializationUtilities` is identical. **SN's Addressables reads the stock JSON `catalog.json`.** BZ's `catalog.json` is a **custom binary format** (`ContentCatalogData.Deserialize(BinaryReader)` in BZ). To load BZ assets in SN, decode BZ's binary catalog offline into SN's JSON form or build `ResourceLocationBase` entries directly, as `SnAddressables.BuildSnLocator` does in reverse.
- **Shared bundles:** 3515 bundle file names exist in both games but only **1439 are the same build** (same CAB names inside). Never decide by file name. `tools/prepare_sn_bundles.py` makes the list. Loading the same CAB twice fails, so SN-base code must reuse SN's own location for those 1439 bundles (see `FindBzLocation` for the method).
- **Addressables lookup order:** `LoadAssetAsync(key)` takes the first locator that matches. `GetResourceLocations` unions all locators. The ResourceManager caches loads by location object.
- **Start and story:** SN starts with `EscapePod` → `RandomStart` (mask texture in the scene, exported live by `SnStartExport`). That is native in an SN base, so the lifepod work is no longer needed.
- **Climate:** BZ's cold is `BodyTemperature` + `WeatherManager.GetFeelsLikeTemperature` + water temperature. SN has none of it, so on an SN base BZ creatures and items that expect weather or temperature systems may need stubs.

## 3. The main blocker, which applies both ways

Both games' Addressables bundles were **built without type trees**. Each MonoBehaviour type entry in a bundle stores an "old type hash" of the script's serialized layout. On load, Unity compares it with the running game's class, and if **any** script in the bundle differs, the **whole bundle is refused**:

```
The AssetBundle '...' could not be loaded because it references scripts that are not compatible with the currently loaded ones.
```

Measured SN → BZ (`tools/script_hashes.py`): 618 classes same, 309 different, 567 never in a BZ bundle. The same problem will hit **BZ → SN**, probably worse, because BZ code is newer and many BZ classes don't exist in SN at all. Run `script_hashes.py` in the new direction first to measure it.

Options, best first:
1. **Bundle converter (the planned fix, not built).** Rewrite each refused bundle offline:
   - Compute Unity serialization layouts from both games' managed DLLs (a reflection dumper; `tools/LayoutDump/` holds only an empty project).
   - Re-serialize each MonoBehaviour's data from the source layout to the target layout, matching fields by name (`[FormerlySerializedAs]` helps).
   - Write the target game's hash, taken from its own bundles.
   - Drop components whose class doesn't exist in the target game.
   - Write an uncompressed UnityFS bundle into the plugin folder. Set the catalog CRC to 0 for converted bundles (the plugin already does this for `data/sn_aa/bundles/`).
   - Validate by checking that parsing with the source layout consumes each object's exact byte size.
   - Rules learned so far: bools and other small fields are padded to 4 bytes, strings and arrays are aligned to 4 after them, and object references (PPtr) are 12 bytes (int32 file id + int64 path id). Enums are probably stored as their underlying type (unverified). Missing target fields get zero unless defaults are taken from the class constructor.
2. **Alternative:** write the bundles **with** type trees, so Unity adapts by field name itself and keeps constructor defaults. This needs type trees for built-in Unity classes (GameObject, Transform, Mesh, Material...) for 2019.4.36. Neither game ships them; they would need an external type-tree database (e.g. the `classdata.tpk` used by UABE / AssetsTools.NET).
3. **Rebuild prefabs at runtime:** load the meshes, materials and textures (no scripts) and add the target game's own components in code. More work per prefab, but it avoids the hash problem.

Note: bundles whose scripts all match load fine. Many shared props and wreck pieces worked straight away.

## 4. New problems an SN base brings (not yet investigated)

- **Placement:** both maps cover the same 4096×3200×4096 space. BZ terrain must be shifted, which means renaming batch files and moving entity cells, batch objects and the biome map. Alternatively, enlarge the world (`index.txt` sizes and `LargeWorldStreamer` allocation). Neither is verified.
- **Palette merge** (see §2) if both terrains are visible at once.
- **BZ systems missing in SN:** weather (`WeatherManager`), temperature, BZ story and PDA, the Seatruck, and BZ's addressable palette and scenes (BZ also keeps hand-placed scenery in additive scenes like `IceCliffs`).
- **Water look:** per-biome water settings live in the Main scene of each game (`WaterBiomeManager.biomeSettings`, `WaterscapeVolume.Settings` struct identical). BZ biome names need entries added at runtime.

## 5. Tools and how to reuse them

All tools are Python standard library only and read-only on the game installs. They write only into `reports/` or the plugin folder.

| Tool | Purpose | Direction-agnostic? |
|---|---|---|
| `tools/inventory.py` | file inventory of both installs | yes |
| `tools/octree_stats.py` | decode `.optoctrees`, type usage | yes |
| `tools/extract_sn_palette.py` | read palette prefabs from `resources.assets` | SN source; BZ palette is in bundles |
| `tools/unity_assets.py`, `tools/unity_bundle.py` | read `.assets` and UnityFS bundles (LZ4/LZMA), SerializedFile v21 | yes |
| `tools/entity_census.py` | classIds in cells vs each `prefabs.db` | swap roles |
| `tools/extract_sn_loot.py` | loot table + `WorldEntityInfo` export | swap roles |
| `tools/script_hashes.py` | script layout hashes, blocked bundles | swap roles |
| `tools/prepare_sn_bundles.py` | identical-bundle list by CAB names | yes |
| `tools/run_autotest.py` + `AutoTest.cs` | unattended in-game test | needs SN equivalents of the BZ intro and pod hooks |
| `tools/build_terrain_overlay.py` | build an octree overlay folder | yes |

Testing tips:
- Use `--start=x,z` for negative coordinates (argparse).
- BepInEx rewrites the config file, so edit existing keys in place; a duplicate key gets overridden.
- BZ's "press any button" screen is `uGUI_SceneIntro` waiting on `GameInput.AnyKeyDown()`. SN has its own equivalent, which must be found.

## 6. Rules that still apply

- No game files or decompiled code in tracked files. `decomp/`, `reports/` and `overlay/` are git-ignored.
- Write only to `BepInEx/plugins/TaleOfTwoWaters/` and `BepInEx/config/` in either install.
- No throwing, logging or Unity calls inside IO hooks or streaming threads.
- Every hook is applied in `Plugin.Awake` and can be switched off in config.

## 7. Suggested first steps for the SN-base restart

1. Decompile both `Assembly-CSharp.dll` files into `decomp/` again, if they're gone.
2. Run `script_hashes.py` with roles swapped to measure how many BZ bundles SN would refuse. This decides whether the converter (§3.1) is the first milestone.
3. Decode BZ's binary catalog (offline, or at runtime with BZ's `ContentCatalogData.Deserialize` logic studied from the decompile) into SN-loadable locations.
4. Decide the placement strategy (§4) before touching terrain.
5. Port `AutoTest` to SN so every step can be checked unattended.
