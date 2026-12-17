using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BeatSaverSharp.Models;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v3.4.5: BeatSaverSharp.DownloadCoverImage uses UnityWebRequest, which rejects
    /// plain http:// URLs ("Non-secure network connections disabled in Player Settings").
    /// Our /info JSON points coverURL to http://&lt;peer&gt;:8991/song/&lt;hash&gt;/cover, so the
    /// lobby banner cover (BeatSaverPreviewMediaData.GetCoverSpriteAsync -> DownloadCoverImage)
    /// threw InvalidOperationException and the banner did not update. Fetch our cover with
    /// HttpClient instead (it allows plain http over Radmin).
    /// </summary>
    internal static class SongCoverClient
    {
        /// <summary>v3.4.6: patch target BeatmapVersion.DownloadCoverImage(CancellationToken, IProgress&lt;double&gt;).</summary>
        internal static bool VersionPrefix(BeatmapVersion __instance, CancellationToken token,
            IProgress<double> progress, ref Task<byte[]?> __result)
            => Prefix(__instance, token, progress, ref __result);

        internal static bool Prefix(BeatmapVersion version, CancellationToken token,
            IProgress<double> progress, ref Task<byte[]?> __result)
        {
            try
            {
                var url = version?.CoverURL;
                if (string.IsNullOrEmpty(url))
                    return true;
                if (url.IndexOf(":8991/song/", StringComparison.OrdinalIgnoreCase) < 0)
                    return true; // not our local cover route — vanilla BeatSaver behaviour

                __result = DownloadAsync(url, token);
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static async Task<byte[]?> DownloadAsync(string url, CancellationToken token)
        {
            try
            {
                using var handler = new HttpClientHandler { UseProxy = false };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
                using var resp = await client.GetAsync(url, token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    ModLog.Warn($"MLH cover: {url} -> {(int)resp.StatusCode}");
                    return null;
                }
                var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                ModLog.Info($"MLH cover: {url} -> ok {bytes.Length}B");
                return bytes;
            }
            catch (Exception e)
            {
                ModLog.Warn($"MLH cover: {url} failed: {e.Message}");
                return null;
            }
        }
    }
}
