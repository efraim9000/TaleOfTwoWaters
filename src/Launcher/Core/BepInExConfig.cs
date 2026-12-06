using System.IO;
using System.Text;

namespace TaleOfTwoWaters.Launcher.Core;

public sealed class ConfigEntry
{
    public string Section { get; init; } = "";
    public string Key { get; init; } = "";
    public string Description { get; set; } = "";
    public string Type { get; set; } = "";
    public string Default { get; set; } = "";
    public string? Acceptable { get; set; }
    public string Value { get; set; } = "";
    internal int Line { get; init; }
    public bool IsBool => Type.Equals("Boolean", StringComparison.OrdinalIgnoreCase);
    public bool BoolValue { get => Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase); set => Value = value ? "true" : "false"; }
    public bool Changed { get; set; }
}

/// <summary>Reads and writes a BepInEx .cfg in place: only "key = value" lines change, comments and order are kept.
/// Format (BepInEx 5 ConfigFile.Save): [Section], "## description", "# Setting type: T", "# Default value: V",
/// "# Acceptable values: ..." / "# Acceptable value range: ...", "Key = Value".</summary>
public sealed class BepInExConfig
{
    private readonly string _path;
    private readonly List<string> _lines;
    public List<ConfigEntry> Entries { get; } = new();

    private BepInExConfig(string path, List<string> lines) { _path = path; _lines = lines; }

    public static BepInExConfig Load(string path)
    {
        var cfg = new BepInExConfig(path, File.ReadAllLines(path).ToList());
        string section = "";
        var desc = new StringBuilder();
        string type = "", def = "";
        string? acc = null;
        for (int i = 0; i < cfg._lines.Count; i++)
        {
            var l = cfg._lines[i].Trim();
            if (l.Length == 0) continue;
            if (l.StartsWith('[') && l.EndsWith(']')) { section = l[1..^1]; desc.Clear(); continue; }
            if (l.StartsWith("##")) { if (desc.Length > 0) desc.Append(' '); desc.Append(l[2..].Trim()); continue; }
            if (l.StartsWith("# Setting type:")) { type = l["# Setting type:".Length..].Trim(); continue; }
            if (l.StartsWith("# Default value:")) { def = l["# Default value:".Length..].Trim(); continue; }
            if (l.StartsWith("# Acceptable")) { acc = l[(l.IndexOf(':') + 1)..].Trim(); continue; }
            if (l.StartsWith('#')) continue;
            int eq = l.IndexOf('=');
            if (eq <= 0) continue;
            cfg.Entries.Add(new ConfigEntry
            {
                Section = section, Key = l[..eq].Trim(), Value = l[(eq + 1)..].Trim(),
                Description = desc.ToString(), Type = type, Default = def, Acceptable = acc, Line = i,
            });
            desc.Clear(); type = ""; def = ""; acc = null;
        }
        return cfg;
    }

    public void Save()
    {
        foreach (var e in Entries) _lines[e.Line] = $"{e.Key} = {e.Value}";
        var tmp = _path + ".tmp";
        File.WriteAllLines(tmp, _lines, new UTF8Encoding(true));
        File.Copy(_path, _path + ".bak", true);
        File.Move(tmp, _path, true);
    }
}
