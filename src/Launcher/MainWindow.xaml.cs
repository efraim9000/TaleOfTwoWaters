using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using TaleOfTwoWaters.Launcher.Core;

namespace TaleOfTwoWaters.Launcher;

public sealed record StatusRow(string Icon, Brush Color, string Label, string Detail);
public sealed record DepRow(Dependency Dep, string Icon, Brush Color, string Description, string InstallLabel, bool CanInstall)
{
    public string Name => Dep.Name;
}

/// <summary>A config entry as shown in the Mod settings tab.</summary>
public sealed class ConfigRow
{
    public ConfigEntry E { get; }
    public ConfigRow(ConfigEntry e) { E = e; }
    public string Section => E.Section;
    public string Key => E.Key;
    public string Description => E.Description;
    public string DefaultText => $"Default: {E.Default}" + (E.Acceptable != null ? $"   ·   Allowed: {E.Acceptable}" : "");
    public bool BoolValue { get => E.BoolValue; set { E.BoolValue = value; E.Changed = true; } }
    public string Value { get => E.Value; set { E.Value = value; E.Changed = true; } }
    /// <summary>Allowed values for list-type settings ("# Acceptable values: A, B"), else null. Ranges stay text.</summary>
    public List<string>? Choices => !E.IsBool && E.Acceptable != null && !E.Acceptable.Contains(" to ")
        ? E.Acceptable.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList() : null;
    public Visibility BoolVisibility => E.IsBool ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ChoiceVisibility => Choices != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TextVisibility => E.IsBool || Choices != null ? Visibility.Collapsed : Visibility.Visible;
}

public partial class MainWindow : Window
{
    private static readonly Brush Ok = new SolidColorBrush(Color.FromRgb(0x4C, 0xD9, 0x7B));
    private static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xF2, 0xC1, 0x4E));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xF2, 0x6B, 0x5E));

    private readonly Settings _s = Settings.Load();
    private readonly Progress<string> _log;
    private CancellationTokenSource? _cts;
    private ReleaseInfo? _latest;
    private BepInExConfig? _cfg;
    private List<ConfigRow> _rows = new();

    public MainWindow()
    {
        InitializeComponent();
        _log = new Progress<string>(Log);
        SubTitle.Text = $"Subnautica + Below Zero, one ocean   ·   launcher {Updater.LauncherVersion}";
        if (string.IsNullOrEmpty(_s.SubnauticaDir)) _s.SubnauticaDir = GameLocator.Find(Game.Subnautica);
        if (string.IsNullOrEmpty(_s.BelowZeroDir)) _s.BelowZeroDir = GameLocator.Find(Game.BelowZero);
        if (Directory.Exists(_s.SubnauticaDir)) _s.SubnauticaDir = GameLocator.TrueCase(_s.SubnauticaDir!);
        if (Directory.Exists(_s.BelowZeroDir)) _s.BelowZeroDir = GameLocator.TrueCase(_s.BelowZeroDir!);
        _s.Save();
        SnPath.Text = _s.SubnauticaDir ?? "";
        BzPath.Text = _s.BelowZeroDir ?? "";
        CheckOnStart.IsChecked = _s.CheckUpdatesOnStart;
        Prereleases.IsChecked = _s.IncludePrereleases;
        Refresh();
        LoadConfig();
        Loaded += async (_, _) => { if (_s.CheckUpdatesOnStart) await CheckUpdatesAsync(quiet: true); };
    }

    private int _logLines;

    /// <summary>Appends to the log box, keeping the last ~1500 lines so long builds stay responsive (every step's full
    /// output is also in workspace/logs).</summary>
    private void Log(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        if (++_logLines > 2000)
        {
            int cut = LogBox.GetCharacterIndexFromLineIndex(500);
            if (cut > 0) LogBox.Text = LogBox.Text[cut..];
            _logLines -= 500;
        }
        LogBox.ScrollToEnd();
    }

    // ------------------------------------------------------------------ status

    private bool PathsValid => GameLocator.Validate(Game.Subnautica, _s.SubnauticaDir) == null && GameLocator.Validate(Game.BelowZero, _s.BelowZeroDir) == null;

    private void Refresh()
    {
        var rows = new List<StatusRow>();
        var snErr = GameLocator.Validate(Game.Subnautica, _s.SubnauticaDir);
        var bzErr = GameLocator.Validate(Game.BelowZero, _s.BelowZeroDir);
        rows.Add(snErr == null ? new("✔", Ok, "Subnautica", _s.SubnauticaDir!) : new("✖", Bad, "Subnautica", snErr + "  (set it in Game folders)"));
        rows.Add(bzErr == null ? new("✔", Ok, "Below Zero", _s.BelowZeroDir!) : new("✖", Bad, "Below Zero", bzErr + "  (set it in Game folders)"));
        SnPathState.Text = snErr == null ? "✔ found" : "✖ " + snErr;
        BzPathState.Text = bzErr == null ? "✔ found" : "✖ " + bzErr;

        bool bep = false, naut = false, mod = false;
        if (snErr == null)
        {
            bep = Prerequisites.HasBepInEx(_s.SubnauticaDir!);
            naut = Prerequisites.HasNautilus(_s.SubnauticaDir!);
            mod = Prerequisites.HasMod(_s.PluginDir!);

            var tag = _s.InstalledModTag ?? (mod ? "installed (not by the launcher)" : null);
            rows.Add(mod ? new("✔", Ok, "Mod", tag + (_latest != null && _latest.Tag != _s.InstalledModTag ? $"   ·   update available: {_latest.Tag}" : ""))
                         : new("✖", Bad, "Mod", "not installed: press 'Check for updates' to install"));
        }

        string dataState = "install the mod first";
        Brush dataColor = Bad;
        bool dataReady = false;
        if (snErr == null && bzErr == null && File.Exists(Pipeline.PipelineJson))
        {
            try
            {
                var p = Pipeline.LoadPipeline()!;
                var pending = new Pipeline(_s, _log).Pending(p, Pipeline.LoadState());
                dataReady = pending.Count == 0;
                dataState = dataReady ? $"built ({p.Steps.Count} steps)" : $"{pending.Count} of {p.Steps.Count} build steps to run: press 'Build mod data'";
                dataColor = dataReady ? Ok : Warn;
            }
            catch (Exception e) { dataState = "pipeline.json unreadable: " + e.Message; }
        }
        rows.Add(new(dataReady ? "✔" : "!", dataColor, "Mod data", dataState));
        StatusList.ItemsSource = rows;
        DepList.ItemsSource = Dependencies.All.Select(d =>
        {
            bool have = snErr == null && d.IsInstalled(_s.SubnauticaDir!);
            return new DepRow(d, have ? "✔" : "✖", have ? Ok : Bad, d.Description + (have ? "" : "   (missing)"),
                              have ? "Reinstall" : "Install", snErr == null && _cts == null);
        }).ToList();

        bool idle = _cts == null;
        PlayButton.IsEnabled = idle && snErr == null && bep && mod;
        PlayButton.ToolTip = dataReady ? null : "Mod data not fully built: the game may start without Below Zero content";
        BuildButton.IsEnabled = idle && snErr == null && bzErr == null && File.Exists(Pipeline.PipelineJson);
        UpdateButton.IsEnabled = idle;
        CancelButton.IsEnabled = !idle;
        Busy.IsIndeterminate = !idle;
    }

    private async Task RunBusy(Func<CancellationToken, Task> work)
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        Refresh();
        try { await work(_cts.Token); }
        catch (OperationCanceledException) { Log("Cancelled."); }
        catch (Exception e) { Log("ERROR: " + e.Message); }
        finally { _cts.Dispose(); _cts = null; Refresh(); }
    }

    // ------------------------------------------------------------------ play / update / build

    private bool DataBuilt()
    {
        try
        {
            var p = Pipeline.LoadPipeline();
            return p != null && PathsValid && new Pipeline(_s, _log).Pending(p, Pipeline.LoadState()).Count == 0;
        }
        catch { return false; }
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (!DataBuilt() && MessageBox.Show(this,
                "The mod data hasn't been built yet, so the Below Zero half of the world will be missing.\n\n" +
                "Press 'Build mod data' first (about 5 minutes). Start the game anyway?",
                "Tale of Two Waters", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var dir = _s.SubnauticaDir!;
        if (GameLocator.IsSteamInstall(dir))
            Process.Start(new ProcessStartInfo($"steam://rungameid/{GameLocator.SubnauticaSteamId}") { UseShellExecute = true });
        else
            Process.Start(new ProcessStartInfo(Path.Combine(dir, GameLocator.ExeName(Game.Subnautica))) { WorkingDirectory = dir, UseShellExecute = true });
        Log("Starting Subnautica...");
    }

    private async void Update_Click(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(quiet: false);

    private async Task CheckUpdatesAsync(bool quiet)
    {
        await RunBusy(async ct =>
        {
            if (!quiet) Log("Checking GitHub for updates...");
            ReleaseInfo? r;
            try { r = await Updater.GetLatestAsync(_s.IncludePrereleases, ct); }
            catch (Exception ex) { Log("Could not reach GitHub: " + ex.Message); return; }
            _latest = r;
            if (r == null) { Log("No releases published yet."); return; }

            if (Updater.LauncherIsOutdated(r))
            {
                if (MessageBox.Show(this, $"A new launcher ({r.Tag}) is available. Update and restart now?", "Tale of Two Waters", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                {
                    var exe = await Updater.DownloadAsync(r.LauncherUrl!, Updater.LauncherAsset, _log, ct);
                    Updater.ReplaceLauncherAndRestart(exe);
                    return;
                }
            }

            bool installed = _s.PluginDir != null && Prerequisites.HasMod(_s.PluginDir);
            if (installed && r.Tag == _s.InstalledModTag) { if (!quiet) Log($"The mod is up to date ({r.Tag})."); return; }
            if (r.ModZipUrl == null) { Log($"Release {r.Tag} has no mod package."); return; }
            if (GameLocator.Validate(Game.Subnautica, _s.SubnauticaDir) != null) { Log("Set the Subnautica folder first (Game folders tab)."); return; }
            if (Process.GetProcessesByName("Subnautica").Length > 0) { Log("Close Subnautica before updating the mod."); return; }

            var what = installed ? $"Update the mod from {_s.InstalledModTag ?? "your current version"} to {r.Tag}?" : $"Install Tale of Two Waters {r.Tag}?";
            if (!string.IsNullOrWhiteSpace(r.Notes)) what += "\n\n" + (r.Notes.Length > 900 ? r.Notes[..900] + "…" : r.Notes);
            if (MessageBox.Show(this, what, "Tale of Two Waters", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;

            Log($"Downloading {r.Tag}...");
            var zip = await Updater.DownloadAsync(r.ModZipUrl, $"{Updater.ModZipPrefix}{r.Tag}.zip", _log, ct);
            Updater.InstallModZip(zip, _s.PluginDir!, _log);
            _s.InstalledModTag = r.Tag;
            _s.Save();
            Log($"Tale of Two Waters {r.Tag} installed.");
            LoadConfig();
            var p = Pipeline.LoadPipeline();
            if (p != null && PathsValid && new Pipeline(_s, _log).Pending(p, Pipeline.LoadState()).Count > 0)
                Log("This version needs mod data built: press 'Build mod data'.");
        });
    }

    private async void Build_Click(object sender, RoutedEventArgs e)
    {
        if (Process.GetProcessesByName("Subnautica").Length > 0) { Log("Close Subnautica before building mod data."); return; }
        bool force = (Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;
        if (force) Log("Shift held: rebuilding everything.");
        await RunBusy(async ct =>
        {
            Log("Building mod data from your own game installs. The first build takes a while and needs about 3 GB of free space.");
            await new Pipeline(_s, _log).RunAsync(force, ct);
        });
    }

    private static class Keyboard { public static System.Windows.Input.ModifierKeys Modifiers => System.Windows.Input.Keyboard.Modifiers; }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    // ------------------------------------------------------------------ requirements

    private void DepPage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DepRow r)
            Process.Start(new ProcessStartInfo(r.Dep.PageUrl) { UseShellExecute = true });
    }

    private async void InstallDep_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DepRow r || _s.SubnauticaDir == null) return;
        if (Process.GetProcessesByName("Subnautica").Length > 0) { Log("Close Subnautica first."); return; }
        var where = Path.GetFullPath(r.Dep.ExtractRoot(_s.SubnauticaDir));
        if (MessageBox.Show(this, $"Download the latest {r.Dep.Description} from github.com/{r.Dep.Repo} and install it into\n{where}?\n\nExisting BepInEx settings files are kept.",
                "Tale of Two Waters", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunBusy(async ct => { await Dependencies.InstallAsync(r.Dep, _s.SubnauticaDir!, _log, ct); });
    }

    // ------------------------------------------------------------------ folders

    private void BrowseSn_Click(object sender, RoutedEventArgs e) => Browse(Game.Subnautica);
    private void BrowseBz_Click(object sender, RoutedEventArgs e) => Browse(Game.BelowZero);

    private void Browse(Game g)
    {
        var dlg = new OpenFolderDialog { Title = $"Select the {GameLocator.DisplayName(g)} folder (the one with {GameLocator.ExeName(g)})" };
        if (dlg.ShowDialog(this) != true) return;
        if (g == Game.Subnautica) SnPath.Text = dlg.FolderName; else BzPath.Text = dlg.FolderName;
        Paths_Changed(this, new RoutedEventArgs());
    }

    private void Paths_Changed(object sender, RoutedEventArgs e)
    {
        _s.SubnauticaDir = string.IsNullOrWhiteSpace(SnPath.Text) ? null : SnPath.Text.Trim();
        _s.BelowZeroDir = string.IsNullOrWhiteSpace(BzPath.Text) ? null : BzPath.Text.Trim();
        _s.Save();
        Refresh();
        LoadConfig();
    }

    private void Detect_Click(object sender, RoutedEventArgs e)
    {
        SnPath.Text = GameLocator.Find(Game.Subnautica) ?? SnPath.Text;
        BzPath.Text = GameLocator.Find(Game.BelowZero) ?? BzPath.Text;
        Paths_Changed(sender, e);
    }

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        _s.CheckUpdatesOnStart = CheckOnStart.IsChecked == true;
        _s.IncludePrereleases = Prereleases.IsChecked == true;
        _s.Save();
    }

    private void OpenPlugin_Click(object sender, RoutedEventArgs e) => OpenFolder(_s.PluginDir);
    private void OpenAppData_Click(object sender, RoutedEventArgs e) => OpenFolder(Settings.AppDataDir);

    private void OpenFolder(string? dir)
    {
        if (dir == null || !Directory.Exists(dir)) { Log("Folder does not exist yet: " + dir); return; }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    // ------------------------------------------------------------------ mod settings

    private void LoadConfig()
    {
        _cfg = null;
        _rows = new();
        var path = _s.ConfigFile;
        if (path == null || !File.Exists(path))
        {
            ConfigState.Text = "The settings file is created the first time the game runs with the mod installed.";
            ConfigList.ItemsSource = null;
            return;
        }
        try
        {
            _cfg = BepInExConfig.Load(path);
            _rows = _cfg.Entries.Select(x => new ConfigRow(x)).ToList();
            ConfigState.Text = $"{_rows.Count} settings in {path}. Changes apply the next time the game starts.";
        }
        catch (Exception ex) { ConfigState.Text = "Could not read the settings file: " + ex.Message; }
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var f = ConfigFilter.Text.Trim();
        ConfigList.ItemsSource = string.IsNullOrEmpty(f) ? _rows
            : _rows.Where(r => r.Key.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Section.Contains(f, StringComparison.OrdinalIgnoreCase)
                               || r.Description.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void ConfigFilter_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => ApplyFilter();
    private void ConfigEdited(object sender, RoutedEventArgs e) { if (_cfg != null) ConfigState.Text = "Unsaved changes."; }
    private void ReloadConfig_Click(object sender, RoutedEventArgs e) => LoadConfig();

    private void SaveConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg == null) return;
        if (Process.GetProcessesByName("Subnautica").Length > 0)
        {
            ConfigState.Text = "Close Subnautica first: the game rewrites this file while it runs.";
            return;
        }
        try
        {
            _cfg.Save();
            ConfigState.Text = $"Saved ({_cfg.Entries.Count(x => x.Changed)} changed). A backup is next to the file (.bak).";
            foreach (var x in _cfg.Entries) x.Changed = false;
        }
        catch (Exception ex) { ConfigState.Text = "Save failed: " + ex.Message; }
    }
}
