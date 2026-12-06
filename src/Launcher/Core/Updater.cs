using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace TaleOfTwoWaters.Launcher.Core;

public sealed record ReleaseInfo(string Tag, string Name, string Notes, bool Prerelease, string? ModZipUrl, string? LauncherUrl, string HtmlUrl);

/// <summary>
/// Mod and launcher updates from GitHub Releases of <see cref="Repo"/>.
/// Release contract (made by tools/make_release.py):
///   TaleOfTwoWaters-&lt;tag&gt;.zip  with  plugin/** (copied into BepInEx/plugins/TaleOfTwoWaters),
///                                     tools/** (copied into the workspace; includes tools/pipeline.json)
///   TaleOfTwoWatersLauncher.exe       the launcher itself
/// Generated data in the plugin folder (data/, world/) is never touched by an update; the pipeline rebuilds
/// what changed.
/// </summary>
public static class Updater
{
    public const string Repo = "efraim9000/TaleOfTwoWaters";
    public const string ModZipPrefix = "TaleOfTwoWaters-";
    public const string LauncherAsset = "TaleOfTwoWatersLauncher.exe";

    public static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("TaleOfTwoWatersLauncher/" + LauncherVersion);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public static string LauncherVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Newest release (or pre-release when allowed); null when the repo has none.</summary>
    public static async Task<ReleaseInfo?> GetLatestAsync(bool includePrereleases, CancellationToken ct)
    {
        var json = await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases?per_page=20", ct);
        using var doc = JsonDocument.Parse(json);
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.GetProperty("draft").GetBoolean()) continue;
            bool pre = r.GetProperty("prerelease").GetBoolean();
            if (pre && !includePrereleases) continue;
            string? mod = null, launcher = null;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                var url = a.GetProperty("browser_download_url").GetString();
                if (n.StartsWith(ModZipPrefix, StringComparison.OrdinalIgnoreCase) && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) mod = url;
                else if (n.Equals(LauncherAsset, StringComparison.OrdinalIgnoreCase)) launcher = url;
            }
            return new ReleaseInfo(r.GetProperty("tag_name").GetString() ?? "", r.GetProperty("name").GetString() ?? "",
                r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "", pre, mod, launcher, r.GetProperty("html_url").GetString() ?? "");
        }
        return null;
    }

    public static bool LauncherIsOutdated(ReleaseInfo r) =>
        r.LauncherUrl != null && TryVersion(r.Tag, out var remote) && TryVersion(LauncherVersion, out var local) && remote > local;

    public static bool TryVersion(string s, out Version v)
    {
        s = s.TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash >= 0) s = s[..dash];
        return Version.TryParse(s, out v!);
    }

    public static async Task<string> DownloadAsync(string url, string fileName, IProgress<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(Settings.DownloadsDir);
        var path = Path.Combine(Settings.DownloadsDir, fileName);
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? -1, done = 0, lastReport = 0;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(path + ".part"))
        {
            var buf = new byte[1 << 16];
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (done - lastReport > (4 << 20)) { lastReport = done; log.Report(total > 0 ? $"  {fileName}: {done * 100 / total}%" : $"  {fileName}: {done >> 20} MB"); }
            }
        }
        File.Move(path + ".part", path, true);
        return path;
    }

    /// <summary>Installs a mod release zip: plugin/** into the plugin folder, tools/** into the workspace (old tools replaced).</summary>
    public static void InstallModZip(string zipPath, string pluginDir, IProgress<string> log)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        if (!zip.Entries.Any(e => e.FullName.StartsWith("plugin/", StringComparison.Ordinal)))
            throw new InvalidDataException("release zip has no plugin/ folder");
        var tools = Path.Combine(Settings.WorkDir, "tools");
        if (Directory.Exists(tools)) Directory.Delete(tools, true);
        int files = 0;
        foreach (var e in zip.Entries)
        {
            if (e.FullName.EndsWith('/')) continue;
            string? target = null;
            if (e.FullName.StartsWith("plugin/", StringComparison.Ordinal)) target = Path.Combine(pluginDir, e.FullName["plugin/".Length..]);
            else if (e.FullName.StartsWith("tools/", StringComparison.Ordinal)) target = Path.Combine(Settings.WorkDir, e.FullName);
            if (target == null) continue;
            var full = Path.GetFullPath(target);
            var root = Path.GetFullPath(e.FullName.StartsWith("plugin/") ? pluginDir : Settings.WorkDir);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("unsafe path in zip: " + e.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            e.ExtractToFile(full, true);
            files++;
        }
        log.Report($"Installed {files} files.");
    }

    /// <summary>Replaces the running launcher with the downloaded one and restarts it. Windows lets a running exe be
    /// renamed, so the old one moves aside to .old (deleted on the next start).</summary>
    public static void ReplaceLauncherAndRestart(string newExe)
    {
        var current = Environment.ProcessPath ?? throw new InvalidOperationException("unknown launcher path");
        var old = current + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(current, old);
        File.Copy(newExe, current);
        Process.Start(new ProcessStartInfo(current) { UseShellExecute = true });
        Environment.Exit(0);
    }

    public static void CleanupOldLauncher()
    {
        try
        {
            var old = (Environment.ProcessPath ?? "") + ".old";
            if (File.Exists(old)) File.Delete(old);
        }
        catch { }
    }
}
