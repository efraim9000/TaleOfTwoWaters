# Tale of Two Waters

One ocean, two games. A Subnautica mod that brings Below Zero's Sector Zero into the same world as the crater, with new biomes between them, in the spirit of Tale of Two Wastelands.

**You need to own and install both Subnautica and Subnautica: Below Zero.** The mod reads Below Zero's data from your install and ships none of it.

> Status: **pre-alpha / proof of concept.** Currently it tests whether Below Zero terrain can stream inside Subnautica. Not playable yet.

## Install (players)
1. Install the [BepInEx pack for Subnautica](https://github.com/toebeann/BepInEx.Subnautica/releases) and [Nautilus](https://github.com/SubnauticaModding/Nautilus/releases).
2. Download `TaleOfTwoWatersLauncher.exe` from the [latest release](https://github.com/efraim9000/TaleOfTwoWaters/releases) and run it.
3. The launcher finds both games (Steam or Epic; set the folders by hand in *Game folders* if needed), installs the mod, then **Build mod data** creates the Below Zero content from your own install (first time: a while, about 3 GB).
4. Press **Play**. The launcher checks GitHub for mod and launcher updates and has a *Mod settings* tab for the mod's options.

## Releasing (maintainers)
`python tools/make_release.py --notes notes.md` builds the mod and the launcher, packages them and creates a **draft** GitHub release (review it, then publish). Bump `Plugin.Version` and the launcher's `<Version>` together. The launcher is in `src/Launcher`; the data build recipe it runs is `tools/pipeline.json`.

## Quick start (developers)
1. Install the BepInEx pack for Subnautica (and optionally for Below Zero).
2. `cp GamePaths.props.example GamePaths.props`, edit the paths.
3. `dotnet build src/TaleOfTwoWaters -c Release`
4. Follow [docs/POC_01_TERRAIN.md](docs/POC_01_TERRAIN.md).

## Docs
- [Project guidelines](docs/PROJECT_GUIDELINES.md): vision, decisions, rules, milestones
- [Pipeline spec](docs/PIPELINE_SPEC.md): how install data becomes mod data
- [Roadmap for the Subnautica-base restart](docs/ROADMAP_SN_BASE.md)
- [Handoff from the Below Zero-base prototype](docs/HANDOFF_BZ_BASE.md)
- [Verified facts](docs/FACTS.md): class names, file formats, in-game results
- [PoC #1 procedure](docs/POC_01_TERRAIN.md)

## Credits
Subnautica and Subnautica: Below Zero are made by Unknown Worlds Entertainment. This is an unofficial, non-commercial fan project.
