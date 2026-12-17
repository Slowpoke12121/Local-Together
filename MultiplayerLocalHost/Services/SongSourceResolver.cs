using System;
using System.Collections.Generic;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v3 stage 5 (P2P song transfer): builds the ordered list of peers that may
    /// serve a song. ANY lobby participant who has the map is a valid source —
    /// the host is only the first candidate, not the only one.
    ///
    /// Candidates: the host (HostIp, if not ourselves) + every peer that announces
    /// itself with the SAME lobby code over Radmin UDP (Discovery "LT_PEER").
    /// </summary>
    public static class SongSourceResolver
    {
        /// <summary>v3.6.18: true while the player is in a lobby (join/leave patches set/clear the code).</summary>
        public static bool IsInLobby
        {
            get
            {
                try { return !string.IsNullOrEmpty(Discovery.LobbyCode); }
                catch { return false; }
            }
        }

        /// <summary>Candidate IPs in priority order (host first), own IP excluded.</summary>
        public static List<string> GetCandidateIps()
        {
            var list = new List<string>();
            string? own;
            try { own = RadminAdapter.GetRadminIp(); }
            catch { own = null; }

            void Add(string? ip)
            {
                if (string.IsNullOrEmpty(ip))
                    return;
                ip = ip.Trim();
                if (ip.Length == 0)
                    return;
                if (own != null && string.Equals(ip, own, StringComparison.OrdinalIgnoreCase))
                    return;
                if (list.Contains(ip))
                    return;
                list.Add(ip);
            }

            // 1. host (joiner side) — only while the host keeps announcing itself (v3.6.18:
            //    a dead host IP must never be a source: it used to cost the game a TCP timeout
            //    on every BeatmapByHash/DownloadZIP from other mods).
            try
            {
                var host = LocalHostManager.HostIp;
                if (!string.IsNullOrEmpty(host) && Discovery.IsHostAlive(host))
                    Add(host);
            }
            catch { /* ignore */ }

            // 2. peers in the same lobby (every player, host included)
            try
            {
                var code = Discovery.LobbyCode;
                if (!string.IsNullOrEmpty(code))
                {
                    foreach (var ip in Discovery.GetPeerIps(code))
                        Add(ip);
                }
            }
            catch { /* ignore */ }

            return list;
        }

        /// <summary>True when our mod's server is the active multiplayer target.</summary>
        public static bool IsLocalRouteActive()
        {
            var mgr = LocalHostManager.Instance;
            if (mgr == null)
                return false;
            return mgr.IsLocalSelectionActive() || LocalHostManager.IsLocalTogetherOverrideActive();
        }
    }
}
