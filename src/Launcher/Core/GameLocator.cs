using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TaleOfTwoWaters.Launcher.Core;

public enum Game { Subnautica, BelowZero }

/// <summary>Finds Steam and Epic installs of both games. Xbox / Game Pass installs are not supported.</summary>
public static class GameLocator
{
    public const int SubnauticaSteamId = 264710;

    public static string FolderName(Game g) => g == Game.Subnautica ? "Subnautica" : "SubnauticaZero";
    public static string DataFolder(Game g) => g == Game.Subnautica ? "Subnautica_Data" : "SubnauticaZero_Data";
    public static string ExeName(Game g) => g == Game.Subnautica ? "Subnautica.exe" : "SubnauticaZero.exe";
    public static string DisplayName(Game g) => g == Game.Subnautica ? "Subnautica" : "Subnautica: Below Zero";

    /// <summary>Null when the folder looks like a valid install, else the reason.</summary>
    public static string? Validate(Game g, string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "not set";
        if (!Directory.Exists(dir)) return "folder does not exist";
        if (!File.Exists(Path.Combine(dir, ExeName(g)))) return $"{ExeName(g)} not found in this folder";
        if (!File.Exists(Path.Combine(dir, DataFolder(g), "Managed", "Assembly-CSharp.dll")))
            return $"{DataFolder(g)}\\Managed\\Assembly-CSharp.dll missing (Xbox/Game Pass installs are not supported)";
        return null;
    }

    public static string? Find(Game g)
    {
        foreach (var dir in Candidates(g))
        {
            try { if (Validate(g, dir) == null) return TrueCase(Path.GetFullPath(dir)); } catch { }
        }
        return null;
    }

    private static IEnumerable<string> Candidates(Game g)
    {
        foreach (var lib in SteamLibraries()) yield return Path.Combine(lib, "steamapps", "common", FolderName(g));
        foreach (var e in EpicInstalls(g)) yield return e;
        yield return Path.Combine(@"C:\Program Files\Epic Games", FolderName(g));
    }

    private static IEnumerable<string> SteamLibraries()
    {
        var roots = new List<string>();
        foreach (var (hive, key) in new[] { (Registry.CurrentUser, @"Software\Valve\Steam"), (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam") })
        {
            try
            {
                using var k = hive.OpenSubKey(key);
                var p = (k?.GetValue("SteamPath") ?? k?.GetValue("InstallPath")) as string;
                if (!string.IsNullOrEmpty(p)) roots.Add(p.Replace('/', '\\'));
            }
            catch { }
        }
        roots.Add(@"C:\Program Files (x86)\Steam");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (seen.Add(root)) yield return root;
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            string text;
            try { text = File.Exists(vdf) ? File.ReadAllText(vdf) : ""; } catch { text = ""; }
            foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
            {
                var lib = m.Groups[1].Value.Replace(@"\\", @"\");
                if (seen.Add(lib)) yield return lib;
            }
        }
    }

    private static IEnumerable<string> EpicInstalls(Game g)
    {
        var dir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
        string[] files;
        try { files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.item") : Array.Empty<string>(); } catch { files = Array.Empty<string>(); }
        foreach (var f in files)
        {
            string? loc = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                if (doc.RootElement.TryGetProperty("InstallLocation", out var il)) loc = il.GetString();
            }
            catch { }
            if (!string.IsNullOrEmpty(loc) && File.Exists(Path.Combine(loc, ExeName(g)))) yield return loc;
        }
    }

    /// <summary>The path with the folder names' real casing (Steam's registry stores it lower-case).</summary>
    public static string TrueCase(string path)
    {
        try
        {
            var di = new DirectoryInfo(path);
            if (di.Parent == null) return di.FullName.ToUpperInvariant();
            var parent = TrueCase(di.Parent.FullName);
            var match = new DirectoryInfo(parent).GetDirectories(di.Name).FirstOrDefault();
            return Path.Combine(parent, match?.Name ?? di.Name);
        }
        catch { return path; }
    }

    public static bool IsSteamInstall(string dir) => dir.Replace('/', '\\').Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase);
}
