using System;
using System.Diagnostics;
using System.IO;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.2.0 (5c-3) — drains the UnifiedServer's stdout/stderr pipes.
    ///
    /// Root cause of the ~97 s lobby-start pause (see docs/QUICKPLAY_MATCHING.md
    /// section "5c-3: причина паузы"): the mod redirected the server's
    /// stdout/stderr but nobody read them, so the ~4 KB pipe buffer filled up
    /// and the server's logging thread blocked on a console write. Everything
    /// released only when the game (the process holding the pipe) closed.
    ///
    /// This class reads BOTH streams asynchronously and appends the lines to
    /// &lt;game root&gt;/Logs/UnifiedServer_console.log (capped at 5 MB, rolled
    /// to .1 when exceeded).
    ///
    /// Rules: never block, never throw outward, never call anything on the
    /// game's main thread. If the file write fails the line is dropped, but
    /// the pipe is always drained. Works identically on Windows and
    /// Wine/Proton (only System.Diagnostics.Process + System.IO).
    /// </summary>
    public static class ServerConsoleLog
    {
        private const long MaxFileSize = 5L * 1024 * 1024; // 5 MB
        private const int MaxLineLength = 4096;

        private static readonly object _lock = new object();
        private static string? _path;
        private static bool _initFailed;
        private static long _size;

        public static string? LogPath => _path;

        /// <summary>
        /// Attach async readers to a freshly started server process.
        /// Safe to call once per process; failures are swallowed.
        /// </summary>
        public static void Attach(Process process)
        {
            try
            {
                process.OutputDataReceived += OnLine;
                process.ErrorDataReceived += OnLine;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch
            {
                // never crash the game over console capture
            }
        }

        // Runs on a thread-pool thread (DataReceived event), not the main thread.
        private static void OnLine(object sender, DataReceivedEventArgs e)
        {
            if (e?.Data == null)
                return;
            try
            {
                var line = e.Data;
                if (line.Length > MaxLineLength)
                    line = line.Substring(0, MaxLineLength) + "...(truncated)";
                var stamped = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}";
                lock (_lock)
                {
                    try
                    {
                        EnsurePath();
                        if (_path == null)
                            return;
                        if (_size > MaxFileSize)
                        {
                            // roll: existing log -> .1, start fresh
                            var rolled = _path + ".1";
                            if (File.Exists(rolled))
                                File.Delete(rolled);
                            File.Move(_path, rolled);
                            _size = 0;
                        }
                        File.AppendAllText(_path, stamped + Environment.NewLine);
                        _size += stamped.Length + 1;
                    }
                    catch
                    {
                        // drop the line; the pipe is drained anyway
                    }
                }
            }
            catch
            {
                // never throw outward
            }
        }

        // Same candidate/fallback pattern as ModLog.Init().
        private static void EnsurePath()
        {
            if (_path != null || _initFailed)
                return;
            var candidates = new[]
            {
                Path.Combine(Environment.CurrentDirectory, "Logs", "UnifiedServer_console.log"),
                Path.Combine(Environment.CurrentDirectory, "UnifiedServer_console.log"),
                Path.Combine(Path.GetTempPath(), "UnifiedServer_console.log"),
            };
            foreach (var candidate in candidates)
            {
                try
                {
                    var dir = Path.GetDirectoryName(candidate);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);
                    File.AppendAllText(candidate, "");
                    _path = candidate;
                    _size = new FileInfo(candidate).Length;
                    break;
                }
                catch
                {
                    // try next candidate
                }
            }
            if (_path == null)
                _initFailed = true;
        }
    }
}
