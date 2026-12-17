using System;
using HarmonyLib;
using MultiplayerLocalHost.Services;

namespace MultiplayerLocalHost.Patches
{
    /// <summary>
    /// v3 stage 4: host mode is started by the vanilla "Create Server" button
    /// (no boot-time auto-start any more).
    ///
    /// 1) HostModeCreateServerButtonPatch: when the Create Server form is opened
    ///    (MultiplayerModeSelectionFlowCoordinator.HandleMultiplayerLobbyControllerDidFinish
    ///    with MenuButton.CreateServer) the local server is pre-warmed in background
    ///    (embedded server install + UnifiedServer start + register/select).
    /// 2) HostModeCreateServerConfirmPatch: right before vanilla CreateParty
    ///    (HandleCreateServerViewControllerDidFinish, success=true) waits briefly until
    ///    the server answers /status, so the party is created on our local server.
    /// 3) HostModeLeaveLobbyPatch: when the host leaves the lobby
    ///    (MultiplayerLobbyConnectionController.LeaveLobby) our server is stopped.
    /// </summary>
    [HarmonyPatch(typeof(MultiplayerModeSelectionFlowCoordinator), "HandleMultiplayerLobbyControllerDidFinish")]
    static class HostModeCreateServerButtonPatch
    {
        static void Postfix(MultiplayerModeSelectionViewController.MenuButton menuButton)
        {
            try
            {
                if (menuButton != MultiplayerModeSelectionViewController.MenuButton.CreateServer)
                    return;
                var mgr = LocalHostManager.Instance;
                if (mgr == null)
                    return;
                ModLog.Info("Host mode: Create Server pressed — preparing local server");
                mgr.PrepareForHosting();
            }
            catch (Exception e)
            {
                ModLog.Warn($"Host mode: prepare error: {e.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(MultiplayerModeSelectionFlowCoordinator), "HandleCreateServerViewControllerDidFinish")]
    static class HostModeCreateServerConfirmPatch
    {
        static void Prefix(bool success)
        {
            try
            {
                var mgr = LocalHostManager.Instance;
                if (mgr == null)
                    return;
                if (!success)
                {
                    // v3.2.1: form cancelled — stop the pre-warmed server so it does not linger
                    // and IsHosting does not stay true while the player is a joiner.
                    mgr.CancelHostingPrep();
                    ModLog.Info("Host mode: Create Server cancelled — pre-warm cleaned up");
                    return;
                }
                // v3.6.2: was 20000 ms main-thread (up to 20 s freeze in VR). Pre-warm already
                // starts when the Create Server form opens; cap the confirm wait at 5 s.
                var ready = mgr.WaitHostingReady(5000);
                // v3.6.3: even if the wait timed out while the server is still starting/pre-warming,
                // the vanilla Create Server still creates the lobby — mark us as host, otherwise
                // IsHosting stays false (server not stopped on lobby leave, no LT_DISCOVER replies).
                if (ready || mgr.IsHostingOrPreparing)
                    mgr.SetHostConfirmed();
                ModLog.Info($"Host mode: Create Server confirmed — local server ready={ready}");
            }
            catch (Exception e)
            {
                ModLog.Warn($"Host mode: wait error: {e.Message}");
            }
        }
    }

    /// <summary>v3.2.1: joining someone else's lobby — drop a pre-warmed (not confirmed) local server.</summary>
    [HarmonyPatch(typeof(MultiplayerLobbyConnectionController), "ConnectToParty")]
    static class HostModeJoinCleanupPatch
    {
        static void Prefix()
        {
            try
            {
                var mgr = LocalHostManager.Instance;
                if (mgr == null || LocalHostManager.IsHosting)
                    return;
                mgr.CancelHostingPrep();
            }
            catch (Exception e)
            {
                ModLog.Warn($"Host mode: join cleanup error: {e.Message}");
            }
        }
    }

    /// <summary>
    /// v3 stage 5: Quick Play on a joiner must join the host's lobby (found over Radmin
    /// discovery, with its lobby code) instead of asking our server for a matchmaking
    /// lobby (which created an empty "BeatTogether Quickplay" lobby on port 30002).
    /// Falls back to vanilla matchmaking when no host with a code is discovered.
    /// </summary>
    [HarmonyPatch(typeof(MultiplayerLobbyConnectionController), "ConnectToMatchmaking")]
    static class QuickPlayRedirectPatch
    {
        static bool Prefix(MultiplayerLobbyConnectionController __instance)
        {
            try
            {
                if (LocalHostManager.IsHosting)
                    return true; // host may still use vanilla matchmaking
                if (!SongSourceResolver.IsLocalRouteActive())
                    return true; // not our server selected — vanilla behaviour

                // v3.5: target the host that is selected in the server list (handles
                // several hosts in the Radmin network); stale/own entries are ignored.
                try { LocalHostManager.Instance?.SyncFromEffectiveConfig(); } catch { /* ignore */ }
                var activeIp = LocalHostManager.Instance?.EffectiveLocalServerIp();
                var ownIp = RadminAdapter.GetRadminIp();
                Discovery.HostAnnounce best = null;
                foreach (var h in Discovery.GetHosts())
                {
                    if (string.IsNullOrEmpty(h.Code))
                        continue;
                    if (!string.IsNullOrEmpty(ownIp) && string.Equals(h.Ip, ownIp, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!Discovery.IsHostAlive(h.Ip))
                        continue; // stale host (lobby closed)
                    if (!string.IsNullOrEmpty(activeIp) &&
                        string.Equals(h.Ip, activeIp, StringComparison.OrdinalIgnoreCase))
                    {
                        best = h;
                        break; // Quick Play -> the server selected in the list
                    }
                    if (best == null || h.LastSeenUtc > best.LastSeenUtc)
                        best = h;
                }
                if (best == null)
                {
                    ModLog.Info("Quick Play: no discovered host with a lobby code — vanilla matchmaking");
                    return true;
                }

                if (!string.Equals(best.Ip, activeIp, StringComparison.OrdinalIgnoreCase))
                {
                    // v3.5: fallback host differs from the selected server - point the game at it first.
                    try { LocalHostManager.Instance?.ConnectTo(best.Ip); } catch { /* ignore */ }
                }

                ModLog.Info($"Quick Play: joining discovered host lobby {best.Code} ({best.Ip}) instead of matchmaking");
                __instance.ConnectToParty(best.Code);
                return false;
            }
            catch (Exception e)
            {
                ModLog.Warn($"Quick Play redirect error: {e.Message}");
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(MultiplayerLobbyConnectionController), "LeaveLobby")]
    static class HostModeLeaveLobbyPatch
    {
        static void Postfix()
        {
            try
            {
                // v3 stage 5: leaving a lobby (any player) — drop lobby code + peer list.
                Discovery.ClearPeers();
                Discovery.SetLobbyCode(null);
            }
            catch (Exception e)
            {
                ModLog.Warn($"Host mode: leave-lobby cleanup error: {e.Message}");
            }
            try
            {
                var mgr = LocalHostManager.Instance;
                if (mgr == null || !LocalHostManager.IsHosting)
                    return;
                ModLog.Info("Host mode: host left the lobby — stopping local server");
                mgr.StopLocalServer();
            }
            catch (Exception e)
            {
                ModLog.Warn($"Host mode: leave-lobby error: {e.Message}");
            }
        }
    }
}
