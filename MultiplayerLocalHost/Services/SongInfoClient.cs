using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BeatSaverSharp.Models;
using HarmonyLib;
using Newtonsoft.Json;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.4.2 (Night Step 15b): client-side Harmony prefix for BeatSaver.BeatmapByHash.
    ///
    /// When our local server is selected and this machine is NOT the host, the prefix
    /// fetches map metadata from http://&lt;host IP&gt;:8991/song/&lt;hash&gt;/info and
    /// returns it as the Beatmap object. This allows MultiplayerCore to proceed with
    /// DownloadLevel even when BeatSaver API is unavailable (Stage 2).
    ///
    /// No-recursion mechanism: [ThreadStatic] _bypass — set BEFORE calling the original
    /// method synchronously; the re-entered prefix sees the flag and lets it through.
    /// Cleared immediately after the synchronous Invoke returns (not after await).
    ///
    /// Pattern: Prefix runs synchronously on the calling thread. Network is async.
    /// After await, ConfigureAwait(true) returns to the main thread for original call.
    /// SynchronizationContext captured in Prefix; if null, skip our route entirely.
    /// </summary>
    // v2.4.0: no [HarmonyPatch] attribute — registered explicitly in Plugin
    static class SongInfoClient
    {
        private const int SongPort = 8991;
        private const int InfoTimeoutMs = 5000; // v2.4.6: reduced from 15s
        private const int MaxInfoJsonBytes = 1024 * 1024; // v3.6.7: peer /info response size limit

        [ThreadStatic] private static bool _bypass;

        // v2.4.1: store original method info for synchronous call
        private static System.Reflection.MethodInfo _originalBeatmapByHash;

        /// <summary>
        /// Called from Plugin.cs to register the original method reference.
        /// </summary>
        internal static void SetOriginalMethod(System.Reflection.MethodInfo method)
        {
            _originalBeatmapByHash = method;
        }

        /// <summary>
        /// Our route only when our server is selected, this machine is NOT the host,
        /// and the host IP is known. Returns true = skip (use original).
        /// </summary>
        private static bool SkipHostRoute(out string reason)
        {
            if (!UI.UIConfig.UseHostBeatmapInfo)
            {
                reason = "UseHostBeatmapInfo=false";
                return true;
            }
            // v3 stage 5 (P2P): the route is active for the host too — any peer who has
            // the map can answer, not only the host.
            if (!SongSourceResolver.IsLocalRouteActive())
            {
                reason = "не наш сервер";
                return true;
            }
            // v3.6.18: the prefix patches BeatSaverSharp globally — intercept only while we are
            // in a lobby (otherwise other mods' BeatSaver calls would be routed to a dead peer).
            if (!SongSourceResolver.IsInLobby)
            {
                reason = "не в лобби";
                return true;
            }
            // v3.6.18: per-IP cooldown — skip only the sources currently marked down,
            // never block the other participants of the lobby.
            var candidates = SongSourceResolver.GetCandidateIps();
            var usable = 0;
            foreach (var c in candidates)
            {
                if (!HostRouteState.IsDown(c))
                    usable++;
            }
            if (usable == 0)
            {
                reason = candidates.Count == 0 ? "нет источников" : "нет доступных источников";
                return true;
            }
            reason = null;
            return false;
        }

        /// <summary>
        /// Harmony prefix for BeatSaver.BeatmapByHash.
        /// </summary>
        static bool Prefix(string hash, CancellationToken token,
            bool skipCacheCheck, object __instance, ref Task<Beatmap?> __result)
        {
            if (_bypass)
                return true; // re-entry: we are calling the original ourselves
            try
            {
                if (SkipHostRoute(out var reason))
                {
                    ModLog.Info($"MLH beatmap info: skipped reason={reason}");
                    return true;
                }

                // Validate hash: must be 40 hex chars
                if (string.IsNullOrEmpty(hash) || hash.Length != 40 || !hash.All(Uri.IsHexDigit))
                {
                    ModLog.Info($"MLH beatmap info: fallback hash={hash} reason=invalid hash");
                    return true;
                }

                // v3.4.4: NO SynchronizationContext is required for /info anymore.
                // MultiplayerCore calls BeatmapByHash from its UI coroutine chain (no Unity
                // sync context) — the old "no-ctx" skip sent those calls to real BeatSaver,
                // which has no custom maps -> lobby banner showed "!Not Defined!" instead of
                // the song name/cover until the map was downloaded locally.
                var syncCtx = SynchronizationContext.Current;

                // v3 stage 5: ordered P2P sources (host first, then peers with the same lobby code).
                var sources = SongSourceResolver.GetCandidateIps();
                if (sources.Count == 0)
                {
                    ModLog.Info($"MLH beatmap info: skipped reason=нет источников");
                    return true;
                }
                ModLog.Info($"MLH beatmap info: start hash={hash} sources=[{string.Join(", ", sources)}]");
                var ctxType = syncCtx?.GetType().FullName ?? "null";
                ModLog.Info($"MLH beatmap info: ctx={ctxType} thread={Environment.CurrentManagedThreadId}");

                // v2.4.3: try our sources first, fall back to original BeatSaver API
                __result = FetchBeatmapInfoAsync(hash, sources, token, skipCacheCheck, __instance);
                return false; // we provided the result (task)
            }
            catch (Exception e)
            {
                // v2.4.2: no _bypass here — only the async method sets it before original call
                ModLog.Info($"MLH beatmap info: fallback hash={hash} reason={e.Message}");
                return true;
            }
        }

        /// <summary>
        /// Tries to fetch beatmap info from host. Returns Beatmap on success, null on any failure.
        /// Does NOT call original — the caller handles fallback.
        /// </summary>
        private static async Task<Beatmap?> TryFetchFromHostAsync(
            string hash, string hostIp, CancellationToken token, bool skipCacheCheck, object __instance)
        {
            var sw = Stopwatch.StartNew();
            // v3.6.18: dispose the linked source (it used to leak on every /info request).
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(InfoTimeoutMs);
            var linkedToken = cts.Token;

            try
            {
                using var client = new HttpClient(new HttpClientHandler
                {
                    UseProxy = false
                })
                {
                    Timeout = TimeSpan.FromMilliseconds(InfoTimeoutMs)
                };

                var url = $"http://{hostIp}:{SongPort}/song/{hash}/info";
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linkedToken);

                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        ModLog.Info($"MLH beatmap info: fallback hash={hash} reason=404");
                    }
                    else
                    {
                        ModLog.Info($"MLH beatmap info: fallback hash={hash} reason={response.StatusCode}");
                    }
                    // 404 is normal (song not on host) — don't mark host down.
                    return null;
                }

                // v3.6.18: MarkUp(hostIp) happens only after the body parsed successfully
                // (a malformed/oversized response must not reset the source cooldown).
                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > MaxInfoJsonBytes)
                {
                    ModLog.Info($"MLH beatmap info: fallback hash={hash} reason=response too large ({contentLength.Value} bytes)");
                    return null;
                }
                string json;
                using (var ms = new MemoryStream())
                using (var bodyStream = await response.Content.ReadAsStreamAsync())
                {
                    var buffer = new byte[8192];
                    int read;
                    while ((read = await bodyStream.ReadAsync(buffer, 0, buffer.Length, linkedToken)) > 0)
                    {
                        if (ms.Length + read > MaxInfoJsonBytes)
                        {
                            ModLog.Info($"MLH beatmap info: fallback hash={hash} reason=response too large (actual > {MaxInfoJsonBytes})");
                            return null;
                        }
                        ms.Write(buffer, 0, read);
                    }
                    json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                }
                var beatmap = JsonConvert.DeserializeObject<Beatmap>(json);

                if (beatmap != null)
                {
                    // Set Client property via reflection (BeatSaverSharp caching)
                    SetBeatmapClient(beatmap, __instance);

                    // v3.6.18: this source answered — mark it reachable again (per IP).
                    HostRouteState.MarkUp(hostIp);

                    var ms = sw.ElapsedMilliseconds;
                    ModLog.Info($"MLH beatmap info: ok hash={hash} from={hostIp} ms={ms}");
                    return beatmap;
                }

                ModLog.Info($"MLH beatmap info: fallback hash={hash} reason=deserialize null");
                return null;
            }
            catch (OperationCanceledException)
            {
                if (token.IsCancellationRequested)
                    return null; // game cancelled the request — not the source's fault
                ModLog.Info($"MLH beatmap info: fallback hash={hash} reason=timeout from={hostIp}");
                HostRouteState.MarkDown(hostIp, TimeSpan.FromSeconds(30));
                return null;
            }
            catch (HttpRequestException e)
            {
                ModLog.Info($"MLH beatmap info: fallback hash={hash} reason={e.Message} from={hostIp}");
                HostRouteState.MarkDown(hostIp, TimeSpan.FromSeconds(30));
                return null;
            }
            catch (IOException e)
            {
                ModLog.Info($"MLH beatmap info: fallback hash={hash} reason={e.Message} from={hostIp}");
                HostRouteState.MarkDown(hostIp, TimeSpan.FromSeconds(30));
                return null;
            }
            catch (Exception e)
            {
                // malformed JSON / oversized response / anything else: do NOT mark the source down.
                ModLog.Info($"MLH beatmap info: fallback hash={hash} reason={e.Message} from={hostIp}");
                return null;
            }
        }

        /// <summary>
        /// Tries host fetch first, then falls back to original BeatSaver API call.
        /// The original call runs on the main thread (await without ConfigureAwait(false)).
        /// </summary>
        private static async Task<Beatmap?> FetchBeatmapInfoAsync(
            string hash, List<string> sources, CancellationToken token, bool skipCacheCheck, object __instance)
        {
            foreach (var sourceIp in sources)
            {
                if (token.IsCancellationRequested)
                    break;
                if (HostRouteState.IsDown(sourceIp))
                {
                    ModLog.Info($"MLH beatmap info: skipping source {sourceIp} (temporarily marked down)");
                    continue;
                }
                var beatmap = await TryFetchFromHostAsync(hash, sourceIp, token, skipCacheCheck, __instance);
                if (beatmap != null)
                    return beatmap;
            }

            if (token.IsCancellationRequested)
                return await Task.FromCanceled<Beatmap?>(token);

            // No source has the map — call original (BeatSaver)
            return await CallOriginalAsync(hash, token, skipCacheCheck, __instance);
        }

        /// <summary>
        /// Calls the original BeatmapByHash method synchronously (sets _bypass around it),
        /// then awaits the result. _bypass is cleared immediately after Invoke returns.
        /// Exceptions from the original propagate to the caller.
        /// </summary>
        private static async Task<Beatmap?> CallOriginalAsync(
            string hash, CancellationToken token, bool skipCacheCheck, object __instance)
        {
            if (_originalBeatmapByHash == null)
            {
                ModLog.Info("MLH beatmap info: original method not registered");
                return null;
            }

            _bypass = true;
            Task<Beatmap?> originalTask;
            try
            {
                originalTask = (Task<Beatmap?>)_originalBeatmapByHash.Invoke(
                    __instance, new object[] { hash, token, skipCacheCheck });
            }
            finally
            {
                _bypass = false;
            }
            return await originalTask;
        }

        /// <summary>
        /// Sets the internal Client field on a deserialized Beatmap via reflection.
        /// BeatSaverSharp.BeatSaverObject.PopulateWithClient(Beatmap) sets Client on
        /// the Beatmap and all its nested objects (Uploader, BeatmapCurator, Versions).
        /// </summary>
        private static void SetBeatmapClient(Beatmap beatmap, object __instance)
        {
            try
            {
                // v3.1.2: BeatSaver's PopulateWithClient(beatmap) throws when the deserialized
                // Beatmap has a null Uploader (NullReferenceException -> TargetInvocationException).
                // Set the private BeatSaverObject._client field directly on the beatmap and its
                // versions instead (this is what prevents BeatSaverClientNullException in
                // BeatmapVersion.DownloadCoverImage).
                var setBeatmap = ForceSetClient(beatmap, __instance);
                var versionCount = 0;
                if (beatmap.Versions != null)
                {
                    foreach (var v in beatmap.Versions)
                    {
                        if (ForceSetClient(v, __instance))
                            versionCount++;
                    }
                }
                ModLog.Info($"MLH beatmap info: client set={(setBeatmap ? "true" : "false")} versions={versionCount}");
            }
            catch (Exception e)
            {
                ModLog.Info($"MLH beatmap info: client set failed: {e.Message}");
            }
        }

        /// <summary>Walks the type chain to find BeatSaverObject._client and sets it.</summary>
        private static bool ForceSetClient(object? obj, object client)
        {
            if (obj == null)
                return false;
            var t = obj.GetType();
            while (t != null)
            {
                var f = t.GetField("_client", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                if (f != null)
                {
                    f.SetValue(obj, client);
                    return true;
                }
                t = t.BaseType;
            }
            return false;
        }
    }
}
