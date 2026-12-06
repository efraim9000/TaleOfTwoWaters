using System.IO;
using System.Text.Json;

namespace TaleOfTwoWaters.Launcher.Core;

/// <summary>Launcher state, stored in %LOCALAPPDATA%\TaleOfTwoWaters\launcher.json.</summary>
public sealed class Settings
{
    public string? SubnauticaDir { get; set; }
    public string? BelowZeroDir { get; set; }
    /// <summary>Tag of the installed mod release (e.g. "v0.1.0"), or null when none is installed by the launcher.</summary>
    public string? InstalledModTag { get; set; }
    /// <summary>Also offer pre-releases (testers).</summary>
    public bool IncludePrereleases { get; set; }
    public bool CheckUpdatesOnStart { get; set; } = true;

    public static string AppDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaleOfTwoWaters");
    /// <summary>Mirrors the repo layout (tools/, decomp/, reports/) so the build tools run unchanged.</summary>
    public static string WorkDir => Path.Combine(AppDataDir, "workspace");
    public static string PythonDir => Path.Combine(AppDataDir, "python");
    public static string DownloadsDir => Path.Combine(AppDataDir, "downloads");
    private static string FilePath => Path.Combine(AppDataDir, "launcher.json");

    /// <summary>Developer self-test only (--selftest-build): builds into another folder instead of the game's.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? PluginDirOverride { get; set; }
    public string? PluginDir => PluginDirOverride ?? (string.IsNullOrEmpty(SubnauticaDir) ? null : Path.Combine(SubnauticaDir, "BepInEx", "plugins", "TaleOfTwoWaters"));
    public string? ConfigFile => string.IsNullOrEmpty(SubnauticaDir) ? null : Path.Combine(SubnauticaDir, "BepInEx", "config", "taleoftwowaters.core.cfg");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { /* corrupt file: start fresh */ }
        return new Settings();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppDataDir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, true);
    }
}
