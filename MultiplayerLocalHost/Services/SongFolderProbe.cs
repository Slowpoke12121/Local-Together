using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.2.1 (Step 8b Part B): one-shot diagnostic. After SongCore finishes
    /// loading, picks 3 random custom songs and checks whether the mod can
    /// resolve the on-disk folder path of a song by its hash — a prerequisite
    /// for the host-side song transfer (host must pack the song folder into a
    /// zip). Reflection-only: the mod has no compile-time SongCore reference.
    ///
    /// Tries, in order:
    ///   1) public instance property BeatmapLevel.folderPath
    ///   2) level.loadedSaveData.customLevelFolderInfo.folderPath
    /// Logs which method worked (or "нет") to Logs/MultiplayerLocalHost.log.
    /// Never throws outward; runs on a background thread.
    /// </summary>
    public static class SongFolderProbe
    {
        private static volatile bool _started;

        /// <summary>Starts the one-shot probe (idempotent). Host-only in practice.</summary>
        public static void Start()
        {
            if (_started)
            {
                ModLog.Info("SongFolderProbe: already started, ignoring duplicate Start()");
                return;
            }
            _started = true;
            new Thread(() => Run()) { IsBackground = true, Name = "LT-SongFolderProbe" }.Start();
        }

        private static void Run()
        {
            try
            {
                // 1) Find the SongCore.Loader type in loaded assemblies.
                Type loaderType = null;
                for (int i = 0; i < 120 && loaderType == null; i++)
                {
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try { loaderType = asm.GetType("SongCore.Loader"); }
                        catch (Exception) { /* some assemblies throw on GetType */ }
                        if (loaderType != null) break;
                    }
                    // gate:allow-background
                    if (loaderType == null) Thread.Sleep(1000);
                }

                if (loaderType == null)
                {
                    ModLog.Info("SongFolderProbe: SongCore.Loader type not found after 120s -> нет");
                    return;
                }
                ModLog.Info("SongFolderProbe: SongCore.Loader type found");

                // 2) Wait until songs are loaded (AreSongsLoaded == true) or CustomLevels non-empty.
                var customLevelsProp = loaderType.GetProperty("CustomLevels", BindingFlags.Public | BindingFlags.Static);
                var areLoadedProp = loaderType.GetProperty("AreSongsLoaded", BindingFlags.Public | BindingFlags.Static);
                if (customLevelsProp == null)
                {
                    ModLog.Info("SongFolderProbe: SongCore.Loader.CustomLevels property not found -> нет");
                    return;
                }

                object dict = null;
                for (int i = 0; i < 180; i++)
                {
                    dict = customLevelsProp.GetValue(null, null);
                    var count = dict as IDictionary;
                    var areLoaded = areLoadedProp?.GetValue(null, null) as bool? ?? false;
                    if (count != null && count.Count > 0 && areLoaded) break;
                    if (count != null && count.Count > 0 && i >= 60) break; // loaded but flag not set — proceed
                    // gate:allow-background
                    Thread.Sleep(1000);
                }

                var id = dict as IDictionary;
                if (id == null || id.Count == 0)
                {
                    ModLog.Info("SongFolderProbe: CustomLevels is empty after 180s -> нет");
                    return;
                }
                ModLog.Info($"SongFolderProbe: CustomLevels count={id.Count}, probing 3 random songs");

                // 3) Pick 3 random entries (hash -> BeatmapLevel).
                var keys = new System.Collections.Generic.List<string>();
                foreach (var k in id.Keys) keys.Add(k.ToString());
                var random = new Random();
                var picked = new System.Collections.Generic.List<string>();
                while (picked.Count < Math.Min(3, keys.Count))
                {
                    var k = keys[random.Next(keys.Count)];
                    if (!picked.Contains(k)) picked.Add(k);
                }

                foreach (var hash in picked)
                {
                    ProbeOne(customLevelsProp, hash, id[hash]);
                }
            }
            catch (Exception e)
            {
                ModLog.Error($"SongFolderProbe: unexpected error: {e}");
            }
        }

        private static void ProbeOne(PropertyInfo customLevelsProp, string hash, object level)
        {
            try
            {
                var levelType = level.GetType();

                // Method 1: public instance property "folderPath".
                var fp = levelType.GetProperty("folderPath");
                if (fp != null && fp.CanRead)
                {
                    var path = fp.GetValue(level, null) as string;
                    LogResult(hash, level, "public property folderPath", path);
                    return;
                }

                // Method 2: level.loadedSaveData.customLevelFolderInfo.folderPath.
                var loadedSaveData = levelType.GetProperty("loadedSaveData")?.GetValue(level, null)
                    ?? levelType.GetField("loadedSaveData")?.GetValue(level);
                if (loadedSaveData != null)
                {
                    var cli = loadedSaveData.GetType().GetProperty("customLevelFolderInfo")?.GetValue(loadedSaveData, null)
                        ?? loadedSaveData.GetType().GetField("customLevelFolderInfo")?.GetValue(loadedSaveData);
                    if (cli != null)
                    {
                        var path = cli.GetType().GetProperty("folderPath")?.GetValue(cli, null) as string
                            ?? cli.GetType().GetField("folderPath")?.GetValue(cli) as string;
                        LogResult(hash, level, "loadedSaveData.customLevelFolderInfo.folderPath", path);
                        return;
                    }
                }

                ModLog.Info($"SongFolderProbe hash={hash}: folder path NOT resolvable by known methods -> нет");
            }
            catch (Exception e)
            {
                ModLog.Warn($"SongFolderProbe hash={hash}: error: {e.Message}");
            }
        }

        private static void LogResult(string hash, object level, string method, string path)
        {
            var exists = false;
            try { exists = path != null && Directory.Exists(path); } catch { /* best effort */ }
            var levelId = level?.GetType().GetProperty("levelID")?.GetValue(level, null) as string ?? "?";
            ModLog.Info($"SongFolderProbe hash={hash} levelID={levelId}: method='{method}', path={path}, dirExists={exists}");
        }
    }
}
