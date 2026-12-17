namespace MultiplayerLocalHost.UI
{
    /// <summary>
    /// UI mode switch.
    /// false (default) — new full-screen "Локальный сервер" page (v1.2.0).
    /// true — legacy FloatingScreen panel (kept as fallback, user request).
    /// </summary>
    public static class UIConfig
    {
        public const bool UseLegacyFloatingPanel = false;

        /// <summary>
        /// BT-style join flow (v1.3.0): after "Подключиться по IP" succeeds the page
        /// auto-dismisses and returns the player to the vanilla multiplayer menu,
        /// where they enter the room code / press Quick Play — exactly like Beat
        /// Together hides its server list after a server is selected.
        /// false — v1.2.0 behavior: the page stays open, user presses "← Назад".
        /// </summary>
        public const bool UseBtStyleJoin = true;

        /// <summary>
        /// v2.0.0 "Local Together" MVP: vanilla-lobby integration — the mod tracks the
        /// vanilla lobby code (discovery beacons, P2P peer announcements) and resolves
        /// an entered party code to the matching host.
        /// v3.6.18: the legacy "IP:port in the lobby-code field" mode was removed
        /// (the vanilla enter-code field only accepts party codes).
        /// </summary>
        public const bool UseLocalTogetherLobby = true;

        /// <summary>
        /// v2.4.0 (Night Step 3): use host /song/&lt;hash&gt;/info route to
        /// override BeatmapByHash (Stage 2 — BeatSaver-independent downloads).
        /// ON (default) — the Harmony prefix on BeatSaver.BeatmapByHash fetches
        /// metadata from the host. OFF — bypass the prefix, use original BeatSaver.
        /// </summary>
        public const bool UseHostBeatmapInfo = true;

        /// <summary>
        /// v3 stage 7: show our own "Play on" server list (Local Together / Official
        /// Servers) on the multiplayer screen when the BeatTogether mod is NOT loaded.
        /// With Beat Together installed its own list is used (our entry is injected there).
        /// </summary>
        public const bool UseOwnServerList = true;

        /// <summary>
        /// v2.4.4 (Night Step 15d): diagnostic postfix on
        /// BeatTogether.UI.ServerSelectionController constructor to log the
        /// server selection tab state. ON — extra log lines, behaviour unchanged.
        /// </summary>
        public const bool UseTabDiagnostics = true;
    }

    /// <summary>
    /// Tiny static log hub so non-Zenject classes (the new page VC) can log
    /// through the IPA logger set up in Plugin.cs.
    /// </summary>
    public static class LogHub
    {
        public static IPA.Logging.Logger? Log;

        // v2.1.2: every line also goes to the mod-local log file
        // (Logs/MultiplayerLocalHost.log) for friend diagnostics.
        public static void Info(string message)
        {
            Log?.Info(message);
            Services.ModLog.Info(message);
        }

        public static void Warn(string message)
        {
            Log?.Warn(message);
            Services.ModLog.Warn(message);
        }

        public static void Error(string message)
        {
            Log?.Error(message);
            Services.ModLog.Error(message);
        }
    }
}
