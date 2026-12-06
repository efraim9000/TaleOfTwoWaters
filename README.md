# Tale of Two Waters

One ocean, two games. A Subnautica mod that brings Below Zero's Sector Zero into the same world as the crater, with new biomes between them, in the spirit of Tale of Two Wastelands.

**You need to own and install both Subnautica and Subnautica: Below Zero.** The mod reads Below Zero's data from your install and ships none of it.

> Status: **pre-alpha / proof of concept.** Currently it tests whether Below Zero terrain can stream inside Subnautica. Not playable yet.

## Quick start (testers)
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
