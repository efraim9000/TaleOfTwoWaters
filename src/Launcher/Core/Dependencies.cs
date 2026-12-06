using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace TaleOfTwoWaters.Launcher.Core;

public sealed record Dependency(string Name, string Repo, string AssetPrefix, bool AllowPrerelease, string PageUrl,
                                string Description, Func<string, bool> IsInstalled, Func<string, string> ExtractRoot);

/// <summary>
/// Installs the mod's requirements from their official GitHub releases, only when the player clicks Install and
/// confirms. This is the launcher's single exception to "write only to BepInEx/plugins/TaleOfTwoWaters and
/// BepInEx/config": the BepInEx pack goes into the game folder, Nautilus into BepInEx/.
/// Zip layouts (checked 2026-12-06): Tobey's BepInEx Pack = game-root layout (winhttp.dll, doorstop_config.ini,
/// BepInEx/core/...); Nautilus_SN.STABLE_*.zip = plugins/Nautilus/Nautilus.dll (relative to BepInEx/).
/// </summary>
public static class Dependencies
{
    public static readonly Dependency BepInEx = new(
        "BepInEx", "toebeann/BepInEx.Subnautica", "Tobey.s.BepInEx.Pack.for.Subnautica", false,
        "https://github.com/toebeann/BepInEx.Subnautica",
        "Tobey's BepInEx Pack for Subnautica (the mod loader)",
        Prerequisites.HasBepInEx, sn => sn);

    public static readonly Dependency Nautilus = new(
        "Nautilus", "SubnauticaModding/Nautilus", "Nautilus_SN.", true, // Nautilus publishes 1.0 as pre-releases only
        "https://github.com/SubnauticaModding/Nautilus",
        "Nautilus modding library for Subnautica",
        Prerequisites.HasNautilus, sn => Path.Combine(sn, "BepInEx"));

    public static readonly Dependency[] All = { BepInEx, Nautilus };

    public static async Task<(string tag, string url, string asset)> LatestAsync(Dependency d, CancellationToken ct)
    {
        var json = await Updater.Http.GetStringAsync($"https://api.github.com/repos/{d.Repo}/releases?per_page=10", ct);
        using var doc = JsonDocument.Parse(json);
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.GetProperty("draft").GetBoolean() || (r.GetProperty("prerelease").GetBoolean() && !d.AllowPrerelease)) continue;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (name.StartsWith(d.AssetPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    return (r.GetProperty("tag_name").GetString() ?? "", a.GetProperty("browser_download_url").GetString()!, name);
            }
        }
        throw new InvalidDataException($"No {d.Name} download found on github.com/{d.Repo}.");
    }

    public static async Task<string> InstallAsync(Dependency d, string snDir, IProgress<string> log, CancellationToken ct)
    {
        var (tag, url, asset) = await LatestAsync(d, ct);
        log.Report($"Downloading {d.Name} {tag}...");
        var zip = await Updater.DownloadAsync(url, asset, log, ct);
        var root = Path.GetFullPath(d.ExtractRoot(snDir));
        int written = 0, kept = 0;
        using (var z = ZipFile.OpenRead(zip))
        {
            foreach (var e in z.Entries)
            {
                if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) continue;
                var target = Path.GetFullPath(Path.Combine(root, e.FullName));
                if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("unsafe path in download: " + e.FullName);
                // never overwrite the player's existing BepInEx settings
                if (File.Exists(target) && e.FullName.Replace('\\', '/').Contains("/config/", StringComparison.OrdinalIgnoreCase)) { kept++; continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                e.ExtractToFile(target, true);
                written++;
            }
        }
        log.Report($"{d.Name} {tag} installed ({written} files{(kept > 0 ? $", {kept} existing settings files kept" : "")}).");
        return tag;
    }
}
