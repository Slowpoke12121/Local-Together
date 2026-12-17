using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.4.0 (Night Step 5): installs the Beat Together UnifiedServer from a
    /// compressed resource (server.zip + server.manifest.json).
    /// Designed for net472 / Unity Mono — uses only APIs available in both.
    /// </summary>
    public static class ServerInstaller
    {
        /// <summary>
        /// Installs or updates the server files in targetDir.
        /// </summary>
        /// <param name="targetDir">Directory where server files should live (e.g. Plugins/MultiplayerLocalHost/server).</param>
        /// <param name="zipStream">Stream containing server.zip (Deflate compressed).</param>
        /// <param name="manifest">Parsed server.manifest.json.</param>
        /// <param name="hostEndpoint">Host IP address for appsettings.json.</param>
        /// <returns>Empty string on success, error description on failure.</returns>
        public static string Install(string targetDir, Stream zipStream, ServerManifest manifest, string hostEndpoint)
        {
            try
            {
                // 1. Check if any file is locked (exe) — must be first, before Directory.Move
                var exePath = Path.Combine(targetDir, "BeatTogether.UnifiedServer.exe");
                if (Directory.Exists(targetDir) && File.Exists(exePath) && IsFileLocked(exePath))
                {
                    return "сервер запущен";
                }

                // 2. Check if all files already exist with matching SHA256
                if (FilesMatch(targetDir, manifest))
                {
                    // 3. Verify appsettings.json has the correct HostEndpoint
                    var appSettingsPath = Path.Combine(targetDir, "appsettings.json");
                    if (File.Exists(appSettingsPath))
                    {
                        var current = File.ReadAllText(appSettingsPath);
                        if (current.Contains($"\"HostEndpoint\": \"{hostEndpoint}\""))
                        {
                            return string.Empty; // Already good
                        }
                    }
                    // v3.6.2: files match — regenerate appsettings in place instead of
                    // re-extracting the whole server (~88 MB) just for an IP change.
                    try
                    {
                        File.WriteAllText(appSettingsPath, GenerateAppSettings(hostEndpoint), Encoding.UTF8);
                        return string.Empty;
                    }
                    catch
                    {
                        // fall through to full re-install
                    }
                }

                // 4. Extract to temp directory
                var tmpDir = targetDir + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try
                {
                    Directory.CreateDirectory(tmpDir);

                    var allowedNames = new System.Collections.Generic.HashSet<string>(
                        manifest.Files.Keys, StringComparer.OrdinalIgnoreCase);
                    using (var archive = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Read))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            // v3.6.7: extract only flat file names listed in the signed manifest.
                            var name = entry.Name;
                            if (string.IsNullOrEmpty(name) || !allowedNames.Contains(name))
                                continue;
                            if (!string.Equals(entry.FullName, name, StringComparison.Ordinal))
                                continue;
                            if (name.Contains("..") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.IsPathRooted(name))
                                continue;
                            var destPath = Path.Combine(tmpDir, name);
                            entry.ExtractToFile(destPath, overwrite: true);
                        }
                    }

                    // 5. Verify SHA256 of each extracted file
                    foreach (var kvp in manifest.Files)
                    {
                        var filePath = Path.Combine(tmpDir, kvp.Key);
                        if (!File.Exists(filePath))
                        {
                            // v3.6.2: remove temp dir before returning an error (was leaking ~88 MB)
                            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* best effort */ }
                            return $"файл отсутствует в архиве: {kvp.Key}";
                        }
                        var actualSha = ComputeSha256(filePath);
                        if (actualSha != kvp.Value.Sha256)
                        {
                            // v3.6.2: remove temp dir before returning an error (was leaking ~88 MB)
                            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* best effort */ }
                            return $"SHA256 не совпадает для {kvp.Key}: ожидалось {kvp.Value.Sha256.Substring(0, 16)}..., получено {actualSha.Substring(0, 16)}...";
                        }
                    }

                    // 6. Generate appsettings.json
                    var appSettingsContent = GenerateAppSettings(hostEndpoint);
                    var appSettingsPath2 = Path.Combine(tmpDir, "appsettings.json");
                    File.WriteAllText(appSettingsPath2, appSettingsContent, Encoding.UTF8);

                    // 7. Atomic replace: old -> .old, new -> targetDir
                    if (Directory.Exists(targetDir))
                    {
                        var oldPath = targetDir + ".old";
                        if (Directory.Exists(oldPath))
                        {
                            try { Directory.Delete(oldPath, true); } catch { /* best effort */ }
                        }
                        try { Directory.Move(targetDir, oldPath); } catch { /* best effort */ }
                    }
                    Directory.Move(tmpDir, targetDir);

                    // 8. Clean up .old
                    var oldDir = targetDir + ".old";
                    if (Directory.Exists(oldDir))
                    {
                        try { Directory.Delete(oldDir, true); } catch { /* best effort */ }
                    }
                }
                catch
                {
                    // Clean up temp directory on any error
                    try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* best effort */ }
                    throw; // Re-throw so caller sees the error
                }

                return string.Empty;
            }
            catch (Exception ex)
            {
                return $"Ошибка установки: {ex.Message}";
            }
        }

        /// <summary>
        /// Checks if all files in targetDir match the manifest SHA256 hashes.
        /// appsettings.json is excluded (generated at install time, not from zip).
        /// </summary>
        private static bool FilesMatch(string targetDir, ServerManifest manifest)
        {
            if (!Directory.Exists(targetDir))
                return false;

            foreach (var kvp in manifest.Files)
            {
                // appsettings.json is generated at install time, not from zip
                if (kvp.Key.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase))
                    continue;

                var filePath = Path.Combine(targetDir, kvp.Key);
                if (!File.Exists(filePath))
                    return false;

                var actualSha = ComputeSha256(filePath);
                if (actualSha != kvp.Value.Sha256)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Checks if a file is locked by another process.
        /// </summary>
        private static bool IsFileLocked(string filePath)
        {
            try
            {
                using (var stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    return false; // Not locked
                }
            }
            catch (IOException)
            {
                return true; // Locked
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        /// <summary>
        /// Computes SHA256 hash of a file, returns lowercase hex string.
        /// </summary>
        private static string ComputeSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(filePath))
            {
                var hash = sha.ComputeHash(stream);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        /// <summary>
        /// Generates appsettings.json from the template with the given HostEndpoint.
        /// </summary>
        private static string GenerateAppSettings(string hostEndpoint)
        {
            // Template based on the real server/appsettings.json
            var json = @"{
  ""Urls"": ""http://0.0.0.0:8989"",
  ""Serilog"": {
    ""File"": {
      ""Path"": ""logs/BeatTogether.UnifiedServer-{Date}.log""
    },
    ""MinimumLevel"": {
      ""Default"": ""Information"",
      ""Overrides"": {
        ""Microsoft"": ""Warning""
      }
    }
  },
  ""Status"": {
    ""MinimumAppVersion"": ""1.37.0"",
    ""ServerDisplayName"": ""BeatTogether Unified server"",
    ""ServerDescription"": """",
    ""ServerImageUrl"": """",
    ""UseSsl"": false,
    ""MaxPlayers"": 30,
    ""ServerSupportsPPModifiers"": true,
    ""ServerSupportsPPDifficulties"": true,
    ""ServerSupportsPPMaps"": false
  },
  ""Quickplay"": {
    ""PredefinedPacks"": [
      {
        ""order"": 0,
        ""packId"": ""ALL_LEVEL_PACKS""
      },
      {
        ""order"": 1,
        ""packId"": ""BUILT_IN_LEVEL_PACKS""
      }
    ],
    ""LocalizedCustomPacks"": [
      {
        ""serializedName"": ""customlevels"",
        ""order"": 2,
        ""localizedNames"": [
          {
            ""language"": ""English"",
            ""packName"": ""Custom""
          }
        ],
        ""packIds"": [
          ""custom_levelpack_CustomLevels""
        ]
      }
    ]
  },
  ""ServerConfiguration"": {
    ""HostEndpoint"": """ + hostEndpoint + @""",
    ""VersionRanges"": [
      {
        ""MinVersion"": ""1.37.0"",
        ""MaxVersion"": ""1.39.1""
      },
      {
        ""MinVersion"": ""1.40.0""
      }
    ],
    ""AuthenticateClients"": false
  }
}";
            // v3.6.2: bind the HTTP API to the Radmin IP (announced endpoint), not 0.0.0.0.
            return json.Replace("http://0.0.0.0:8989", "http://" + hostEndpoint + ":8989");
        }
    }

    /// <summary>
    /// v2.4.0 (Night Step 5): parsed from server.manifest.json.
    /// </summary>
    public class ServerManifest
    {
        [JsonProperty("version")]
        public string Version { get; set; } = string.Empty;

        [JsonProperty("files")]
        public Dictionary<string, ServerFileManifest> Files { get; set; } = new();

        /// <summary>
        /// Parses a server.manifest.json string into a ServerManifest.
        /// </summary>
        public static ServerManifest Parse(string json)
        {
            return Newtonsoft.Json.JsonConvert.DeserializeObject<ServerManifest>(json) ?? new ServerManifest();
        }
    }

    public class ServerFileManifest
    {
        [JsonProperty("size")]
        public long Size { get; set; }

        [JsonProperty("sha256")]
        public string Sha256 { get; set; } = string.Empty;
    }
}
