using System;
using System.Reflection;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v3 stage 2.5: optional compatibility bridge to the BeatTogether mod's server list.
    ///
    /// No compile-time dependency: works via reflection only when the BeatTogether
    /// assembly is loaded. Keeps the BT "Play on" tile and BT's own UI selecting our
    /// "Local Together (IP)" entry until our own server list (v3 stage 7) replaces it.
    /// Without BeatTogether every method here is a no-op.
    /// </summary>
    public static class BeatTogetherBridge
    {
        private static readonly object _lock = new object();
        private static object? _registry;   // BeatTogether.Registries.ServerDetailsRegistry
        private static PendingServer? _pending;

        private sealed class PendingServer
        {
            public string Name = string.Empty;
            public string ApiUrl = string.Empty;
            public string StatusUri = string.Empty;
            public int MaxPartySize = 5;
            public bool DisableSsl = true;
            public bool Select;
        }

        public static bool IsLoaded()
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "BeatTogether")
                        return true;
                }
            }
            catch { /* ignore */ }
            return false;
        }

        /// <summary>Called by the BT controller ctor postfix (main thread, BT present).</summary>
        internal static void OnControllerAttached(object controller)
        {
            try
            {
                var f = controller.GetType().GetField("_serverRegistry",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var reg = f?.GetValue(controller);
                if (reg == null)
                    return;
                lock (_lock) { _registry = reg; }
                ApplyPending();
                EnsureLocalRegistered();
            }
            catch (Exception e)
            {
                ModLog.Warn($"BT bridge: attach error: {e.Message}");
            }
        }

        /// <summary>
        /// v3.2.1: adds our "Local Together (IP)" entry to the BT list without selecting it,
        /// so the tile is visible from boot (selection happens on Create Server / ConnectTo).
        /// </summary>
        public static void EnsureLocalRegistered()
        {
            try
            {
                lock (_lock)
                {
                    if (_pending != null)
                        return;
                }
                var mgr = LocalHostManager.Instance;
                if (mgr == null)
                    return;
                var ip = RadminAdapter.GetAnnounceIp();
                if (ip == null)
                    return;
                var apiUrl = $"http://{ip}:{LocalHostManager.ApiPort}";
                var ownName = Discovery.GetLocalDisplayName();
                var tag = string.IsNullOrEmpty(ownName) ? ip : ownName;
                RegisterLocal(ServerCatalog.LocalServerNamePrefix + tag + ")", apiUrl,
                    apiUrl + "/status", 30, true);
            }
            catch (Exception e)
            {
                ModLog.Warn($"BT bridge: ensure registered error: {e.Message}");
            }
        }

        /// <summary>v3.2.1: register in the BT registry only (no selection).</summary>
        public static void RegisterLocal(string name, string apiUrl, string statusUri, int maxPartySize, bool disableSsl)
        {
            lock (_lock)
            {
                _pending = new PendingServer
                {
                    Name = name,
                    ApiUrl = apiUrl,
                    StatusUri = statusUri,
                    MaxPartySize = maxPartySize,
                    DisableSsl = disableSsl,
                    Select = false,
                };
            }
            ApplyPending();
        }

        /// <summary>LocalHostManager: our local server became the selected one.</summary>
        public static void SelectLocal(string name, string apiUrl, string statusUri, int maxPartySize, bool disableSsl)
        {
            lock (_lock)
            {
                _pending = new PendingServer
                {
                    Name = name,
                    ApiUrl = apiUrl,
                    StatusUri = statusUri,
                    MaxPartySize = maxPartySize,
                    DisableSsl = disableSsl,
                    Select = true,
                };
            }
            ApplyPending();
        }

        /// <summary>LocalHostManager: local server stopped, official server restored.</summary>
        public static void SelectOfficial()
        {
            lock (_lock) { _pending = null; }
            try
            {
                object? reg;
                lock (_lock) { reg = _registry; }
                if (reg == null)
                    return;

                var regType = reg.GetType();
                var official = regType.GetProperty("OfficialServer")?.GetValue(reg);
                if (official != null)
                    regType.GetMethod("SetSelectedServer")?.Invoke(reg, new[] { official });
                Patches.TabDiagnosticPatch.RequestSync();
            }
            catch (Exception e)
            {
                ModLog.Warn($"BT bridge: select official error: {e.Message}");
            }
        }

        private static void ApplyPending()
        {
            try
            {
                object? reg;
                PendingServer? p;
                lock (_lock)
                {
                    reg = _registry;
                    p = _pending;
                }
                if (reg == null || p == null)
                    return;

                var regType = reg.GetType();
                var sdType = FindServerDetailsType();
                if (sdType == null)
                    return;

                object? found = FindByApiUrl(reg, regType, p.ApiUrl) ?? FindByName(reg, regType, p.Name);

                if (found == null)
                {
                    found = Activator.CreateInstance(sdType);
                    if (found == null)
                        return;
                    SetProp(found, "ServerName", p.Name);
                    SetProp(found, "ApiUrl", p.ApiUrl);
                    SetProp(found, "StatusUri", p.StatusUri);
                    SetProp(found, "MaxPartySize", p.MaxPartySize);
                    SetProp(found, "DisableSsl", p.DisableSsl);
                    try
                    {
                        regType.GetMethod("AddServer")?.Invoke(reg, new[] { found });
                        ModLog.Info($"BT bridge: added \"{p.Name}\" to BeatTogether server registry");
                    }
                    catch (Exception e)
                    {
                        var inner = e is TargetInvocationException tie ? tie.InnerException : e;
                        ModLog.Warn($"BT bridge: AddServer failed: {inner?.Message ?? e.Message}");
                        found = FindByName(reg, regType, p.Name);
                        if (found == null)
                            return;
                    }
                }

                if (found != null)
                {
                    try
                    {
                        var curName = found.GetType().GetProperty("ServerName")?.GetValue(found) as string;
                        if (!string.Equals(curName, p.Name, StringComparison.Ordinal))
                        {
                            SetProp(found, "ServerName", p.Name);
                            ModLog.Info($"BT bridge: renamed \"{curName}\" -> \"{p.Name}\"");
                        }
                    }
                    catch { /* ignore */ }
                }

                if (p.Select)
                {
                    try
                    {
                        regType.GetMethod("SetSelectedServer")?.Invoke(reg, new[] { found });
                        ModLog.Info($"BT bridge: selected \"{p.Name}\" in BeatTogether registry");
                    }
                    catch (Exception e)
                    {
                        ModLog.Warn($"BT bridge: SetSelectedServer error: {e.Message}");
                    }
                }

                // refresh the BT "Playing on" list (snapshot taken in the controller ctor)
                Patches.TabDiagnosticPatch.RequestSync();
            }
            catch (Exception e)
            {
                ModLog.Warn($"BT bridge: apply error: {e.Message}");
            }
        }

        private static Type? FindServerDetailsType()
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name != "BeatTogether")
                        continue;
                    return asm.GetType("BeatTogether.Models.ServerDetails");
                }
            }
            catch { /* ignore */ }
            return null;
        }

        private static object? FindByApiUrl(object reg, Type regType, string apiUrl)
        {
            try
            {
                var servers = regType.GetProperty("Servers")?.GetValue(reg) as System.Collections.IEnumerable;
                if (servers == null)
                    return null;
                foreach (var s in servers)
                {
                    var url = s?.GetType().GetProperty("ApiUrl")?.GetValue(s) as string;
                    if (string.Equals(url, apiUrl, StringComparison.OrdinalIgnoreCase))
                        return s;
                }
            }
            catch { /* ignore */ }
            return null;
        }

        private static object? FindByName(object reg, Type regType, string name)
        {
            try
            {
                var servers = regType.GetProperty("Servers")?.GetValue(reg) as System.Collections.IEnumerable;
                if (servers == null)
                    return null;
                foreach (var s in servers)
                {
                    var n = s?.GetType().GetProperty("ServerName")?.GetValue(s) as string;
                    if (string.Equals(n, name, StringComparison.Ordinal))
                        return s;
                }
            }
            catch { /* ignore */ }
            return null;
        }

        private static void SetProp(object o, string name, object value)
        {
            try { o.GetType().GetProperty(name)?.SetValue(o, value); } catch { /* ignore */ }
        }
    }
}
