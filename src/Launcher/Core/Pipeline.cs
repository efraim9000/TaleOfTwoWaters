using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaleOfTwoWaters.Launcher.Core;

public sealed class PipelineFile
{
    [JsonPropertyName("pipelineVersion")] public int PipelineVersion { get; set; }
    /// <summary>Interpreter flags for every python step (e.g. -X utf8 -u: piped stdout is cp1252 otherwise).</summary>
    [JsonPropertyName("pythonArgs")] public List<string> PythonArgs { get; set; } = new() { "-X", "utf8", "-u" };
    [JsonPropertyName("decompile")] public List<DecompileSpec> Decompile { get; set; } = new();
    [JsonPropertyName("steps")] public List<PipelineStep> Steps { get; set; } = new();
}

public sealed class DecompileSpec
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>"SN", "BZ" or "PLUGIN" (Nautilus etc. inside the SN install's BepInEx).</summary>
    [JsonPropertyName("game")] public string Game { get; set; } = "";
    [JsonPropertyName("dll")] public string Dll { get; set; } = "";
}

public sealed class PipelineStep
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "python";
    [JsonPropertyName("script")] public string? Script { get; set; }
    [JsonPropertyName("exe")] public string? Exe { get; set; }
    [JsonPropertyName("args")] public List<string> Args { get; set; } = new();
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("timeoutMinutes")] public int TimeoutMinutes { get; set; } = 60;
    [JsonPropertyName("optional")] public bool Optional { get; set; }
}

/// <summary>What was built, so only what changed is rebuilt (workspace/pipeline_state.json).</summary>
public sealed class PipelineState
{
    public string GameFingerprint { get; set; } = "";
    public Dictionary<string, int> Done { get; set; } = new();
}

/// <summary>
/// Runs tools/pipeline.json: decompiles the listed assemblies, then runs the steps in order. A step reruns when it
/// is new, its version changed, it failed last time, a game was updated (fingerprint), or an earlier step reran
/// (later steps read earlier outputs).
/// </summary>
public sealed class Pipeline
{
    private readonly Settings _s;
    private readonly IProgress<string> _log;
    public Pipeline(Settings s, IProgress<string> log) { _s = s; _log = log; }

    private static string StateFile => Path.Combine(Settings.WorkDir, "pipeline_state.json");
    public static string PipelineJson => Path.Combine(Settings.WorkDir, "tools", "pipeline.json");

    public static PipelineFile? LoadPipeline()
    {
        if (!File.Exists(PipelineJson)) return null;
        return JsonSerializer.Deserialize<PipelineFile>(File.ReadAllText(PipelineJson));
    }

    public static PipelineState LoadState()
    {
        try { if (File.Exists(StateFile)) return JsonSerializer.Deserialize<PipelineState>(File.ReadAllText(StateFile)) ?? new(); } catch { }
        return new PipelineState();
    }

    private static void SaveState(PipelineState st) =>
        File.WriteAllText(StateFile, JsonSerializer.Serialize(st, new JsonSerializerOptions { WriteIndented = true }));

    /// <summary>Changes when either game updates (size + time of the main assembly and the data folders' key files).</summary>
    public string Fingerprint()
    {
        var sb = new StringBuilder();
        foreach (var (dir, g) in new[] { (_s.SubnauticaDir!, Game.Subnautica), (_s.BelowZeroDir!, Game.BelowZero) })
        {
            foreach (var rel in new[] { Path.Combine(GameLocator.DataFolder(g), "Managed", "Assembly-CSharp.dll"),
                                        Path.Combine(GameLocator.DataFolder(g), "StreamingAssets", "aa", "catalog.json") })
            {
                var f = new FileInfo(Path.Combine(dir, rel));
                sb.Append(rel).Append(':').Append(f.Exists ? $"{f.Length}/{f.LastWriteTimeUtc.Ticks}" : "-").Append(';');
            }
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    /// <summary>Steps that would run now (for the UI).</summary>
    public List<PipelineStep> Pending(PipelineFile p, PipelineState st)
    {
        bool gameChanged = st.GameFingerprint != Fingerprint();
        var list = new List<PipelineStep>();
        bool dirty = gameChanged;
        foreach (var step in p.Steps)
        {
            if (!dirty && (!st.Done.TryGetValue(step.Id, out var v) || v != step.Version)) dirty = true;
            if (dirty) list.Add(step);
        }
        return list;
    }

    public async Task<bool> RunAsync(bool force, CancellationToken ct)
    {
        var p = LoadPipeline() ?? throw new InvalidOperationException("tools/pipeline.json missing: install the mod first.");
        var st = force ? new PipelineState() : LoadState();
        var fp = Fingerprint();
        bool gameChanged = st.GameFingerprint != fp;
        if (gameChanged) st.Done.Clear();
        var pending = Pending(p, st);
        if (pending.Count == 0) { _log.Report("Mod data is up to date."); return true; }

        await PythonRuntime.EnsureAsync(_log, ct);

        if (gameChanged || p.Decompile.Any(d => !Directory.Exists(Path.Combine(Settings.WorkDir, "decomp", d.Name))))
        {
            _log.Report("Reading game code (local decompile, a few minutes)...");
            foreach (var d in p.Decompile)
            {
                ct.ThrowIfCancellationRequested();
                var root = d.Game.ToUpperInvariant() switch { "SN" => _s.SubnauticaDir, "BZ" => _s.BelowZeroDir, "PLUGIN" => _s.SubnauticaDir, _ => null }
                           ?? throw new InvalidDataException("pipeline.json: unknown game " + d.Game);
                var dll = Path.Combine(root, d.Dll);
                if (!File.Exists(dll)) throw new FileNotFoundException("Needed for the build but missing: " + dll);
                await Task.Run(() => Decompiler.Decompile(dll, Path.Combine(Settings.WorkDir, "decomp", d.Name), _log, ct), ct);
            }
        }

        st.GameFingerprint = fp;
        int i = 0;
        foreach (var step in pending)
        {
            ct.ThrowIfCancellationRequested();
            i++;
            _log.Report($"[{i}/{pending.Count}] {step.Title}...");
            var sw = Stopwatch.StartNew();
            int code = await RunStepAsync(step, p.PythonArgs, ct);
            if (code != 0)
            {
                st.Done.Remove(step.Id);
                SaveState(st);
                if (step.Optional) { _log.Report($"  optional step '{step.Id}' failed (exit {code}); continuing."); continue; }
                _log.Report($"  FAILED: '{step.Id}' exited with {code}. See the log above; details in {Path.Combine(Settings.WorkDir, "logs")}.");
                return false;
            }
            st.Done[step.Id] = step.Version;
            SaveState(st);
            _log.Report($"  done in {sw.Elapsed.TotalSeconds:F0} s");
        }
        _log.Report("Mod data built.");
        return true;
    }

    private string Expand(string a) => a
        .Replace("{SN}", _s.SubnauticaDir).Replace("{BZ}", _s.BelowZeroDir)
        .Replace("{PLUGIN}", _s.PluginDir).Replace("{WORK}", Settings.WorkDir)
        .Replace("{DECOMP}", Path.Combine(Settings.WorkDir, "decomp"));

    private async Task<int> RunStepAsync(PipelineStep step, List<string> pythonArgs, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = Settings.WorkDir,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (step.Type == "python")
        {
            psi.FileName = PythonRuntime.Exe;
            foreach (var a in pythonArgs) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add(Path.Combine(Settings.WorkDir, step.Script ?? throw new InvalidDataException(step.Id + ": no script")));
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
        }
        else if (step.Type == "exe") psi.FileName = Path.Combine(Settings.WorkDir, step.Exe ?? throw new InvalidDataException(step.Id + ": no exe"));
        else throw new InvalidDataException($"{step.Id}: unknown step type {step.Type}");
        foreach (var a in step.Args) psi.ArgumentList.Add(Expand(a));

        var logDir = Path.Combine(Settings.WorkDir, "logs");
        Directory.CreateDirectory(logDir);
        await using var logFile = new StreamWriter(Path.Combine(logDir, step.Id + ".log"), false, Encoding.UTF8);
        using var proc = new Process { StartInfo = psi };
        var lockObj = new object();
        void OnLine(string? line, bool err)
        {
            if (line == null) return;
            lock (lockObj) logFile.WriteLine(line);
            if (err || line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Length < 160) _log.Report("    " + line);
        }
        proc.OutputDataReceived += (_, e) => OnLine(e.Data, false);
        proc.ErrorDataReceived += (_, e) => OnLine(e.Data, true);
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, step.TimeoutMinutes)));
        try { await proc.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw;
            _log.Report($"  '{step.Id}' timed out after {step.TimeoutMinutes} min");
            return -1;
        }
        return proc.ExitCode;
    }
}
