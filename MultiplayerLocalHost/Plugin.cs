using System.Threading.Tasks;
using IPA;
using SiraUtil.Zenject;
using IPALogger = IPA.Logging.Logger;
using MultiplayerLocalHost.Patches;

namespace MultiplayerLocalHost
{
    [Plugin(RuntimeOptions.SingleStartInit)]
    public class Plugin
    {
        public const string ID = "ru.slowpoke.multiplayerlocalhost";
        public const string Name = "MultiplayerLocalHost";
        public const string Version = "3.6.8";

        private readonly Zenjector _zenjector;
        private readonly IPALogger _logger;
        // v2.3.0 step 12b: keep harmony for the OnEnable retry; the flag
        // guarantees the DownloadZIP patch is applied at most once.
        private HarmonyLib.Harmony _harmony;
        private volatile bool _songPatchApplied;
        // v2.4.0: flag for BeatmapByHash patch (Stage 2)
        private volatile bool _beatmapInfoPatchApplied;
        // v2.4.4: flag for TabDiagnostic patch
        private volatile bool _tabPatchApplied;
        private static readonly object _exitHookLock = new object();
        private static bool _exitHookRegistered;

        [Init]
        public Plugin(IPALogger logger, Zenjector zenjector)
        {
            _zenjector = zenjector;
            _logger = logger;
            zenjector.UseLogger(logger);
            UI.LogHub.Log = logger;
            // v2.1.2: mod-local diagnostic log file + boot environment dump
            Services.ModLog.Init();
            Services.ModLog.DumpEnvironment(Version);
            // v3.6.6: auto-update removed (user security concerns).
            RegisterExitHook();
            zenjector.Install<Installers.LocalHostMenuInstaller>(Location.Menu);

            // v2.3.0: the DownloadZIP patch is NOT attribute-registered (no
            // [HarmonyPatch] on SongClientDownloader) so a missing BeatSaverSharp
            // cannot break PatchAll for the other patches; it is applied
            // separately in its own try/catch.
            _harmony = new HarmonyLib.Harmony(ID);
            _harmony.PatchAll(typeof(Patches.ServerStatusPatch).Assembly);
            logger.Info("Harmony patches applied: ServerStatusPatch + QuickPlaySetupPatch + ServerPanel patches");
            ApplySongDownloadPatch();
            ApplyBeatmapInfoPatch();
            ApplyTabDiagnosticPatch();
        }

        /// <summary>
        /// v2.3.0 (task C): registers the DownloadZIP patch on its own. If the
        /// type or method is unavailable (BeatSaverSharp not loaded) or the
        /// patch fails, the mod keeps working with vanilla BeatSaver downloads.
        /// </summary>
        private bool ApplySongDownloadPatch()
        {
            if (_songPatchApplied)
                return true;
            try
            {
                // typeof works at compile time (csproj references BeatSaverSharp,
                // Private=False); Mono loads the assembly on first touch.
                var method = typeof(BeatSaverSharp.Models.BeatmapVersion)
                    .GetMethod("DownloadZIP",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                        null,
                        new[] { typeof(System.Threading.CancellationToken), typeof(System.IProgress<double>) },
                        null);
                if (method == null)
                {
                    Services.ModLog.Info("MLH song download: patch FAILED DownloadZIP method not found");
                    return false;
                }
                var prefix = new HarmonyLib.HarmonyMethod(typeof(Services.SongClientDownloader)
                    .GetMethod("Prefix", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
                _harmony.Patch(method, prefix: prefix);
                // v3.6.1/3.6.1: also patch DownloadCoverImage (UnityWebRequest rejects our http cover URL).
                try
                {
                    var coverPatched = 0;
                    var coverPrefix = new HarmonyLib.HarmonyMethod(typeof(Services.SongCoverClient)
                        .GetMethod("Prefix", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
                    var versionPrefix = new HarmonyLib.HarmonyMethod(typeof(Services.SongCoverClient)
                        .GetMethod("VersionPrefix", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));

                    // 1) BeatmapVersion.DownloadCoverImage(CancellationToken, IProgress<double>)
                    var versionMethod = typeof(BeatSaverSharp.Models.BeatmapVersion).GetMethod("DownloadCoverImage",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                        null,
                        new[]
                        {
                            typeof(System.Threading.CancellationToken),
                            typeof(System.IProgress<double>),
                        },
                        null);
                    if (versionMethod != null)
                    {
                        _harmony.Patch(versionMethod, prefix: versionPrefix);
                        coverPatched++;
                    }

                    // 2) BeatSaver.DownloadCoverImage(<any 3-arg variant with BeatmapVersion>)
                    foreach (var m in typeof(BeatSaverSharp.BeatSaver).GetMethods(
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                    {
                        if (m.Name != "DownloadCoverImage")
                            continue;
                        var ps = m.GetParameters();
                        if (ps.Length != 3 || ps[0].ParameterType != typeof(BeatSaverSharp.Models.BeatmapVersion))
                            continue;
                        _harmony.Patch(m, prefix: coverPrefix);
                        coverPatched++;
                    }

                    Services.ModLog.Info(coverPatched > 0
                        ? $"MLH cover: patch applied ({coverPatched})"
                        : "MLH cover: patch skipped — DownloadCoverImage not found");
                }
                catch (System.Exception ce)
                {
                    Services.ModLog.Info($"MLH cover: patch FAILED {ce.GetType().Name}: {ce.Message}");
                }
                _songPatchApplied = true;
                Services.ModLog.Info("MLH song download: patch applied");
                return true;
            }
            catch (System.Exception e)
            {
                Services.ModLog.Info($"MLH song download: patch FAILED {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// v2.4.0 (Night Step 3): registers the BeatmapByHash prefix for Stage 2.
        /// Intercepts BeatSaver.BeatmapByHash to fetch metadata from the host.
        /// </summary>
        private bool ApplyBeatmapInfoPatch()
        {
            if (_beatmapInfoPatchApplied)
                return true;
            try
            {
                // BeatSaver.BeatmapByHash(string hash, CancellationToken token, bool skipCacheCheck)
                var method = typeof(BeatSaverSharp.BeatSaver)
                    .GetMethod("BeatmapByHash",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                        null,
                        new[] { typeof(string), typeof(System.Threading.CancellationToken), typeof(bool) },
                        null);
                if (method == null)
                {
                    Services.ModLog.Info("MLH beatmap info: patch FAILED BeatmapByHash method not found");
                    return false;
                }
                // v2.4.1: store original method for synchronous call in fallback
                Services.SongInfoClient.SetOriginalMethod(method);

                var prefix = new HarmonyLib.HarmonyMethod(typeof(Services.SongInfoClient)
                    .GetMethod("Prefix", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
                _harmony.Patch(method, prefix: prefix);
                _beatmapInfoPatchApplied = true;
                Services.ModLog.Info("MLH beatmap info: patch applied");
                return true;
            }
            catch (System.Exception e)
            {
                Services.ModLog.Info($"MLH beatmap info: patch FAILED {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// v2.4.4 (Night Step 15d): registers a diagnostic postfix on
        /// BeatTogether.UI.ServerSelectionController constructor.
        /// Logs server tab state without changing behaviour.
        /// </summary>
        private bool ApplyTabDiagnosticPatch()
        {
            if (_tabPatchApplied)
                return true;
            try
            {
                // v3.6.1: BeatTogether is optional and (no manifest dependency) its plugin
                // initializes AFTER ours, so "assembly not loaded yet" is expected at Init.
                // OnEnable starts a fast retry loop until the BeatTogether assembly appears.
                if (!TabDiagnosticPatch.TryResolve(out var type, out var ctor))
                {
                    if (TabDiagnosticPatch.IsBeatTogetherLoaded())
                        Services.ModLog.Info("MLH tab diag: type not found");
                    return false;
                }
                // v2.4.7: Postfix is `public static` — the old NonPublic-only lookup
                // returned null and HarmonyMethod(null) threw ArgumentNullException.
                var postfixMethod = typeof(TabDiagnosticPatch)
                    .GetMethod("Postfix",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (postfixMethod == null)
                {
                    Services.ModLog.Info("MLH tab diag: patch FAILED Postfix method not found");
                    return false;
                }
                var postfix = new HarmonyLib.HarmonyMethod(postfixMethod);
                _harmony.Patch(ctor, postfix: postfix);
                _tabPatchApplied = true;
                Services.ModLog.Info("MLH tab diag: patch applied");
                return true;
            }
            catch (System.Exception e)
            {
                Services.ModLog.Info($"MLH tab diag: patch FAILED {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        [OnEnable]
        public void OnEnable()
        {
            // v2.3.0 step 12b: one retry in case BeatSaverSharp was not loaded
            // at construction time. The flag prevents applying the patch twice.
            if (!_songPatchApplied)
                ApplySongDownloadPatch();
            // v2.4.0: retry BeatmapByHash patch too
            if (!_beatmapInfoPatchApplied)
                ApplyBeatmapInfoPatch();
            // v3.6.1: BeatTogether (optional) loads after us, so retry the BT server-list patch
            // on a background thread until it applies (the menu installer builds the controller
            // several seconds after plugin init) or the timeout expires.
            if (!_tabPatchApplied)
                ApplyTabDiagnosticPatch();
            if (!_tabPatchApplied)
            {
                Task.Run(async () =>
                {
                    for (var i = 0; i < 60 && !_tabPatchApplied; i++)
                    {
                        await Task.Delay(500);
                        ApplyTabDiagnosticPatch();
                    }
                });
            }

            // v2.0.5: LocalHostManager is constructed by the menu-scene Zenject installer,
            // which runs after OnEnable. Poll until it exists, then auto-register + select
            // the local server and start UnifiedServer — this makes the MP screen render
            // immediately (no Beat Together cloud wait) and makes vanilla Create Party work.
            Task.Run(async () =>
            {
                for (var i = 0; i < 240; i++)
                {
                    var mgr = Services.LocalHostManager.Instance;
                    if (mgr != null)
                    {
                        // v3.6.1: show our "Local Together (IP)" entry in the BT list from boot (not selected).
                        Services.BeatTogetherBridge.EnsureLocalRegistered();
                        // v3 stage 4: no boot-time auto-start — host mode starts on vanilla Create Server.
                        // v2.1.0: finder auto-selects the host's local server
                        // in the Radmin network so vanilla Quick Play joins it.
                        mgr.StartDiscovery();
                        // v3.6.18: pre-verify/install the embedded server in the background at boot
                        // (previously warmed up only from our own Play on panel, i.e. without BeatTogether).
                        try { mgr.WarmUpServerInstall(); } catch { /* best effort */ }
                        // v2.1.1: re-apply our server if BT re-asserts its cloud one
                        // (keeps the "Local Together (IP)" tile visible for friends).
                        mgr.StartSelfHeal();
                        // v2.1.3: joiner-side /status reachability probe (30s)
                        mgr.StartStatusProbe();
                        return;
                    }
                    await Task.Delay(500);
                }
                _logger.Warn("AutoStart skipped: LocalHostManager never became available");
            });
        }

        private static void RegisterExitHook()
        {
            lock (_exitHookLock)
            {
                if (_exitHookRegistered)
                    return;
                _exitHookRegistered = true;
            }
            try { System.AppDomain.CurrentDomain.ProcessExit += (_, __) => ShutdownRuntime(); } catch { /* best effort */ }
        }

        private static void ShutdownRuntime()
        {
            // v3.6.18: stop the background loops FIRST — a SelfHeal tick could otherwise re-add
            // listeners or firewall rules right after they were removed during shutdown.
            try { Services.LocalHostManager.Instance?.StopBackgroundLoops(); } catch { /* best effort */ }
            // v3.6.11: stop the local server first (kills UnifiedServer), then listeners and firewall rules.
            try { Services.LocalHostManager.Instance?.StopLocalServer(); } catch { /* best effort */ }
            try { Services.SongProbeListener.Stop(); } catch { /* best effort */ }
            try { Services.Discovery.StopFinder(); } catch { /* best effort */ }
            try { Services.Discovery.StopListener(); } catch { /* best effort */ }
            try { Services.LocalHostManager.Instance?.RemoveFirewallRules(); } catch { /* best effort */ }
        }

        [OnDisable]
        public void OnDisable()
        {
            ShutdownRuntime();
        }
    }
}