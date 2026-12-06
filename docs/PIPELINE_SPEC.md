# Tale of Two Waters — Pipeline Specification

The pipeline turns **the user's two installs** into **mod-owned data** that the plugin loads inside **Subnautica (the base game)**. Tools only read the games. Everything they produce lives in the plugin folder and can be rebuilt at any time.

```
 Subnautica install ─┐                               ┌─> plugins/TaleOfTwoWaters/data/...
                     ├─> tools (discover / convert) ─┤
 Below Zero install ─┘                               └─> manifests (inputs, params, hashes)
                                                              │
                                     Subnautica + plugin  <───┘  (runtime redirect / injection)
```

## Background: how both games store the world (to be confirmed in Stage 0)

Both games share a world streaming design:

- **Batches**: the world is a 3D grid of cubic batches, each `blocksPerBatch` voxels wide. A batch is addressed by integer `(x, y, z)`. World position = `land origin + batch * batchSize`.
- **Terrain**: per-batch voxel octrees in `StreamingAssets/.../CompiledOctreesCache/compiled-batch-x-y-z.optoctrees`. Meshes are built at runtime from these files.
- **Entities**: per-batch cell files (plants, resources, wrecks, creature spawners) that reference prefabs by ClassId.
- **Biomes/atmosphere**: a biome lookup over world space, plus per-biome water and sky settings.
- **Save slots** keep their own copies of modified terrain and cells, and those take priority over shipped data.

Every item above is a working assumption. Stage 0 turns them into verified facts, written in `docs/FACTS.md` with the source (decompiled class/method or trace evidence).

---

## Stage 0 — Discovery

| | |
|---|---|
| **Input** | Both installs |
| **Tools** | `tools/inventory.py`, plugin `TraceIo` + probe (F9) in both games, `ilspycmd` decompile (local only) |
| **Output** | `reports/inventory.md/json`, `io_trace.txt`, `probe_BelowZero.txt`, `probe_Subnautica.txt`, `docs/FACTS.md` |
| **Accept when** | We know: Unity versions, file layout and naming for terrain and entity cells, header compatibility, batch size, grid dimensions and land origin for both games, and which code path opens terrain files. |

## Stage T1 — Terrain overlay (PoC #1)

| | |
|---|---|
| **Input** | BZ octree batches selected by center + radius. Target SN batch center. |
| **Tool** | `tools/build_terrain_overlay.py` → `overlay/` + `overlay_manifest.json` + `warp_target.txt` |
| **Runtime** | `OctreeRedirect`: when SN opens a shipped octree file and the overlay has a file with the same name, it's served from the overlay. Hooked at `FileStream`/`File.Exists`/`Directory.*` level, with an optional named game method. |
| **Accept when** | Recognizable BZ terrain (e.g. the area around Robin's drop pod) renders and has collision in SN at the target, on a new save. No errors in the log. Vanilla behavior returns when Mode=Off. |
| **Known limits** | SN entities in replaced batches stay (they float or get buried). Lighting and biome are SN's. Batches outside SN's grid are clipped. |

## Stage T2 — World grid expansion

- Patch the streamer's grid dimensions (and any arrays sized from them) so the world is `BZ grid ∪ SN grid at offset`.
- Overlay files sit in **new** batch coordinates. Nothing in SN gets replaced.
- The crater edge (the void and its Ghost Leviathan spawns) has to open up where the north connection goes.
- Check: octree streaming, entity cell streaming, the map/ping systems, save and load at the new coordinates, and the world-edge/void logic.
- **Accept when** you can swim from SN terrain into BZ terrain without a seam, and save and load on both sides.

## Stage T3 — Atmosphere & biomes

- Extract BZ's biome lookup and biome settings (water color, fog, sky, ambient audio) into mod data.
- Runtime: biome queries for positions inside the BZ region go to BZ data, with offset applied.
- **Accept when** standing in BZ's Arctic Kelp looks like the Arctic Kelp, the biome name shows correctly, and crossing a region boundary blends instead of snapping.

## Stage E1 — Entity cells

- Convert BZ entity cell files to SN's format if they differ, and re-address them to the new coordinates.
- **Port registry** (`data/port_registry.json`): BZ ClassId → one of
  - `native`: SN has an equivalent prefab (e.g. shared resources),
  - `ported`: a mod-built prefab on SN classes that borrows the BZ mesh, materials and audio loaded from the BZ install,
  - `skip`: logged and omitted for now.
- **Accept when** the BZ region has its flora and resources. Every unresolved ClassId is listed in a report.

## Stage A1 — Asset bridge

- Load BZ assets (meshes, textures, materials, audio) from the BZ install inside SN, for example through BZ's Addressables catalog or bundles. Prefabs are never deserialized with BZ scripts. Components are rebuilt on SN classes.
- **Accept when** a single ported BZ object (e.g. a coral, then a Pengwing) appears with correct visuals and no missing-script warnings.

## Stage C1+ — Below Zero systems & creatures

Each system is a separate module with its own config switch and design doc, in dependency order:
1. **Temperature/cold**: body heat, heat sources, cold suit. Needed before any arctic surface is playable.
2. **Land & surface areas**: walking on land and snow, climbing, surface spawns.
3. **Weather**: storms, snow, fog and wind, applied by region (the crater stays tropical).
4. **Seatruck** (with modules) → **Snowfox**.
5. **BZ creatures**: passive fauna → aggressive → leviathans.

Study existing community ports of BZ content to SN first. Reuse with permission, or keep compatible with them.

## Stage W1 — Connecting biomes

- Authoring path for new terrain (voxel edit tooling → our own octree files), new biome definitions, and the Breach through the crater edge.
- Original assets only. These are the mod's own content and *can* be redistributed.

## Stage S1 — Story & progression

Design doc first: protagonist handling, start options, tech tree merge, PDA/encyclopedia merge, the two endings.

## Stage R1 — Installer

- One command (later a GUI): detect both installs → verify game builds → run all stages → write `data/` + top-level `build_manifest.json`.
- Refuse to run when the recorded game build or source hashes don't match. The user rebuilds after game updates.

---

## Data contracts

- All generated data goes under `BepInEx/plugins/TaleOfTwoWaters/` (`overlay/` for PoC, `data/` later).
- Every output folder has a manifest: tool name and version, UTC timestamp, source paths, parameters, file counts, and (from R1 on) source hashes plus game build numbers.
- The plugin reads manifests at startup and logs what it loaded. A mismatched or missing manifest turns off the matching feature.

## Launcher build recipe (2026-12-06)
The authoritative from-scratch run order is `tools/pipeline.json` (26 steps, verified from an empty workspace with the
embeddable Python 3.12.8: output byte-identical to a hand-built plugin folder except timestamps/recorded paths). The
launcher (`src/Launcher`) runs it on the player's machine: it decompiles only BZ's `Assembly-CSharp.dll` (needed by
`extract_bz_crafttree.py` and `extract_bz_creatures.py`) into `workspace/decomp/bz`, runs each step with
`python -X utf8 -u` and cwd = workspace, and reruns a step plus everything after it when the step's `version`, the
games (fingerprint of both `Assembly-CSharp.dll` and Addressables catalogs) or a previous failure says so. When a
tool's output format changes, bump that step's `version` in `pipeline.json`.

The launcher writes only to `BepInEx/plugins/TaleOfTwoWaters/` and `BepInEx/config/`, with one opt-in exception: its
Requirements panel installs Tobey's BepInEx Pack (into the game folder) and Nautilus (into `BepInEx/`) from their
official GitHub releases when the player clicks Install and confirms.
