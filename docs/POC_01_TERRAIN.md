# PoC #1 — Below Zero terrain inside Subnautica

**Question:** can Subnautica (the base game) stream Below Zero's terrain files as they are?
If yes, the merge has solid ground to stand on. If no, we've learned it cheaply and know a converter stage is needed.

> Always test on a **new game**. Save slots cache their own terrain, which would hide the result. Back up your Subnautica saves first.

## Prerequisites

- Both games installed (Steam or Epic), each launched once.
- BepInEx pack for **Subnautica** installed (Tobey's BepInEx Pack), game launched once so `BepInEx/` is populated.
- Optional but recommended: the BepInEx pack for **Below Zero** too (lets you read BZ coordinates with F9).
- .NET SDK 8+ (`dotnet --version`) and Python 3.10+.
- Optional: the in-game developer console, used for the `warp x y z` fallback.

## 1. Build and deploy

```bash
cp GamePaths.props.example GamePaths.props   # edit paths
dotnet build src/TaleOfTwoWaters -c Release  # copies the DLL into BepInEx/plugins/TaleOfTwoWaters (both games if set)
```

## 2. Inventory (no game running)

```bash
python tools/inventory.py --sn "<Subnautica dir>" --bz "<SubnauticaZero dir>"
```

Open `reports/inventory.md`. Note:
- [ ] Unity versions match
- [ ] `CompiledOctreesCache` exists in both and the magic bytes match
- [ ] SN vs BZ batch ranges (especially Y)

## 3. Test A — trace (Mode = Off)

1. Launch Subnautica once to generate `BepInEx/config/taleoftwowaters.core.cfg`. Keep `Mode = Off` and `TraceIo = true`.
2. Start a new game, wait until you're in the lifepod, then quit.
3. Open `BepInEx/plugins/TaleOfTwoWaters/io_trace.txt` (inside the Subnautica folder).

**Pass:** there are `READ ... CompiledOctreesCache/compiled-batch-...` lines. This proves the game loads terrain through the hooked file APIs, so redirection will work.
**If no octree lines appear:** terrain is loaded another way. Have Claude Code search the decompile for `CompiledOctreesCache` and add the method that builds the path to `ExtraPatchTargets`.

Also press **F9** in game and keep `probe_Subnautica.txt`. It records batch size, land origin and grid fields. Check that "batch (game method)" and "batch (our formula)" agree.

## 4. Test B — swap smoke test (Mode = Swap)

Set `Mode = Swap` and start a new game.

| What you see | Meaning |
|---|---|
| Subnautica objects (lifepod, plants, wrecks) floating over unfamiliar seafloor; Below Zero's terrain shapes where the crater's should be | ✅ **Formats are compatible.** Best case. |
| No terrain at all, no errors | Files may be read but rejected silently, or the grids don't line up. Check the trace for `REDIRECT` lines. |
| Exceptions mentioning octree/version/header | Format diverged. A converter is needed (record the exception text). |
| Crash / hang | Note the last log lines and the trace. Report it. |

## 5. Test C — overlay at a chosen spot (Mode = Overlay)

1. **In Below Zero** (probe-only plugin): go to an area you'd recognize, like near Robin's drop pod, and press F9. Write down the batch, e.g. `10,15,10`.
2. **In Subnautica** (Mode = Off): go somewhere away from the start area, such as open water toward the crater edge, and press F9. Write down the batch, e.g. `12,22,2`, and the grid size from the dump.
3. Build:
   ```bash
   python tools/build_terrain_overlay.py --sn "<SN>" --bz "<BZ>" \
     --bz-center 10,15,10 --sn-center 12,22,2 --radius 2 --sn-grid <x,y,z> \
     --out "<SN>/BepInEx/plugins/TaleOfTwoWaters/overlay" --clean
   ```
   Run it with `--dry-run` first to see what it will do.
4. Set `Mode = Overlay`, start a new game, then press **F10** to warp to the overlay center. Adjust `WarpHeightOffset` if you land inside rock.

**Pass:** you recognize Below Zero terrain, with collision, inside Subnautica's world.

## 6. Report back

```
Game builds: SN ____  BZ ____   Unity: ____ / ____
Inventory: magic match Y/N   SN y-range ____  BZ y-range ____  SN grid ____
Test A: octree reads traced Y/N   path pattern: ____
Test B: result ____ (screenshot)
Test C: result ____ (screenshot)  offset ____  replaced batches ____
Log excerpts: ...
```

If Test C passes, the next steps are T2 (grid expansion, so we stop overwriting crater batches) and T3 (making it *look* like the Arctic).
