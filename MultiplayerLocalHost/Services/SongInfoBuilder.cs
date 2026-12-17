using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.4.1 (Night Step 15a): builds BeatSaver API JSON response from a song folder.
    /// Reads Info.dat in Beat Saber internal format (_songName, _difficultyBeatmapSets, etc.)
    /// and converts to BeatSaver API format.
    /// Pure C# — no Unity, no sockets.
    /// </summary>
    public static class SongInfoBuilder
    {
        /// <summary>
        /// Builds a BeatSaver API JSON object for the given song folder.
        /// </summary>
        /// <param name="folder">Absolute path to the song folder (contains Info.dat).</param>
        /// <param name="hash">40-char hex hash (upper case, as in SongHashData.dat).</param>
        /// <param name="hostIp">Host IP for downloadURL in the response.</param>
        /// <returns>JSON string matching BeatSaver API format.</returns>
        public static string Build(string folder, string hash, string hostIp)
        {
            var normalized = hash.ToUpperInvariant();
            var id = normalized.Substring(0, 5).ToLowerInvariant();

            // Find Info.dat (case-insensitive, top-level only)
            var infoFile = Directory.EnumerateFiles(folder, "info.dat", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "info.dat", StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(infoFile))
                throw new FileNotFoundException($"Info.dat not found in {folder}");

            var infoJson = File.ReadAllText(infoFile);
            var root = JObject.Parse(infoJson);

            // v3.4.1: support BOTH Info.dat schemas:
            //   v2/v3: "_songName", "_beatsPerMinute", "_difficultyBeatmapSets", ...
            //   v4:    "song": {title, subTitle, author}, "audio": {bpm, ...},
            //          "difficultyBeatmaps": [ {characteristic, difficulty, ...} ]
            var songObj = root["song"] as JObject;
            var audioObj = root["audio"] as JObject;

            var songName = (string)root["_songName"] ?? (string)songObj?["title"] ?? "Unknown Song";
            var songSubName = (string)root["_songSubName"] ?? (string)songObj?["subTitle"] ?? "";
            var songAuthorName = (string)root["_songAuthorName"] ?? (string)songObj?["author"] ?? "Unknown Artist";
            var levelAuthorName = (string)root["_levelAuthorName"] ?? "Unknown Mapper";
            var bpm = (double)(root["_beatsPerMinute"] ?? audioObj?["bpm"] ?? 0);
            var previewStart = (double)(root["_previewStartTime"] ?? audioObj?["previewStartTime"] ?? 0);
            var previewDuration = (double)(root["_previewDuration"] ?? audioObj?["previewDuration"] ?? 0);

            // Duration from preview (72.25+20=92) differs from actual song length (~226s).
            // Since we can't reliably get full length from Info.dat alone, use 0.
            var duration = 0;

            // Parse difficulty lists: v2/v3 "_difficultyBeatmapSets"[0]._difficultyBeatmaps
            // or v4 top-level "difficultyBeatmaps". Never fail: a map whose Info.dat cannot
            // be parsed still must be downloadable over P2P (we just emit one default diff).
            var diffs = new JArray();

            void AddDiff(string characteristicName, string diffName, JObject? bmObj)
            {
                var bsChar = characteristicName switch
                {
                    "Standard" => "Standard",
                    "OneSaber" => "OneSaber",
                    "NoArrows" => "NoArrows",
                    "90Degree" => "90Degree",
                    "360Degree" => "360Degree",
                    "Lightshow" => "Lightshow",
                    "Lawless" => "Lawless",
                    "Legacy" => "Legacy",
                    _ => "Standard"
                };
                var bsDiff = diffName switch
                {
                    "Easy" => "Easy",
                    "Normal" => "Normal",
                    "Hard" => "Hard",
                    "Expert" => "Expert",
                    "Expert+" => "ExpertPlus",
                    "Expert Plus" => "ExpertPlus",
                    "ExpertPlus" => "ExpertPlus",
                    _ => "Expert"
                };
                var diffObj = new JObject
                {
                    ["difficulty"] = bsDiff,
                    ["characteristic"] = bsChar,
                    ["notes"] = (int)(bmObj?["_notes"] ?? bmObj?["notes"] ?? 0),
                    ["bombs"] = (int)(bmObj?["_bombs"] ?? bmObj?["bombs"] ?? 0),
                    ["length"] = (double)(bmObj?["_length"] ?? bmObj?["length"] ?? 0),
                    ["seconds"] = (double)(bmObj?["_seconds"] ?? bmObj?["seconds"] ?? 0),
                    ["njs"] = (float)(bmObj?["_noteJumpMovementSpeed"] ?? bmObj?["noteJumpMovementSpeed"] ?? 0),
                    ["stars"] = (float?)(bmObj?["_stars"] ?? null),
                    ["nps"] = 0,
                    ["events"] = 0,
                    ["obstacles"] = 0,
                    ["offset"] = 0f,
                    ["chroma"] = false,
                    ["cinema"] = false,
                    ["me"] = false,
                    ["ne"] = false
                };
                diffs.Add(diffObj);
            }

            var beatmapSets = root["_difficultyBeatmapSets"] as JArray;
            if (beatmapSets != null && beatmapSets.Count > 0)
            {
                // v3.6.18: walk EVERY beatmap set (characteristic), not only the first one
                // (maps with e.g. Standard + OneSaber lost the other difficulties in /info).
                foreach (var setToken in beatmapSets)
                {
                    if (!(setToken is JObject set))
                        continue;
                    var beatmaps = set["_difficultyBeatmaps"] as JArray;
                    if (beatmaps == null)
                        continue;
                    var characteristicName = (string)set["_beatmapCharacteristicName"] ?? "Standard";
                    foreach (var bm in beatmaps)
                    {
                        if (bm is JObject bmObj)
                            AddDiff(characteristicName, (string)bmObj["_difficulty"] ?? "Expert", bmObj);
                    }
                }
            }
            else
            {
                // v4 schema: top-level "difficultyBeatmaps" array
                var v4Beatmaps = root["difficultyBeatmaps"] as JArray;
                if (v4Beatmaps != null)
                {
                    foreach (var bm in v4Beatmaps)
                    {
                        if (bm is JObject bmObj)
                            AddDiff((string)bmObj["characteristic"] ?? "Standard",
                                (string)bmObj["difficulty"] ?? "Expert", bmObj);
                    }
                }
            }
            if (diffs.Count == 0)
            {
                // unknown schema — still produce a valid Beatmap version
                AddDiff("Standard", "Expert", null);
                ModLog.Warn($"SongInfoBuilder: {folder} — no difficulty list in Info.dat (unknown schema), default diff emitted");
            }

            // Build versions array
            var versions = new JArray(new JObject
            {
                // v2.4.5: lowercase hash and downloadURL (BeatSaver API returns lowercase)
                ["hash"] = normalized.ToLowerInvariant(),
                ["key"] = id,
                ["state"] = "Published",
                ["diffs"] = diffs,
                ["downloadURL"] = $"http://{hostIp}:8991/song/{hash.ToLowerInvariant()}",
                ["createdAt"] = DateTime.UtcNow.ToString("o"),
                ["coverURL"] = $"http://{hostIp}:8991/song/{hash.ToLowerInvariant()}/cover",
                ["previewURL"] = ""
            });

            // Build full BeatSaver API response
            var response = new JObject
            {
                ["id"] = id,
                ["name"] = $"{songAuthorName} - {songName}",
                ["metadata"] = new JObject
                {
                    ["songName"] = songName,
                    ["songSubName"] = songSubName,
                    ["songAuthorName"] = songAuthorName,
                    ["levelAuthorName"] = levelAuthorName,
                    ["bpm"] = bpm,
                    ["duration"] = duration
                },
                ["versions"] = versions
            };

            return response.ToString(Formatting.None);
        }
    }
}
