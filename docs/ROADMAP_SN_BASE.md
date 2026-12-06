# Roadmap — Subnautica-base restart

Based on `HANDOFF_BZ_BASE.md` and `FACTS.md`. Subnautica is the base game, so the crater half is native. All the work goes into bringing the Below Zero half in.

## What carries over / what's dropped

- **Carries over unchanged:** `FileIoPatches`/`OctreeRedirect` (same file APIs in both games), `IoTrace`, `WorldProbe`, `AutoTest` (needs SN intro hooks), and the stdlib tools (`unity_bundle.py`, `unity_assets.py`, `octree_stats.py`, `inventory.py`, `prepare_*_bundles.py`).
- **Mirrored (roles swapped):** `SnAddressables` → `BzAddressables` (BZ catalog is **binary**, so decode it rather than reading JSON), `SnLoot` → `BzLoot`, `entity_census.py`, `script_hashes.py`.
- **Not needed on SN base:** `SnPalette` (SN's own palette), `LifepodStart`/`SnStartExport` (SN's start is native), `WorldDataFilter`/`SceneryFilter` for hiding BZ (becomes the reverse: placing BZ data), `WeatherOverride` (becomes the weather *port*).
- **Expected wins:** BZ's palette uses only the capping shader, which SN has. BZ entity cells use the same protobuf version, so they should load in SN unchanged.

## Order

### 1. Grid expansion test (decides whether the merged map can exist)
Both worlds fill the full 26×20×26 grid at the same coordinates, and SN terrain spans all of x/z, so **there is no free space**. The world has to grow.
- Serve a modified `index.txt` through the existing file hooks, e.g. `4096 3200 8192` / `128 100 256` (z doubled).
- Check: `LargeWorldStreamer` allocates 26×20×52; overlay batches with z ≥ 26 load; behavior of the biome map, clipmap, map/pings, void/world edge, save/load.
- **Done when** an overlay batch at z ≥ 26 renders with collision and survives save/load.

### 2. Measure the bundle problem in this direction
- `script_hashes.py` with roles swapped: BZ bundles vs SN classes.
- Output: count of refused BZ bundles, top blocking classes, BZ classes missing from SN entirely.

### 3. BZ catalog → SN locator
- Decode BZ's binary `catalog.json` (`ContentCatalogData.Deserialize(BinaryReader)`, study it in the decompile) offline into a mod-owned file, then build `ResourceLocationBase` entries in SN (`SnAddressables.BuildSnLocator` in reverse).
- Reuse SN's own location for bundles with identical CABs (the `prepare_sn_bundles.py` method). Loading the same CAB twice fails.

### 4. Bundle converter, with script retargeting
Converter as specified in HANDOFF §3.1, plus one change for this direction:
- For BZ classes **with an SN equivalent**: re-serialize to SN's layout and write SN's hash.
- For BZ classes **missing in SN**: re-point the MonoScript reference to the mod's own assembly (e.g. `TaleOfTwoWaters.Ports.SeaTruckSegment`), where the ported class lives, and write *that* class's layout hash. Porting BZ systems and loading BZ prefabs become one pipeline.
- **Early check:** confirm that Subnautica resolves scripts from a BepInEx-loaded assembly in a bundle. This works in other Unity 2019.4 BepInEx games (e.g. Risk of Rain 2 / ThunderKit), but test one bundle before building on it.
- First target: one passive BZ creature end to end.

### 5. Palette merge + placement
- SN terrain uses 209 of 255 slots, which leaves about 46 (empty slots plus palette entries the terrain never uses). BZ terrain uses 111.
- Offline: rank BZ types by leaf usage (`octree_stats.py`), fold visually identical ones (`IsVisuallySame` / `CreateTypeConversionTable` logic), merge transition types, map the long tail to the nearest kept type, then rewrite type bytes while shifting BZ octrees into the new area.
- Shift BZ entity cells, batch objects and the biome map by the same offset. Add BZ biome water settings (from BZ's Main scene) to SN's `WaterBiomeManager` at runtime.
- Fallback if 46 slots aren't enough: a per-region palette (requires patching the mesher).

### 6. AutoTest on SN
Port it early (SN intro / "press any button" equivalent, lifepod hooks) so every step above can be checked unattended.

### Then: Below Zero systems as modules
Temperature/cold → land & surface → weather by region (the crater stays tropical) → Seatruck → Snowfox → BZ creatures. Each one is a ported class set in the mod assembly, which the converter binds BZ prefabs to.
