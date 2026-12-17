using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MultiplayerLocalHost.Services
{
    /// <summary>v3 stage 2: info about the Radmin VPN interface.</summary>
    public sealed class RadminNetwork
    {
        public string InterfaceName = string.Empty;
        public string Ip = string.Empty;
        public string Mask = string.Empty;
        /// <summary>Subnet broadcast address of the Radmin interface (null when unknown).</summary>
        public string? Broadcast;
    }

    /// <summary>
    /// v3 stage 2: Radmin-only network detection.
    ///
    /// Finds the Radmin VPN virtual adapter (name contains "radmin", operational, not
    /// loopback) and returns its IPv4 address, mask and subnet broadcast.
    ///
    /// v3 invariant: NO fallbacks to LAN / loopback — when Radmin is absent everything
    /// that needs the network must fail explicitly instead of silently using another
    /// interface.
    /// </summary>
    public static class RadminAdapter
    {
        private static string? _lastLoggedIp;

        /// <summary>
        /// Returns the Radmin interface info, or null when Radmin VPN is not available.
        /// Logs only on state change (found / lost / changed).
        /// </summary>
        public static RadminNetwork? GetNetwork()
        {
            try
            {
                foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (iface.OperationalStatus != OperationalStatus.Up)
                        continue;
                    if (iface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;
                    if (iface.Name.IndexOf("radmin", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;

                        var ip = unicast.Address.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal))
                            continue; // APIPA

                        var net = new RadminNetwork
                        {
                            InterfaceName = iface.Name,
                            Ip = ip,
                        };

                        try
                        {
                            if (unicast.IPv4Mask != null)
                            {
                                net.Mask = unicast.IPv4Mask.ToString();
                                var maskBits = ToUInt32(unicast.IPv4Mask);
                                if (maskBits != 0)
                                {
                                    var addrBits = ToUInt32(unicast.Address);
                                    var broadcast = (addrBits & maskBits) | (~maskBits & 0xFFFFFFFFu);
                                    net.Broadcast = new IPAddress(new[]
                                    {
                                        (byte)(broadcast >> 24),
                                        (byte)(broadcast >> 16),
                                        (byte)(broadcast >> 8),
                                        (byte)broadcast,
                                    }).ToString();
                                }
                            }
                        }
                        catch
                        {
                            // mask/broadcast are optional — the IP alone is still usable
                        }

                        LogChangeIfNeeded(net.Ip, iface.Name);
                        return net;
                    }
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"RadminAdapter: network enumeration failed: {e.Message}");
            }

            LogChangeIfNeeded(null, null);
            return null;
        }

        /// <summary>Radmin IPv4 address, or null when Radmin VPN is not running.</summary>
        public static string? GetRadminIp() => GetNetwork()?.Ip;

        /// <summary>
        /// v3: the only address we announce to friends — the Radmin IP.
        /// Returns null when Radmin is absent (no LAN / loopback fallback in v3).
        /// </summary>
        public static string? GetAnnounceIp() => GetRadminIp();

        public static bool IsAvailable => GetRadminIp() != null;

        /// <summary>v3.6.7: true when the IPv4 address belongs to the current Radmin subnet.</summary>
        public static bool IsInRadminSubnet(IPAddress address)
        {
            try
            {
                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    if (!address.IsIPv4MappedToIPv6)
                        return false;
                    address = address.MapToIPv4();
                }
                if (address.AddressFamily != AddressFamily.InterNetwork)
                    return false;

                var net = GetNetwork();
                if (net == null || string.IsNullOrEmpty(net.Ip) || string.IsNullOrEmpty(net.Mask))
                    return false;
                if (!IPAddress.TryParse(net.Ip, out var radminAddr) ||
                    !IPAddress.TryParse(net.Mask, out var maskAddr))
                    return false;

                var a = address.GetAddressBytes();
                var r = radminAddr.GetAddressBytes();
                var m = maskAddr.GetAddressBytes();
                if (a.Length != 4 || r.Length != 4 || m.Length != 4)
                    return false;
                for (var i = 0; i < 4; i++)
                {
                    if ((a[i] & m[i]) != (r[i] & m[i]))
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static uint ToUInt32(IPAddress address)
        {
            var b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static void LogChangeIfNeeded(string? ip, string? ifaceName)
        {
            if (ip == _lastLoggedIp)
                return;

            if (ip == null)
            {
                ModLog.Error("RadminAdapter: Radmin VPN interface not found (Radmin VPN must be running; v3 uses Radmin only — no LAN/loopback fallback)");
            }
            else
            {
                var changed = _lastLoggedIp != null ? $" [changed from {_lastLoggedIp}]" : string.Empty;
                ModLog.Info($"RadminAdapter: Radmin IP = {ip} (adapter \"{ifaceName}\"){changed}");
            }
            _lastLoggedIp = ip;
        }
    }
}
