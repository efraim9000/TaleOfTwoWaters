using System;
using System.Collections.Concurrent;
using System.IO;

namespace TaleOfTwoWaters
{
    /// <summary>
    /// Records which StreamingAssets files the game touches. Discovery tool: it shows exactly
    /// how terrain/entity data is loaded without guessing class names. Thread-safe; logs are
    /// flushed from the main thread.
    /// </summary>
    internal static class IoTrace
    {
        private static bool _enabled;
        private static int _limit;
        private static int _count;
        private static string _marker;
        private static readonly ConcurrentDictionary<string, byte> Seen = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentQueue<string> Pending = new ConcurrentQueue<string>();
        private static StreamWriter _file;

        public static void Init(bool enabled, int limit, string hostStreamingAssets)
        {
            _enabled = enabled;
            _limit = limit;
            _marker = "StreamingAssets";
            if (!enabled) return;
            try
            {
                // Opened before hooks are installed, so it does not trace itself.
                _file = new StreamWriter(Path.Combine(Plugin.PluginDir, "io_trace.txt"), false) { AutoFlush = true };
                _file.WriteLine("# StreamingAssets root: " + hostStreamingAssets);
            }
            catch (Exception e) { Plugin.Log.LogWarning("io_trace.txt: " + e.Message); }
        }

        public static void Record(string path, string redirectedTo)
        {
            if (!_enabled || _count >= _limit) return;
            if (path.IndexOf(_marker, StringComparison.OrdinalIgnoreCase) < 0) return;
            if (!Seen.TryAdd(path, 0)) return;
            System.Threading.Interlocked.Increment(ref _count);
            Pending.Enqueue(redirectedTo == null ? "READ     " + path : "REDIRECT " + path + "  ->  " + redirectedTo);
        }

        public static void Flush()
        {
            while (Pending.TryDequeue(out var line))
            {
                Plugin.Log.LogInfo("[io] " + line);
                _file?.WriteLine(line);
                if (_count >= _limit && Pending.IsEmpty)
                    _file?.WriteLine("# trace limit reached");
            }
        }
    }
}
