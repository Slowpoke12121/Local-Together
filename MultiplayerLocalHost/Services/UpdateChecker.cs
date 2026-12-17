using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v3.6: checks GitHub releases for a newer version and stages the new DLL + manifest
    /// into BSIPA's IPA/Pending folder. BSIPA installs pending files on the next game launch.
    ///
    /// Works without auth for a public repository. For a private repository create
    /// UserData/MultiplayerLocalHost/update.json:
    ///   { "repo": "owner/name", "token": "github_pat_..." }
    /// </summary>
    public static class UpdateChecker
    {
        private const string DefaultRepo = "Slowpoke12121/MultiplayerLocalHost";

        private static bool _started;

        public static void Start()
        {
            if (_started)
                return;
            _started = true;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(10000).ConfigureAwait(false);
                    await CheckAndStageAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    ModLog.Warn($"Update: check failed: {e.Message}");
                }
            });
        }

        private static void LoadConfig(out string repo, out string? token)
        {
            repo = DefaultRepo;
            token = null;
            try
            {
                var path = Path.Combine(Environment.CurrentDirectory, "UserData", "MultiplayerLocalHost", "update.json");
                if (!File.Exists(path))
                    return;
                var json = JObject.Parse(File.ReadAllText(path));
                var r = (string?)json["repo"];
                if (!string.IsNullOrWhiteSpace(r))
                    repo = r!.Trim();
                var t = (string?)json["token"];
                if (!string.IsNullOrWhiteSpace(t))
                    token = t!.Trim();
            }
            catch (Exception e)
            {
                ModLog.Warn($"Update: config read failed: {e.Message}");
            }
        }

        private static async Task CheckAndStageAsync()
        {
            LoadConfig(out var repo, out var token);

            // v3.6.2: 25 s was too short for a ~39 MB zip on slow links; assets are verified by sha256 below.
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("MultiplayerLocalHost-updater");
                if (!string.IsNullOrEmpty(token))
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                var api = $"https://api.github.com/repos/{repo}/releases/latest";
                var resp = await http.GetAsync(api).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    ModLog.Info($"Update: {repo} latest release unavailable (HTTP {(int)resp.StatusCode}) - skipped");
                    return;
                }

                var json = JObject.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                var tag = ((string?)json["tag_name"] ?? string.Empty).Trim().TrimStart('v', 'V');
                if (!Version.TryParse(tag, out var latest))
                {
                    ModLog.Warn($"Update: bad tag_name \"{tag}\"");
                    return;
                }

                var currentText = Plugin.Version;
                if (!Version.TryParse(currentText, out var current))
                    current = new Version(0, 0);

                if (latest <= current)
                {
                    ModLog.Info($"Update: up to date (current={currentText}, latest={tag})");
                    return;
                }

                string? dllUrl = null, dllApiUrl = null;
                string? manifestUrl = null, manifestApiUrl = null;
                string? zipUrl = null, zipApiUrl = null, zipDigest = null;
                if (json["assets"] is JArray assets)
                {
                    foreach (var a in assets)
                    {
                        var name = ((string?)a["name"] ?? string.Empty).Trim();
                        var browser = (string?)a["browser_download_url"];
                        var apiUrl = (string?)a["url"];
                        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            zipUrl = browser;
                            zipApiUrl = apiUrl;
                            zipDigest = (string?)a["digest"];
                        }
                        else if (name.Equals("MultiplayerLocalHost.dll", StringComparison.OrdinalIgnoreCase))
                        {
                            dllUrl = browser;
                            dllApiUrl = apiUrl;
                        }
                        else if (name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                        {
                            manifestUrl = browser;
                            manifestApiUrl = apiUrl;
                        }
                    }
                }

                // v3.6.1: release ships a single plug-and-play zip (same layout as the friend zip:
                // MultiplayerLocalHost.dll + MultiplayerLocalHost/manifest.json at the archive root).
                if (!string.IsNullOrEmpty(zipUrl) || !string.IsNullOrEmpty(zipApiUrl))
                {
                    var useZipApi = !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(zipApiUrl);
                    var zipTarget = useZipApi ? zipApiUrl! : (zipUrl ?? zipApiUrl!);
                    var zipBytes = await DownloadAsync(http, zipTarget, useZipApi ? "application/octet-stream" : null).ConfigureAwait(false);
                    if (zipBytes == null)
                    {
                        ModLog.Warn($"Update: download of zip {tag} failed");
                        return;
                    }
                    // v3.6.2: verify the archive hash from the release metadata before staging it.
                    if (string.IsNullOrWhiteSpace(zipDigest))
                    {
                        ModLog.Warn($"Update: release {tag} zip has no digest (sha256) in metadata - update NOT staged");
                        return;
                    }
                    if (!VerifySha256(zipBytes, zipDigest!))
                    {
                        ModLog.Error($"Update: zip {tag} SHA256 verification FAILED - update NOT staged");
                        return;
                    }
                    ModLog.Info($"Update: zip {tag} sha256 verified ({zipBytes.Length} B)");
                    var pendingRoot = Path.Combine(Environment.CurrentDirectory, "IPA", "Pending");
                    var files = 0;
                    using (var ms = new MemoryStream(zipBytes))
                    using (var za = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read))
                    {
                        foreach (var e in za.Entries)
                        {
                            if (string.IsNullOrEmpty(e.Name))
                                continue; // directory entry
                            var rel = e.FullName.Replace('\\', '/').TrimStart('/');
                            if (rel.Contains(".."))
                                continue;
                            var destRel = rel.StartsWith("Plugins/", StringComparison.OrdinalIgnoreCase) ? rel : "Plugins/" + rel;
                            var destPath = Path.Combine(pendingRoot, destRel.Replace('/', Path.DirectorySeparatorChar));
                            var dir = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(dir))
                                Directory.CreateDirectory(dir);
                            if (File.Exists(destPath))
                                File.Delete(destPath);
                            using (var es = e.Open())
                            using (var fs = File.Create(destPath))
                            {
                                await es.CopyToAsync(fs).ConfigureAwait(false);
                            }
                            files++;
                        }
                    }
                    ModLog.Info($"Update: staged release zip {tag} ({files} files, {zipBytes.Length} B) -> IPA/Pending/Plugins");
                    ModLog.Info($"Update: version {tag} will be installed by BSIPA on next game launch");
                    return;
                }

                if (string.IsNullOrEmpty(dllUrl) && string.IsNullOrEmpty(dllApiUrl))
                {
                    ModLog.Warn($"Update: release {tag} has no zip or MultiplayerLocalHost.dll asset");
                    return;
                }

                var pendingPlugins = Path.Combine(Environment.CurrentDirectory, "IPA", "Pending", "Plugins");
                Directory.CreateDirectory(pendingPlugins);
                Directory.CreateDirectory(Path.Combine(pendingPlugins, "MultiplayerLocalHost"));

                // private repository: API asset URL + auth header; public: browser_download_url
                var useApi = !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(dllApiUrl);
                var dllTargetUrl = useApi ? dllApiUrl! : (dllUrl ?? dllApiUrl!);
                var dllBytes = await DownloadAsync(http, dllTargetUrl, useApi ? "application/octet-stream" : null).ConfigureAwait(false);
                if (dllBytes == null)
                {
                    ModLog.Warn($"Update: download of DLL {tag} failed");
                    return;
                }
                var dllPath = Path.Combine(pendingPlugins, "MultiplayerLocalHost.dll");
                if (File.Exists(dllPath))
                    File.Delete(dllPath);
                File.WriteAllBytes(dllPath, dllBytes);
                ModLog.Info($"Update: staged MultiplayerLocalHost.dll {tag} ({dllBytes.Length} B) -> IPA/Pending");

                var useManifestApi = !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(manifestApiUrl);
                var manifestTargetUrl = useManifestApi ? manifestApiUrl! : (manifestUrl ?? manifestApiUrl);
                if (!string.IsNullOrEmpty(manifestTargetUrl))
                {
                    var manifestBytes = await DownloadAsync(http, manifestTargetUrl!,
                        useManifestApi ? "application/octet-stream" : null).ConfigureAwait(false);
                    if (manifestBytes != null)
                    {
                        var manifestPath = Path.Combine(pendingPlugins, "MultiplayerLocalHost", "manifest.json");
                        if (File.Exists(manifestPath))
                            File.Delete(manifestPath);
                        File.WriteAllBytes(manifestPath, manifestBytes);
                        ModLog.Info("Update: staged manifest.json -> IPA/Pending");
                    }
                }

                ModLog.Info($"Update: version {tag} will be installed by BSIPA on next game launch");
            }
        }

        private static bool VerifySha256(byte[] data, string digest)
        {
            try
            {
                var expected = digest.Trim();
                var colon = expected.IndexOf(':');
                if (colon >= 0)
                    expected = expected.Substring(colon + 1);
                expected = expected.Trim().ToLowerInvariant();
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    var actual = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
                    if (actual == expected)
                        return true;
                    ModLog.Warn($"Update: SHA256 mismatch (expected={expected}, actual={actual})");
                    return false;
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"Update: SHA256 verify error: {e.Message}");
                return false;
            }
        }

        private static async Task<byte[]?> DownloadAsync(HttpClient http, string url, string? accept)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    if (!string.IsNullOrEmpty(accept))
                        req.Headers.Accept.ParseAdd(accept);
                    using (var r = await http.SendAsync(req).ConfigureAwait(false))
                    {
                        if (!r.IsSuccessStatusCode)
                        {
                            ModLog.Warn($"Update: asset download HTTP {(int)r.StatusCode}");
                            return null;
                        }
                        return await r.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"Update: asset download error: {e.Message}");
                return null;
            }
        }

    }
}
