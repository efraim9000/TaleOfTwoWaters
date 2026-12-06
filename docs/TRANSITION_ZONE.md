# Transition zone (SN north edge to BZ south shelf)

`tools/build_transition_zone.py` turns the void strip between Subnautica's north rim and Below Zero's southern shelf into a playable band of seabed. Run it after the world grid and entity steps (see FACTS.md, "Run order"). It is standard-library Python and deterministic (`--seed`, default 4546). Use `--dry-run` to write only `reports/transition/`.

## What it writes
Everything goes under `<SN>/BepInEx/plugins/TaleOfTwoWaters/`:
- `world/Build18/CompiledOctreesCache/*.optoctrees`: the band batches only.
- `world/Build18/CellsCache/*.bin`: loot slot cells, merged into the existing files.
- `world/Build18/biomeMap.bin` and `biomes.csv`
- `world/transition_manifest.json`: lists every file written. On the next run, files that run no longer needs are restored or deleted.
- `data/transition/transition_water.json`, `transition_loot.json` and `transition_band.json`

Reports go to `reports/transition/`: the manifest, `transition_heightmap.ppm` (4 m/px) and `transition_heightmap.txt` (64 m/char).

## Method
1. **Band.** The band covers biome-map cells with no terrain between SN's north edge and BZ's south edge, from world x -1732 to 1544 and world z 1056 to 3300, 3.81 km² of generated terrain in total. Two kinds of cells get special treatment:
   - SN's rim cliff, where the edge drops into the void, gets new terrain but keeps its SN biome. Replacement runs per 4 m cell and then per column: walking south from the band edge, every column more than 40 m below the plateau is replaced (`RIM_LIP_DROP`). Without the column pass, deep cliff columns beside the band pulled the seam blend into trenches 50-200 m deep.
   - Deep void pockets beside the band stay as scenery.
2. **Base surface.** The base is a membrane (SOR, 8 m grid) between the two edge profiles:
   - Edges are Dirichlet where terrain touches the band and Neumann where the band meets open void.
   - Near open edges the rim drops away.
   - A broad uplift ("thermocline shelf", up to 170 m) runs through the middle of the band.
3. **Detail.** Hills, masked ridges, three north-south canyons and outcrops on a 110 m grid are added on top. They fade out near the edges.
4. **Seam.** Over the last 16 m the height blends to the smoothed neighbour height, so the step to the matching neighbour is 0.
5. **Encoding.** Trees are rebuilt from the height field with the game's density encoding and collapse rules. The original trees are kept outside the band.
6. **Types.** Block types follow zone u (0 = south, 1 = north): warm, then temperate, then cold, with a steep-slope rock type. Ids come from the SN palette south of world z 2048 and from BZ slot ids north of it.
7. **Biomes.** Three new names, `t2w_transitionWarm` / `Temperate` / `Cold`, by thirds of u. Water is interpolated from SN grassyPlateaus+mountains to BZ EastArctic+WestArctic at 24 / 14 / 6 °C, using SN skies GrassyPlateaus / Dunes / Mountains.
8. **Loot.** Each 32 m cell gets 10 ground slots, 3 open-water slots, and up to 6 rock slots on steep ground. Slot biome values are 20110-20112 (warm), 20120-20122 (temperate) and 20130-20132 (cold).
   - `transition_loot.json` takes warm loot from SN species and cold loot from BZ species, and mixes both at half weight for temperate.
   - BZ prefabs are used only if their bundle is SN-loadable or converted. Shared classIds use their BZ variant id.
   - Excluded: fragments, crates, leviathans, data boxes, penguins.

## Runtime
- `BzWater.Apply` and `BzLoot.Apply` take optional extra files in their usual format. Plugin.cs passes the two transition files when `[World] TransitionZone = true`, which is the default.
- Terrain and biome map are world files and are always used. Turning the switch off only drops the band's water settings and spawns.

## Decoded-octree check
`--check` re-reads the written octrees, without regenerating, and writes `reports/transition/transition_check.json`. A real run also does this.
- **Floating solid.** Columns with more than one solid run above Y_FLOOR, at node sizes 1, 2, 4 and 8. Those are the voxel sizes that clipmap levels 0-3 mesh. BZ's deep filler at -3040 to -2400 m, under an air gap, is ignored.
- **Seam dips.** Notches across the SN rim and the BZ shelf, using the mask edges saved in `transition_band.json`.
- **Test points.** Points verified as open water, 3 m above the decoded seabed: no overhang within 14 m, seabed clear within 3 m.

## Validation (last run)
- Every written file re-parses: 2,088 octree files and 347 cell files.
- Decoded surface vs intended: max 0.14 m.
- Type errors: 0. Invalid biome indices: 0. Water list: 253/254.
- Seam step to the matching neighbour: max 0.0 m over 10,195 columns.
- All seam pairs: p99 11 m. The max of 314 m is a BZ iceberg next to the band edge.
- Interior steps: p99 3.8 m. More than 32 m from any edge: max 7.8 m.
- Floating solid in generated columns at full resolution: 0.
- Coarse LODs only, per 1000 columns: 2.2 / 4.7 / 7.4 at node sizes 2 / 4 / 8. The original terrain around the band has 8.5 / 18 / 24, so this is the game's own downsampling rule.
- SN rim seam dip: p50 8 m, p90 33 m. Before the column pass: p50 68 m, p90 157 m.

## Check in game
- The seams at the SN north rim and at the BZ shelf, and the palette seam at world z 2048.
- The east and west void cliffs.
- Floating or buried SN objects where rim cliffs were replaced.
- Spawns in all three zones.
- Water colour and temperature.
- BZ prefabs spawned through variants.

Test points, south to north: (-416, -366, 1865), (-416, -229, 2125), (-416, -206, 2397), (-416, -242, 2657). Seams: SN rim (-432, -376, 1639), BZ shelf (-416, -230, 2827).

Use Creative mode for these points. In Survival the player drowns at depth, and the respawn unloads the streamed batches, so later points show stale or partial clipmap meshes with no voxel data.
