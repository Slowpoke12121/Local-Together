using System;
using System.Threading;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v2.4.6: tracks whether the host's song server is considered down.
    /// Used to skip network requests when the host is unreachable.
    /// Uses Interlocked for long (volatile is not allowed on long in C#).
    /// </summary>
    static class HostRouteState
    {
        private static long _untilTicks;

        /// <summary>Mark host as down for the given duration.</summary>
        public static void MarkDown(TimeSpan duration)
        {
            Interlocked.Exchange(ref _untilTicks, DateTime.UtcNow.Ticks + duration.Ticks);
        }

        /// <summary>True while the host is considered unreachable.</summary>
        public static bool IsDown
        {
            get
            {
                return DateTime.UtcNow.Ticks < Interlocked.Read(ref _untilTicks);
            }
        }

        /// <summary>Reset: host is considered reachable again.</summary>
        public static void MarkUp()
        {
            Interlocked.Exchange(ref _untilTicks, 0);
        }
    }
}
