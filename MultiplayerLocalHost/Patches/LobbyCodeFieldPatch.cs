using HarmonyLib;
using MultiplayerLocalHost.Services;
using MultiplayerLocalHost.UI;

namespace MultiplayerLocalHost.Patches
{
    /// <summary>
    /// Host/joiner: tracks the vanilla lobby code.
    /// v3.6.18: the legacy "IP:port in the lobby-code field" entry was removed — the
    /// vanilla enter-code field only accepts party codes, so joins happen by code
    /// (host lookup via Radmin discovery) or Quick Play.
    ///
    /// Target: MultiplayerSettingsPanelController.SetLobbyCode(string) in Main.dll
    /// (verified against 1.40.8 decompile, Main.cs line ~44055).
    ///
    /// Fully-qualified type names are used because Main.dll is not referenced
    /// at compile time (same pattern as the other patches in this project).
    /// </summary>
    [HarmonyPatch(
        "MultiplayerSettingsPanelController",
        "SetLobbyCode")]
    static class LobbyCodeFieldHostPatch
    {
        // v2.2.0 (Step 5d-2): dedup — don't re-log the same code repeatedly.
        static string _lastLoggedCode;

        static void Prefix(ref string code)
        {
            if (!UIConfig.UseLocalTogetherLobby)
                return;

            // v2.2.0 (Step 5d-2): always log the lobby code the game sets into
            // the field (no IsHosting gate), with dedup. Uppercase in the log
            // only; the value passed to the game is not modified.
            var upper = code?.ToUpperInvariant();
            if (upper != _lastLoggedCode)
            {
                _lastLoggedCode = upper;
                LogHub.Info($"MLH lobby code (host view): {upper} (IsHosting={LocalHostManager.IsHosting})");
            }

            // v3 stage 2: publish the lobby code in the Radmin discovery beacon (host).
            // v3 stage 5: every player stores the current lobby code — it is used for
            // the P2P peer beacon ("LT_PEER <ip> <CODE>") of the song sources.
            if (!string.IsNullOrEmpty(upper))
                Discovery.SetLobbyCode(upper);
            else
                Discovery.SetLobbyCode(null); // v3.5: stale lobby code must not survive a kick/disconnect

            // v3.6.18: the vanilla lobby code is always left untouched (no IP:port in the field).
        }
    }

    /// <summary>
    /// Joiner side: a lobby code may belong to any host that advertises it in its Radmin
    /// discovery beacon (handles several hosts with different codes). Sync the server
    /// selection to that host before the vanilla ConnectToParty runs.
    /// v3.6.18: the legacy "IP:port" entry was removed — the vanilla enter-code field only
    /// accepts party codes and that join method is not supported by the mod.
    ///
    /// Target: MultiplayerModeSelectionFlowCoordinator.HandleServerCodeEntryViewControllerDidFinish
    /// (private, Main.cs line ~63365; calls ConnectToParty(code.ToUpper())).
    /// </summary>
    [HarmonyPatch(
        "MultiplayerModeSelectionFlowCoordinator",
        "HandleServerCodeEntryViewControllerDidFinish")]
    static class LobbyCodeFieldJoinPatch
    {
        static void Prefix(bool success, string code)
        {
            if (!UIConfig.UseLocalTogetherLobby || !success)
                return;

            // v2.2.0 (Step 5d): log the entered code and the currently selected server.
            var mgr = LocalHostManager.Instance;
            LogHub.Info($"MLH join by code: code={code?.Trim()?.ToUpperInvariant()}, selected={mgr?.SelectedServerDesc() ?? "<no manager>"}");

            // v3 stage 4: a normal lobby code may belong to any host that advertises it in its
            // Radmin discovery beacon. Sync the server selection to that host before the
            // vanilla ConnectToParty runs.
            var trimmedCode = code?.Trim() ?? "";
            if (mgr != null && trimmedCode.Length > 0)
            {
                var knownHost = Discovery.FindHostByCode(trimmedCode);
                if (knownHost != null)
                {
                    LogHub.Info($"MLH_ join-by-code: code {trimmedCode.ToUpperInvariant()} -> host {knownHost.Ip}, syncing server selection");
                    mgr.ConnectTo(knownHost.Ip);
                    // v3.6.20: remember the lobby code right away (P2P peer announcements / song
                    // sources); the game may not call SetLobbyCode again after a rejoin.
                    Discovery.SetLobbyCode(trimmedCode);
                }
            }
        }
    }
}
