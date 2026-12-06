using System.Windows;

namespace TaleOfTwoWaters.Launcher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Core.Updater.CleanupOldLauncher();
        // Developer check: TaleOfTwoWatersLauncher.exe --decompile <dll> <outDir>  (no window; same code the build uses)
        if (e.Args.Length == 3 && e.Args[0] == "--decompile")
        {
            int code = 0;
            try { Core.Decompiler.Decompile(e.Args[1], e.Args[2], new Progress<string>(_ => { }), CancellationToken.None); }
            catch (Exception ex) { System.IO.File.WriteAllText(System.IO.Path.Combine(e.Args[2], "error.txt"), ex.ToString()); code = 1; }
            Shutdown(code);
            return;
        }
        // Developer check: --install-dep <BepInEx|Nautilus> <folder>  (installs into that folder, no window)
        if (e.Args.Length == 3 && e.Args[0] == "--install-dep")
        {
            int code = 0;
            try
            {
                var dep = Core.Dependencies.All.First(d => d.Name.Equals(e.Args[1], StringComparison.OrdinalIgnoreCase));
                Task.Run(() => Core.Dependencies.InstallAsync(dep, e.Args[2], new Progress<string>(_ => { }), CancellationToken.None)).GetAwaiter().GetResult();
            }
            catch (Exception ex) { System.IO.File.WriteAllText(System.IO.Path.Combine(e.Args[2], "error.txt"), ex.ToString()); code = 1; }
            Shutdown(code);
            return;
        }
        // Developer check: --selftest-build <release.zip> <pluginDir> <log.txt>
        // Installs the zip and runs the whole data build into pluginDir (not the game's plugin folder), no window.
        if (e.Args.Length == 4 && e.Args[0] == "--selftest-build")
        {
            int code = 1;
            using var log = new System.IO.StreamWriter(e.Args[3], false) { AutoFlush = true };
            var prog = new SyncLog(log);
            try
            {
                var s = Core.Settings.Load();
                s.PluginDirOverride = e.Args[2];
                Core.Updater.InstallModZip(e.Args[1], e.Args[2], prog);
                bool ok = Task.Run(() => new Core.Pipeline(s, prog).RunAsync(true, CancellationToken.None)).GetAwaiter().GetResult();
                code = ok ? 0 : 2;
            }
            catch (Exception ex) { log.WriteLine("EXCEPTION " + ex); }
            Shutdown(code);
            return;
        }
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "Tale of Two Waters", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        base.OnStartup(e);
    }

    private sealed class SyncLog : IProgress<string>
    {
        private readonly System.IO.StreamWriter _w;
        public SyncLog(System.IO.StreamWriter w) { _w = w; }
        public void Report(string value) { lock (_w) _w.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + value); }
    }
}
