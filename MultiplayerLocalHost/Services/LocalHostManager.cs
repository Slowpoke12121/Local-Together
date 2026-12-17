using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MultiplayerCore.Patchers;
using SiraUtil.Logging;

namespace MultiplayerLocalHost.Services
{
    public enum LocalServerState
    {
        Stopped,
        Starting,
        Running,
    }

    /// <summary>
    /// Manages a local UnifiedServer instance (bundled in Plugins/MultiplayerLocalHost/server)
    /// and wires it into BeatTogether's server selection + MultiplayerCore network config.
    /// </summary>
    public class LocalHostManager : IDisposable
    {
        public const int ApiPort = 8989;

        private static readonly string[] ServerProcessNames =
        {
            "BeatTogether.UnifiedServer",
        };

        private readonly SiraLog _logger;
        // v3 stage 1: own server catalog + selection (replaces BeatTogether.Config / ServerDetailsRegistry).
        private readonly ServerCatalog _catalog;
        private readonly NetworkConfigPatcher _networkConfig;

        /// <summary>Set in the constructor; used by UI code that isn't Zenject-bound.</summary>
        public static LocalHostManager? Instance;

        private Process? _serverProcess;
        // v3.6.18: volatile — written from health-check/prep threads and read from the main thread.
        private volatile LocalServerState _state = LocalServerState.Stopped;
        // v3.6.18: bumped on every start/stop so a stale health-check cannot publish Running,
        // re-register the server or start the beacon after StopLocalServer.
        private int _serverGeneration;
        private readonly HttpClient _httpClient;
        private string? _lastLocalIp;
        private Thread? _selfHealThread;
        private volatile bool _selfHealStop;
        private Thread? _probeThread;
        private volatile bool _probeStop;

        public event Action<LocalServerState>? StateChanged;

        public LocalHostManager(
            SiraLog logger,
            ServerCatalog catalog,
            NetworkConfigPatcher networkConfig)
        {
            _logger = logger;
            _catalog = catalog;
            _networkConfig = networkConfig;
            _networkConfigRef = networkConfig;
            Instance = this;
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(3),
            };

            // v3.6.18: the plugin bootstraps the loops only once. If the menu context is recreated
            // mid-session (new LocalHostManager instance), start its loops here as well.
            if (_loopsBootstrapped)
            {
                try { StartDiscovery(); } catch (Exception e) { ModLog.Warn($"StartDiscovery (re-init) failed: {e.Message}"); }
                try { StartSelfHeal(); } catch (Exception e) { ModLog.Warn($"StartSelfHeal (re-init) failed: {e.Message}"); }
                try { StartStatusProbe(); } catch (Exception e) { ModLog.Warn($"StartStatusProbe (re-init) failed: {e.Message}"); }
            }
        }

        // v3.6.18: set once the plugin has started our loops (process lifetime, not menu context).
        private static volatile bool _loopsBootstrapped;

        public LocalServerState State => _state;

        /// <summary>
        /// True while a local (LAN) server is the selected multiplayer server.
        /// Used by ServerStatusPatch to skip the 60s "Checking Server Status"
        /// request to master.beattogether.systems (the no-VPN hang fix).
        /// </summary>
        public static volatile bool IsLocalServerActive;

        /// <summary>
        /// True while THIS machine is hosting the local server (v2.0.0).
        /// The lobby code-field patch uses it to show "IP:port" instead of the room code.
        /// </summary>
        public static volatile bool IsHosting;

        /// <summary>
        /// The endpoint announced to friends ("IP:port") — set when a local server
        /// is registered/connected. Shown in the vanilla lobby code field (v2.0.0).
        /// </summary>
        public static volatile string? AnnouncedEndpoint;

        /// <summary>
        /// v2.3.0: the host machine's IP (as seen by this client), or null. Set on the
        /// joiner when a local server is applied (discovery beacon or ConnectTo). Used
        /// by the song-download client to target the host's /song/ endpoint.
        /// </summary>
        public static string? HostIp => Instance?._lastLocalIp;

        // v3.6: in-game (Steam) player name, fetched from the game's platform user model.
        private static volatile string? _playerName;

        public static string? PlayerName => _playerName;

        /// <summary>v3.6: fetch the platform (Steam/Beat Saber) user name for server tiles and the beacon.</summary>
        public static void StartUserNameFetch(IPlatformUserModel? model)
        {
            if (model == null || _playerName != null)
                return;
            Task.Run(async () =>
            {
                try
                {
                    var task = model.GetUserInfo(CancellationToken.None);
                    var done = await Task.WhenAny(task, Task.Delay(8000)).ConfigureAwait(false);
                    if (!ReferenceEquals(done, task))
                    {
                        ModLog.Warn("Player name fetch: timeout");
                        return;
                    }
                    var info = await task.ConfigureAwait(false);
                    var name = Discovery.SanitizeName(info?.userName);
                    if (name.Length == 0)
                    {
                        ModLog.Warn("Player name fetch: empty name");
                        return;
                    }
                    _playerName = name;
                    ModLog.Info($"Player name (Steam/in-game): \"{name}\"");
                    Instance?.RefreshOwnDisplayName();
                }
                catch (Exception e)
                {
                    ModLog.Warn($"Player name fetch failed: {e.Message}");
                }
            });
        }

        private void RefreshOwnDisplayName()
        {
            try
            {
                var ip = RadminAdapter.GetRadminIp();
                if (ip == null)
                    return;
                var apiUrl = $"http://{ip}:{ApiPort}";
                var display = BuildLocalServerName(ip);
                var entry = _catalog.FindByApiUrl(apiUrl);
                if (entry != null && !string.Equals(entry.Name, display, StringComparison.Ordinal))
                {
                    entry.Name = display;
                    ModLog.Info($"Local server entry renamed: {display}");
                    BeatTogetherBridge.SyncFromCatalog();
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"RefreshOwnDisplayName error: {e.Message}");
            }
        }

        public static string ServerDirectory => Path.Combine(
            Environment.CurrentDirectory, "Plugins", "MultiplayerLocalHost", "server");

        /// <summary>
        /// Full path of the UnifiedServer executable (single source of truth,
        /// used by both StartLocalServer and the host detection in AutoStart).
        /// </summary>
        public static string ServerExecutablePath => Path.Combine(
            ServerDirectory, "BeatTogether.UnifiedServer.exe");

        #region LAN IP detection

        /// <summary>
        /// All non-loopback IPv4 addresses of running interfaces (LAN IPs friends can reach).
        /// </summary>
        public static List<string> LanIps()
        {
            var result = new List<string>();
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (iface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    var ip = unicast.Address.ToString();
                    // Skip APIPA (169.254.x.x) link-local addresses
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    if (!result.Contains(ip))
                        result.Add(ip);
                }
            }
            return result;
        }

        /// <summary>
        /// Best-guess primary LAN IP (private ranges first: 192.168.x, 172.16-31.x, 10.x).
        /// </summary>
        public static string? PrimaryLanIp()
        {
            var ips = LanIps();
            return ips.FirstOrDefault(ip => ip.StartsWith("192.168.", StringComparison.Ordinal))
                   ?? ips.FirstOrDefault(Private172)
                   ?? ips.FirstOrDefault(ip => ip.StartsWith("10.", StringComparison.Ordinal))
                   ?? ips.FirstOrDefault();
        }

        private static bool Private172(string ip)
        {
            return ip.StartsWith("172.16.", StringComparison.Ordinal)
                   || ip.StartsWith("172.17.", StringComparison.Ordinal)
                   || ip.StartsWith("172.18.", StringComparison.Ordinal)
                   || ip.StartsWith("172.19.", StringComparison.Ordinal)
                   || ip.StartsWith("172.20.", StringComparison.Ordinal)
                   || ip.StartsWith("172.21.", StringComparison.Ordinal)
                   || ip.StartsWith("172.22.", StringComparison.Ordinal)
                   || ip.StartsWith("172.23.", StringComparison.Ordinal)
                   || ip.StartsWith("172.24.", StringComparison.Ordinal)
                   || ip.StartsWith("172.25.", StringComparison.Ordinal)
                   || ip.StartsWith("172.26.", StringComparison.Ordinal)
                   || ip.StartsWith("172.27.", StringComparison.Ordinal)
                   || ip.StartsWith("172.28.", StringComparison.Ordinal)
                   || ip.StartsWith("172.29.", StringComparison.Ordinal)
                   || ip.StartsWith("172.30.", StringComparison.Ordinal)
                   || ip.StartsWith("172.31.", StringComparison.Ordinal);
        }

        #endregion

        #region Server lifecycle

        /// <summary>
        /// v3.6.2: kills only server processes whose executable path equals our server exe path
        /// (orphans from a previous run / stop). A user's own BeatTogether.UnifiedServer from
        /// another folder is never touched.
        /// </summary>
        private void KillOwnServerProcesses(string reason)
        {
            try
            {
                var fullExePath = Path.GetFullPath(ServerExecutablePath);
                foreach (var name in ServerProcessNames)
                {
                    Process[] procs;
                    try { procs = Process.GetProcessesByName(name); }
                    catch (Exception e)
                    {
                        _logger.Warn($"{reason}: could not enumerate processes '{name}': {e.Message}");
                        continue;
                    }
                    foreach (var proc in procs)
                    {
                        try
                        {
                            var procPath = proc.MainModule?.FileName;
                            if (procPath == null)
                            {
                                _logger.Debug($"{reason}: skip {proc.Id} ({name}) - MainModule unavailable");
                                continue;
                            }
                            var procFull = Path.GetFullPath(procPath);
                            if (!string.Equals(procFull, fullExePath, StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.Debug($"{reason}: skip {proc.Id} - path mismatch {procPath} != {fullExePath}");
                                continue;
                            }
                            _logger.Debug($"{reason}: killing {proc.Id} ({procPath})");
                            proc.Kill();
                            proc.WaitForExit(3000);
                        }
                        catch (Exception e)
                        {
                            _logger.Warn($"{reason}: could not kill process {proc.Id}: {e.Message}");
                        }
                        finally
                        {
                            try { proc.Dispose(); } catch { /* best effort */ }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _logger.Warn($"{reason}: error: {e.Message}");
            }
        }

        public void StartLocalServer()
        {
            var serverDir = ServerDirectory;

            // v3 stage 2: Radmin is mandatory (no LAN/loopback fallback).
            var announceIp = RadminAdapter.GetAnnounceIp();
            if (announceIp == null)
            {
                ModLog.Error("StartLocalServer: Radmin VPN not found — server not started (Radmin required in v3)");
                _logger.Error("UnifiedServer not started: Radmin VPN interface not found");
                SetState(LocalServerState.Stopped);
                return;
            }
            var announce = announceIp;
            // v3.6.18: generation at entry — a Stop/cancel during the slow steps below must win.
            var entryGen = Volatile.Read(ref _serverGeneration);

            // v3.6.2: kill our own orphaned server BEFORE verifying/installing files
            // (otherwise a locked exe blocks reinstall of an updated embedded server).
            KillOwnServerProcesses("StartLocalServer orphan");

            // v3.6.7: fail-closed integrity: start only if the embedded server verified/installed
            // successfully (EnsureServerInstalled returns false on a failed SHA256/install).
            if (!EnsureServerInstalled(announce))
            {
                _logger.Error("UnifiedServer integrity check/install failed — refusing to start server");
                ModLog.Error("StartLocalServer: server integrity verification FAILED — server not started (fail-closed)");
                SetState(LocalServerState.Stopped);
                return;
            }

            var exePath = ServerExecutablePath;
            if (!File.Exists(exePath))
            {
                _logger.Error($"UnifiedServer not found at {exePath} — embedded server install failed?");
                ModLog.Error($"StartLocalServer: UnifiedServer missing at {exePath} (embedded install failed)");
                SetState(LocalServerState.Stopped);
                return;
            }

            // v3 stage 4: song probe starts together with the server (host on demand).
            try { SongProbeListener.Start(announce); } catch (Exception e) { ModLog.Warn($"SongProbeListener.Start failed: {e.Message}"); }
            try { SongFolderProbe.Start(); } catch (Exception e) { ModLog.Warn($"SongFolderProbe.Start failed: {e.Message}"); }

            // Advertise the Radmin IP to clients: HostEndpoint is the ENet
            // endpoint the server tells clients to connect to (NOT the bind
            // address — 0.0.0.0 here caused CFR-5 "server does not exist").
            PatchHostEndpoint(serverDir, announce);

            // Firewall rules (best effort — may need admin once)
            EnsureFirewallRules(true);

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = serverDir,
                UseShellExecute = false,
                // v3.4.3: do not pop a console window for the server process
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            // v3.6.18: final launch transition is serialized and re-validates cancellation/stop:
            // a StopLocalServer / CancelHostingPrep that happened while we were installing,
            // patching or running netsh must win over this start.
            Process startedProc = null;
            int myGen;
            lock (_lifecycleGate)
            {
                if (entryGen != Volatile.Read(ref _serverGeneration))
                {
                    ModLog.Info("StartLocalServer: aborted — stopped/cancelled while preparing");
                    return;
                }
                if (_hostPrepCancel)
                {
                    ModLog.Info("StartLocalServer: aborted — hosting preparation was cancelled");
                    return;
                }
                SetState(LocalServerState.Starting);
                myGen = Interlocked.Increment(ref _serverGeneration);
                try
                {
                    startedProc = Process.Start(startInfo);
                    _serverProcess = startedProc;
                    ServerProcessGuard.Assign(startedProc);
                }
                catch (Exception e)
                {
                    _logger.Error($"Failed to start UnifiedServer: {e.Message}");
                    SetState(LocalServerState.Stopped);
                    return;
                }
            }
            if (startedProc != null)
            {
                // v2.2.0 (5c-3): drain stdout/stderr asynchronously — an unread
                // pipe buffer was blocking the server's logging thread and
                // stalling lobby start for ~97 s (docs/QUICKPLAY_MATCHING.md 5c-3).
                // (outside the lifecycle gate: pipe setup/logging must not block a stop)
                ServerConsoleLog.Attach(startedProc);
                _logger.Info($"Started UnifiedServer (pid {startedProc.Id}), console capture -> {ServerConsoleLog.LogPath ?? "not initialized yet"}");
            }

            // Health-check in the background, then register + select our local server
            // v3.6.18: capture our generation + process; if the server was stopped (or restarted)
            // in the meantime, this health-check must not publish Running / re-register / start
            // the beacon (it used to resurrect a phantom host after StopLocalServer).
            bool StillCurrent() =>
                myGen == Volatile.Read(ref _serverGeneration) &&
                ReferenceEquals(_serverProcess, startedProc);
            Task.Run(async () =>
            {
                // v3.6.16: faster polling (250 ms, same ~30 s total) - Create Server no longer
                // blocks the main thread for ~1.5 s waiting for the first 1.5 s tick.
                for (var i = 0; i < 120; i++)
                {
                    if (!StillCurrent())
                        return;
                    try
                    {
                        startedProc?.Refresh();
                        if (startedProc != null && startedProc.HasExited)
                            break;

                        using var response = await _httpClient.GetAsync(
                                $"http://{announce}:{ApiPort}/status").ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                        {
                            // v3.6.18: side effects are published under the lifecycle gate so a
                            // concurrent Stop cannot interleave between check and publication.
                            lock (_lifecycleGate)
                            {
                                if (!StillCurrent())
                                    return;
                                SetState(LocalServerState.Running);
                                // v3.2.1: IsHosting is set only on Create Server confirm (SetHostConfirmed)
                                RegisterAndSelectLocalServer(announce);
                                Discovery.StartResponder();
                                _logger.Info($"UnifiedServer is up and running (announce IP: {announce})");
                            }
                            return;
                        }
                    }
                    catch (Exception)
                    {
                        // not ready yet
                    }

                    await Task.Delay(250).ConfigureAwait(false);
                }

                if (!StillCurrent())
                    return;
                startedProc?.Refresh();
                if (startedProc != null && !startedProc.HasExited)
                {
                    lock (_lifecycleGate)
                    {
                        if (!StillCurrent())
                            return;
                        SetState(LocalServerState.Running);
                        // v3.2.1: IsHosting is set only on Create Server confirm (SetHostConfirmed)
                        RegisterAndSelectLocalServer(announce);
                        Discovery.StartResponder();
                        _logger.Warn("UnifiedServer health check timed out, but the process is alive — assuming running");
                    }
                }
                else
                {
                    lock (_lifecycleGate)
                    {
                        if (StillCurrent())
                            SetState(LocalServerState.Stopped);
                    }
                    _logger.Error("UnifiedServer exited during startup or never answered /status");
                }
            });
        }

        // v3 stage 3: embedded server install (server.zip + server.manifest.json resources).
        private static readonly object _installLock = new object();
        private volatile bool _serverVerifiedThisSession;

        /// <summary>v3.6.16: background pre-verification of the embedded server (multiplayer screen opened).</summary>
        public void WarmUpServerInstall()
        {
            try
            {
                if (_serverVerifiedThisSession)
                    return;
                Task.Run(() =>
                {
                    try
                    {
                        var ip = RadminAdapter.GetAnnounceIp();
                        if (ip == null)
                            return;
                        EnsureServerInstalled(ip);
                    }
                    catch (Exception e)
                    {
                        ModLog.Warn($"WarmUpServerInstall error: {e.Message}");
                    }
                });
            }
            catch { /* best effort */ }
        }

        private bool EnsureServerInstalled(string hostEndpoint)
        {
            lock (_installLock)
            {
                // v3.6.16: full SHA256 verification runs once per game session; the positive
                // result is cached so Create Server does not re-hash 88 MB every time.
                if (_serverVerifiedThisSession && File.Exists(ServerExecutablePath))
                    return true;

                // v3.6.2: do not short-circuit on exe existing — ServerInstaller.Install checks
                // SHA256 of every manifest file and re-extracts an updated embedded server.
                Stream? zip = null;
                Stream? man = null;
                try
                {
                    var asm = typeof(LocalHostManager).Assembly;
                    zip = asm.GetManifestResourceStream("MultiplayerLocalHost.server.zip");
                    man = asm.GetManifestResourceStream("MultiplayerLocalHost.server.manifest.json");
                    if (zip == null || man == null)
                    {
                        ModLog.Error($"Server install: embedded resources missing (zip={zip != null}, manifest={man != null})");
                        return false;
                    }


                    string manifestJson;
                    using (var reader = new StreamReader(man))
                        manifestJson = reader.ReadToEnd();

                    var manifest = ServerManifest.Parse(manifestJson);
                    var sw = Stopwatch.StartNew();
                    ModLog.Info($"Server install: extracting embedded server -> {ServerDirectory} (hostEndpoint={hostEndpoint})");
                    var err = ServerInstaller.Install(ServerDirectory, zip, manifest, hostEndpoint);
                    if (err.Length > 0)
                    {
                        ModLog.Error($"Server install FAILED after {sw.ElapsedMilliseconds} ms: {err}");
                        return false; // fail-closed: do not trust an existing exe after a failed verification
                    }
                    ModLog.Info($"Server install OK in {sw.ElapsedMilliseconds} ms");
                    if (!File.Exists(ServerExecutablePath))
                    {
                        ModLog.Error($"Server install reported OK but {ServerExecutablePath} is missing");
                        return false;
                    }
                    _serverVerifiedThisSession = true;
                    return true;
                }
                catch (Exception e)
                {
                    ModLog.Error($"Server install exception: {e}");
                    return false; // fail-closed
                }
                finally
                {
                    try { zip?.Dispose(); } catch { /* ignore */ }
                    try { man?.Dispose(); } catch { /* ignore */ }
                }
            }
        }

        // v3 stage 4: host mode is started on demand by the vanilla "Create Server" button.
        private volatile bool _hostPrepRunning;
        private volatile bool _hostPrepCancel;
        private volatile bool _hostPrepFailed;
        private volatile bool _hostIpRestartPending;
        // v3.6.18: serializes the final launch/stop transition and health-check side effects
        // (never held during install, netsh or network waits).
        private readonly object _lifecycleGate = new object();
        // v3.6.18: atomic "only one PrepareForHosting at a time" guard (Interlocked).
        private int _hostPrepLock;

        /// <summary>
        /// v3 stage 4: pre-warms the local server when the Create Server form is opened:
        /// embedded server install (if needed) + UnifiedServer start + register/select our entry.
        /// Runs in background; safe to call repeatedly.
        /// </summary>
        public void PrepareForHosting()
        {
            // v3.6.18: host mode belongs to the "Local Together" route only — never start our
            // server / switch MultiplayerCore when Official Servers or BeatTogether is selected.
            if (!SongSourceResolver.IsLocalRouteActive())
            {
                ModLog.Info("PrepareForHosting: skipped — a non-local server is selected");
                return;
            }
            // v3.6.18: atomic guard — two concurrent PrepareForHosting calls used to both pass
            // the check-then-set below and start two preparations.
            if (_hostPrepRunning || Interlocked.CompareExchange(ref _hostPrepLock, 1, 0) != 0)
                return;
            _hostPrepRunning = true;
            _hostPrepCancel = false;
            _hostPrepFailed = false;
            Task.Run(() =>
            {
                try
                {
                    var ip = RadminAdapter.GetAnnounceIp();
                    if (ip == null)
                    {
                        _hostPrepFailed = true;
                        ModLog.Error("PrepareForHosting: Radmin VPN not found — cannot host (Radmin required)");
                        _logger.Error("PrepareForHosting: Radmin VPN interface not found");
                        return;
                    }
                    if (_state == LocalServerState.Running && IsHosting)
                        return;

                    if (_hostPrepCancel)
                    {
                        ModLog.Info("PrepareForHosting: cancelled before server start");
                        return;
                    }
                    ModLog.Info($"PrepareForHosting: announce IP={ip}, state={_state} -> register/select + start UnifiedServer");
                    RegisterAndSelectLocalServer(ip);
                    // v3.6.18: re-check the cancel flag AFTER the (slow) register/install steps —
                    // CancelHostingPrep used to be a no-op while state was still Stopped.
                    if (_hostPrepCancel)
                    {
                        ModLog.Info("PrepareForHosting: cancelled during preparation — not starting UnifiedServer");
                        return;
                    }
                    StartLocalServer();
                }
                catch (Exception e)
                {
                    _hostPrepFailed = true;
                    _logger.Error($"PrepareForHosting failed: {e.Message}");
                    ModLog.Error($"PrepareForHosting failed: {e}");
                }
                finally
                {
                    _hostPrepRunning = false;
                    Interlocked.Exchange(ref _hostPrepLock, 0);
                }
            });
        }

        /// <summary>
        /// v3 stage 4: called right before vanilla CreateParty — waits (short, main thread)
        /// until our server is Running (bounded main-thread wait). Returns false if preparation failed.
        /// </summary>
        public bool WaitHostingReady(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                // v3.2.2: wait for the server state only. IsHosting is set by
                // SetHostConfirmed() AFTER this returns — waiting for it here deadlocked
                // for the whole timeout (20 s main-thread freeze in logs).
                if (_state == LocalServerState.Running)
                    return true;
                if (!_hostPrepRunning && _state == LocalServerState.Stopped)
                    return false;
                // gate:allow-background
                try { Thread.Sleep(10); } catch { return false; }
            }
            return _state == LocalServerState.Running;
        }

        // v3.2.2: static reference for the UI-freezing status/quick-play patches:
        // MultiplayerCore is actually overriding the API to our local server (port 8989),
        // even if the selection was made manually in the BeatTogether list.
        private static NetworkConfigPatcher? _networkConfigRef;

        public static bool IsLocalTogetherOverrideActive()
        {
            try
            {
                var mgr = Instance;
                if (mgr == null)
                    return false;
                if (mgr.EffectiveLocalServerIp() != null)
                    return true;
                // v3.6.21: when BeatTogether is installed ITS Play-on selection is authoritative.
                // If BeatTogether currently selects BeatTogether / Official Servers / another
                // server, our stale catalog "Local Together" entry must NOT count as the active
                // local route — otherwise Create Server / Quick Play got hijacked to our local
                // UnifiedServer while the user had "BeatTogether" selected.
                try
                {
                    var btSel = BeatTogetherBridge.GetSelectedServerName();
                    if (!string.IsNullOrEmpty(btSel))
                    {
                        return btSel.Equals(ServerCatalog.GenericLocalServerName, StringComparison.Ordinal)
                            || btSel.StartsWith(ServerCatalog.LocalServerNamePrefix, StringComparison.Ordinal);
                    }
                }
                catch { /* ignore */ }
                // v3.6.14: "Local Together" mode selected in our own list (even before a host
                // is found) - skip the official status/quick-play HTTP checks (they hang ~60 s).
                var sel = mgr._catalog.Selected;
                return sel != null && sel.Kind == ServerKind.LocalTogether;
            }
            catch { return false; }
        }

        /// <summary>v3.6.14: the generic "Local Together" placeholder entry is selected (no concrete host yet).</summary>
        public bool IsGenericLocalSelected =>
            _catalog.Selected != null &&
            _catalog.Selected.Kind == ServerKind.LocalTogether &&
            string.IsNullOrEmpty(_catalog.Selected.ApiUrl);

        /// <summary>v3.2.1: host lobby confirmed by the Create Server form — from now on we are the host.</summary>
        public void SetHostConfirmed()
        {
            IsHosting = true;
            ModLog.Info("Host mode: local server confirmed as lobby host (IsHosting=true)");
        }

        /// <summary>v3.2.1: true while we host OR pre-warm our server (discovery must not hijack the selection).</summary>
        public bool IsHostingOrPreparing => _hostPrepRunning || _state != LocalServerState.Stopped || IsHosting;

        /// <summary>v3.2.1: drop a pre-warmed server that was not confirmed (Create Server cancelled / joining another host).</summary>
        public void CancelHostingPrep()
        {
            try
            {
                if (IsHosting)
                    return;
                // v3.6.18: while a preparation is still in flight (state is still Stopped) the
                // old guard returned immediately and the server started right after the cancel.
                _hostPrepCancel = true;
                if (_state == LocalServerState.Stopped && !_hostPrepRunning)
                    return;
                ModLog.Info($"Host mode: cancel prep (state={_state}, prep={_hostPrepRunning}) — stopping pre-warmed local server");
                StopLocalServer();
            }
            catch (Exception e)
            {
                ModLog.Warn($"CancelHostingPrep error: {e.Message}");
            }
        }

        public void StopLocalServer()
        {
            // v3.6.4: ordinary lobby end — clear pending host-IP restart intent.
            _hostIpRestartPending = false;
            StopLocalServerCore(resetLobbyCode: true);
        }

        private void StopLocalServerCore(bool resetLobbyCode)
        {
            // v3.6.18: invalidate any in-flight health-check and take the current process under
            // the lifecycle gate (so it cannot interleave with the final launch transition).
            Process? started;
            int stopGen;
            lock (_lifecycleGate)
            {
                stopGen = Interlocked.Increment(ref _serverGeneration);
                started = _serverProcess;
                _serverProcess = null;
            }
            if (started != null)
            {
                try
                {
                    // v3.6.17: give the server a moment to close the session and send ENet
                    // disconnect packets to the players (they are kicked much faster).
                    if (resetLobbyCode && !started.HasExited)
                        Thread.Sleep(400);

                    if (!started.HasExited)
                    {
                        started.Kill();
                        started.WaitForExit(3000);
                    }
                }
                catch (Exception e)
                {
                    _logger.Warn($"StopLocalServer: could not kill started process: {e.Message}");
                }
            }
            KillOwnServerProcesses("StopLocalServer");
            IsLocalServerActive = false;
            IsHosting = false;
            AnnouncedEndpoint = null;
            Discovery.StopResponder();
            if (resetLobbyCode)
                Discovery.SetLobbyCode(null);

            // Restore the original (official) network configuration so the
            // status check / GameLift path works normally again.
            try
            {
                _networkConfig.UseOfficialServer();
                var genericLocal = _catalog.EnsureGenericLocalEntry();
                _catalog.Select(genericLocal);
                BeatTogetherBridge.SelectOfficial();
                _logger.Info("Multiplayer server reset to official (official server restored)");
            }
            catch (Exception e)
            {
                _logger.Warn($"Could not restore official server config: {e.Message}");
            }

            lock (_lifecycleGate)
            {
                // only publish Stopped if no newer Start/Stop has taken over in the meantime
                if (stopGen == Volatile.Read(ref _serverGeneration))
                    SetState(LocalServerState.Stopped);
            }

            // v3.6.15: our own host entry is no longer alive -> drop it from the list right away.
            try { PruneDeadLocalEntries(); } catch { /* best effort */ }
        }

        private void SetState(LocalServerState state)
        {
            if (_state == state)
                return;
            _state = state;
            StateChanged?.Invoke(state);
        }

        #endregion

        #region Config wiring

        /// <summary>
        /// Registers a local server entry in-memory (server dropdown), selects it and
        /// applies it to MultiplayerCore immediately. Does NOT touch the persisted
        /// BeatTogether config (avoids stale entries in BeatTogether.json).
        /// </summary>
        public void RegisterAndSelectLocalServer(string ip)
        {
            ApplyLocalServer(ip);
        }

        /// <summary>
        /// v2.1.0: starts the UDP discovery finder — the joiner's client
        /// automatically finds the host's local server in the Radmin network
        /// and selects it, so vanilla Quick Play connects to the host.
        /// </summary>
        public void StartDiscovery()
        {
            // v3 stage 5 (P2P song transfer): EVERY player serves their own library on
            // port 8991 while Radmin is up — any lobby member with the map can be the source.
            try
            {
                var ip = RadminAdapter.GetAnnounceIp();
                if (ip != null)
                    SongProbeListener.Start(ip);
                else
                    ModLog.Warn("StartDiscovery: Radmin VPN not found — song source listener not started");
            }
            catch (Exception e)
            {
                ModLog.Warn($"StartDiscovery: SongProbeListener.Start failed: {e.Message}");
            }
            // v3.6.2: every player accepts inbound discovery (UDP 8990) and song transfer (TCP 8991)
            try { EnsureFirewallRules(false); } catch (Exception e) { ModLog.Warn($"Firewall rules (common) error: {e.Message}"); }
            Discovery.StartFinder();
        }

        /// <summary>
        /// v2.1.1: true while Beat Together's selected server is still one of
        /// our local entries ("Local Together (...)" on port 8989). BT re-asserts
        /// its official cloud server on scene transitions, which deselects us and
        /// hides our switcher tile — this is what the self-heal loop restores.
        /// </summary>
        public bool IsLocalSelectionActive()
        {
            try
            {
                var selected = _catalog.Selected;
                if (selected == null)
                    return false;

                // v3.1.1: the EFFECTIVE server is what MultiplayerCore is actually overriding to
                // (NetworkConfigPatcher). Another mod (BeatTogether UI) may have overridden it
                // after our selection — then our selection is NOT active and self-heal re-applies.
                var effective = _networkConfig.IsOverridingApi ? (_networkConfig.GraphUrl ?? string.Empty) : string.Empty;
                if (effective.Length == 0)
                    return false;

                // v3 stage 1: our own "Local Together" entries are identified by kind/name.
                if (selected.Kind == ServerKind.LocalTogether ||
                    (selected.Name ?? string.Empty).StartsWith(ServerCatalog.LocalServerNamePrefix, StringComparison.Ordinal))
                {
                    var ourUrl = selected.ApiUrl ?? string.Empty;
                    return ourUrl.Length > 0 &&
                           effective.IndexOf(ourUrl, StringComparison.OrdinalIgnoreCase) >= 0;
                }

                // v2.1.3: strict check — only OUR last local IP counts.
                return _lastLocalIp != null &&
                       effective.IndexOf($"http://{_lastLocalIp}:{ApiPort}", StringComparison.Ordinal) >= 0;
            }
            catch (Exception e)
            {
                ModLog.Warn($"IsLocalSelectionActive error: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// v2.1.1: background loop — every 5 s, if we intend a local server
        /// (IsLocalServerActive) but BT re-asserted its official one, re-apply
        /// our local server selection so the "Local Together (IP)" tile and
        /// Quick Play targeting come back. App-lifetime, idempotent.
        /// </summary>
        public void StartSelfHeal()
        {
            _loopsBootstrapped = true;
            if (_selfHealThread != null && _selfHealThread.IsAlive)
                return;

            _selfHealStop = false;
            _selfHealThread = new Thread(SelfHealLoop) { IsBackground = true, Name = "MLH-SelfHeal" };
            _selfHealThread.Start();
            _logger.Debug("Self-heal loop started (5s interval)");
        }

        private void SelfHealLoop()
        {
            while (!_selfHealStop)
            {
                // gate:allow-background
                try { Thread.Sleep(5000); }
                catch { break; }
                if (_selfHealStop)
                    break;

                try
                {
                    // v3.5: adopt manual selection of another "Local Together (host)" entry first.
                    try { SyncFromEffectiveConfig(); } catch { /* ignore */ }
                    // v3.6.3: include host ports while hosting/preparing (also updates rules on IP change).
                    try { EnsureFirewallRules(IsHostingOrPreparing); } catch { /* ignore */ }
                    // v3.6.2: start/re-bind discovery + song listeners when Radmin appears or IP changes.
                    try { EnsureRadminListeners(); } catch (Exception e) { ModLog.Warn($"SelfHeal: EnsureRadminListeners error: {e.Message}"); }
                    // v3.6.3: if the Radmin IP changed while hosting, restart our server on the new IP.
                    try { EnsureHostIpCurrent(); } catch (Exception e) { ModLog.Warn($"SelfHeal: EnsureHostIpCurrent error: {e.Message}"); }
                    // v3.6.15: drop "Local Together (Host)" entries whose host stopped announcing.
                    try { PruneDeadLocalEntries(); } catch (Exception e) { ModLog.Warn($"SelfHeal: PruneDeadLocalEntries error: {e.Message}"); }

                    // v2.1.2: per-tick state for diagnostics (friend log analysis)
                    ModLog.Info($"SelfHeal tick: active={IsLocalServerActive}, lastIp={_lastLocalIp ?? "<null>"}, " +
                                $"localSel={IsLocalSelectionActive()}, selected={SelectedServerDesc()}");

                    if (!IsLocalServerActive || _lastLocalIp == null)
                        continue;
                    if (IsLocalSelectionActive())
                        continue;

                    _logger.Info("Self-heal: Beat Together re-asserted its server — re-applying local server");
                    ApplyLocalServer(_lastLocalIp);
                }
                catch (Exception e)
                {
                    _logger.Warn($"Self-heal error: {e.Message}");
                }
            }
        }

        /// <summary>
        /// v2.1.3: background loop — every 30 s, probe the selected server's
        /// /status endpoint and log reachability to MultiplayerLocalHost.log.
        /// This is the joiner-side diagnostic that answers "can I actually reach
        /// the host over Radmin?" (TCP 8989 vs UDP 8990).
        /// </summary>
        public void StartStatusProbe()
        {
            if (_probeThread != null && _probeThread.IsAlive)
                return;

            _probeStop = false;
            _probeThread = new Thread(StatusProbeLoop) { IsBackground = true, Name = "MLH-StatusProbe" };
            _probeThread.Start();
            _logger.Debug("Status probe loop started (30s interval)");
        }

        /// <summary>v2.4.6: flag to log 'no server selected yet' only once.</summary>
        private volatile bool _statusProbeNotified;

        private void StatusProbeLoop()
        {
            while (!_probeStop)
            {
                // gate:allow-background
                try { Thread.Sleep(30000); }
                catch { break; }
                if (_probeStop)
                    break;

                try
                {
                    // v2.4.6: skip probe until our local server is selected.
                    if (!LocalHostManager.IsLocalServerActive)
                    {
                        if (!_statusProbeNotified)
                        {
                            _statusProbeNotified = true;
                            ModLog.Info("StatusProbe: no server selected yet");
                        }
                        continue;
                    }
                    _statusProbeNotified = false; // reset if server becomes selected

                    var selected = _catalog.Selected;
                    if (selected == null || selected.IsOfficial || string.IsNullOrEmpty(selected.ApiUrl))
                    {
                        ModLog.Info("StatusProbe: no selected server");
                        continue;
                    }

                    var statusUri = string.IsNullOrEmpty(selected.StatusUri)
                        ? $"{selected.ApiUrl}/status"
                        : selected.StatusUri;

                    var sw = Stopwatch.StartNew();
                    // gate:allow-background
                    try
                    {
                        // gate:allow-background
                        using var resp = _httpClient.GetAsync(statusUri).GetAwaiter().GetResult();
                        sw.Stop();
                        // gate:allow-background
                        var body = resp.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                        var snippet = body.Trim();
                        if (snippet.Length > 200)
                            snippet = snippet.Substring(0, 200);
                        ModLog.Info($"StatusProbe: {statusUri} -> {(int)resp.StatusCode} in {sw.ElapsedMilliseconds} ms, body=[{snippet}]");
                    }
                    catch (Exception e)
                    {
                        sw.Stop();
                        ModLog.Warn($"StatusProbe: {statusUri} -> FAIL in {sw.ElapsedMilliseconds} ms: {e.Message}");
                    }
                }
                catch (Exception e)
                {
                    ModLog.Warn($"StatusProbe error: {e.Message}");
                }
            }
        }

        /// <summary>
        /// Connects the client to a remote local server at the given IP.
        /// </summary>
        public bool ConnectTo(string ip)
        {
            ip = ip.Trim();
            if (ip.Length == 0)
                return false;

            // Strip a trailing scheme/port if the user pasted a full URL
            var schemeIdx = ip.IndexOf("://", StringComparison.Ordinal);
            if (schemeIdx >= 0)
            {
                var hostPart = ip.Substring(schemeIdx + 3);
                var slashIdx = hostPart.IndexOf('/');
                if (slashIdx >= 0)
                    hostPart = hostPart.Substring(0, slashIdx);
                var colonIdx = hostPart.IndexOf(':');
                if (colonIdx >= 0)
                    hostPart = hostPart.Substring(0, colonIdx);
                ip = hostPart;
            }

            var ok = ApplyLocalServer(ip);
            ModLog.Info($"ConnectTo: {ip} -> {(ok ? "ok" : "failed")}");
            return ok;
        }

        /// <summary>
        /// In-memory only: finds or adds the local server entry in the registry and
        /// applies it. Never writes to the persisted BeatTogether config.
        /// </summary>
        private static bool IsValidIpv4Host(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
                return false;
            if (!System.Net.IPAddress.TryParse(ip, out var addr))
                return false;
            if (addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                return false;
            if (System.Net.IPAddress.IsLoopback(addr))
                return false;
            var b = addr.GetAddressBytes();
            if (b[0] == 0 || b[0] >= 224) // 0.0.0.0, multicast, broadcast/reserved
                return false;
            if (b[0] == 169 && b[1] == 254) // APIPA
                return false;
            return true;
        }

        private bool ApplyLocalServer(string ip)
        {
            if (!IsValidIpv4Host(ip))
            {
                ModLog.Warn($"ApplyLocalServer: invalid host IP '{ip}' rejected");
                return false;
            }
            var apiUrl = $"http://{ip}:{ApiPort}";
            var statusUri = $"{apiUrl}/status";

            _lastLocalIp = ip;

            // v3 stage 1: own catalog entry instead of BeatTogether's ServerDetailsRegistry.
            var display = BuildLocalServerName(ip);
            var server = _catalog.FindByApiUrl(apiUrl);
            if (server == null)
            {
                server = _catalog.GetOrAdd(display, ServerKind.LocalTogether, apiUrl, statusUri, 30, true);
            }
            else if (!string.Equals(server.Name, display, StringComparison.Ordinal))
            {
                server.Name = display;
                _catalog.NotifyServersChanged();
            }

            AnnouncedEndpoint = $"{ip}:{ApiPort}";
            ApplyServer(server);
            return true;
        }

        /// <summary>v3.5: "Local Together (&lt;host name&gt;)" when the host name is known, otherwise the IP.</summary>
        private static string BuildLocalServerName(string ip)
        {
            string? name = null;
            try
            {
                if (string.Equals(ip, RadminAdapter.GetRadminIp(), StringComparison.OrdinalIgnoreCase))
                    name = Discovery.GetLocalDisplayName();
                if (string.IsNullOrEmpty(name))
                    name = Discovery.GetHostName(ip);
            }
            catch { /* ignore */ }
            // v3.6.16: never show a raw IP in the list - use a placeholder until the host name arrives.
            var tag = string.IsNullOrEmpty(name) ? "user" : name;
            return ServerCatalog.LocalServerNamePrefix + tag + ")";
        }

        /// <summary>v3.5: Discovery heard a new/renamed host on Radmin - show it in the server list too.</summary>
        public void OnDiscoveredHost(string ip, int port, string? name)
        {
            try
            {
                if (string.IsNullOrEmpty(ip))
                    return;
                var own = RadminAdapter.GetRadminIp();
                if (!string.IsNullOrEmpty(own) && string.Equals(own, ip, StringComparison.OrdinalIgnoreCase))
                    return;
                var apiUrl = $"http://{ip}:{ApiPort}";
                var statusUri = $"{apiUrl}/status";
                var display = BuildLocalServerName(ip);
                var entry = _catalog.FindByApiUrl(apiUrl);
                var changed = false;
                if (entry == null)
                {
                    _catalog.GetOrAdd(display, ServerKind.LocalTogether, apiUrl, statusUri, 30, true);
                    changed = true;
                }
                else if (!string.Equals(entry.Name, display, StringComparison.Ordinal))
                {
                    entry.Name = display;
                    changed = true;
                }
                if (changed)
                {
                    _catalog.NotifyServersChanged();
                    ModLog.Info($"Discovery: host entry \"{display}\" ({apiUrl}) added to server list");
                    BeatTogetherBridge.SyncFromCatalog();
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"OnDiscoveredHost error: {e.Message}");
            }
        }

        /// <summary>
        /// v3.5: IP of the local server that MultiplayerCore is actually overriding to
        /// (port 8989, IPv4 host only). Covers both our own selection and a manual
        /// click on another "Local Together (host)" entry in the BeatTogether list.
        /// </summary>
        public string? EffectiveLocalServerIp()
        {
            try
            {
                var nc = _networkConfigRef;
                if (nc == null || !nc.IsOverridingApi)
                    return null;
                var url = nc.GraphUrl ?? string.Empty;
                if (url.Length == 0)
                    return null;
                var u = new Uri(url);
                if (u.Port != ApiPort)
                    return null;
                if (!System.Net.IPAddress.TryParse(u.Host, out var addr) ||
                    addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                    return null;
                return u.Host;
            }
            catch { return null; }
        }

        /// <summary>v3.5: true once this session has ever selected a local server (after that beacons do not hijack).</summary>
        public bool HasLocalHistory => _lastLocalIp != null;

        /// <summary>
        /// v3.5: adopt a manual "Local Together (host)" selection made in the server list
        /// (MultiplayerCore config switched to another host's 8989 endpoint) into our state,
        /// so self-heal/song sourcing/discovery all agree on the same host.
        /// </summary>
        public void SyncFromEffectiveConfig()
        {
            try
            {
                var ip = EffectiveLocalServerIp();
                if (ip == null)
                    return;
                // v3.6.19: never adopt an override that points to a host which is not alive
                // (e.g. BeatTogether re-applying its stored "Local Together (old nick)" selection
                // after the host stopped) — reset to official instead of resurrecting a stale tile.
                try
                {
                    var ownTmp = RadminAdapter.GetRadminIp();
                    var isOwn = !string.IsNullOrEmpty(ownTmp) &&
                                string.Equals(ip, ownTmp, StringComparison.OrdinalIgnoreCase);
                    if (!isOwn && !IsHosting && !IsHostingOrPreparing && !Discovery.IsHostAlive(ip))
                    {
                        ModLog.Info($"Sync: override points to offline host {ip} - resetting to official");
                        ResetOverrideToOfficial();
                        if (string.Equals(_lastLocalIp, ip, StringComparison.OrdinalIgnoreCase))
                            _lastLocalIp = null;
                        return;
                    }
                }
                catch { /* ignore */ }
                var apiUrl = $"http://{ip}:{ApiPort}";
                var statusUri = $"{apiUrl}/status";
                var display = BuildLocalServerName(ip);
                var server = _catalog.FindByApiUrl(apiUrl);
                var changed = false;
                if (server == null)
                {
                    server = _catalog.GetOrAdd(display, ServerKind.LocalTogether, apiUrl, statusUri, 30, true);
                    changed = true;
                }
                else if (!string.Equals(server.Name, display, StringComparison.Ordinal))
                {
                    server.Name = display;
                    changed = true;
                    _catalog.NotifyServersChanged();
                }
                if (!ReferenceEquals(_catalog.Selected, server))
                {
                    _catalog.Select(server);
                    changed = true;
                }
                if (!string.Equals(_lastLocalIp, ip, StringComparison.OrdinalIgnoreCase))
                {
                    _lastLocalIp = ip;
                    changed = true;
                }
                if (!IsLocalServerActive)
                {
                    IsLocalServerActive = true;
                    changed = true;
                }
                var endpoint = $"{ip}:{ApiPort}";
                if (!string.Equals(AnnouncedEndpoint, endpoint, StringComparison.Ordinal))
                {
                    AnnouncedEndpoint = endpoint;
                    changed = true;
                }
                if (changed)
                {
                    ModLog.Info($"Sync: active local server from network config -> {server.Name} ({apiUrl})");
                    BeatTogetherBridge.SyncFromCatalog();
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"SyncFromEffectiveConfig error: {e.Message}");
            }
        }


        private void ApplyServer(ServerEntry server)
        {
            _catalog.Select(server);
            if (server.IsOfficial)
            {
                _networkConfig.UseOfficialServer();
                IsLocalServerActive = false;
                BeatTogetherBridge.SelectOfficial();
            }
            else
            {
                _networkConfig.UseCustomApiServer(
                    server.ApiUrl, server.StatusUri, server.MaxPartySize, null, server.DisableSsl);
                IsLocalServerActive = server.Kind == ServerKind.LocalTogether;
                // v3 stage 2.5: optional BT-mod compatibility (reflection; no-op without BT).
                BeatTogetherBridge.SelectLocal(server.Name, server.ApiUrl, server.StatusUri,
                    server.MaxPartySize, server.DisableSsl);
            }
            _logger.Info($"Multiplayer server set to: {server.Name} ({server.ApiUrl})");
            ModLog.Info($"ApplyServer: {server.Name} ({server.ApiUrl})");
            // v3.6.17: keep the BeatTogether list in sync with our catalog (add/rename/remove).
            try { BeatTogetherBridge.SyncFromCatalog(); } catch { /* best effort */ }
        }

        /// <summary>v3 stage 7: own "Play on" list — switch back to vanilla Official Servers.</summary>
        public void SelectOfficialFromUi()
        {
            try
            {
                ServerEntry? official = null;
                foreach (var s in _catalog.Servers)
                {
                    if (s.IsOfficial) { official = s; break; }
                }
                if (official == null)
                    return;
                ApplyServer(official);
                ModLog.Info("UI: server switched to Official Servers");
            }
            catch (Exception e)
            {
                ModLog.Warn($"SelectOfficialFromUi error: {e.Message}");
            }
        }

        /// <summary>
        /// v3 stage 7: own "Play on" list — select "Local Together".
        /// Host: our own server; joiner: the last connected host or the most recent
        /// host discovered over Radmin.
        /// </summary>
        public void SelectLocalTogetherFromUi()
        {
            try
            {
                string? ip = IsHosting ? RadminAdapter.GetAnnounceIp() : HostIp;
                if (ip == null)
                {
                    var hosts = Discovery.GetHosts();
                    Discovery.HostAnnounce? best = null;
                    foreach (var h in hosts)
                    {
                        if (best == null || h.LastSeenUtc > best.LastSeenUtc)
                            best = h;
                    }
                    ip = best?.Ip;
                }
                if (ip == null)
                {
                    ModLog.Info("UI: Local Together — no host found yet (waiting for discovery)");
                    return;
                }
                ApplyLocalServer(ip);
                ModLog.Info($"UI: server switched to Local Together ({ip})");
            }
            catch (Exception e)
            {
                ModLog.Warn($"SelectLocalTogetherFromUi error: {e.Message}");
            }
        }

        /// <summary>
        /// v3.6.13: own "Play on" list (no BeatTogether) вЂ” select a concrete catalog entry
        /// ("Local Together (HostName)" or "Official Servers").
        /// </summary>
        public void SelectServerFromUi(ServerEntry? entry)
        {
            try
            {
                if (entry == null)
                    return;
                if (entry.IsOfficial)
                {
                    SelectOfficialFromUi();
                    return;
                }
                if (entry.Kind == ServerKind.LocalTogether && string.IsNullOrEmpty(entry.ApiUrl))
                {
                    // v3.6.14: generic "Local Together" placeholder - join a live host or wait
                    SelectGenericLocalFromUi();
                    return;
                }
                var ip = IpFromApiUrl(entry.ApiUrl);
                if (ip == null)
                {
                    ModLog.Warn($"UI: cannot select \"{entry.Name}\" вЂ” invalid api url \"{entry.ApiUrl}\"");
                    return;
                }
                ApplyLocalServer(ip);
                ModLog.Info($"UI: server switched to {entry.Name} ({ip})");
            }
            catch (Exception e)
            {
                ModLog.Warn($"SelectServerFromUi error: {e.Message}");
            }
        }

        private static string? IpFromApiUrl(string? apiUrl)
        {
            if (string.IsNullOrEmpty(apiUrl))
                return null;
            try
            {
                var uri = new Uri(apiUrl);
                var ip = uri.Host;
                return IsValidIpv4Host(ip) ? ip : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// v3.6.13: default selection when entering the multiplayer screen without BeatTogether:
        /// if we host (or pre-warm) our own server, or a live host is visible in the Radmin
        /// network, select that "Local Together (HostName)" entry; otherwise keep Official.
        /// </summary>
        public bool EnsureDefaultLocalSelection()
        {
            try
            {
                var selected = _catalog.Selected;
                if (selected != null && selected.Kind == ServerKind.LocalTogether)
                    return false; // already in Local Together mode (concrete host or generic)

                var ip = FindBestLocalHostIp();
                if (ip != null)
                {
                    if (!ApplyLocalServer(ip))
                        return false;
                    ModLog.Info($"UI: default selection -> Local Together ({ip})");
                    return true;
                }

                // v3.6.14: no host yet - stay in "Local Together" mode (generic entry selected):
                // the item stays visible in the list and the official status check is skipped.
                var generic = _catalog.EnsureGenericLocalEntry();
                if (ReferenceEquals(_catalog.Selected, generic))
                    return false;
                ResetOverrideToOfficial();
                _catalog.Select(generic);
                ModLog.Info("UI: default selection -> Local Together (no host found yet)");
                return true;
            }
            catch (Exception e)
            {
                ModLog.Warn($"EnsureDefaultLocalSelection error: {e.Message}");
                return false;
            }
        }

        /// <summary>v3.6.14: our own Radmin IP while hosting, otherwise the most recent live discovered host.</summary>
        private string? FindBestLocalHostIp()
        {
            if (IsHosting || IsHostingOrPreparing)
            {
                var ownIp = RadminAdapter.GetAnnounceIp();
                if (ownIp != null)
                    return ownIp;
            }
            var own = RadminAdapter.GetRadminIp();
            Discovery.HostAnnounce? best = null;
            foreach (var h in Discovery.GetHosts())
            {
                if (string.IsNullOrEmpty(h.Ip))
                    continue;
                if (!string.IsNullOrEmpty(own) && string.Equals(h.Ip, own, StringComparison.OrdinalIgnoreCase))
                    continue; // own entry, not a remote host
                if (!Discovery.IsHostAlive(h.Ip))
                    continue;
                if (best == null || h.LastSeenUtc > best.LastSeenUtc)
                    best = h;
            }
            return best?.Ip;
        }

        /// <summary>v3.6.14: generic "Local Together" selection - join a live host if there is one, otherwise wait.</summary>
        public void SelectGenericLocalFromUi()
        {
            try
            {
                var ip = FindBestLocalHostIp();
                if (ip != null)
                {
                    ApplyLocalServer(ip);
                    ModLog.Info($"UI: server switched to Local Together ({ip})");
                    return;
                }
                var generic = _catalog.EnsureGenericLocalEntry();
                ResetOverrideToOfficial();
                if (!ReferenceEquals(_catalog.Selected, generic))
                {
                    _catalog.Select(generic);
                    ModLog.Info("UI: Local Together mode (no host found yet, waiting for discovery)");
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"SelectGenericLocalFromUi error: {e.Message}");
            }
        }

        /// <summary>v3.6.15: back to the vanilla network config (no host override) while staying in Local Together mode.</summary>
        private void ResetOverrideToOfficial()
        {
            try { _networkConfig.UseOfficialServer(); } catch { /* best effort */ }
            IsLocalServerActive = false;
            AnnouncedEndpoint = null;
            // v3.6.17: with BeatTogether installed also reflect "no local host selected".
            try { BeatTogetherBridge.SelectOfficial(); } catch { /* best effort */ }
        }

        /// <summary>
        /// v3.6.15: removes "Local Together (Host)" entries whose host stopped announcing
        /// (beacons every 2 s; alive threshold 12 s). Keeps our own entry while hosting.
        /// If the removed entry was selected, falls back to the generic "Local Together" mode.
        /// </summary>
        public void PruneDeadLocalEntries()
        {
            try
            {
                var own = RadminAdapter.GetRadminIp();
                var dead = new List<ServerEntry>();
                foreach (var s in _catalog.Servers)
                {
                    if (s.Kind != ServerKind.LocalTogether)
                        continue;
                    if (string.IsNullOrEmpty(s.ApiUrl))
                        continue; // generic placeholder
                    var ip = IpFromApiUrl(s.ApiUrl);
                    if (ip == null)
                    {
                        dead.Add(s);
                        continue;
                    }
                    if (!string.IsNullOrEmpty(own) &&
                        string.Equals(ip, own, StringComparison.OrdinalIgnoreCase))
                    {
                        // v3.6.16: our own host entry is alive only while we host/pre-warm.
                        if (IsHosting || IsHostingOrPreparing)
                            continue;
                        dead.Add(s);
                        continue;
                    }
                    if (Discovery.IsHostAlive(ip))
                        continue;
                    dead.Add(s);
                }
                if (dead.Count == 0)
                    return;
                foreach (var d in dead)
                {
                    // v3.6.18: forget the dead host IP so it is never used as a song source again
                    // (HostIp used to survive until game restart).
                    var deadIp = IpFromApiUrl(d.ApiUrl);
                    if (!IsHosting && deadIp != null &&
                        string.Equals(deadIp, _lastLocalIp, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastLocalIp = null;
                        ModLog.Info($"UI: cleared last host IP {deadIp} (host is offline)");
                    }
                    if (ReferenceEquals(_catalog.Selected, d))
                    {
                        ResetOverrideToOfficial();
                        var generic = _catalog.EnsureGenericLocalEntry();
                        _catalog.Select(generic);
                    }
                    if (_catalog.Remove(d))
                        ModLog.Info($"UI: removed inactive host entry \"{d.Name}\"");
                }
                // v3.6.17: mirror the removals into the BeatTogether list.
                try { BeatTogetherBridge.SyncFromCatalog(); } catch { /* best effort */ }
            }
            catch (Exception e)
            {
                ModLog.Warn($"PruneDeadLocalEntries error: {e.Message}");
            }
        }

        // v2.2.0 (Step 5d): public so the joiner patch can log the selected
        // server (name + URL) at code-entry time.
        public string SelectedServerDesc()
        {
            try
            {
                var s = _catalog.Selected;
                return s == null ? "<null>" : $"{s.Name} ({s.ApiUrl})";
            }
            catch (Exception e)
            {
                return $"<error: {e.Message}>";
            }
        }

        // v2.2.0 (Step 5e): diagnostic — names of all servers in the BT registry,
        // so the "MLH menu open" log can show whether our entry is present.
        public string ServerListDesc()
        {
            try
            {
                var names = new List<string>();
                foreach (var s in _catalog.Servers)
                    names.Add(s?.Name ?? "<null>");
                return names.Count == 0 ? "<empty>" : string.Join(", ", names);
            }
            catch (Exception e)
            {
                return $"<error: {e.Message}>";
            }
        }

        #endregion

        #region Patches (appsettings + firewall)

        private void PatchHostEndpoint(string serverDir, string announceIp)
        {
            var path = Path.Combine(serverDir, "appsettings.json");
            try
            {
                if (!File.Exists(path))
                {
                    _logger.Warn("appsettings.json not found — skipping HostEndpoint patch");
                    return;
                }

                var content = File.ReadAllText(path);
                var patched = Regex.Replace(
                    content,
                    "(\"HostEndpoint\"\\s*:\\s*\")[^\"]*(\")",
                    "${1}" + announceIp + "${2}");
                // v3.6.2: bind the UnifiedServer HTTP API to the Radmin IP only (not 0.0.0.0).
                patched = Regex.Replace(
                    patched,
                    "(\"Urls\"\\s*:\\s*\"http://)[^\"]*(\")",
                    "${1}" + announceIp + ":" + ApiPort + "${2}");

                if (patched != content)
                {
                    File.WriteAllText(path, patched);
                    _logger.Info($"appsettings.json patched: HostEndpoint = {announceIp}, Urls = http://{announceIp}:{ApiPort}");
                }
            }
            catch (Exception e)
            {
                _logger.Warn($"Could not patch appsettings.json: {e.Message}");
            }
        }

        private static readonly object _firewallLock = new object();
        private static readonly object _firewallApplyGate = new object();
        private static readonly HashSet<string> _firewallApplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, long> _firewallNextAttemptTicks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _firewallInProgress = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> _firewallFailures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static volatile bool _firewallRadminMissingLogged;
        private static volatile string? _firewallBadSubnetLogged;
        private static volatile bool _legacyFirewallCleanupDone;
        private static volatile bool _firewallNoAdminLogged;
        private static int _isAdminCached; // 0 = unknown, 1 = admin, 2 = not admin

        /// <summary>v3.6.16: netsh needs elevation - skip (and log once) instead of failing on every tick.</summary>
        private static bool IsRunningAsAdministrator()
        {
            var cached = _isAdminCached;
            if (cached != 0)
                return cached == 1;
            try
            {
                using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    var principal = new System.Security.Principal.WindowsPrincipal(id);
                    var admin = principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                    _isAdminCached = admin ? 1 : 2;
                    return admin;
                }
            }
            catch
            {
                _isAdminCached = 2;
                return false;
            }
        }

        private static volatile bool _radminListenersMissingLogged;

        /// <summary>
        /// v3.6.3: when the Radmin IP changes while we are hosting, the server process and its
        /// appsettings/Kestrel URL are still bound to the old IP — restart the server on the new IP.
        /// </summary>
        private void EnsureHostIpCurrent()
        {
            var net = RadminAdapter.GetNetwork();
            if (net == null)
                return;

            // v3.6.4: a previous restart attempt may have failed (StopLocalServer reset IsHosting);
            // keep retrying while _hostIpRestartPending is set.
            if (_hostIpRestartPending && _state == LocalServerState.Running)
            {
                SetHostConfirmed();
                _hostIpRestartPending = false;
                ModLog.Info("SelfHeal: local server is Running again after restart - host confirmed");
                return;
            }

            var ipChangedWhileHosting = IsHosting && !string.IsNullOrEmpty(_lastLocalIp) &&
                !string.Equals(_lastLocalIp, net.Ip, StringComparison.OrdinalIgnoreCase);
            if (!ipChangedWhileHosting && !_hostIpRestartPending)
                return;

            _hostIpRestartPending = true;
            ModLog.Info($"SelfHeal: restarting local server for Radmin IP {net.Ip} (hosting={IsHosting}, lastIp={_lastLocalIp ?? "<null>"}, pending={_hostIpRestartPending})");
            try
            {
                // v3.6.4: internal stop keeps the lobby code in Discovery (beacon/peer announcements).
                StopLocalServerCore(resetLobbyCode: false);
                RegisterAndSelectLocalServer(net.Ip);
                StartLocalServer();
                // Health-check inside StartLocalServer runs up to ~30 s (20 x 1.5 s).
                if (WaitHostingReady(35000))
                {
                    SetHostConfirmed();
                    _hostIpRestartPending = false;
                    ModLog.Info("SelfHeal: local server restarted on new Radmin IP and host confirmed");
                }
                else
                {
                    ModLog.Warn("SelfHeal: local server did not become ready after IP change restart - will retry on next tick");
                }
            }
            catch (Exception e)
            {
                ModLog.Error($"SelfHeal: host IP change restart failed: {e}");
                // keep _hostIpRestartPending = true for the next SelfHeal tick
            }
        }

        /// <summary>
        /// v3.6.2: starts or re-binds discovery (UDP 8990) and song (TCP 8991) listeners when
        /// Radmin VPN appears after mod startup or its IP changes. Idempotent: StartListener
        /// and SongProbeListener.Start do nothing when already bound to the same Radmin IP.
        /// </summary>
        private void EnsureRadminListeners()
        {
            var net = RadminAdapter.GetNetwork();
            if (net == null)
            {
                // v3.6.3: stop listeners when Radmin disappears; otherwise on reconnect with the
                // same IP StartListener/Start would assume they are still alive while the socket
                // is bound to a vanished interface.
                try { Discovery.StopListener(); } catch { /* best effort */ }
                try { SongProbeListener.Stop(); } catch { /* best effort */ }
                if (!_radminListenersMissingLogged)
                {
                    _radminListenersMissingLogged = true;
                    ModLog.Warn("SelfHeal: Radmin VPN interface not available - discovery/song listeners stopped; will restart when it appears");
                }
                return;
            }

            if (_radminListenersMissingLogged)
            {
                _radminListenersMissingLogged = false;
                ModLog.Info($"SelfHeal: Radmin interface available ({net.Ip}) - ensuring discovery/song listeners");
            }

            try { Discovery.StartListener(); }
            catch (Exception e) { ModLog.Warn($"EnsureRadminListeners: Discovery.StartListener failed: {e.Message}"); }
            try { SongProbeListener.Start(net.Ip); }
            catch (Exception e) { ModLog.Warn($"EnsureRadminListeners: SongProbeListener.Start failed: {e.Message}"); }
        }

        /// <summary>v3.6.3: must be called under _firewallLock. Removes cached state for the same rule name on other IP/subnet.</summary>
        private static void PruneFirewallStateForRuleLocked(string ruleName, string currentKey)
        {
            var prefix = ruleName + "|";
            var stale = new List<string>();
            foreach (var k in _firewallApplied)
                if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !k.Equals(currentKey, StringComparison.OrdinalIgnoreCase))
                    stale.Add(k);
            foreach (var k in stale) _firewallApplied.Remove(k);
            stale.Clear();
            foreach (var k in _firewallNextAttemptTicks.Keys)
                if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !k.Equals(currentKey, StringComparison.OrdinalIgnoreCase))
                    stale.Add(k);
            foreach (var k in stale) _firewallNextAttemptTicks.Remove(k);
            stale.Clear();
            foreach (var k in _firewallFailures.Keys)
                if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !k.Equals(currentKey, StringComparison.OrdinalIgnoreCase))
                    stale.Add(k);
            foreach (var k in stale) _firewallFailures.Remove(k);
        }

        /// <summary>v3.6.3: must be called under _firewallLock. 30 s retry after 1-2 failures, 10 min after 3+.</summary>
        private static long NextFirewallAttemptTicksLocked(string key)
        {
            var count = _firewallFailures.TryGetValue(key, out var c) ? c + 1 : 1;
            _firewallFailures[key] = count;
            var delay = count >= 3 ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(30);
            return DateTime.UtcNow.Ticks + delay.Ticks;
        }

        /// <summary>
        /// v3.6.2: firewall rules restricted to the Radmin VPN address/subnet.
        /// Common rules (all players): UDP 8990 discovery, TCP 8991 song transfer.
        /// Host-only rules (includeHostPorts=true): TCP 8989 server API, UDP 30000-30500 ENet.
        /// A rule is marked applied only after netsh succeeds; on failure SelfHeal retries
        /// (with a short backoff). If the Radmin subnet cannot be determined, no rule is
        /// created (never create unrestricted/remoteip-less rules).
        /// </summary>
        private void EnsureFirewallRules(bool includeHostPorts)
        {
            if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                    System.Runtime.InteropServices.OSPlatform.Windows))
            {
                ModLog.Info("Firewall: skipping netsh rules (non-Windows OS) - open ports for the Radmin interface manually: UDP 8990, TCP 8991 (every player); TCP 8989, UDP 30000-30500 (host)");
                return;
            }

            // v3.6.16: without elevation netsh fails and used to retry every 30 s (and to delay
            // Create Server). Skip it entirely with a single diagnostic line.
            if (!IsRunningAsAdministrator())
            {
                if (!_firewallNoAdminLogged)
                {
                    _firewallNoAdminLogged = true;
                    ModLog.Warn("Firewall: game is not running as administrator - automatic netsh rules skipped (run as admin once or open the ports manually: UDP 8990, TCP 8991, TCP 8989, UDP 30000-30500)");
                }
                return;
            }

            var net = RadminAdapter.GetNetwork();
            if (net == null)
            {
                if (!_firewallRadminMissingLogged)
                {
                    _firewallRadminMissingLogged = true;
                    ModLog.Warn("Firewall: Radmin VPN interface not found - firewall rules skipped (will retry when Radmin appears)");
                }
                return;
            }
            _firewallRadminMissingLogged = false;

            var localIp = net.Ip;
            var remoteCidr = BuildRadminCidr(net.Ip, net.Mask);
            if (string.IsNullOrEmpty(remoteCidr))
            {
                var badKey = $"{net.Ip}/{net.Mask}";
                if (!string.Equals(_firewallBadSubnetLogged, badKey, StringComparison.OrdinalIgnoreCase))
                {
                    _firewallBadSubnetLogged = badKey;
                    ModLog.Error($"Firewall: cannot determine valid Radmin subnet from ip={net.Ip} mask='{net.Mask}' - firewall rules NOT created (refusing to create rules without remoteip restriction)");
                    _logger.Warn("Firewall rules not applied: invalid Radmin subnet/mask");
                }
                return;
            }
            _firewallBadSubnetLogged = null;

            var rules = new List<(string Name, string Protocol, string Port)>
            {
                ("Local Together Discovery", "UDP", $"{Discovery.Port}"),
                ("Local Together Song Transfer", "TCP", $"{SongProbeListener.SongPort}"),
            };
            if (includeHostPorts)
            {
                // v3.6.2: unique rule names (never delete/modify another mod's "BeatTogether ..." rules).
                rules.Add(("Local Together Server API", "TCP", $"{ApiPort}"));
                rules.Add(("Local Together Server ENet", "UDP", "30000-30500"));
            }

            // v3.6.3: one-time cleanup of legacy rule names from earlier versions (best effort).
            if (!_legacyFirewallCleanupDone)
            {
                _legacyFirewallCleanupDone = true;
                foreach (var legacy in new[] { "BeatTogether UnifiedServer API", "BeatTogether UnifiedServer ENet" })
                    RunNetsh($"advfirewall firewall delete rule name=\"{legacy}\"", out _, out _);
            }

            var now = DateTime.UtcNow.Ticks;
            foreach (var (name, protocol, port) in rules)
            {
                var key = $"{name}|{localIp}|{remoteCidr}|{protocol}|{port}";
                lock (_firewallLock)
                {
                    // v3.6.3: drop cached state for the same rule name on other IP/subnet
                    // (so switching back to a previous IP re-creates the rule instead of skipping).
                    PruneFirewallStateForRuleLocked(name, key);
                    if (_firewallApplied.Contains(key) || _firewallInProgress.Contains(key))
                        continue;
                    if (_firewallNextAttemptTicks.TryGetValue(key, out var next) && now < next)
                        continue;
                    _firewallInProgress.Add(key);
                }

                lock (_firewallApplyGate)
                {
                // v3.6.4: serialize firewall changes (same rule name) and re-check the current
                // Radmin address after acquiring the gate: a queued operation for an old IP
                // must not overwrite a newer rule.
                var netNow = RadminAdapter.GetNetwork();
                var cidrNow = netNow == null ? null : BuildRadminCidr(netNow.Ip, netNow.Mask);
                if (netNow == null ||
                    !string.Equals(netNow.Ip, localIp, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(cidrNow, remoteCidr, StringComparison.OrdinalIgnoreCase))
                {
                    lock (_firewallLock) { _firewallInProgress.Remove(key); }
                    ModLog.Info($"Firewall rule '{name}' ({localIp}) skipped: Radmin address changed to {netNow?.Ip ?? "<none>"}");
                    continue;
                }
                bool alreadyApplied;
                lock (_firewallLock) { alreadyApplied = _firewallApplied.Contains(key); }
                if (alreadyApplied)
                {
                    lock (_firewallLock) { _firewallInProgress.Remove(key); }
                    continue;
                }
                try
                {
                    // Best effort: remove an old rule with the same name (could be a legacy rule
                    // without Radmin restrictions created by earlier mod versions).
                    RunNetsh($"advfirewall firewall delete rule name=\"{name}\"", out _, out _);

                    var args = $"advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol={protocol} localport={port} localip={localIp} remoteip={remoteCidr} profile=any";
                    var ok = RunNetsh(args, out var output, out var err);
                    ModLog.Info($"Firewall rule '{name}' ({protocol} {port}, localip={localIp}, remoteip={remoteCidr}): {(ok ? "ok" : "FAILED")} stdout=[{output}] stderr=[{err}]");
                    lock (_firewallLock)
                    {
                        if (ok)
                        {
                            _firewallApplied.Add(key);
                            _firewallNextAttemptTicks.Remove(key);
                            _firewallFailures.Remove(key);
                        }
                        else
                        {
                            // Key stays unapplied: 30 s after 1-2 failures, 10 min after 3+ failures.
                            _firewallNextAttemptTicks[key] = NextFirewallAttemptTicksLocked(key);
                        }
                    }
                    if (ok)
                        _logger.Debug($"Firewall rule added: {name}");
                    else
                        _logger.Warn($"Firewall rule '{name}' not applied ({(err.Length > 0 ? err : output)}) - may need admin rights once; will retry");
                }
                catch (Exception e)
                {
                    lock (_firewallLock)
                    {
                        _firewallNextAttemptTicks[key] = NextFirewallAttemptTicksLocked(key);
                    }
                    _logger.Warn($"Could not add firewall rule '{name}': {e.Message}");
                    ModLog.Warn($"Firewall rule '{name}' exception: {e}");
                }
                finally
                {
                    lock (_firewallLock)
                    {
                        _firewallInProgress.Remove(key);
                    }
                }
                }
            }
        }

        /// <summary>v3.6.2: best-effort cleanup of our own firewall rules on game exit (unique names only).</summary>
        public void RemoveFirewallRules()
        {
            try
            {
                if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                        System.Runtime.InteropServices.OSPlatform.Windows))
                    return;
                bool any;
                lock (_firewallLock) { any = _firewallApplied.Count > 0; }
                if (!any)
                    return;
                // v3.6.18: serialized with EnsureFirewallRules — removals used to race with a
                // concurrent add and resurrect/delete rules out of order.
                lock (_firewallApplyGate)
                {
                    foreach (var name in new[]
                             {
                                 "Local Together Discovery",
                                 "Local Together Song Transfer",
                                 "Local Together Server API",
                                 "Local Together Server ENet",
                                 // legacy names from earlier versions
                                 "BeatTogether UnifiedServer API",
                                 "BeatTogether UnifiedServer ENet",
                             })
                    {
                        RunNetsh($"advfirewall firewall delete rule name=\"{name}\"", out _, out _);
                    }
                }
                lock (_firewallLock)
                {
                    _firewallApplied.Clear();
                    _firewallNextAttemptTicks.Clear();
                    _firewallFailures.Clear();
                }
                ModLog.Info("Firewall: removed Local Together firewall rules on shutdown");
            }
            catch (Exception e)
            {
                ModLog.Warn($"Firewall cleanup error: {e.Message}");
            }
        }

        private static bool RunNetsh(string arguments, out string stdout, out string stderr)
        {
            stdout = string.Empty;
            stderr = string.Empty;
            try
            {
                var psi = new ProcessStartInfo("netsh", arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var proc = Process.Start(psi);
                if (proc == null)
                    return false;
                // v3.6.3: start reading asynchronously BEFORE waiting; ReadToEnd() first
                // could block forever and the 5 s timeout never applied.
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(5000))
                {
                    try { proc.Kill(); } catch { /* best effort */ }
                    try { proc.WaitForExit(1000); } catch { /* best effort */ }
                    stdout = string.Empty;
                    stderr = "netsh timeout (5s)";
                    return false;
                }
                try { Task.WaitAll(new Task[] { outTask, errTask }, 2000); } catch { /* best effort */ }
                stdout = outTask.Status == TaskStatus.RanToCompletion ? outTask.Result.Trim() : string.Empty;
                stderr = errTask.Status == TaskStatus.RanToCompletion ? errTask.Result.Trim() : string.Empty;
                return proc.ExitCode == 0;
            }
            catch (Exception e)
            {
                stderr = e.Message;
                return false;
            }
        }

        /// <summary>
        /// v3.6.2: Radmin subnet in CIDR form (e.g. 26.0.0.0/8) for firewall remoteip=.
        /// Returns null if IP/mask are invalid, the mask is non-contiguous, or the prefix
        /// is outside 1..30 (so the rule is never created without a valid remote restriction).
        /// </summary>
        private static string? BuildRadminCidr(string ip, string mask)
        {
            try
            {
                if (!System.Net.IPAddress.TryParse(ip, out var addr) ||
                    !System.Net.IPAddress.TryParse(mask, out var maskAddr))
                    return null;
                var ab = addr.GetAddressBytes();
                var mb = maskAddr.GetAddressBytes();
                if (ab.Length != 4 || mb.Length != 4)
                    return null;
                uint a = ((uint)ab[0] << 24) | ((uint)ab[1] << 16) | ((uint)ab[2] << 8) | ab[3];
                uint m = ((uint)mb[0] << 24) | ((uint)mb[1] << 16) | ((uint)mb[2] << 8) | mb[3];
                if (m == 0)
                    return null;
                var seenZero = false;
                var prefix = 0;
                for (var i = 31; i >= 0; i--)
                {
                    var bit = (m >> i) & 1u;
                    if (bit == 1u)
                    {
                        if (seenZero)
                            return null; // non-contiguous mask
                        prefix++;
                    }
                    else
                    {
                        seenZero = true;
                    }
                }
                if (prefix < 1 || prefix > 30)
                    return null; // reject /0 and host/point-to-point masks
                var network = a & m;
                var netAddr = new System.Net.IPAddress(new[]
                {
                    (byte)(network >> 24),
                    (byte)(network >> 16),
                    (byte)(network >> 8),
                    (byte)network,
                });
                return $"{netAddr}/{prefix}";
            }
            catch
            {
                return null;
            }
        }

        #endregion

        /// <summary>v3.6.18: stops the background loops (SelfHeal / StatusProbe) and waits briefly for them.</summary>
        public void StopBackgroundLoops()
        {
            _selfHealStop = true;
            _probeStop = true;
            try { _selfHealThread?.Join(2000); } catch { /* best effort */ }
            try { _probeThread?.Join(2000); } catch { /* best effort */ }
        }

        public void Dispose()
        {
            // v3.6.3: do NOT remove firewall rules here — Zenject may recreate the menu context
            // mid-session; cleanup is done in Plugin.OnDisable (mod shutdown) only.
            // v3.6.18: stop the loops owned by THIS instance (a recreated manager starts its own
            // loops in the ctor), so old SelfHeal/StatusProbe threads do not keep running against
            // a disposed HttpClient and a stale catalog.
            var isCurrent = ReferenceEquals(Instance, this);
            try { StopBackgroundLoops(); } catch { /* best effort */ }
            // v3.6.18: SongProbeListener is shared/static — an old manager being disposed after a
            // replacement was created must not stop the listener owned by the new instance.
            if (isCurrent)
            {
                try { SongProbeListener.Stop(); } catch { /* best effort */ }
            }
            try { _httpClient.Dispose(); } catch { /* best effort */ }
        }
    }
}