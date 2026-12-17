using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v3 stage 2: Radmin-only UDP discovery (UDP 8990).
    ///
    /// Wire format:
    ///   host beacon : "LT_HOST &lt;ip&gt;:&lt;apiPort&gt; [&lt;LOBBYCODE&gt;]"  (every 2 s)
    ///   scan query  : "LT_DISCOVER"                     (legacy active scan)
    ///
    /// Rules (v3 invariants):
    ///  - the listener binds the Radmin IP only; the beacon/finder send to the Radmin
    ///    subnet broadcast only (no LAN / loopback / all-interfaces broadcasts);
    ///  - no Radmin interface -> no sockets, explicit log, no fallback;
    ///  - incoming packets are strictly validated (canonical IPv4, port range, code);
    ///  - stop/start are immediate and idempotent (no stale beacon/finder threads).
    /// </summary>
    public static class Discovery
    {
        public const int Port = 8990;
        private const string DiscoverMagic = "LT_DISCOVER";
        private const string HostPrefix = "LT_HOST ";
        private const string PeerPrefix = "LT_PEER ";
        private const int BeaconIntervalMs = 2000;
        private const int ScanIntervalMs = 5000;
        private const int ScanListenMs = 1500;

        // ---------- discovered hosts (for join-by-code / future UI) ----------

        public sealed class HostAnnounce
        {
            public string Ip = string.Empty;
            public int ApiPort;
            public string? Code;
            public string? Name; // v3.5: host display name (machine name in the Radmin network)
            public long LastSeenTicks;
            public DateTime LastSeenUtc => new DateTime(Interlocked.Read(ref LastSeenTicks), DateTimeKind.Utc);
        }

        private static readonly ConcurrentDictionary<string, HostAnnounce> _hosts =
            new ConcurrentDictionary<string, HostAnnounce>(StringComparer.OrdinalIgnoreCase);

        public static IReadOnlyList<HostAnnounce> GetHosts() => _hosts.Values.ToList();

        public static HostAnnounce? FindHostByCode(string? code)
        {
            if (code == null)
                return null;
            var want = code.Trim().ToUpperInvariant();
            if (want.Length == 0)
                return null;
            HostAnnounce? best = null;
            foreach (var h in _hosts.Values)
            {
                if (!string.Equals(h.Code, want, StringComparison.OrdinalIgnoreCase))
                    continue;
                var b = best;
                if (b == null || Interlocked.Read(ref h.LastSeenTicks) > Interlocked.Read(ref b.LastSeenTicks))
                    best = h;
            }
            return best;
        }

        /// <summary>v3: lobby code published by the host in its beacon (set by the lobby-code patch).</summary>
        private static volatile string? _lobbyCode;

        public static void SetLobbyCode(string? code)
        {
            if (code == null)
            {
                _lobbyCode = null;
                return;
            }
            var trimmed = code.Trim();
            _lobbyCode = trimmed.Length == 0 ? null : trimmed.ToUpperInvariant();
        }

        public static string? LobbyCode => _lobbyCode;

        private static void RecordHost(string ip, int port, string? code, string? name)
        {
            var now = DateTime.UtcNow.Ticks;
            var changed = false;
            var cleanName = SanitizeName(name);
            _hosts.AddOrUpdate(ip,
                k =>
                {
                    changed = true;
                    return new HostAnnounce
                    {
                        Ip = k,
                        ApiPort = port,
                        Code = code,
                        Name = cleanName.Length == 0 ? null : cleanName,
                        LastSeenTicks = now,
                    };
                },
                (k, h) =>
                {
                    h.ApiPort = port;
                    if (!string.IsNullOrEmpty(code))
                        h.Code = code;
                    if (cleanName.Length > 0 && !string.Equals(h.Name, cleanName, StringComparison.Ordinal))
                    {
                        h.Name = cleanName;
                        changed = true;
                    }
                    Interlocked.Exchange(ref h.LastSeenTicks, now);
                    return h;
                });

            // v3.5: every newly discovered (or renamed) host appears in the server list as its own entry.
            if (changed)
            {
                try { LocalHostManager.Instance?.OnDiscoveredHost(ip, port, cleanName); }
                catch { /* never break discovery */ }
            }
        }

        /// <summary>v3.5: display name of a discovered host (null if unknown).</summary>
        public static string? GetHostName(string? ip)
        {
            if (string.IsNullOrEmpty(ip))
                return null;
            return _hosts.TryGetValue(ip, out var h) ? h.Name : null;
        }

        private const long HostAliveTicks = TimeSpan.TicksPerSecond * 12;

        /// <summary>v3.5: true while the host keeps announcing itself (beacons every 2 s).</summary>
        public static bool IsHostAlive(string? ip)
        {
            if (string.IsNullOrEmpty(ip))
                return false;
            if (!_hosts.TryGetValue(ip, out var h))
                return false;
            return DateTime.UtcNow.Ticks - Interlocked.Read(ref h.LastSeenTicks) <= HostAliveTicks;
        }

        /// <summary>v3.6: own display name for the beacon / server list - in-game (Steam) name first, machine name as fallback.</summary>
        public static string GetLocalDisplayName()
        {
            try
            {
                var player = LocalHostManager.PlayerName;
                if (!string.IsNullOrEmpty(player))
                    return SanitizeName(player);
                return SanitizeName(Environment.MachineName);
            }
            catch { return string.Empty; }
        }

        internal static string SanitizeName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;
            var sb = new StringBuilder(32);
            foreach (var ch in raw.Trim())
            {
                if (sb.Length >= 32)
                    break;
                if (char.IsControl(ch))
                    continue;
                if (ch == ' ' && (sb.Length == 0 || sb[sb.Length - 1] == ' '))
                    continue;
                if (char.IsLetterOrDigit(ch) || ch == ' ' || ch == '-' || ch == '_' || ch == '.' || ch == '(' || ch == ')')
                    sb.Append(ch);
            }
            return sb.ToString().Trim();
        }

        // ---------- peers in the same lobby (P2P song sources, v3 stage 5) ----------
        // Wire format: "LT_PEER <ipv4> <LOBBYCODE>" (sent every 2 s by every player
        // whose current lobby code is known; the host also sends it).

        private sealed class PeerAnnounce
        {
            public string Ip = string.Empty;
            public string Code = string.Empty;
            public long LastSeenTicks;
        }

        private static readonly ConcurrentDictionary<string, PeerAnnounce> _peers =
            new ConcurrentDictionary<string, PeerAnnounce>(StringComparer.OrdinalIgnoreCase);

        private const long PeerStaleTicks = TimeSpan.TicksPerSecond * 30;

        private static void RecordPeer(string ip, string code)
        {
            var now = DateTime.UtcNow.Ticks;
            _peers.AddOrUpdate(ip,
                k => new PeerAnnounce { Ip = k, Code = code, LastSeenTicks = now },
                (k, p) => { p.Code = code; Interlocked.Exchange(ref p.LastSeenTicks, now); return p; });
        }

        /// <summary>Peer IPs that announced the given lobby code recently (own IP excluded).</summary>
        public static List<string> GetPeerIps(string? code)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(code))
                return result;
            var want = code.Trim().ToUpperInvariant();
            var now = DateTime.UtcNow.Ticks;
            var own = RadminAdapter.GetRadminIp();
            foreach (var p in _peers.Values)
            {
                if (!string.Equals(p.Code, want, StringComparison.OrdinalIgnoreCase))
                    continue;
                var seen = Interlocked.Read(ref p.LastSeenTicks);
                if (now - seen > PeerStaleTicks)
                    continue; // dead peer
                if (!string.IsNullOrEmpty(own) && string.Equals(p.Ip, own, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(p.Ip);
            }
            return result;
        }

        public static void ClearPeers() => _peers.Clear();

        private static bool TryParsePeerPayload(string msg, out string ip, out string code)
        {
            ip = string.Empty;
            code = string.Empty;
            if (string.IsNullOrEmpty(msg) || !msg.StartsWith(PeerPrefix, StringComparison.Ordinal))
                return false;
            var rest = msg.Substring(PeerPrefix.Length).Trim();
            if (rest.Length == 0 || rest.Length > 128)
                return false;
            var parts = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
                return false;
            if (!IPAddress.TryParse(parts[0], out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
                return false;
            if (addr.ToString() != parts[0])
                return false;
            if (IPAddress.IsLoopback(addr) || parts[0].StartsWith("169.254.", StringComparison.Ordinal))
                return false;
            var c = parts[1].Trim().ToUpperInvariant();
            if (c.Length < 3 || c.Length > 16)
                return false;
            if (!c.All(ch => (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9')))
                return false;
            ip = parts[0];
            code = c;
            return true;
        }

        // ---------- listener (passive beacon receiver, every machine) ----------

        private static readonly object _sync = new object();
        private static UdpClient? _listener;
        private static Thread? _listenerThread;
        private static CancellationTokenSource? _listenerCts;
        private static volatile string? _listenerIp;
        private static volatile bool _listenerHealthy;

        /// <summary>v3.6.2: Radmin IP the discovery listener is currently bound to (null if not running).</summary>
        public static string? ListenerIp => _listenerIp;

        public static void StartListener()
        {
            lock (_sync)
            {
                var net = RadminAdapter.GetNetwork();
                if (net == null)
                {
                    ModLog.Error("Discovery listener: Radmin interface not found - listener not started (Radmin required)");
                    return;
                }

                if (_listenerThread != null && _listenerThread.IsAlive && _listenerHealthy)
                {
                    if (string.Equals(_listenerIp, net.Ip, StringComparison.OrdinalIgnoreCase))
                        return; // already listening on this Radmin IP (no duplicate listener)

                    ModLog.Info($"Discovery listener: Radmin IP changed ({_listenerIp ?? "<none>"} -> {net.Ip}) - restarting listener");
                }
                else if (_listenerThread != null || _listener != null)
                {
                    // v3.6.4: thread dead or socket faulted — recreate instead of trusting stale state.
                    ModLog.Warn($"Discovery listener: previous listener unhealthy (threadAlive={_listenerThread != null && _listenerThread.IsAlive}, healthy={_listenerHealthy}) - recreating");
                }
                if (_listenerThread != null || _listener != null)
                {
                    try { _listenerCts?.Cancel(); } catch { /* ignore */ }
                    try { _listener?.Close(); } catch { /* ignore */ }
                    _listener = null;
                    _listenerThread = null;
                    _listenerCts = null;
                    _listenerIp = null;
                    _listenerHealthy = false;
                }

                try
                {
                    var endpoint = new IPEndPoint(IPAddress.Parse(net.Ip), Port);
                    var socket = new UdpClient(endpoint);
                    var cts = new CancellationTokenSource();
                    _listener = socket;
                    _listenerCts = cts;
                    _listenerIp = net.Ip;
                    _listenerThread = new Thread(() => ListenerLoop(socket, cts.Token))
                    {
                        IsBackground = true,
                        Name = "MLH-Discovery-Listener",
                    };
                    _listenerThread.Start();
                    _listenerHealthy = true;
                    UI.LogHub.Info($"Discovery listener started (Radmin {net.Ip}:{Port})");
                }
                catch (Exception e)
                {
                    UI.LogHub.Warn($"Discovery listener: cannot bind Radmin {net.Ip}:{Port}: {e.Message}");
                    ModLog.Error($"Discovery listener: bind {net.Ip}:{Port} FAILED: {e}");
                    try { _listener?.Close(); } catch { /* ignore */ }
                    _listener = null;
                    _listenerCts = null;
                    _listenerIp = null;
                    _listenerHealthy = false;
                }
            }
        }

        public static void StopListener()
        {
            Thread? t;
            UdpClient? l;
            CancellationTokenSource? cts;
            lock (_sync)
            {
                cts = _listenerCts;
                t = _listenerThread;
                l = _listener;
                _listenerThread = null;
                _listener = null;
                _listenerCts = null;
                _listenerIp = null;
                _listenerHealthy = false;
            }
            try { cts?.Cancel(); } catch { /* ignore */ }
            try { l?.Close(); } catch { /* ignore */ }
            try { t?.Join(2000); } catch { /* ignore */ }
            if (t == null || !t.IsAlive)
            {
                try { cts?.Dispose(); } catch { /* ignore */ }
            }
        }

        private static void ListenerLoop(UdpClient socket, CancellationToken token)
        {
            var endpoint = new IPEndPoint(IPAddress.Any, 0);
            var consecutiveErrors = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    byte[] data;
                    try
                    {
                        data = socket.Receive(ref endpoint);
                    }
                    catch
                    {
                        if (token.IsCancellationRequested)
                            break; // stopped on purpose
                        consecutiveErrors++;
                        if (consecutiveErrors >= 5)
                        {
                            ModLog.Error($"Discovery listener: repeated socket errors ({consecutiveErrors}) - exiting loop so SelfHeal can recreate the listener");
                            break;
                        }
                        // gate:allow-background
                        try { Thread.Sleep(100); } catch { break; }
                        continue;
                    }
                    consecutiveErrors = 0;

                    try
                    {
                        var msg = Encoding.UTF8.GetString(data).Trim();
                        HandleIncoming(msg, endpoint, socket);
                    }
                    catch (Exception e)
                    {
                        ModLog.Warn($"Discovery listener: packet handling error: {e.Message}");
                    }
                }
            }
            finally
            {
                try { socket.Close(); } catch { /* ignore */ }
                if (ReferenceEquals(_listener, socket))
                {
                    _listenerHealthy = false;
                    _listener = null;
                    _listenerThread = null;
                    _listenerCts = null;
                    _listenerIp = null;
                    ModLog.Warn("Discovery listener: loop exited - listener marked unhealthy");
                }
            }
        }

        private static void HandleIncoming(string msg, IPEndPoint from, UdpClient responder)
        {
            if (msg.Length == 0 || msg.Length > 512)
                return;

            if (msg == DiscoverMagic)
            {
                // Legacy request/reply: only answer while we ARE the host.
                if (!LocalHostManager.IsHosting)
                    return;
                var net = RadminAdapter.GetNetwork();
                if (net == null)
                    return;
                var reply = BuildHostPayload(net.Ip);
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(reply);
                    responder.Send(bytes, bytes.Length, from);
                    ModLog.Info($"Discovery listener: answered LT_DISCOVER from {from} -> {reply}");
                }
                catch { /* best effort */ }
                return;
            }

            if (msg.StartsWith(PeerPrefix, StringComparison.Ordinal))
            {
                // v3 stage 5: peer presence for P2P song transfer.
                if (TryParsePeerPayload(msg, out var pip, out var pcode))
                {
                    // v3.6.2: the announced IP must equal the UDP sender address (no spoofed peers).
                    if (!SourceIpMatches(from, pip))
                    {
                        ModLog.Warn($"Discovery: LT_PEER from {from} claims ip={pip} - ignored (sender mismatch)");
                        return;
                    }
                    RecordPeer(pip, pcode);
                }
                return;
            }

            if (!msg.StartsWith(HostPrefix, StringComparison.Ordinal))
                return;

            if (!TryParseHostPayload(msg, out var ip, out var port, out var code, out var hostName))
            {
                ModLog.Warn($"Discovery: invalid LT_HOST packet from {from} ignored");
                return;
            }
            if (!SourceIpMatches(from, ip))
            {
                ModLog.Warn($"Discovery: LT_HOST from {from} claims ip={ip} - ignored (sender mismatch)");
                return;
            }

            // v3.6.16: own beacons must not enter the host table (otherwise our own entry
            // stayed "alive" for 12 s after we stopped hosting).
            if (IsOwnIp(ip) || IsOwnIp(from.Address.ToString()))
                return;

            RecordHost(ip, port, code, hostName);

            ApplyHost($"{ip}:{port}", ip);
        }

        // ---------- beacon (host) ----------

        private static Thread? _beaconThread;
        private static volatile bool _beaconStop;
        private static readonly ManualResetEvent _beaconWake = new ManualResetEvent(false);
        private static long _beaconLogTicks;

        public static void StartBeacon()
        {
            lock (_sync)
            {
                if (_beaconThread != null && _beaconThread.IsAlive)
                    return;
                _beaconStop = false;
                _beaconWake.Reset();
                _beaconThread = new Thread(BeaconLoop) { IsBackground = true, Name = "MLH-Discovery-Beacon" };
                _beaconThread.Start();
            }
            UI.LogHub.Info($"Discovery beacon started (Radmin UDP {Port}, every {BeaconIntervalMs / 1000}s)");
        }

        public static void StopBeacon()
        {
            Thread? t;
            lock (_sync)
            {
                _beaconStop = true;
                t = _beaconThread;
            }
            _beaconWake.Set();
            try { t?.Join(3000); } catch { /* ignore */ }
            lock (_sync)
            {
                if (ReferenceEquals(_beaconThread, t))
                    _beaconThread = null;
            }
            UI.LogHub.Info("Discovery beacon stopped");
        }

        private static void BeaconLoop()
        {
            while (!_beaconStop)
            {
                try
                {
                    var net = RadminAdapter.GetNetwork();
                    if (net == null)
                    {
                        LogBeaconThrottled("Discovery beacon: Radmin interface not found — beacon skipped (Radmin required)");
                    }
                    else if (string.IsNullOrEmpty(net.Broadcast))
                    {
                        LogBeaconThrottled($"Discovery beacon: no subnet broadcast for Radmin interface ({net.InterfaceName} {net.Ip}) — beacon skipped");
                    }
                    else
                    {
                        var payload = BuildHostPayload(net.Ip);
                        var msg = Encoding.UTF8.GetBytes(payload);
                        using (var udp = new UdpClient(AddressFamily.InterNetwork))
                        {
                            try { udp.Client.Bind(new IPEndPoint(IPAddress.Parse(net.Ip), 0)); }
                            catch { /* default bind; send still goes out via routing table */ }
                            udp.EnableBroadcast = true;
                            try
                            {
                                udp.Send(msg, msg.Length, new IPEndPoint(IPAddress.Parse(net.Broadcast), Port));
                                LogBeaconThrottled($"Discovery beacon: sent \"{payload}\" -> {net.Broadcast}:{Port} (radmin {net.Ip})");
                            }
                            catch (Exception e)
                            {
                                LogBeaconThrottled($"Discovery beacon: send error: {e.Message}");
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    UI.LogHub.Warn($"Discovery beacon error: {e.Message}");
                }

                try { _beaconWake.WaitOne(BeaconIntervalMs); } catch { /* ignore */ }
            }
            _beaconWake.Reset();
        }

        /// <summary>Beacon diagnostics at most once per 30 s (no 2-second log spam).</summary>
        private static void LogBeaconThrottled(string line)
        {
            var now = DateTime.UtcNow.Ticks;
            var last = Interlocked.Read(ref _beaconLogTicks);
            if (now - last < TimeSpan.TicksPerSecond * 30)
                return;
            Interlocked.Exchange(ref _beaconLogTicks, now);
            ModLog.Info(line);
        }

        private static string BuildHostPayload(string ip)
        {
            var code = _lobbyCode;
            if (string.IsNullOrEmpty(code))
                return $"{HostPrefix}{ip}:{LocalHostManager.ApiPort}";
            var name = GetLocalDisplayName();
            return name.Length == 0
                ? $"{HostPrefix}{ip}:{LocalHostManager.ApiPort} {code}"
                : $"{HostPrefix}{ip}:{LocalHostManager.ApiPort} {code} {name}";
        }

        // ---------- compat aliases (LocalHostManager calls these with the server lifecycle) ----------

        public static void StartResponder() => StartBeacon();

        public static void StopResponder() => StopBeacon();

        // ---------- finder (active scan, fallback) ----------

        private static Thread? _finderThread;
        private static volatile bool _finderStop;
        private static readonly ManualResetEvent _finderWake = new ManualResetEvent(false);

        public static void StartFinder()
        {
            StartListener();
            StartPeerBroadcast();

            lock (_sync)
            {
                if (_finderThread != null && _finderThread.IsAlive)
                    return;
                _finderStop = false;
                _finderWake.Reset();
                _finderThread = new Thread(FinderLoop) { IsBackground = true, Name = "MLH-Discovery-Finder" };
                _finderThread.Start();
            }
            UI.LogHub.Info("Discovery finder started (Radmin scan every 5s)");
        }

        public static void StopFinder()
        {
            Thread? t;
            lock (_sync)
            {
                _finderStop = true;
                t = _finderThread;
            }
            _finderWake.Set();
            try { t?.Join(3000); } catch { /* ignore */ }
            lock (_sync)
            {
                if (ReferenceEquals(_finderThread, t))
                    _finderThread = null;
            }
            UI.LogHub.Info("Discovery finder stopped");
        }

        // ---------- peer presence beacon (every player with a known lobby code, v3 stage 5) ----------

        private static Thread? _peerThread;
        private static volatile bool _peerStop;
        private static readonly ManualResetEvent _peerWake = new ManualResetEvent(false);
        private static long _peerLogTicks;

        public static void StartPeerBroadcast()
        {
            lock (_sync)
            {
                if (_peerThread != null && _peerThread.IsAlive)
                    return;
                _peerStop = false;
                _peerWake.Reset();
                _peerThread = new Thread(PeerLoop) { IsBackground = true, Name = "MLH-Peer-Beacon" };
                _peerThread.Start();
            }
            UI.LogHub.Info("Discovery peer beacon started (Radmin UDP 8990, every 2s while in a lobby)");
        }

        public static void StopPeerBroadcast()
        {
            Thread? t;
            lock (_sync)
            {
                _peerStop = true;
                t = _peerThread;
            }
            _peerWake.Set();
            try { t?.Join(3000); } catch { /* ignore */ }
            lock (_sync)
            {
                if (ReferenceEquals(_peerThread, t))
                    _peerThread = null;
            }
        }

        private static void PeerLoop()
        {
            while (!_peerStop)
            {
                try
                {
                    var code = _lobbyCode;
                    if (!string.IsNullOrEmpty(code))
                    {
                        var net = RadminAdapter.GetNetwork();
                        if (net != null && !string.IsNullOrEmpty(net.Broadcast))
                        {
                            var payload = $"{PeerPrefix}{net.Ip} {code}";
                            var msg = Encoding.UTF8.GetBytes(payload);
                            using (var udp = new UdpClient(AddressFamily.InterNetwork))
                            {
                                try { udp.Client.Bind(new IPEndPoint(IPAddress.Parse(net.Ip), 0)); }
                                catch { /* default bind */ }
                                udp.EnableBroadcast = true;
                                try
                                {
                                    udp.Send(msg, msg.Length, new IPEndPoint(IPAddress.Parse(net.Broadcast), Port));
                                    LogPeerThrottled($"Discovery peer beacon: sent \"{payload}\" -> {net.Broadcast}:{Port}");
                                }
                                catch (Exception e)
                                {
                                    LogPeerThrottled($"Discovery peer beacon: send error: {e.Message}");
                                }
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    LogPeerThrottled($"Discovery peer beacon error: {e.Message}");
                }

                try { _peerWake.WaitOne(BeaconIntervalMs); } catch { /* ignore */ }
            }
            _peerWake.Reset();
        }

        private static void LogPeerThrottled(string line)
        {
            var now = DateTime.UtcNow.Ticks;
            var last = Interlocked.Read(ref _peerLogTicks);
            if (now - last < TimeSpan.TicksPerSecond * 30)
                return;
            Interlocked.Exchange(ref _peerLogTicks, now);
            ModLog.Info(line);
        }

        private static void FinderLoop()
        {
            while (!_finderStop)
            {
                try { ScanOnce(); }
                catch (Exception e) { ModLog.Warn($"Discovery scan error: {e.Message}"); }
                try { _finderWake.WaitOne(ScanIntervalMs); } catch { /* ignore */ }
            }
            _finderWake.Reset();
        }

        private static void ScanOnce()
        {
            var net = RadminAdapter.GetNetwork();
            if (net == null || string.IsNullOrEmpty(net.Broadcast))
                return;

            using (var udp = new UdpClient(AddressFamily.InterNetwork))
            {
                try { udp.Client.Bind(new IPEndPoint(IPAddress.Parse(net.Ip), 0)); }
                catch { /* default bind */ }
                udp.EnableBroadcast = true;

                try
                {
                    var magic = Encoding.UTF8.GetBytes(DiscoverMagic);
                    udp.Send(magic, magic.Length, new IPEndPoint(IPAddress.Parse(net.Broadcast), Port));
                }
                catch (Exception e)
                {
                    ModLog.Warn($"Discovery scan: send error: {e.Message}");
                    return;
                }

                var deadline = Environment.TickCount + ScanListenMs;
                while (!_finderStop)
                {
                    var remaining = deadline - Environment.TickCount;
                    if (remaining <= 0)
                        break;
                    try
                    {
                        udp.Client.ReceiveTimeout = Math.Max(100, remaining);
                        var endpoint = new IPEndPoint(IPAddress.Any, 0);
                        var data = udp.Receive(ref endpoint);
                        var msg = Encoding.UTF8.GetString(data).Trim();
                        if (!msg.StartsWith(HostPrefix, StringComparison.Ordinal))
                            continue;
                        if (!TryParseHostPayload(msg, out var ip, out var port, out var code, out var hostName))
                            continue;
                        if (!SourceIpMatches(endpoint, ip))
                            continue;
                        if (IsOwnIp(ip) || IsOwnIp(endpoint.Address.ToString()))
                            continue;

                        RecordHost(ip, port, code, hostName);
                        ApplyHost($"{ip}:{port}", ip);
                        break; // one host is enough per scan
                    }
                    catch
                    {
                        break; // timeout or socket error
                    }
                }
            }
        }

        private static void ApplyHost(string host, string ip)
        {
            var mgr = LocalHostManager.Instance;
            if (mgr == null)
                return;

            // v3.2.1: never join someone else while we host or pre-warm our own server.
            if (LocalHostManager.IsHosting || mgr.IsHostingOrPreparing)
                return;

            // v3.5: never switch servers while we are inside a lobby (host or joiner):
            // another host's beacon must not hijack an active session.
            if (!string.IsNullOrEmpty(_lobbyCode))
                return;

            var current = LocalHostManager.AnnouncedEndpoint;
            if (current == host && mgr.IsLocalSelectionActive())
                return; // already pointing at this host and selection intact

            // v3.5: several hosts in the Radmin network must not make the client ping-pong
            // between them every 2 s. Keep the active local host (manual list selection
            // included) while it is alive; do not hijack a deliberate Official/BeatTogether
            // choice. Switch only when the active host is dead or on first discovery.
            var activeIp = mgr.EffectiveLocalServerIp();
            if (!string.IsNullOrEmpty(activeIp))
            {
                if (string.Equals(activeIp, ip, StringComparison.OrdinalIgnoreCase))
                    return; // already pointing at this host
                if (IsHostAlive(activeIp))
                    return; // current host is alive - stay on it
            }
            else if (mgr.HasLocalHistory && !mgr.IsGenericLocalSelected)
            {
                return; // user is intentionally on Official/BeatTogether
            }

            UI.LogHub.Info($"Discovery: found host {host} — switching server");
            mgr.ConnectTo(ip);
        }

        // ---------- packet validation ----------

        /// <summary>
        /// Parses "LT_HOST &lt;ipv4&gt;:&lt;port&gt; [&lt;CODE&gt;]" with strict validation.
        /// </summary>
        internal static bool TryParseHostPayload(string msg, out string ip, out int port, out string? code, out string? name)
        {
            ip = string.Empty;
            port = 0;
            code = null;
            name = null;

            if (string.IsNullOrEmpty(msg) || !msg.StartsWith(HostPrefix, StringComparison.Ordinal))
                return false;

            var rest = msg.Substring(HostPrefix.Length).Trim();
            if (rest.Length == 0 || rest.Length > 192)
                return false;

            var parts = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return false;

            var hp = parts[0].Split(':');
            if (hp.Length != 2)
                return false;

            if (!IPAddress.TryParse(hp[0], out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
                return false;
            if (addr.ToString() != hp[0])
                return false; // canonical dotted-quad only
            if (IPAddress.IsLoopback(addr) || hp[0].StartsWith("169.254.", StringComparison.Ordinal))
                return false;

            if (!int.TryParse(hp[1], out port) || port < 1 || port > 65535)
                return false;

            if (parts.Length >= 2)
            {
                var c = parts[1].Trim().ToUpperInvariant();
                if (c.Length >= 3 && c.Length <= 16 &&
                    c.All(ch => (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9')))
                {
                    code = c;
                    if (parts.Length >= 3) // v3.5: optional host display name (rest of the packet)
                    {
                        var nm = SanitizeName(string.Join(" ", parts, 2, parts.Length - 2));
                        if (nm.Length > 0)
                            name = nm;
                    }
                }
            }

            ip = hp[0];
            return true;
        }

        private static bool SourceIpMatches(IPEndPoint from, string claimedIp)
        {
            try
            {
                var addr = from.Address;
                if (addr.IsIPv4MappedToIPv6)
                    addr = addr.MapToIPv4();
                return string.Equals(addr.ToString(), claimedIp, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsOwnIp(string ip)
        {
            var own = RadminAdapter.GetRadminIp();
            return own != null && string.Equals(own, ip, StringComparison.OrdinalIgnoreCase);
        }
    }
}
