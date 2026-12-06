# Tale of Two Waters — Project Guidelines

## 1. Vision

One continuous ocean on planet 4546B. Subnautica's crater (the Safe Shallows down to the Lava Lakes) and Below Zero's Sector Zero (the arctic) become a single world. Between them is a band of new, custom biomes that blends warm crater water into the cold northern seas. The player can swim, drive or pilot from the lifepod all the way to the Arctic without a loading screen.

Like Tale of Two Wastelands, it **requires both games**. Content is read from the player's own installs. The mod ships none of Unknown Worlds' files.

## 2. Core decisions (settled, do not reopen without a written proposal)

| Decision | Choice | Why |
|---|---|---|
| Base game | **Subnautica** | It has the bigger player base and modding community, existing mods that already bring Below Zero content over, and several community expansions. A merge lives on its contributors and players. The cost: Below Zero's systems (temperature, weather, land movement, Seatruck, Snowfox) have to be ported into Subnautica's code. That's the bulk of the engineering, and it's planned as separate, testable modules. |
| Community compatibility | First-class goal | Stay compatible with popular Subnautica mods and community expansions where practical: additive Harmony patches, Nautilus for content, a public API for region/biome queries, and compatibility patches for the big ones. |
| Asset sourcing | Read from the user's installs at runtime or build time | Legal and ethical baseline. It also enforces ownership of both games. |
| Mod framework | BepInEx 5 + HarmonyX, Nautilus where it helps | Community standard for both games. |
| World layout | SN crater to the south, Sector Zero to the north, connecting biomes between them | Fits the lore (same planet, the arctic is a separate region) and matches the concept map. |
| Build model | **Pipeline**: offline tools turn installed game data into mod-owned data. The plugin consumes that data. | Repeatable, testable, and it survives game updates by rebuilding. |

## 3. Non-negotiable rules

1. **No game files in the repo or in releases.** That includes terrain, textures, models, audio, text and decompiled code. `.gitignore` blocks the common types. Reviewers reject anything that slips through.
2. **Never modify the user's game install.** Tools write only to the plugin folder or a user-chosen output folder. `build_terrain_overlay.py` refuses to write into StreamingAssets.
3. **Save slots are sacred.** Back up saves before testing. Experimental modes are tested on new games only.
4. **Every reflected or patched game name is a hypothesis until it's checked against the decompiled code.** Write down where you checked it (class and method) in the PR.
5. **Port systems as modules.** Every Below Zero system (temperature, weather, land movement, Seatruck…) is its own feature with its own config switch, so it can be tested alone and other mods can live with it.
6. **Fail soft.** If a hook target is missing, log a warning and turn that feature off. Never throw inside an IO hook or on a streaming thread.

## 4. Scope tiers

- **M0 — Discovery:** inventory both installs, trace how the game loads world data. *(PoC #1)*
- **M1 — Terrain:** BZ terrain streams inside SN at an offset. *(PoC #1)*
- **M2 — World grid:** expand SN's batch grid so both maps fit side by side without overwriting anything.
- **M3 — Atmosphere:** BZ biome map, water color, fog, sky and lighting apply to the BZ region.
- **M4 — Entities:** BZ plants, resources and structures spawn from BZ's entity cell data (prefabs resolved through a port registry).
- **M5 — Systems:** the Below Zero systems Subnautica lacks, one module at a time: temperature/cold → land movement & surface areas → weather → Seatruck → Snowfox. Plus BZ creatures.
- **M6 — Connecting biomes:** custom terrain and biomes between the two maps, and the opening through the crater edge.
- **M7 — Story & progression:** merged PDA, tech tree, two storylines, protagonist handling.
- **M8 — Installer & release:** one-click build from both installs, version checks, save compatibility.

Each milestone has to be playable before the next one starts.

## 5. Placeholder connecting biomes (to be designed)

- **Thermocline Shelf:** where warm crater water meets cold currents. Kelp from both games grows side by side.
- **Brine Falls:** dense brine rivers spill from the arctic down into the deep, with hazard zones.
- **Drift Ice Margin:** the first sea ice, transitioning to BZ's Twisty Bridges and Arctic Kelp.
- **The Breach:** a canyon cut through the crater edge where the void used to be. This is the gameplay gate between the two halves.

## 6. Repository layout

```
docs/                    design + specs (this file, PIPELINE_SPEC, PoC procedures)
src/TaleOfTwoWaters/     BepInEx plugin (C#, net472)
tools/                   offline pipeline tools (Python 3.10+, stdlib only)
GamePaths.props          local install paths (git-ignored; copy from .example)
reports/ overlay/ decomp/  local outputs, git-ignored
```

## 7. Conventions

**C#**
- One concern per file. Harmony patches live in `*Patches.cs` and are applied explicitly from `Plugin.Awake` (no `PatchAll`), so every hook is visible and can be switched off in config.
- Access game types by reflection (`AccessTools`) during discovery. Switch to direct references through a publicized `Assembly-CSharp` once a name is confirmed and stable.
- Code that runs on streaming threads: no Unity API, no logging, no exceptions. Queue messages and flush them on the main thread.
- Every feature has a config entry that defaults to the safe setting.

**Python tools**
- Standard library only, read-only on game installs, and `--dry-run` wherever files get written.
- Each tool writes a JSON manifest of what it did (inputs, hashes or counts, parameters).

**Git**
- Branch per milestone task (`m1/terrain-overlay`). Each PR includes test notes: game build number, what was checked, and screenshots.

## 8. Definition of done (any feature)

- Builds from a clean checkout plus the user's installs.
- Tested in game on a new save, with the log attached.
- Config switch exists and turning it off restores vanilla behavior.
- Documented in the relevant spec section.

## 9. Risks

| Risk | Impact | Mitigation |
|---|---|---|
| BZ data formats have diverged from SN's | Terrain or entities can't load as-is | PoC #1 checks terrain first. Fallback: a converter stage in the pipeline. |
| Hardcoded world bounds (SN's crater edge/void) | Maps can't sit side by side | M2: patch batch grid size. Fallback: put the maps in a shared grid with an offset. |
| Script class mismatch (same names, different fields) | BZ prefabs break in SN | Port registry: rebuild prefabs on SN classes and only borrow meshes, materials and audio. |
| Porting BZ systems is big | Land, cold and weather touch the player, HUD and physics | One module per system, behind config switches. Study existing community ports first and reuse or credit them where licenses allow. |
| Conflicts with community mods/expansions | Players have to choose | Compatibility is a goal (section 2). Maintain a tested-mods list and patches. |
| Game updates | Paths, hooks and data shift | Manifests record game build and file hashes. Tools refuse stale data. |
| Scope | Burnout | Strict milestones. Every one ends in something you can show. |
| Publisher stance | Takedown | Never redistribute assets, stay non-commercial, credit Unknown Worlds. |
