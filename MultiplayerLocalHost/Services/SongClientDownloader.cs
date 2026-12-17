using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BeatSaverSharp.Models;
using HarmonyLib;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.3.0 — client-side song download from the host.
    ///
    /// Intercepts BeatmapVersion.DownloadZIP (the lowest point where the zip
    /// bytes arrive, docs/SONG_CLIENT_PLAN.md §Б). When our local server is
    /// selected and this machine is NOT the host, the zip is fetched from
    /// http://&lt;host IP&gt;:8991/song/&lt;hash&gt; instead of BeatSaver. On any
    /// failure (incl. 404) the original BeatSaver download runs, so behavior
    /// degrades to vanilla.
    ///
    /// No-recursion mechanism: [ThreadStatic] _bypass (11a §Б, option 2).
    /// The original is invoked synchronously on the thread where _bypass is
    /// true, so the re-entered prefix sees the flag and lets it through.
    /// </summary>
    // v2.3.0: no [HarmonyPatch] attribute — the patch is registered explicitly
    // in Plugin.ApplySongDownloadPatch (try/catch, so a missing BeatSaverSharp
    // cannot break PatchAll for the other patches).
    static class SongClientDownloader
    {
        private const int SongPort = 8991;
        private const long MaxZipBytes = 300L * 1024 * 1024;
        // v3.6.7: zip from a peer is untrusted input — validate structure/limits before handing it to SongCore/MultiplayerCore.
        private const int MaxZipEntries = 64;
        private const long MaxUncompressedFileBytes = 200L * 1024 * 1024;
        private const long MaxUncompressedTotalBytes = 400L * 1024 * 1024;
        private static readonly HashSet<string> AllowedZipExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".dat", ".json", ".ogg", ".egg", ".wav", ".png", ".jpg", ".jpeg", ".txt",
        };
        // v3 stage 5: 2 attempts from EACH owner (host, then every peer with the map).
        private const int AttemptsPerSource = 2;
        private const int RetryPauseMs = 1500;
        // v3.1.2: was 120 s — large songs over a slow Radmin link need much more time
        // (the game-side 20 s GetMultiplayerGameState timeout is extended separately by
        // MultiplayerGameStateTimeoutPatch).
        private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(1800);

        [ThreadStatic] private static bool _bypass;

        /// <summary>
        /// Decision 3: our route only when our server is selected, this machine
        /// is NOT the host, and the host IP is known. Returns true = skip.
        /// </summary>
        private static bool SkipHostRoute(out string reason)
        {
            // v3 stage 5 (P2P): the route is active for the host too — the song may be
            // served by any lobby member who has it.
            if (!SongSourceResolver.IsLocalRouteActive())
            {
                reason = "не наш сервер";
                return true;
            }
            if (SongSourceResolver.GetCandidateIps().Count == 0)
            {
                reason = "нет источников";
                return true;
            }
            reason = null;
            return false;
        }

        static bool Prefix(BeatmapVersion __instance, CancellationToken token,
            IProgress<double> progress, ref Task<byte[]?> __result)
        {
            if (_bypass)
                return true; // re-entry: we are calling the original ourselves
            try
            {
                if (SkipHostRoute(out var reason))
                {
                    ModLog.Info($"MLH song download: skipped reason={reason}");
                    return true;
                }
                var hash = __instance.Hash;
                if (string.IsNullOrEmpty(hash))
                    return true; // cannot target /song/ — original

                // v2.3.1 (step 14b, REVIEW §з): validate the hash on the CLIENT before
                // it is placed in the URL. The host only accepts exactly 40 hex; a
                // malformed hash would just 400, so log a precise reason and use the
                // original BeatSaver download instead.
                if (!IsValidHash(hash))
                {
                    ModLog.Info($"MLH song download: fallback hash={hash} reason=invalid client hash (len={hash.Length}, want 40 hex)");
                    return true;
                }

                // v2.3.1 (step 14b, CRASH_ANALYSIS §6): remember the Unity main-thread
                // SynchronizationContext HERE, before any await. All progress Reports
                // are marshalled back through it so they run on the main thread, like
                // the original BeatSaverSharp does.
                // v2.3.2 (step 14d, REVIEW §г): if no context, skip our route entirely
                // and let the original BeatSaverSharp download proceed.
                var syncCtx = SynchronizationContext.Current;
                if (syncCtx == null)
                {
                    ModLog.Info("MLH song download: skipped reason=no-ctx");
                    return true;
                }
                var sources = SongSourceResolver.GetCandidateIps();
                __result = DownloadFromSourcesAsync(__instance, hash, sources, token, progress, syncCtx);
                return false;
            }
            catch (Exception e)
            {
                ModLog.Info($"MLH song download: fallback hash={__instance.Hash} reason=prefix:{e.Message}");
                return true; // any error in the prefix itself — vanilla behavior
            }
        }

        /// <summary>
        /// v2.3.1 (step 14b, REVIEW §з): exactly 40 hex characters — the only form
        /// the host /song/ route accepts.
        /// </summary>
        private static bool IsValidHash(string hash)
        {
            if (hash.Length != 40)
                return false;
            foreach (var c in hash)
            {
                var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok)
                    return false;
            }
            return true;
        }

        private static async Task<byte[]?> DownloadFromSourcesAsync(BeatmapVersion instance,
            string hash, List<string> sources, CancellationToken token, IProgress<double> progress,
            SynchronizationContext? syncCtx)
        {
            var sw = Stopwatch.StartNew();
            ModLog.Info($"MLH song download: start hash={hash} sources=[{string.Join(", ", sources)}]");
            // v2.3.1 (step 14b, diagnostics): what context did the prefix capture,
            // and on which thread does the download itself run?
            var ctxType = syncCtx == null ? "null" : syncCtx.GetType().FullName;
            ModLog.Info($"MLH song download: ctx={ctxType} thread={Environment.CurrentManagedThreadId}");

            // v2.3.1 (step 14b, CRASH_ANALYSIS §6): progress ONLY via the Unity main
            // thread. Every Report goes through the captured SynchronizationContext;
            // if there is none, progress is skipped entirely (never from a pool thread).
            var gate = new MainThreadProgress(syncCtx, progress);
            try
            {
                var lastReason = "no sources";
                foreach (var source in sources)
                {
                    if (token.IsCancellationRequested)
                    {
                        ModLog.Info($"MLH song download: cancelled hash={hash} reason=cancelled by game");
                        return await Task.FromCanceled<byte[]?>(token);
                    }

                    var (bytes, failReason) = await TryDownloadAsync(hash, source, token, gate);
                    if (bytes != null)
                    {
                        var ms = sw.ElapsedMilliseconds;
                        var kbs = ms > 0 ? (bytes.Length / 1024.0) / (ms / 1000.0) : 0;
                        // The final Report(1.0) was ENQUEUED via syncCtx.Post inside
                        // TryDownloadAsync right before these bytes were returned, so it
                        // reaches the main-thread queue before the game processes the result.
                        ModLog.Info($"MLH song download: ok hash={hash} from={source} bytes={bytes.Length} ms={ms} avg={kbs:0}KB/s progress=100%");
                        return bytes;
                    }
                    lastReason = failReason ?? "unknown";
                    ModLog.Info($"MLH song download: source {source} failed hash={hash} reason={lastReason}");
                }

                // v2.3.2 (step 14d, REVIEW §е): return cancelled task so MPC
                // (MpEntitlementChecker / MpLevelLoader) sees OCE and handles it gracefully.
                if (token.IsCancellationRequested)
                {
                    ModLog.Info($"MLH song download: cancelled hash={hash} reason={lastReason}");
                    return await Task.FromCanceled<byte[]?>(token);
                }
                ModLog.Info($"MLH song download: fallback hash={hash} reason=all sources failed ({sources.Count}): {lastReason}");
                // v2.3.2 (step 14d, REVIEW §д): run on main thread (no ConfigureAwait(false))
                // so the original BeatSaverSharp progress reports from the main thread too.
                return await CallOriginalAsync(instance, token, progress).ConfigureAwait(true);
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested)
                {
                    ModLog.Info($"MLH song download: cancelled hash={hash} reason={e.GetType().Name}:{e.Message}");
                    // v2.3.2 (step 14d, REVIEW §е): return cancelled task
                    return await Task.FromCanceled<byte[]?>(token);
                }
                ModLog.Info($"MLH song download: fallback hash={hash} reason={e.GetType().Name}:{e.Message}");
                // v2.3.2 (step 14d, REVIEW §д): run on main thread
                return await CallOriginalAsync(instance, token, progress).ConfigureAwait(true);
            }
        }

        /// <summary>
        /// v2.3.1 (step 14b, CRASH_ANALYSIS §6): IProgress wrapper that marshals
        /// every Report to the Unity main thread through the SynchronizationContext
        /// captured in Prefix — the same thread the original BeatSaverSharp reports
        /// from. If the prefix captured no context (null), progress is skipped
        /// entirely. Every Report is swallowed: progress must never crash the game.
        /// </summary>
        private sealed class MainThreadProgress : IProgress<double>
        {
            private readonly SynchronizationContext? _ctx;
            private readonly IProgress<double>? _inner;
            private int _firstReported;

            public MainThreadProgress(SynchronizationContext? ctx, IProgress<double>? inner)
            {
                _ctx = ctx;
                _inner = inner;
            }

            public void Report(double value)
            {
                try
                {
                    if (_ctx == null || _inner == null)
                        return; // no main-thread context — skip progress (14b)
                    var ctx = _ctx;
                    var inner = _inner;
                    if (Interlocked.Exchange(ref _firstReported, 1) == 0)
                    {
                        // one-time diagnostic (14b): which thread ACTUALLY runs the report
                        ctx.Post(_ =>
                        {
                            try { ModLog.Info($"MLH song download: progress thread={Environment.CurrentManagedThreadId}"); }
                            catch { /* logging must never crash */ }
                        }, null);
                    }
                    ctx.Post(_ =>
                    {
                        try { inner.Report(value); }
                        catch (Exception e)
                        {
                            try { ModLog.Warn($"MLH song download: progress report failed: {e.Message}"); }
                            catch { /* swallowed */ }
                        }
                    }, null);
                }
                catch (Exception e)
                {
                    try { ModLog.Warn($"MLH song download: progress marshal failed: {e.Message}"); }
                    catch { /* swallowed */ }
                }
            }
        }

        /// <summary>
        /// Calls the original DownloadZIP with _bypass set on THIS thread, so the
        /// re-entered prefix lets it through (11a §Б option 2). The call is
        /// synchronous at the call site; the returned Task continues the original
        /// BeatSaver download.
        /// </summary>
        private static Task<byte[]?> CallOriginalAsync(BeatmapVersion instance,
            CancellationToken token, IProgress<double> progress)
        {
            _bypass = true;
            try
            {
                return instance.DownloadZIP(token, progress);
            }
            finally
            {
                _bypass = false;
            }
        }

        /// <summary>
        /// Decision 2: retries ONLY on 503 and connection errors (max 3 attempts,
        /// 1.5 s pause, within the overall 1800 s). 404 (host has no song) — no
        /// retries. Returns null + reason on any failure; the caller falls back
        /// to the original BeatSaver download.
        /// </summary>
        private static async Task<(byte[]? Bytes, string? Reason)> TryDownloadAsync(
            string hash, string host, CancellationToken token, IProgress<double> progress)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(OverallTimeout);
            using var handler = new HttpClientHandler
            {
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            using var client = new HttpClient(handler)
            {
                // Game Mono HttpClient (System.Net.Http.dll set_Timeout IL):
                // throws ArgumentOutOfRangeException unless value ==
                // Timeout.InfiniteTimeSpan (-1 ms) or 0 < ms <= int.MaxValue.
                // TimeSpan.Zero is REJECTED — use -1 ms (infinite) explicitly.
                Timeout = new TimeSpan(0, 0, 0, 0, -1),
            };
            var url = $"http://{host}:{SongPort}/song/{hash}";
                        for (var attempt = 1; attempt <= AttemptsPerSource; attempt++)
            {
                if (cts.IsCancellationRequested)
                {
                    return (null, token.IsCancellationRequested ? "cancelled by game" : "timeout 1800s");
                }
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    using var resp = await client.SendAsync(req,
                        HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                    if (resp.StatusCode == HttpStatusCode.NotFound)
                    {
                        return (null, "404 host has no song"); // no retries on 404
                    }
                    if (!resp.IsSuccessStatusCode)
                    {
                        if (resp.StatusCode == (HttpStatusCode)503 && attempt < AttemptsPerSource)
                        {
                            await Task.Delay(RetryPauseMs, cts.Token).ConfigureAwait(false);
                            continue;
                        }
                        return (null, $"http {(int)resp.StatusCode}");
                    }
                    var contentLength = resp.Content.Headers.ContentLength;
                    if (contentLength.HasValue && contentLength.Value > MaxZipBytes)
                    {
                        return (null, $"too large {contentLength.Value} bytes");
                    }
                    var buffer = new byte[65536];
                    using var ms = new MemoryStream();
                    long total = 0;
                    var lastReport = -1.0;
                    using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        int read;
                        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false)) > 0)
                        {
                            ms.Write(buffer, 0, read);
                            total += read;
                            if (total > MaxZipBytes)
                            {
                                return (null, $"too large >{MaxZipBytes} bytes");
                            }
                            if (contentLength.HasValue && contentLength.Value > 0)
                            {
                                var p = (double)total / contentLength.Value;
                                if (p > lastReport) // monotonic 0..1
                                {
                                    lastReport = p;
                                    progress?.Report(p);
                                }
                            }
                        }
                    }
                    if (contentLength.HasValue && total != contentLength.Value)
                    {
                        return (null, $"truncated {total}/{contentLength.Value}");
                    }
                    var bytes = ms.ToArray();
                    var zipError = VerifyZip(bytes);
                    if (zipError != null)
                    {
                        return (null, zipError);
                    }
                    progress?.Report(1.0); // required so _isDownloading resets
                    return (bytes, null);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return (null, token.IsCancellationRequested ? "cancelled by game" : "timeout 1800s");
                }
                catch (HttpRequestException e)
                {
                    // connection error — retryable
                    if (attempt < AttemptsPerSource)
                    {
                        await Task.Delay(RetryPauseMs, cts.Token).ConfigureAwait(false);
                        continue;
                    }
                    return (null, $"conn:{e.Message}");
                }
                catch (Exception e)
                {
                    return (null, $"{e.GetType().Name}:{e.Message}"); // unexpected — do not retry
                }
            }
            return (null, "failed");
        }

        /// <summary>
        /// Self-check: the archive must open (same check the host does before
        /// sending). Returns null on success, an error description otherwise.
        /// </summary>
        private static string? VerifyZip(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
                if (zip.Entries.Count == 0)
                    return "empty zip";
                if (zip.Entries.Count > MaxZipEntries)
                    return $"too many zip entries ({zip.Entries.Count} > {MaxZipEntries})";

                long total = 0;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var buffer = new byte[81920];
                foreach (var entry in zip.Entries)
                {
                    var name = entry.Name;
                    if (string.IsNullOrEmpty(name))
                        return "zip contains a directory entry";
                    if (!string.Equals(entry.FullName, name, StringComparison.Ordinal))
                        return $"zip entry has a path: {SafeName(entry.FullName)}";
                    if (name.Contains("..") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        return $"zip entry has invalid name: {SafeName(name)}";
                    var ext = Path.GetExtension(name);
                    if (string.IsNullOrEmpty(ext) || !AllowedZipExtensions.Contains(ext))
                        return $"zip entry has disallowed extension: {SafeName(name)}";
                    if (!seen.Add(name))
                        return $"duplicate zip entry: {SafeName(name)}";
                    if (entry.Length > MaxUncompressedFileBytes)
                        return $"zip entry too large: {SafeName(name)} ({entry.Length} bytes)";

                    long entryTotal = 0;
                    using (var es = entry.Open())
                    {
                        int read;
                        while ((read = es.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            entryTotal += read;
                            total += read;
                            if (entryTotal > MaxUncompressedFileBytes)
                                return $"zip entry too large (uncompressed): {SafeName(name)}";
                            if (total > MaxUncompressedTotalBytes)
                                return $"zip total uncompressed too large (> {MaxUncompressedTotalBytes} bytes)";
                        }
                    }
                    if (entry.Length >= 0 && entryTotal != entry.Length)
                        return $"zip entry size mismatch: {SafeName(name)}";
                }
                return null;
            }
            catch (Exception e)
            {
                return $"bad zip: {e.GetType().Name}";
            }
        }

        private static string SafeName(string? s)
        {
            if (string.IsNullOrEmpty(s))
                return "<null>";
            var t = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            return t.Length > 64 ? t.Substring(0, 64) : t;
        }
    }
}
