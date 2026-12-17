using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MultiplayerLocalHost.Services;

namespace MultiplayerLocalHost.Patches
{
    /// <summary>
    /// Skips the 60s "Checking Server Status" HTTP request to the official
    /// master server while a local (LAN) server is selected — the no-VPN
    /// infinite-loading fix. Only active while LocalHostManager.IsLocalServerActive.
    /// </summary>
    [HarmonyPatch(typeof(MultiplayerStatusModel), nameof(MultiplayerStatusModel.GetMultiplayerStatusAsync))]
    static class ServerStatusPatch
    {
        static bool Prefix(ref Task<MultiplayerStatusData> __result)
        {
            // v3.2.2: also skip when MultiplayerCore is redirected to our local server,
            // even if it was picked manually in the server list (IsLocalServerActive
            // is only set by our own ConnectTo/StartLocalServer) — otherwise the game
            // hangs ~60 s on the unreachable status check.
            if (!LocalHostManager.IsLocalServerActive && !LocalHostManager.IsLocalTogetherOverrideActive())
                return true;

            __result = Task.FromResult(new MultiplayerStatusData
            {
                status = MultiplayerStatusData.AvailabilityStatus.Online,
                minimum_app_version = "1.0.0",
                use_gamelift = false,
                use_xplatform_auth = false,
            });
            return false;
        }
    }

    /// <summary>
    /// Skips the quick-play setup request while a local server is selected
    /// (same 60s timeout problem).
    /// </summary>
    [HarmonyPatch(typeof(QuickPlaySetupModel), nameof(QuickPlaySetupModel.GetQuickPlaySetupAsync))]
    static class QuickPlaySetupPatch
    {
        static bool Prefix(ref Task<QuickPlaySetupData> __result)
        {
            if (!LocalHostManager.IsLocalServerActive && !LocalHostManager.IsLocalTogetherOverrideActive())
                return true;

            __result = Task.FromResult(new QuickPlaySetupData());
            return false;
        }
    }
}