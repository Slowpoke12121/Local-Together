using System;
using System.IO;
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
                    return true; // no cover URL at all — vanilla behaviour
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    ModLog.Warn("MLH cover: rejected malformed cover URL");
                    return Reject(ref __result);
                }

                // Verified official BeatSaver / CDN covers stay on the vanilla downloader.
                if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    IsOfficialBeatSaverHost(uri.Host))
                    return true;

                // Everything else must be one of OUR validated local cover URLs; rejected URLs
                // must never fall through to the original downloader (SSRF).
                if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                    uri.Port != 8991 || !string.IsNullOrEmpty(uri.UserInfo) ||
                    !CoverPathRegex.IsMatch(uri.AbsolutePath))
                {
                    ModLog.Warn($"MLH cover: rejected untrusted cover URL (scheme={uri.Scheme}, host={SafeHost(uri.Host)})");
                    return Reject(ref __result);
                }

                var host = uri.Host;
                if (!System.Net.IPAddress.TryParse(host, out var addr) ||
                    addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    ModLog.Warn($"MLH cover: rejected non-IPv4 cover host {SafeHost(host)}");
                    return Reject(ref __result);
                }
                var addrBytes = addr.GetAddressBytes();
                if (System.Net.IPAddress.IsLoopback(addr) ||
                    addrBytes[0] == 0 || addrBytes[0] >= 224 || // 0.0.0.0, multicast, broadcast/reserved
                    (addrBytes[0] == 169 && addrBytes[1] == 254)) // APIPA
                {
                    ModLog.Warn($"MLH cover: rejected loopback/reserved cover host {SafeHost(host)}");
                    return Reject(ref __result);
                }

                var allowed = false;
                try
                {
                    if (SongSourceResolver.IsInLobby)
                    {
                        foreach (var ip in SongSourceResolver.GetCandidateIps())
                        {
                            if (string.Equals(ip, host, StringComparison.OrdinalIgnoreCase))
                            {
                                allowed = true;
                                break;
                            }
                        }
                        if (!allowed)
                        {
                            var own = RadminAdapter.GetRadminIp();
                            if (!string.IsNullOrEmpty(own) && string.Equals(own, host, StringComparison.OrdinalIgnoreCase))
                                allowed = true;
                        }
                    }
                }
                catch { allowed = false; }
                if (!allowed)
                {
                    ModLog.Warn($"MLH cover: rejected cover host not in current lobby sources ({SafeHost(host)})");
                    return Reject(ref __result);
                }

                // Rebuild the URL from the validated parts — never use the peer-provided string.
                var safeUrl = $"http://{addr}:8991{uri.AbsolutePath}";
                __result = DownloadAsync(safeUrl, token);
                return false;
            }
            catch
            {
                return Reject(ref __result);
            }
        }

        /// <summary>v3.6.18: untrusted URL -> safe failed result (never the original downloader).</summary>
        private static bool Reject(ref Task<byte[]?> __result)
        {
            __result = Task.FromResult<byte[]?>(null);
            return false;
        }

        private static bool IsOfficialBeatSaverHost(string host)
        {
            if (string.IsNullOrEmpty(host))
                return false;
            return string.Equals(host, "beatsaver.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".beatsaver.com", StringComparison.OrdinalIgnoreCase);
        }

        private static string SafeHost(string host)
        {
            if (string.IsNullOrEmpty(host))
                return "<empty>";
            var sb = new System.Text.StringBuilder();
            foreach (var ch in host)
            {
                if (sb.Length >= 48)
                    break;
                if (!char.IsControl(ch))
                    sb.Append(ch);
            }
            return sb.ToString();
        }

        private static readonly System.Text.RegularExpressions.Regex CoverPathRegex =
            new System.Text.RegularExpressions.Regex(@"^/song/[0-9a-fA-F]{40}/cover$",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        // v3.6.18: cover size cap, enforced while streaming (not after buffering everything).
        private const int MaxCoverBytes = 8 * 1024 * 1024;

        private static async Task<byte[]?> DownloadAsync(string url, CancellationToken token)
        {
            try
            {
                using var handler = new HttpClientHandler { UseProxy = false };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
                using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    ModLog.Warn($"MLH cover: {url} -> {(int)resp.StatusCode}");
                    return null;
                }
                var len = resp.Content.Headers.ContentLength;
                if (len.HasValue && len.Value > MaxCoverBytes)
                {
                    ModLog.Warn($"MLH cover: {url} rejected: response too large ({len.Value} bytes)");
                    return null;
                }
                using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var ms = new MemoryStream();
                var buf = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buf, 0, buf.Length, token).ConfigureAwait(false)) > 0)
                {
                    if (ms.Length + read > MaxCoverBytes)
                    {
                        ModLog.Warn($"MLH cover: {url} rejected: response exceeded {MaxCoverBytes} bytes");
                        return null;
                    }
                    ms.Write(buf, 0, read);
                }
                var bytes = ms.ToArray();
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
