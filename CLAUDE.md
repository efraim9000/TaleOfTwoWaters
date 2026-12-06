# CLAUDE.md — Tale of Two Waters

A mod that merges Subnautica and Subnautica: Below Zero into one world, in the style of Tale of Two Wastelands. **Subnautica is the base game.** Below Zero content is read from the user's own install, and Below Zero's systems (temperature, land movement, weather, Seatruck, Snowfox) get ported into Subnautica as separate modules. Compatibility with popular Subnautica mods and community expansions is a goal. Read `docs/PROJECT_GUIDELINES.md` and `docs/PIPELINE_SPEC.md` before making changes.

## Hard rules
- Never copy game files or decompiled code into tracked files. `decomp/`, `reports/`, `overlay/` are git-ignored scratch space.
- Never write into either game's install except `BepInEx/plugins/TaleOfTwoWaters/` and `BepInEx/config/`.
- Code that runs inside IO hooks or on streaming threads must not throw, log directly, or call Unity APIs.
- New hooks are applied explicitly in `Plugin.Awake`, are additive (prefer postfixes, avoid replacing whole methods), and can be switched off in config, so other mods keep working.

## Status
The project was first prototyped with **Below Zero as the base** and is now restarting with **Subnautica as the base**. Read these first, in this order:
1. `docs/HANDOFF_BZ_BASE.md`: what was achieved on the BZ base, what carries over, the main blocker (script-layout hashes in type-tree-less bundles).
2. `docs/FACTS.md`: verified class/method names, file formats and in-game results (checked 2026-12-05, Unity 2019.4.36f1 in both games).
3. `docs/ROADMAP_SN_BASE.md`: the order of work for the restart.

Names in FACTS.md are verified. Anything not listed there is still a hypothesis: check it against the decompile and add it to FACTS.md.

The BZ-base prototype code and tools named in the handoff (`SnPalette`, `SnAddressables`, `SnLoot`, `AutoTest`, `WorldDataFilter`, `unity_bundle.py`, `script_hashes.py`, `octree_stats.py`, …) live in the user's earlier working copy, not in this scaffold. Bring them in from there before mirroring them.

## First tasks
1. Decompile both `Assembly-CSharp.dll` files into `decomp/` if they're missing:
   ```bash
   ilspycmd -p -o decomp/sn "<SN>/Subnautica_Data/Managed/Assembly-CSharp.dll"
   ilspycmd -p -o decomp/bz "<BZ>/SubnauticaZero_Data/Managed/Assembly-CSharp.dll"
   ```
2. Build: `dotnet build src/TaleOfTwoWaters -c Release` (needs `GamePaths.props` with `SNGameDir`).
3. Follow `docs/ROADMAP_SN_BASE.md`, starting with step 1 (grid expansion test via an `index.txt` redirect).

## Commands
- Build + deploy: `dotnet build src/TaleOfTwoWaters -c Release`
- Inventory: `python tools/inventory.py --sn <SN> --bz <BZ>`
- Overlay: `python tools/build_terrain_overlay.py --help`
- Logs: `<SN>/BepInEx/LogOutput.log`, `<SN>/BepInEx/plugins/TaleOfTwoWaters/io_trace.txt`, `probe_*.txt`
