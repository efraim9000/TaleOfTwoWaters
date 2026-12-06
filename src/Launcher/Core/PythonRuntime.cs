using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TaleOfTwoWaters.Launcher.Core;

/// <summary>A private copy of the official embeddable CPython in %LOCALAPPDATA%\TaleOfTwoWaters\python. The build tools
/// are standard-library only, so nothing else is installed. The download is checked against a pinned SHA-256.</summary>
public static class PythonRuntime
{
    public const string Version = "3.12.8";
    private const string Url = "https://www.python.org/ftp/python/3.12.8/python-3.12.8-embed-amd64.zip";
    private const string Sha256 = "8d3f33be9eb810f23c102f08475af2854e50484b8e4e06275e937be61ce3d2fb";

    public static string Exe => Path.Combine(Settings.PythonDir, "python.exe");
    public static bool Installed => File.Exists(Exe) && File.Exists(Path.Combine(Settings.PythonDir, "t2w_version.txt"))
                                    && File.ReadAllText(Path.Combine(Settings.PythonDir, "t2w_version.txt")).Trim() == Version;

    public static async Task EnsureAsync(IProgress<string> log, CancellationToken ct)
    {
        if (Installed) { WritePth(); return; }
        log.Report($"Downloading Python {Version} (embeddable, ~11 MB) from python.org...");
        var zip = await Updater.DownloadAsync(Url, $"python-{Version}-embed-amd64.zip", log, ct);
        string hash;
        await using (var s = File.OpenRead(zip)) hash = Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
        if (hash != Sha256) { File.Delete(zip); throw new InvalidDataException("Python download failed its checksum; try again."); }
        if (Directory.Exists(Settings.PythonDir)) Directory.Delete(Settings.PythonDir, true);
        ZipFile.ExtractToDirectory(zip, Settings.PythonDir);
        File.WriteAllText(Path.Combine(Settings.PythonDir, "t2w_version.txt"), Version);
        WritePth();
        log.Report("Python ready.");
    }

    /// <summary>The embeddable build ignores PYTHONPATH and only searches what python312._pth lists; the workspace's
    /// tools folder is added so the tools can import each other.</summary>
    private static void WritePth()
    {
        var pth = Path.Combine(Settings.PythonDir, "python312._pth");
        File.WriteAllLines(pth, new[] { "python312.zip", ".", Path.Combine(Settings.WorkDir, "tools") });
    }
}
