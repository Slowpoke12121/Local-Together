using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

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

        /// <summary>
        /// v3.6.21: ServerName currently selected inside the BeatTogether registry
        /// (null when BeatTogether is absent or no registry is attached).
        /// </summary>
        public static string? GetSelectedServerName()
        {
            try
            {
                object? reg;
                lock (_lock) { reg = _registry; }
                if (reg == null)
                    return null;
                var regType = reg.GetType();
                var sel = regType.GetProperty("SelectedServer")?.GetValue(reg)
                    ?? regType.GetField("SelectedServer",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(reg);
                if (sel == null)
                    return null;
                return sel.GetType().GetProperty("ServerName")?.GetValue(sel) as string;
            }
            catch { return null; }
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
                // v3.6.18: remember the main-thread context for marshalling registry mutations.
                try { _mainCtx = SynchronizationContext.Current ?? _mainCtx; } catch { /* ignore */ }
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
        /// v3.6.17: legacy entry point - now just syncs the BT registry with our catalog.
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
                SyncFromCatalog();
            }
            catch (Exception e)
            {
                ModLog.Warn($"BT bridge: ensure registered error: {e.Message}");
            }
        }

        // v3.6.18: the BT registry list is mutated by us and read by the BT UI on the main thread.
        // SyncFromCatalog may be called from the UDP listener / SelfHeal / health-check threads,
        // so all mutations are marshalled to the main thread through the context captured when the
        // BT controller was attached (main thread).
        private static SynchronizationContext? _mainCtx;
        private static int _syncPosted;

        /// <summary>
        /// v3.6.17: mirrors our ServerCatalog "Local Together" entries into the BeatTogether
        /// registry: generic "Local Together" when we are not hosting / no host known,
        /// "Local Together (Nick)" entries for live hosts, stale entries removed.
        /// </summary>
        public static void SyncFromCatalog()
        {
            if (TryMarshalToMain(SyncFromCatalogCore, "sync"))
                return;
            if (_mainCtx == null)
                return; // never mutate the BT registry from a worker thread; the next main-thread sync applies the catalog
            SyncFromCatalogCore();
        }

        private static void SyncFromCatalogCore()
        {
            try
            {
                object? reg;
                lock (_lock) { reg = _registry; }
                if (reg == null)
                    return;
                var catalog = ServerCatalog.Instance;
                if (catalog == null)
                    return;
                var regType = reg.GetType();
                var sdType = FindServerDetailsType();
                if (sdType == null)
                    return;

                var ownIp = RadminAdapter.GetAnnounceIp();
                var desired = new List<(string Name, string ApiUrl, string StatusUri)>();
                var hasOwn = false;
                foreach (var s in catalog.Servers)
                {
                    if (s.Kind != ServerKind.LocalTogether || string.IsNullOrEmpty(s.ApiUrl))
                        continue;
                    desired.Add((s.Name, s.ApiUrl, s.StatusUri));
                    if (!string.IsNullOrEmpty(ownIp) &&
                        s.ApiUrl.IndexOf(ownIp, StringComparison.OrdinalIgnoreCase) >= 0)
                        hasOwn = true;
                }
                if (!hasOwn && !string.IsNullOrEmpty(ownIp))
                {
                    var url = $"http://{ownIp}:{LocalHostManager.ApiPort}";
                    desired.Insert(0, (ServerCatalog.GenericLocalServerName, url, url + "/status"));
                }

                // 1) remove stale entries of ours (name starts with "Local Together")
                var existing = new List<object>();
                var servers = regType.GetProperty("Servers")?.GetValue(reg) as System.Collections.IEnumerable;
                if (servers != null)
                {
                    foreach (var o in servers)
                        if (o != null) existing.Add(o);
                }
                var selectedName = string.Empty;
                try
                {
                    var sel = regType.GetProperty("SelectedServer")?.GetValue(reg);
                    selectedName = sel?.GetType().GetProperty("ServerName")?.GetValue(sel) as string ?? string.Empty;
                }
                catch { /* optional */ }

                foreach (var e in existing)
                {
                    var nm = e.GetType().GetProperty("ServerName")?.GetValue(e) as string ?? string.Empty;
                    if (!nm.StartsWith("Local Together", StringComparison.Ordinal))
                        continue;
                    var url = e.GetType().GetProperty("ApiUrl")?.GetValue(e) as string ?? string.Empty;
                    var wanted = false;
                    foreach (var d in desired)
                    {
                        if (string.Equals(d.ApiUrl, url, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(d.Name, nm, StringComparison.Ordinal))
                        {
                            wanted = true;
                            break;
                        }
                    }
                    if (wanted)
                        continue;
                    if (RemoveFromRegistry(reg, regType, e))
                        ModLog.Info($"BT bridge: removed \"{nm}\" from BeatTogether server registry");
                    if (string.Equals(selectedName, nm, StringComparison.Ordinal))
                        SelectOfficial();
                }

                ApplyDesiredEntries(reg, regType, sdType, desired);
                Patches.TabDiagnosticPatch.RequestSync();
            }
            catch (Exception e)
            {
                ModLog.Warn($"BT bridge: sync error: {e.Message}");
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
            if (string.IsNullOrEmpty(apiUrl))
            {
                // v3.6.17: generic "Local Together" placeholder has no URL yet - just sync names.
                SyncFromCatalog();
                return;
            }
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
            if (TryMarshalToMain(SelectOfficialCore, "select-official"))
                return;
            if (_mainCtx == null)
                return; // never mutate the BT registry from a worker thread
            SelectOfficialCore();
        }

        private static void SelectOfficialCore()
        {
            try
            {
                object? reg;
                lock (_lock) { reg = _registry; }
                if (reg == null)
                    return;

                var regType = reg.GetType();
                // v3.6.19: BeatTogether declares OfficialServer as a public READONLY FIELD, not a
                // property — the old GetProperty() returned null, so SelectOfficial() was a silent
                // no-op and BeatTogether kept its stored "Local Together (Nick)" selection, which it
                // re-applied on every menu open (stale tile + override to a dead host).
                object? official = regType.GetProperty("OfficialServer",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(reg)
                    ?? regType.GetField("OfficialServer",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(reg);
                if (official != null)
                {
                    regType.GetMethod("SetSelectedServer")?.Invoke(reg, new[] { official });
                    ModLog.Info("BT bridge: selected official server in BeatTogether registry");
                }
                else
                {
                    ModLog.Warn("BT bridge: official server entry not found in BeatTogether registry");
                }
                Patches.TabDiagnosticPatch.RequestSync();
            }
            catch (Exception e)
            {
                ModLog.Warn($"BT bridge: select official error: {e.Message}");
            }
        }

        /// <summary>
        /// v3.6.18: returns true when the caller must NOT run the action here (it was queued to
        /// the main thread, or no main-thread context exists yet). Registry mutations may only
        /// happen on the Unity main thread.
        /// </summary>
        private static bool TryMarshalToMain(Action action, string what)
        {
            var ctx = _mainCtx;
            if (ctx == null)
                return false; // caller checks _mainCtx and skips
            if (ReferenceEquals(SynchronizationContext.Current, ctx))
                return false; // already on the main thread
            if (Interlocked.Exchange(ref _syncPosted, 1) == 1)
                return true; // a sync is already queued
            try
            {
                ctx.Post(_ =>
                {
                    try
                    {
                        // The queue flag is reset before the body, so a state change made
                        // during the sync schedules a fresh (coalesced) sync with latest state.
                        Interlocked.Exchange(ref _syncPosted, 0);
                        action();
                    }
                    catch (Exception e)
                    {
                        // a queued callback must never surface as an unhandled exception on the
                        // Unity main thread (e.g. during controller replacement/shutdown)
                        ModLog.Warn($"BT bridge: queued {what} error: {e.Message}");
                    }
                }, null);
            }
            catch
            {
                Interlocked.Exchange(ref _syncPosted, 0);
            }
            return true;
        }

        private static void ApplyDesiredEntries(object reg, Type regType, Type sdType,
            List<(string Name, string ApiUrl, string StatusUri)> desired)
        {
            foreach (var d in desired)
            {
                var found = FindByApiUrl(reg, regType, d.ApiUrl) ?? FindByName(reg, regType, d.Name);
                if (found == null)
                {
                    found = Activator.CreateInstance(sdType);
                    if (found == null)
                        continue;
                    SetProp(found, "ServerName", d.Name);
                    SetProp(found, "ApiUrl", d.ApiUrl);
                    SetProp(found, "StatusUri", d.StatusUri);
                    SetProp(found, "MaxPartySize", 30);
                    SetProp(found, "DisableSsl", true);
                    try
                    {
                        regType.GetMethod("AddServer")?.Invoke(reg, new[] { found });
                        ModLog.Info($"BT bridge: added \"{d.Name}\" to BeatTogether server registry");
                    }
                    catch (Exception e)
                    {
                        var inner = e is TargetInvocationException tie ? tie.InnerException : e;
                        ModLog.Warn($"BT bridge: AddServer failed: {inner?.Message ?? e.Message}");
                    }
                    continue;
                }

                var curName = found.GetType().GetProperty("ServerName")?.GetValue(found) as string ?? string.Empty;
                if (!string.Equals(curName, d.Name, StringComparison.Ordinal))
                {
                    // rename must not collide with another entry that already has the target name
                    var same = FindByName(reg, regType, d.Name);
                    if (same != null && !ReferenceEquals(same, found))
                    {
                        if (RemoveFromRegistry(reg, regType, same))
                            ModLog.Info($"BT bridge: removed duplicate \"{d.Name}\" from BeatTogether server registry");
                    }
                    SetProp(found, "ServerName", d.Name);
                    ModLog.Info($"BT bridge: renamed \"{curName}\" -> \"{d.Name}\"");
                }
                SetProp(found, "StatusUri", d.StatusUri);
            }
        }

        private static bool RemoveFromRegistry(object reg, Type regType, object entry)
        {
            try
            {
                var f = regType.GetField("_servers", BindingFlags.Instance | BindingFlags.NonPublic);
                var list = f?.GetValue(reg) as System.Collections.IList;
                if (list == null)
                    return false;
                var entryName = entry.GetType().GetProperty("ServerName")?.GetValue(entry) as string ?? string.Empty;
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    var item = list[i];
                    if (ReferenceEquals(item, entry))
                    {
                        list.RemoveAt(i);
                        return true;
                    }
                    var itemName = item?.GetType().GetProperty("ServerName")?.GetValue(item) as string ?? string.Empty;
                    if (string.Equals(itemName, entryName, StringComparison.Ordinal))
                    {
                        list.RemoveAt(i);
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static void ApplyPending()
        {
            if (TryMarshalToMain(ApplyPendingCore, "apply-pending"))
                return;
            if (_mainCtx == null)
                return; // never mutate the BT registry from a worker thread (pending is kept for the next main-thread call)
            ApplyPendingCore();
        }

        private static void ApplyPendingCore()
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
