using System;
using HarmonyLib;
using MultiplayerLocalHost.UI;

namespace MultiplayerLocalHost.Patches
{
    // Show the floating panel when the multiplayer mode selection screen opens.
    // (Harmony fallback for the SiraUtil affinity registration, which was
    // timing-dependent: the panel was created hidden and never shown.)
    [HarmonyPatch(typeof(MultiplayerModeSelectionFlowCoordinator), "DidActivate")]
    static class ServerPanelShowPatch
    {
        // v2.2.0 (Step 5e): per-open guard so the diagnostic line is logged at most
        // once per multiplayer-screen open (DidActivate can fire more than once).
        internal static bool _menuOpenLogged;

        static void Postfix(MultiplayerModeSelectionFlowCoordinator __instance)
        {
            // v2.4.7: Beat Together snapshots the "Playing on" server list in the
            // ServerSelectionController constructor, so a server registered later
            // (our "Local Together (IP)" entry from AutoStart/discovery) is missing.
            // Re-sync the snapshot right before the screen becomes usable.
            TabDiagnosticPatch.SyncNow();

            // v2.2.0 (Step 5e): diagnostic — log the BT server list + selection at
            // each open (once). Placed BEFORE the UseLocalTogetherLobby early return
            // because that flag is const true, so it must run in the current config.
            if (!_menuOpenLogged)
            {
                _menuOpenLogged = true;
                try
                {
                    var mgr = Services.LocalHostManager.Instance;
                    Services.ModLog.Info(
                        $"MLH menu open: BT servers=[{mgr?.ServerListDesc() ?? "<no manager>"}], " +
                        $"selected={mgr?.SelectedServerDesc() ?? "<no manager>"}, " +
                        $"tileOptions=[{TabDiagnosticPatch.OptionsDesc()}], " +
                        $"IsLocalServerActive={Services.LocalHostManager.IsLocalServerActive}");
                }
                catch (Exception e)
                {
                    Services.ModLog.Info($"MLH menu open: log error {e.Message}");
                }
            }

            // v3 stage 7: own "Play on" server list when BeatTogether is NOT installed
            // (with Beat Together its own list is used and our entry is injected there).
            if (MultiplayerLocalHost.UI.UIConfig.UseOwnServerList &&
                !Services.BeatTogetherBridge.IsLoaded())
            {
                // v3.6.12: do NOT create/show the panel here (BeatTogether's panel is
                // created once at menu load and shown only in TopViewControllerWillChange).
                MultiplayerLocalHost.UI.ServerListPanelController.Instance?.OnFlowActivated(__instance);
                return;
            }

            // v2.0.4: with the vanilla-lobby integration (UseLocalTogetherLobby) the
            // MP screen must stay 100% vanilla — no custom page on top of it.
            // Host/join is handled by LobbyCodeFieldPatch + the switcher entry only.
            if (MultiplayerLocalHost.UI.UIConfig.UseLocalTogetherLobby)
                return;

            if (!MultiplayerLocalHost.UI.UIConfig.UseLegacyFloatingPanel)
            {
                MultiplayerLocalHost.UI.ServerPageViewController.EnsurePresented(__instance);
                return;
            }
            ServerPanelController.Instance?.ShowPanel();
        }
    }

    // v3.6.12: BeatTogether anchors its "Playing on" panel to the current menu screen
    // container in TopViewControllerWillChange (and shows it only there). Do the same.
    [HarmonyPatch(typeof(MultiplayerModeSelectionFlowCoordinator), "TopViewControllerWillChange")]
    static class ServerListPanelPositionPatch
    {
        static void Prefix(MultiplayerModeSelectionFlowCoordinator __instance,
            HMUI.ViewController oldViewController, HMUI.ViewController newViewController)
        {
            try
            {
                MultiplayerLocalHost.UI.ServerListPanelController.Instance?
                    .Reposition(__instance, oldViewController, newViewController);
            }
            catch { /* UI positioning must never throw */ }
        }
    }

    [HarmonyPatch(typeof(MultiplayerModeSelectionFlowCoordinator), "DidDeactivate")]
    static class ServerPanelHidePatch
    {
        static void Postfix()
        {
            // v2.2.0 (Step 5e): reset the per-open log guard on deactivate.
            ServerPanelShowPatch._menuOpenLogged = false;
            MultiplayerLocalHost.UI.ServerListPanelController.Instance?.HidePanel();
            if (MultiplayerLocalHost.UI.UIConfig.UseLegacyFloatingPanel)
                ServerPanelController.Instance?.HidePanel();
        }
    }

    // While a modal popup is open (global user interaction disabled) the panel
    // buttons must not be clickable behind it. Same guard BeatTogether uses.
    // NOTE: FlowCoordinator class lives in BeatSaber.ViewSystem.dll but its
    // namespace is HMUI (verified with ilspycmd on 1.40.8).
    [HarmonyPatch(typeof(HMUI.FlowCoordinator), "SetGlobalUserInteraction")]
    static class ServerPanelInteractionPatch
    {
        static void Postfix(bool value)
        {
            if (MultiplayerLocalHost.UI.UIConfig.UseLegacyFloatingPanel)
                ServerPanelController.Instance?.OnGlobalUserInteractionChanged(value);
            // v3.6.12: same guard as BeatTogether for our own "Play on" list.
            MultiplayerLocalHost.UI.ServerListPanelController.Instance?.OnGlobalUserInteractionChanged(value);
        }
    }
}