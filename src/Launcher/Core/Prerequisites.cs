using System.IO;

namespace TaleOfTwoWaters.Launcher.Core;

/// <summary>Checks what the mod needs inside the Subnautica install. The launcher never installs BepInEx or
/// Nautilus itself (it only writes to BepInEx/plugins/TaleOfTwoWaters and BepInEx/config); it links to them.</summary>
public static class Prerequisites
{
    public const string BepInExUrl = "https://github.com/toebeann/BepInEx.Subnautica/releases";
    public const string NautilusUrl = "https://github.com/SubnauticaModding/Nautilus/releases";

    public static bool HasBepInEx(string snDir) =>
        File.Exists(Path.Combine(snDir, "BepInEx", "core", "BepInEx.dll")) &&
        (File.Exists(Path.Combine(snDir, "winhttp.dll")) || File.Exists(Path.Combine(snDir, "doorstop_config.ini")));

    public static bool HasNautilus(string snDir)
    {
        var plugins = Path.Combine(snDir, "BepInEx", "plugins");
        if (!Directory.Exists(plugins)) return false;
        try { return Directory.EnumerateFiles(plugins, "Nautilus.dll", SearchOption.AllDirectories).Any(); }
        catch { return false; }
    }

    public static bool HasMod(string pluginDir) => File.Exists(Path.Combine(pluginDir, "TaleOfTwoWaters.dll"));
}
