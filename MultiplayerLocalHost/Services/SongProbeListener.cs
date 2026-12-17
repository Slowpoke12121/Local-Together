using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using IPA.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.2.1 (Step 8b Part B): host-only reachability probe for the future
    /// song-transfer port. Binds a plain TCP listener on the Radmin announce IP
    /// (port <see cref="SongPort"/>, single constant) and answers every request
    /// with an HTTP 200 text body "LT_SONG_OK", then closes the connection.
    ///
    /// Purpose: verify BEFORE any song-transfer code that port 8991 on
    /// Beat Saber.exe is reachable through the Windows firewall (the mod cannot
    /// create firewall rules itself, see host_mod.log:19-21).
    ///
    /// Safety: mirrors the ServerConsoleLog pattern — everything is in
    /// try/catch, nothing ever throws outward, all work happens on a dedicated
    /// background thread (never on the game's main thread).
    /// </summary>
    public static class SongProbeListener
    {
        /// <summary>Single place where the probe port is defined.</summary>
        public const int SongPort = 8991;

        // v2.2.2: song-transfer limits (user-approved values).
        private const long MaxZipBytes = 300L * 1024 * 1024; // 300 MB
        // v3.6.18: was 2 with an instant 503 (3rd guest rejected in 1.5 s -> BeatSaver fallback).
        private const int MaxConcurrentDownloads = 4;
        private const int DownloadQueueTimeoutMs = 60000;
        private static readonly SemaphoreSlim _downloadSlots =
            new SemaphoreSlim(MaxConcurrentDownloads, MaxConcurrentDownloads);
        // v3.6.7: global inbound connection limit (info/cover/zip requests share it).
        private const int MaxConcurrentConnections = 16;
        private static int _activeConnections;

        private static readonly object _lifecycleLock = new object();
        private static volatile bool _started;
        private static Thread? _thread;
        private static TcpListener? _listener;
        private static CancellationTokenSource? _runCts;
        private static string _hostIp = string.Empty;

        private static readonly object _concurrencyLock = new object();
        private static int _activeDownloads;

        // SongHashData.dat cache (songHash uppercase -> relative path from .dat).
        private static readonly object _hashCacheLock = new object();
        private static Dictionary<string, string> _hashToPath;
        private static string _hashCacheFile;
        private static DateTime _hashCacheWriteTime;

        /// <summary>v3.6.2: IP the listener is currently bound to (or last requested).</summary>
        public static string BoundIp => _hostIp;

        /// <summary>
        /// Starts the listener (idempotent per Radmin IP). If called with the same IP while
        /// running, nothing happens. If the Radmin IP changed, the old listener is stopped
        /// and a new one is bound to the new IP.
        /// </summary>
        public static void Start(string bindIp)
        {
            if (string.IsNullOrEmpty(bindIp))
            {
                ModLog.Warn("SongProbe: Start() with empty IP ignored");
                return;
            }

            lock (_lifecycleLock)
            {
                if (_started)
                {
                    var alive = _thread != null && _thread.IsAlive;
                    if (string.Equals(_hostIp, bindIp, StringComparison.OrdinalIgnoreCase) && alive)
                        return; // already listening on this Radmin IP (no duplicate start)
                    ModLog.Warn($"SongProbe: listener unhealthy/rebind (started={_started}, threadAlive={alive}, oldIp={_hostIp}, newIp={bindIp}) - restarting listener");
                    StopLocked();
                }

                _started = true;
                _hostIp = bindIp; // v2.4.0: for downloadURL in /info responses
                var cts = new CancellationTokenSource();
                _runCts = cts;
                _thread = new Thread(() => RunLoop(bindIp, cts)) { IsBackground = true, Name = "LT-SongProbe" };
                _thread.Start();
            }
        }

        /// <summary>Stops the listener (idempotent, safe to call twice). Closes the listening socket.</summary>
        public static void Stop()
        {
            lock (_lifecycleLock)
            {
                if (!_started && _thread == null && _listener == null)
                    return;
                StopLocked();
                ModLog.Info("SongProbe: stop requested");
            }
        }

        // Must be called under _lifecycleLock. Cancels the run token, closes the listening
        // socket (unblocks AcceptTcpClient) and waits briefly for the loop to exit.
        private static void StopLocked()
        {
            var cts = _runCts;
            var listener = _listener;
            var thread = _thread;
            _runCts = null;
            _listener = null;
            _thread = null;
            _started = false;
            try { cts?.Cancel(); } catch { /* best effort */ }
            try { listener?.Stop(); } catch { /* best effort */ }
            try { thread?.Join(2000); } catch { /* best effort */ }
            if (thread == null || !thread.IsAlive)
            {
                try { cts?.Dispose(); } catch { /* best effort */ }
            }
        }

        private static void MarkRunStopped(CancellationTokenSource cts)
        {
            // Do not lock here: StopLocked may hold _lifecycleLock while joining this thread.
            if (!ReferenceEquals(_runCts, cts))
                return; // a newer run has already replaced us
            _started = false;
            _thread = null;
            _runCts = null;
            _listener = null;
        }

        private static void RunLoop(string bindIp, CancellationTokenSource cts)
        {
            var token = cts.Token;
            // v2.4.6: attempt to bind with retries (port may be held by previous run).
            const int retryIntervalMs = 3000;
            const int maxWaitMs = 60000;
            var sw = Stopwatch.StartNew();
            Exception lastBindError = null;
            int logTick = 0;

            while (!token.IsCancellationRequested && sw.ElapsedMilliseconds < maxWaitMs)
            {
                TcpListener listener = null;
                try
                {
                    listener = new TcpListener(IPAddress.Parse(bindIp), SongPort);
                    listener.ExclusiveAddressUse = false;
                    listener.Start();
                    if (token.IsCancellationRequested)
                    {
                        try { listener.Stop(); } catch { /* best effort */ }
                        break;
                    }
                    _listener = listener;
                    ModLog.Info($"SongProbe: listening on {bindIp}:{SongPort} (HTTP 200 'LT_SONG_OK' probe)");

                    while (!token.IsCancellationRequested)
                    {
                        if (listener.Server == null || !listener.Server.IsBound)
                        {
                            ModLog.Warn("SongProbe: listening socket is not bound - exiting loop for restart");
                            break;
                        }
                        TcpClient client = null;
                        try
                        {
                            client = listener.AcceptTcpClient();
                            var remoteEp = client.Client.RemoteEndPoint as System.Net.IPEndPoint;
                            var remote = remoteEp?.ToString() ?? "?";
                            // v3.6.7: accept only Radmin-subnet clients.
                            if (remoteEp == null || !RadminAdapter.IsInRadminSubnet(remoteEp.Address))
                            {
                                ModLog.Warn($"SongProbe: rejected connection from {remote} (not in Radmin subnet)");
                                try { client.Dispose(); } catch { /* best effort */ }
                                continue;
                            }
                            // v3.6.7: global limit on concurrent inbound requests.
                            if (Interlocked.Increment(ref _activeConnections) > MaxConcurrentConnections)
                            {
                                Interlocked.Decrement(ref _activeConnections);
                                ModLog.Warn($"SongProbe: too many concurrent connections from {remote} -> 503");
                                try { SendSimpleResponse(client, "503 Service Unavailable", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("busy")); } catch { /* best effort */ }
                                try { client.Dispose(); } catch { /* best effort */ }
                                continue;
                            }
                            // v3.6.2: handle each connection on the thread pool so one slow song
                            // transfer cannot block accept/info/cover and MaxConcurrentDownloads works.
                            var accepted = client;
                            ThreadPool.QueueUserWorkItem(_ =>
                            {
                                try { HandleRequest(accepted, remote); }
                                finally { Interlocked.Decrement(ref _activeConnections); }
                            });
                        }
                        catch (Exception e)
                        {
                            if (token.IsCancellationRequested)
                                break;
                            // v3.6.4: do not spin on a failing/broken listening socket — exit the loop
                            // and MarkRunStopped below so SelfHeal can recreate the listener.
                            ModLog.Warn($"SongProbe: accept/listener error ({e.GetType().Name}): {e.Message} - listener will restart");
                            try { client?.Dispose(); } catch { /* best effort */ }
                            break;
                        }
                    }

                    try { listener.Stop(); } catch { /* best effort */ }
                    if (ReferenceEquals(_listener, listener))
                        _listener = null;
                    ModLog.Info("SongProbe: listener stopped");
                    MarkRunStopped(cts);
                    return;
                }
                catch (Exception e)
                {
                    if (listener != null && ReferenceEquals(_listener, listener))
                        _listener = null;
                    if (token.IsCancellationRequested)
                        break;
                    lastBindError = e;
                    // Log every 10 s.
                    if (sw.ElapsedMilliseconds / 10000 > logTick)
                    {
                        logTick = (int)(sw.ElapsedMilliseconds / 10000);
                        ModLog.Info($"SongProbe: waiting for port {SongPort} ({(int)sw.ElapsedMilliseconds / 1000}s / {maxWaitMs / 1000}s)");
                    }
                    // gate:allow-background
                    try { Thread.Sleep(retryIntervalMs); } catch { break; }
                }
            }

            MarkRunStopped(cts);
            if (token.IsCancellationRequested)
            {
                ModLog.Info("SongProbe: run loop cancelled");
            }
            else if (lastBindError != null)
            {
                ModLog.Error($"SongProbe: gave up after {maxWaitMs}ms: {lastBindError.Message}");
            }
            else
            {
                ModLog.Error($"SongProbe: gave up after {maxWaitMs}ms");
            }
        }

        // ------------------------------------------------------------------
        // v2.2.2: request routing + song transfer (GET /song/<40 hex hash>)
        // ------------------------------------------------------------------

        private static void HandleRequest(TcpClient client, string remote)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    var stream = client.GetStream();
                    var line = ReadRequest(stream, 5000);
                    ModLog.Info($"SongProbe: request from {remote} at {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}: {SanitizeLogText(line, 100)}");
                    if (line == null || line.Length == 0)
                    {
                        return;
                    }

                    var parts = line.Split(' ');
                    string path = null;
                    if (parts.Length >= 2 && parts[0] == "GET")
                    {
                        path = parts[1];
                    }

                    if (path == null || path == "/")
                    {
                        SendSimpleResponse(client, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("LT_SONG_OK"));
                        return;
                    }

                    const string prefix = "/song/";
                    // v2.4.0 (fixed v2.4.6): /song/<40hex>/info route for Stage 2 (BeatSaver-independent)
                    const string infoSuffix = "/info";
                    if (path.StartsWith(prefix, StringComparison.Ordinal) &&
                        path.EndsWith(infoSuffix, StringComparison.Ordinal) &&
                        path.Length == prefix.Length + 40 + infoSuffix.Length) // 6+40+5=51
                    {
                        var hash = path.Substring(prefix.Length, 40);
                        if (hash.Length == 40 && hash.All(Uri.IsHexDigit))
                        {
                            HandleInfoRequest(client, remote, hash);
                            return;
                        }
                    }

                    // v3.4.2: /song/<40hex>/cover — cover image for the lobby banner (BeatSaver coverURL)
                    const string coverSuffix = "/cover";
                    if (path.StartsWith(prefix, StringComparison.Ordinal) &&
                        path.EndsWith(coverSuffix, StringComparison.Ordinal) &&
                        path.Length == prefix.Length + 40 + coverSuffix.Length)
                    {
                        var coverHash = path.Substring(prefix.Length, 40);
                        if (coverHash.Length == 40 && coverHash.All(Uri.IsHexDigit))
                        {
                            HandleCoverRequest(client, remote, coverHash);
                            return;
                        }
                    }

                    if (path.StartsWith(prefix, StringComparison.Ordinal) && path.Length == prefix.Length + 40)
                    {
                        HandleSongRequest(client, remote, path.Substring(prefix.Length));
                        return;
                    }

                    SendSimpleResponse(client, "400 Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("bad request"));
                }
                catch (Exception e)
                {
                    ModLog.Warn($"SongProbe: request handling error: {e.Message}");
                }
            }
        }

        // v2.2.3: read the WHOLE request (until blank line \r\n\r\r\n, 8 KB limit) so no
        // unread bytes remain in the socket buffer — closing with unread data makes
        // Windows send RST and the client loses the unsent tail of our response.
        private static string? ReadRequest(Stream stream, int timeoutMs)
        {
            // v3.6.18: was a byte-by-byte ReadByte loop calling sb.ToString().EndsWith(...) after
            // every byte — O(n²) (an 8 KB request allocated ~67 MB) and a cheap DoS vector.
            // Now: read in blocks and search for the \r\n\r\n terminator in the byte buffer.
            const int maxBytes = 8192;
            var buf = new byte[maxBytes];
            var total = 0;
            var sw = Stopwatch.StartNew();
            var found = -1;
            while (total < maxBytes)
            {
                if (sw.ElapsedMilliseconds > timeoutMs)
                {
                    ModLog.Warn($"SongProbe: request read timeout after {timeoutMs} ms (slow client)");
                    break;
                }
                int read;
                try { read = stream.Read(buf, total, maxBytes - total); }
                catch (Exception e) { ModLog.Warn($"SongProbe: request read error: {e.Message}"); break; }
                if (read <= 0) break;
                var prev = total;
                total += read;
                var from = Math.Max(0, prev - 3);
                for (var i = from; i + 3 < total; i++)
                {
                    if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                    {
                        found = i;
                        break;
                    }
                }
                if (found >= 0)
                    break;
            }
            if (found < 0)
            {
                // v3.6.18: incomplete HTTP headers (no terminator within 5 s / 8 KB) are rejected
                // instead of being parsed as a request line.
                ModLog.Warn($"SongProbe: incomplete request headers ({total} bytes, no terminator) - rejected");
                return null;
            }
            var text = Encoding.ASCII.GetString(buf, 0, found);
            var idx = text.IndexOf('\n');
            return idx < 0 ? text : text.Substring(0, idx).TrimEnd('\r');
        }

        /// <summary>v3.6.18: genuinely compressed formats — stored as-is in the zip (PCM .wav is NOT compressed).</summary>
        private static bool IsAlreadyCompressed(string fileName)
        {
            var ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext))
                return false;
            return ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".egg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
        }

        private static void HandleSongRequest(TcpClient client, string remote, string hash)
        {
            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            {
                SendSimpleResponse(client, "400 Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("bad hash"));
                return;
            }
            // v2.4.0: SendTimeout for zip transfer (30 s per write)
            client.SendTimeout = 30000;

            // v3.6.18: queue for a free download slot instead of an instant 503 (lobbies of
            // 4+ players: the 3rd guest used to get 503 within 1.5 s and go to BeatSaver).
            // Waits up to 60 s (the client retries 503 within the same window).
            var slotWait = Stopwatch.StartNew();
            if (!_downloadSlots.Wait(DownloadQueueTimeoutMs))
            {
                ModLog.Warn($"SongZip: hash={hash} rejected: all {MaxConcurrentDownloads} download slots busy > {DownloadQueueTimeoutMs} ms -> 503");
                SendSimpleResponse(client, "503 Service Unavailable", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("too many downloads"));
                return;
            }
            Interlocked.Increment(ref _activeDownloads);
            var queuedMs = slotWait.ElapsedMilliseconds;
            if (queuedMs > 1000)
                ModLog.Info($"SongZip: hash={hash} got a download slot after waiting {queuedMs} ms");

            try
            {
                var normalized = hash.ToUpperInvariant();

                // v2.2.3: linger on close as an extra guard against RST (best effort).
                try { client.Client.LingerState = new LingerOption(true, 5); }
                catch (Exception e) { ModLog.Warn($"SongZip: failed to set LingerState: {e.Message}"); }

                var folder = ResolveSongFolder(normalized, out string error);
                if (folder == null)
                {
                    ModLog.Info($"SongZip: hash={normalized} from {remote}: folder not found ({error}) -> 404");
                    SendSimpleResponse(client, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("song not found"));
                    return;
                }
                ModLog.Info($"SongZip: hash={normalized} from {remote}: folder={folder}");

                var pkgStart = DateTime.Now;
                using (var ms = new MemoryStream())
                {
                    var tooLarge = false;
                    using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                    {
                        // v2.3.0: top-level files only (decision 4, 11a §Q5) —
                        // the client-side ZipExtractor does not extract nested paths.
                        foreach (var file in Directory.EnumerateFiles(folder, "*"))
                        {
                            // v3.6.2: abort early instead of building an oversized archive in memory.
                            if (ms.Length > MaxZipBytes)
                            {
                                tooLarge = true;
                                break;
                            }
                            var entryName = MakeRelativePath(folder, file);
                            // v3.6.18: media files are already compressed — storing them (NoCompression)
                            // is much faster and avoids pointless CPU/LOH work on both sides.
                            var level = IsAlreadyCompressed(entryName) ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
                            zip.CreateEntryFromFile(file, entryName, level);
                        }
                    }

                    var pkgMs = (long)(DateTime.Now - pkgStart).TotalMilliseconds;
                    var sizeLong = ms.Length;
                    if (tooLarge || sizeLong > MaxZipBytes)
                    {
                        ModLog.Warn($"SongZip: hash={normalized} zip={sizeLong}B > limit {MaxZipBytes}B -> 413");
                        SendSimpleResponse(client, "413 Request Entity Too Large", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("zip too large"));
                        return;
                    }
                    var length = (int)sizeLong;
                    var buffer = ms.GetBuffer();

                    // v2.2.3: self-check — the archive must open as a valid zip before sending.
                    try
                    {
                        using (var check = new ZipArchive(new MemoryStream(buffer, 0, length, writable: false), ZipArchiveMode.Read))
                        {
                            var names = new List<string>();
                            foreach (var en in check.Entries)
                            {
                                if (names.Count < 5) names.Add(en.FullName);
                            }
                            ModLog.Info($"SongZip: hash={normalized} zip check OK: files={check.Entries.Count} first5=[{string.Join(", ", names)}]");
                        }
                    }
                    catch (Exception e)
                    {
                        ModLog.Error($"SongZip: hash={normalized} zip self-check FAILED: {e} -> 500");
                        SendSimpleResponse(client, "500 Internal Server Error", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("corrupt zip"));
                        return;
                    }

                    var header = "HTTP/1.1 200 OK\r\n" +
                                 "Content-Type: application/zip\r\n" +
                                 $"Content-Length: {length}\r\n" +
                                 "Connection: close\r\n\r\n";
                    var sendStart = DateTime.Now;
                    var stream = client.GetStream();
                    stream.Write(Encoding.ASCII.GetBytes(header), 0, header.Length);
                    var written = 0;
                    try
                    {
                        while (written < length)
                        {
                            var chunk = Math.Min(65536, length - written);
                            stream.Write(buffer, written, chunk);
                            written += chunk;
                        }
                    }
                    catch (Exception e)
                    {
                        ModLog.Warn($"SongZip: hash={normalized} send aborted at {written}/{length}: {e.Message}");
                        return; // client is disposed by HandleRequest's using
                    }
                    var sendMs = (long)(DateTime.Now - sendStart).TotalMilliseconds;
                    var kbPerSec = sendMs > 0 ? length / 1024.0 / (sendMs / 1000.0) : 0;

                    // v2.2.3: graceful close — FIN (Shutdown Send), then drain incoming bytes
                    // so no unread data remains in the socket buffer (RST on close otherwise).
                    var drainStart = DateTime.Now;
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch { /* best effort */ }
                    try
                    {
                        client.ReceiveTimeout = 3000;
                        var dbuf = new byte[4096];
                        while (stream.Read(dbuf, 0, dbuf.Length) > 0) { /* drain */ }
                    }
                    catch (Exception e)
                    {
                        // Timeout (3 s) or socket already closed — normal at end of drain.
                        ModLog.Info($"SongProbe: drain ended: {e.Message}");
                    }
                    var drainMs = (long)(DateTime.Now - drainStart).TotalMilliseconds;
                    ModLog.Info($"SongZip: hash={normalized} zip={length}B pkg={pkgMs}ms sent={sendMs}ms avg={kbPerSec:F1}KB/s written={written} contentLength={length} drain={drainMs}ms from {remote}");
                    if (written != length)
                    {
                        ModLog.Warn($"SongZip: hash={normalized} MISMATCH written={written} contentLength={length}");
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeDownloads);
                try { _downloadSlots.Release(); } catch { /* best effort */ }
            }
        }

        // v2.4.1 (Step 15a): delegate JSON building to SongInfoBuilder (extracted static class).
        // v2.4.0: handle GET /song/<40hex>/info — returns BeatSaver API JSON format
        private static void HandleInfoRequest(TcpClient client, string remote, string hash)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var normalized = hash.ToUpperInvariant();

                // Find folder
                var folder = ResolveSongFolder(normalized, out string error);
                if (folder == null)
                {
                    ModLog.Info($"SongInfo: hash={normalized} from {remote}: not found ({error}) -> 404");
                    SendSimpleResponse(client, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("song not found"));
                    return;
                }
                ModLog.Info($"SongInfo: hash={normalized} from {remote}: folder={folder}");

                // Delegate to SongInfoBuilder (reads Info.dat, builds JSON)
                string json;
                try
                {
                    json = SongInfoBuilder.Build(folder, hash, _hostIp);
                }
                catch (Exception e)
                {
                    ModLog.Error($"SongInfo: hash={normalized} build failed: {e}");
                    SendSimpleResponse(client, "500 Internal Error", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("internal error"));
                    return;
                }

                var body = Encoding.UTF8.GetBytes(json);
                var responseHeader = $"HTTP/1.1 200 OK\r\n" +
                                     "Content-Type: application/json; charset=utf-8\r\n" +
                                     $"Content-Length: {body.Length}\r\n" +
                                     "Connection: close\r\n\r\n";

                client.SendTimeout = 5000;
                var stream = client.GetStream();
                stream.Write(Encoding.ASCII.GetBytes(responseHeader), 0, responseHeader.Length);
                stream.Write(body, 0, body.Length);

                var elapsed = sw.ElapsedMilliseconds;
                ModLog.Info($"SongInfo: hash={normalized} from {remote}: 200 OK json={body.Length}B time={elapsed}ms");
            }
            catch (Exception e)
            {
                ModLog.Error($"SongInfo: hash={hash} from {remote}: error {e.Message}");
                try
                {
                    var errBody = Encoding.UTF8.GetBytes("{\"error\":\"internal error\"}");
                    var errHeader = "HTTP/1.1 500 Internal Server Error\r\n" +
                                   "Content-Type: text/plain; charset=utf-8\r\n" +
                                   $"Content-Length: {errBody.Length}\r\n" +
                                   "Connection: close\r\n\r\n";
                    client.SendTimeout = 5000;
                    var stream = client.GetStream();
                    stream.Write(Encoding.ASCII.GetBytes(errHeader), 0, errHeader.Length);
                    stream.Write(errBody, 0, errBody.Length);
                }
                catch { /* best effort */ }
                finally
                {
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                }
                return;
            }
            finally
            {
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
            }
        }

        // v3.4.2: serve the map's cover image (coverURL in our BeatSaver-compatible /info JSON)
        private static void HandleCoverRequest(TcpClient client, string remote, string hash)
        {
            try
            {
                var normalized = hash.ToUpperInvariant();
                var folder = ResolveSongFolder(normalized, out string error);
                if (folder == null)
                {
                    SendSimpleResponse(client, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("song not found"));
                    return;
                }

                byte[] bytes = null;
                var contentType = "image/png";

                // cover file name from Info.dat (_coverImageFilename / coverImageFilename)
                try
                {
                    var infoFile = Directory.EnumerateFiles(folder, "info.dat", SearchOption.TopDirectoryOnly)
                        .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "info.dat", StringComparison.OrdinalIgnoreCase));
                    if (infoFile != null)
                    {
                        var root = JObject.Parse(File.ReadAllText(infoFile));
                        var name = (string)root["_coverImageFilename"] ?? (string)root["coverImageFilename"];
                        if (!string.IsNullOrEmpty(name))
                        {
                            // v3.6.2: only a plain file name inside the song folder is allowed
                            // (a malicious Info.dat with ..\..\ or an absolute path must not leak files).
                            var safeName = Path.GetFileName(name);
                            var folderFull = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            var candidate = string.IsNullOrEmpty(safeName)
                                ? null
                                : Path.GetFullPath(Path.Combine(folderFull, safeName));
                            var cmp = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)
                                ? StringComparison.OrdinalIgnoreCase
                                : StringComparison.Ordinal;
                            if (candidate != null &&
                                candidate.StartsWith(folderFull + Path.DirectorySeparatorChar, cmp) &&
                                File.Exists(candidate))
                            {
                                bytes = File.ReadAllBytes(candidate);
                            }
                            else
                            {
                                ModLog.Warn($"SongCover: hash={normalized} rejected unsafe/missing cover path \"{name}\"");
                            }
                        }
                    }
                }
                catch { /* fall back to folder scan */ }

                if (bytes == null)
                {
                    foreach (var ext in new[] { "cover.png", "cover.jpg", "cover.jpeg" })
                    {
                        var candidate = Path.Combine(folder, ext);
                        if (File.Exists(candidate))
                        {
                            bytes = File.ReadAllBytes(candidate);
                            break;
                        }
                    }
                }

                if (bytes == null)
                {
                    SendSimpleResponse(client, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("cover not found"));
                    return;
                }

                if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8)
                    contentType = "image/jpeg";

                var header = $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                client.SendTimeout = 5000;
                var stream = client.GetStream();
                stream.Write(Encoding.ASCII.GetBytes(header), 0, header.Length);
                stream.Write(bytes, 0, bytes.Length);
                ModLog.Info($"SongCover: hash={normalized} from {remote}: 200 OK {bytes.Length}B ({contentType})");
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
            }
            catch (Exception e)
            {
                ModLog.Warn($"SongCover: hash={hash} from {remote}: error {e.Message}");
            }
        }

        private static string ResolveSongFolder(string hashUpper, out string error)
        {
            error = null;
            var installPath = GetInstallPath();
            if (installPath == null)
            {
                error = "install path unknown";
                return null;
            }

            var hashFile = Path.Combine(installPath, "UserData", "SongCore", "SongHashData.dat");
            var map = LoadHashMap(hashFile, out string loadError);
            if (map == null)
            {
                error = loadError;
                return null;
            }

            string relPath;
            if (!map.TryGetValue(hashUpper, out relPath))
            {
                error = "hash not in SongHashData.dat";
                return null;
            }

            // Same logic as SongCore Hashing.GetAbsolutePath: ".<sep>..." is relative to InstallPath.
            var normalizedSep = relPath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            string abs;
            if (normalizedSep.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                abs = Path.Combine(installPath, normalizedSep.Substring(2));
            }
            else
            {
                abs = normalizedSep;
            }
            abs = Path.GetFullPath(abs);

            // v3 stage 6: case-insensitive on Windows (and under Wine/Proton, which uses
            // the Windows APIs), exact-case on native Linux file systems.
            var pathComparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            // v3.4.1: MultiplayerCore installs downloaded maps into CustomMultiplayerLevels;
            // they must be servable to other peers as well.
            var allowedRoots = new[]
            {
                Path.GetFullPath(Path.Combine(installPath, "Beat Saber_Data", "CustomLevels")),
                Path.GetFullPath(Path.Combine(installPath, "Beat Saber_Data", "CustomMultiplayerLevels")),
            };
            var inside = false;
            foreach (var rootDir in allowedRoots)
            {
                if (abs.StartsWith(rootDir + Path.DirectorySeparatorChar, pathComparison))
                {
                    inside = true;
                    break;
                }
            }
            if (!inside)
            {
                error = $"path outside CustomLevels: {abs}";
                return null;
            }

            if (!Directory.Exists(abs))
            {
                error = $"folder missing: {abs}";
                return null;
            }
            return abs;
        }

        private static Dictionary<string, string> LoadHashMap(string hashFile, out string error)
        {
            error = null;
            lock (_hashCacheLock)
            {
                if (_hashToPath != null && _hashCacheFile == hashFile)
                {
                    DateTime writeTime;
                    try
                    {
                        writeTime = File.GetLastWriteTime(hashFile);
                    }
                    catch
                    {
                        writeTime = _hashCacheWriteTime; // keep cache if stat fails
                    }
                    if (writeTime == _hashCacheWriteTime)
                    {
                        return _hashToPath;
                    }
                }

                try
                {
                    var root = JObject.Parse(File.ReadAllText(hashFile));
                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in root.Properties())
                    {
                        var songHash = (string)prop.Value["songHash"];
                        if (!string.IsNullOrEmpty(songHash))
                        {
                            map[songHash.ToUpperInvariant()] = prop.Name;
                        }
                    }
                    _hashToPath = map;
                    _hashCacheFile = hashFile;
                    _hashCacheWriteTime = File.GetLastWriteTime(hashFile);
                    ModLog.Info($"SongZip: loaded SongHashData.dat ({map.Count} entries) from {hashFile}");
                    return map;
                }
                catch (Exception e)
                {
                    error = $"failed to read {hashFile}: {e.Message}";
                    ModLog.Error($"SongZip: {error}");
                    return null;
                }
            }
        }

        private static string GetInstallPath()
        {
            try
            {
                var p = UnityGame.InstallPath;
                return string.IsNullOrEmpty(p) ? null : p;
            }
            catch (Exception e)
            {
                ModLog.Warn($"SongZip: failed to get install path: {e.Message}");
                return null;
            }
        }

        // Path.GetRelativePath is not available in the game's Mono mscorlib — manual equivalent.
        private static string MakeRelativePath(string folder, string file)
        {
            var f = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var p = Path.GetFullPath(file);
            if (!p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFileName(p); // should not happen (files enumerated under folder)
            }
            return p.Substring(f.Length + 1).Replace('\\', '/');
        }

        private static string SanitizeLogText(string? text, int maxLen)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            var sb = new StringBuilder(Math.Min(text.Length, maxLen));
            foreach (var ch in text)
            {
                if (sb.Length >= maxLen)
                    break;
                sb.Append(char.IsControl(ch) ? ' ' : ch);
            }
            return sb.ToString();
        }

        private static void SendSimpleResponse(TcpClient client, string status, string contentType, byte[] body)
        {
            var response =
                $"HTTP/1.1 {status}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Connection: close\r\n\r\n";
            var bytes = new byte[Encoding.UTF8.GetByteCount(response) + body.Length];
            Encoding.UTF8.GetBytes(response, 0, response.Length, bytes, 0);
            Buffer.BlockCopy(body, 0, bytes, response.Length, body.Length);
            client.SendTimeout = 3000;
            client.Client.Send(bytes);
        }
    }
}
