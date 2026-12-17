using System;
using System.Collections.Concurrent;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.4.6: tracks whether a song source (peer IP) is considered unreachable.
    /// v3.6.18: failures are tracked PER IP — one dead peer must not disable P2P for
    /// every other participant of the lobby.
    /// </summary>
    static class HostRouteState
    {
        private static readonly ConcurrentDictionary<string, long> _downUntilTicks =
            new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Mark one source IP as down for the given duration.</summary>
        public static void MarkDown(string ip, TimeSpan duration)
        {
            if (string.IsNullOrEmpty(ip))
                return;
            _downUntilTicks[ip.Trim()] = DateTime.UtcNow.Ticks + duration.Ticks;
        }

        /// <summary>True while the given source IP is considered unreachable.</summary>
        public static bool IsDown(string ip)
        {
            if (string.IsNullOrEmpty(ip))
                return false;
            ip = ip.Trim();
            if (!_downUntilTicks.TryGetValue(ip, out var until))
                return false;
            if (DateTime.UtcNow.Ticks >= until)
            {
                _downUntilTicks.TryRemove(ip, out _);
                return false;
            }
            return true;
        }

        /// <summary>The source answered successfully — it is reachable again.</summary>
        public static void MarkUp(string ip)
        {
            if (string.IsNullOrEmpty(ip))
                return;
            _downUntilTicks.TryRemove(ip.Trim(), out _);
        }
    }
}
