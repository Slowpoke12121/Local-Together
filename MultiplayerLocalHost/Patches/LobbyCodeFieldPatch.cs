using System.Text.RegularExpressions;
using HarmonyLib;
using MultiplayerLocalHost.Services;
using MultiplayerLocalHost.UI;

namespace MultiplayerLocalHost.Patches
{
    /// <summary>
    /// Host side: in the vanilla lobby the room-code field shows our announced
    /// endpoint ("IP:8989") instead of the vanilla party code, so friends can
    /// copy it and paste it into the join-by-code field.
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

            // v2.2.0 (Step 5b): endpoint-in-field is now opt-in. When the flag
            // is OFF (default) the vanilla lobby code stays untouched, so the
            // real lobby code is what friends type into Join by Code.
            if (!UIConfig.UseEndpointInLobbyCodeField)
                return;

            var endpoint = LocalHostManager.AnnouncedEndpoint;
            if (LocalHostManager.IsHosting && !string.IsNullOrEmpty(endpoint))
            {
                LogHub.Info($"MLH_ lobby code field -> {endpoint}");
                code = endpoint;
            }
        }
    }

    /// <summary>
    /// Joiner side: the vanilla "enter code" screen accepts "IP:port" instead of
    /// a party code. We select our local server (UseCustomApiServer +
    /// SetSelectedServer, same plumbing as v1.3.0's "Подключиться по IP") and
    /// then let the vanilla ConnectToParty flow continue — it now talks to our
    /// local UnifiedServer.
    ///
    /// Target: MultiplayerModeSelectionFlowCoordinator.HandleServerCodeEntryViewControllerDidFinish
    /// (private, Main.cs line ~63365; calls ConnectToParty(code.ToUpper())).
    /// </summary>
    [HarmonyPatch(
        "MultiplayerModeSelectionFlowCoordinator",
        "HandleServerCodeEntryViewControllerDidFinish")]
    static class LobbyCodeFieldJoinPatch
    {
        static readonly Regex IpPortRegex =
            new Regex(@"^(\d{1,3}\.){3}\d{1,3}:(\d{1,5})$", RegexOptions.Compiled);

        static void Prefix(bool success, string code)
        {
            if (!UIConfig.UseLocalTogetherLobby || !success)
                return;

            // v2.2.0 (Step 5d): log the entered code and the currently selected
            // server before the IP:port regex check. Uppercase in the log only;
            // the value passed to the game is not modified.
            var mgr = LocalHostManager.Instance;
            LogHub.Info($"MLH join by code: code={code?.Trim()?.ToUpperInvariant()}, selected={mgr?.SelectedServerDesc() ?? "<no manager>"}");

            // v3 stage 4: a normal lobby code may belong to any host that advertises it in its
            // Radmin discovery beacon (handles several hosts with different codes). Sync the
            // server selection to that host before the vanilla ConnectToParty runs.
            var trimmedCode = code?.Trim() ?? "";
            if (mgr != null && trimmedCode.Length > 0 && !IpPortRegex.IsMatch(trimmedCode))
            {
                var knownHost = Discovery.FindHostByCode(trimmedCode);
                if (knownHost != null)
                {
                    LogHub.Info($"MLH_ join-by-code: code {trimmedCode.ToUpperInvariant()} -> host {knownHost.Ip}, syncing server selection");
                    mgr.ConnectTo(knownHost.Ip);
                }
            }

            var match = IpPortRegex.Match(code?.Trim() ?? "");
            if (!match.Success)
                return;

            var ip = match.Groups[1].Value;
            LogHub.Info($"MLH_ join-by-code received {ip}, switching server");

            if (mgr == null)
            {
                LogHub.Error("MLH_ LocalHostManager.Instance is null — cannot join by IP:port");
                return;
            }

            if (!mgr.ConnectTo(ip))
            {
                LogHub.Error($"MLH_ ConnectTo({ip}) failed");
                return;
            }

            // Server is now selected; vanilla ConnectToParty proceeds against
            // our local UnifiedServer.
        }
    }
}
