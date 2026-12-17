using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.1.2 — mod-local diagnostic log file.
    ///
    /// Writes to &lt;game root&gt;/Logs/MultiplayerLocalHost.log (fallbacks: game
    /// root, then %TEMP%). Every diagnostic the mod produces — network
    /// interfaces/IPs at boot, discovery beacons, self-heal ticks, server
    /// selection state — is appended here, so a friend can send this single
    /// file to diagnose "the tile is missing" without the full IPA log.
    ///
    /// Logging must never crash the game: every write is swallowed.
    /// </summary>
    public static class ModLog
    {
        private static readonly object _lock = new object();
        private const long MaxLogBytes = 5L * 1024 * 1024; // v3.6.2: rotate at 5 MB
        private static string? _path;
        private static long _sizeBytes;
        private static bool _initFailed;
        private static bool _envDumped;

        public static string? LogPath => _path;

        public static void Init()
        {
            lock (_lock)
            {
                if (_path != null || _initFailed)
                    return;

                var candidates = new[]
                {
                    Path.Combine(Environment.CurrentDirectory, "Logs", "MultiplayerLocalHost.log"),
                    Path.Combine(Environment.CurrentDirectory, "MultiplayerLocalHost.log"),
                    Path.Combine(Path.GetTempPath(), "MultiplayerLocalHost.log"),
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
                        try { _sizeBytes = new FileInfo(candidate).Length; } catch { _sizeBytes = 0; }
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

        private static void Write(string level, string message)
        {
            try
            {
                Init();
                if (_path == null)
                    return;
                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";
                lock (_lock)
                {
                    File.AppendAllText(_path, line + Environment.NewLine);
                    _sizeBytes += line.Length + Environment.NewLine.Length;
                    if (_sizeBytes > MaxLogBytes)
                        RotateLocked(_path);
                }
            }
            catch
            {
                // logging must never crash the game
            }
        }

        /// <summary>v3.6.2: rotation (log -> log.1) so the mod log cannot grow without limit.</summary>
        private static void RotateLocked(string path)
        {
            try
            {
                var old = path + ".1";
                if (File.Exists(old))
                    File.Delete(old);
                if (File.Exists(path))
                    File.Move(path, old);
                _sizeBytes = 0;
            }
            catch
            {
                // best effort: keep appending if rotation is not possible
            }
        }

        public static void Info(string message) => Write("INFO", message);
        public static void Warn(string message) => Write("WARN", message);
        public static void Error(string message) => Write("ERROR", message);

        /// <summary>
        /// One-shot boot dump: OS, working dir, log path, every network
        /// interface with its IPs, Radmin/announce IP, server folder state.
        /// This is the first thing to read when a friend reports a problem.
        /// </summary>
        public static void DumpEnvironment(string version)
        {
            lock (_lock)
            {
                if (_envDumped)
                    return;
                _envDumped = true;
            }

            Info($"=== MultiplayerLocalHost v{version} diagnostics ===");
            Info($"OS: {Environment.OSVersion}");
            Info($"CurrentDirectory: {Environment.CurrentDirectory}");
            Info($"Log file: {LogPath}");
            try
            {
                var serverDir = LocalHostManager.ServerDirectory;
                Info($"ServerDirectory: {serverDir} (exists: {Directory.Exists(serverDir)})");
            }
            catch (Exception e)
            {
                Error($"ServerDirectory check failed: {e.Message}");
            }

            try
            {
                foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
                {
                    var ips = new StringBuilder();
                    try
                    {
                        foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
                        {
                            if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                                continue;
                            ips.Append(unicast.Address.ToString()).Append(' ');
                        }
                    }
                    catch
                    {
                        // some interfaces throw on GetIPProperties — keep going
                    }

                    Info($"IFACE: name='{iface.Name}' type={iface.NetworkInterfaceType} " +
                         $"status={iface.OperationalStatus} ips=[{ips.ToString().Trim()}]");
                }
            }
            catch (Exception e)
            {
                Error($"Interface dump failed: {e.Message}");
            }

            try
            {
                Info($"Radmin IP: {RadminAdapter.GetRadminIp() ?? "<not found>"}");
                Info($"Announce IP: {RadminAdapter.GetAnnounceIp() ?? "<not found>"}");
            }
            catch (Exception e)
            {
                Error($"Announce IP check failed: {e.Message}");
            }
        }
    }
}
