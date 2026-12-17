using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using MultiplayerLocalHost.Services;

namespace MultiplayerLocalHost.Patches
{
    /// <summary>
    /// v2.4.4 (Night Step 15d): postfix on
    /// BeatTogether.UI.ServerSelectionController constructor.
    ///
    /// v2.4.7: the postfix also fixes the "Playing on" server list (tile). Beat
    /// Together takes `_serverOptions` as a SNAPSHOT in its constructor
    /// (dumps/BeatTogether/UI/ServerSelectionController.cs:69:
    /// `_serverOptions = new(_serverRegistry.Servers);`). Our "Local Together (IP)"
    /// entry is registered later (AutoStart on the host, discovery ConnectTo on a
    /// joiner), so it never appears in that snapshot. SyncCore() appends missing
    /// registry entries (and drops stale ones) and raises
    /// OnPropertyChanged("server-options") — the same notification Beat Together
    /// itself uses in SyncTemporarySelectedServer().
    /// </summary>
    static class TabDiagnosticPatch
    {
        /// Cached type and constructor info, resolved once.
        private static Type? _controllerType;
        private static ConstructorInfo? _controllerCtor;

        // v2.4.7: live controller instance + main-thread context (captured in the ctor postfix).
        private static object? _controller;
        private static SynchronizationContext? _mainCtx;
        private static int _syncScheduled;

        /// <summary>v3 stage 1: true if the BeatTogether assembly is loaded at all.</summary>
        public static bool IsBeatTogetherLoaded()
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
        /// Resolve the controller type and its constructor.
        /// Returns true if both were found.
        /// </summary>
        public static bool TryResolve(out Type? type, out ConstructorInfo? ctor)
        {
            type = null;
            ctor = null;
            if (_controllerType != null && _controllerCtor != null)
            {
                type = _controllerType;
                ctor = _controllerCtor;
                return true;
            }
            try
            {
                // BeatTogether is loaded by IPA; try by full name first.
                var btAssembly = AppDomain.CurrentDomain.GetAssemblies();
                foreach (var asm in btAssembly)
                {
                    if (asm.GetName().Name == "BeatTogether")
                    {
                        _controllerType = asm.GetType("BeatTogether.UI.ServerSelectionController");
                        if (_controllerType != null)
                        {
                            // Constructor has 6 parameters (see ServerSelectionController.cs:53).
                            // Use 'object' for compile-time safety; resolved at runtime.
                            // Find constructor with the maximum number of parameters
                            // (the only public/internal constructor on ServerSelectionController).
                            var ctors = _controllerType.GetConstructors(
                                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                            _controllerCtor = ctors.OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
                            if (_controllerCtor != null)
                            {
                                var paramTypes = string.Join(", ",
                                    _controllerCtor.GetParameters().Select(p => p.ParameterType.FullName ?? p.ParameterType.Name));
                                ModLog.Info($"MLH tab diag: ctor params=[{paramTypes}]");
                            }
                        }
                        break;
                    }
                }
                type = _controllerType;
                ctor = _controllerCtor;
                return type != null && ctor != null;
            }
            catch (Exception e)
            {
                ModLog.Info($"MLH tab diag: resolve error {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// Harmony postfix on the ServerSelectionController constructor: keeps the
        /// controller reference, re-syncs the server list with the registry and
        /// (when UseTabDiagnostics is on) logs the tab state.
        /// </summary>
        public static void Postfix(object __instance)
        {
            try
            {
                _controller = __instance;
                _mainCtx = SynchronizationContext.Current;

                // v3 stage 2.5: hand the BT registry to the optional compatibility bridge.
                BeatTogetherBridge.OnControllerAttached(__instance);

                SyncCore(__instance, "ctor");

                if (UI.UIConfig.UseTabDiagnostics == false)
                    return;

                var inst = __instance;
                var instType = inst.GetType();

                // 1. _serverOptions — List<object>, extract names.
                var optionsField = instType.GetField("_serverOptions",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var optionsNames = string.Empty;
                if (optionsField?.GetValue(inst) is List<object> opts)
                {
                    var names = new List<string>();
                    foreach (var o in opts)
                    {
                        var serverName = o.GetType().GetProperty("ServerName")?.GetValue(o)?.ToString();
                        names.Add(serverName ?? o.ToString() ?? "<null>");
                    }
                    optionsNames = string.Join(", ", names);
                }

                // 2. _serverRegistry — ServerDetailsRegistry, log Servers count + names.
                var registryField = instType.GetField("_serverRegistry",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var registryInfo = string.Empty;
                if (registryField?.GetValue(inst) is object registry)
                {
                    var regType = registry.GetType();
                    var serversProp = regType.GetProperty("Servers");
                    var selectedProp = regType.GetProperty("SelectedServer");
                    var servers = serversProp?.GetValue(registry) as System.Collections.IList;
                    var selected = selectedProp?.GetValue(registry)?.ToString() ?? "<none>";
                    var srvCount = servers?.Count ?? -1;

                    // Build names list for registry.
                    var regNames = new List<string>();
                    if (servers != null)
                    {
                        foreach (var srv in servers)
                        {
                            var sn = srv.GetType().GetProperty("ServerName")?.GetValue(srv)?.ToString();
                            regNames.Add(sn ?? srv.ToString() ?? "<null>");
                        }
                    }
                    registryInfo = $"servers={srvCount} [{string.Join(", ", regNames)}] selected={selected}";
                }

                // 3. IsLocalServerActive from LocalHostManager.
                var isLocalActive = LocalHostManager.IsLocalServerActive;

                // 4. hasLocalEntry — check if our server name is in the list.
                bool hasLocalEntry = optionsNames.Contains("Local Together");

                ModLog.Info(
                    $"MLH tab diag: controller created options=[{optionsNames}] " +
                    $"registry=[{registryInfo}] isLocalActive={isLocalActive} " +
                    $"hasLocalEntry={hasLocalEntry}");
            }
            catch (Exception e)
            {
                // Never throw out — diagnostic only.
                ModLog.Warn($"MLH tab diag: postfix error {e.Message}");
            }
        }

        // ------------------------------------------------------------------
        // v2.4.7: "Playing on" tile sync
        // ------------------------------------------------------------------

        /// <summary>
        /// v2.4.7: called from the multiplayer DidActivate postfix (main thread).
        /// Adds servers that were registered after the controller snapshot.
        /// </summary>
        public static void SyncNow()
        {
            var c = _controller;
            if (c == null)
                return;
            try { SyncCore(c, "menu"); }
            catch (Exception e) { ModLog.Warn($"MLH tile sync error: {e.Message}"); }
        }

        /// <summary>
        /// v2.4.7: thread-safe sync request (may be called from the discovery or
        /// health-check thread). Marshals to the Unity main thread through the
        /// SynchronizationContext captured when the controller was constructed.
        /// </summary>
        public static void RequestSync()
        {
            if (_controller == null)
                return;
            var ctx = _mainCtx;
            if (ctx == null)
                return;
            if (Interlocked.Exchange(ref _syncScheduled, 1) == 1)
                return;
            try
            {
                ctx.Post(_ =>
                {
                    Interlocked.Exchange(ref _syncScheduled, 0);
                    var c = _controller;
                    if (c == null)
                        return;
                    try { SyncCore(c, "async"); }
                    catch (Exception e) { ModLog.Warn($"MLH tile sync error: {e.Message}"); }
                }, null);
            }
            catch (Exception e)
            {
                Interlocked.Exchange(ref _syncScheduled, 0);
                ModLog.Warn($"MLH tile sync post error: {e.Message}");
            }
        }

        /// <summary>
        /// v2.4.7: appends registry servers missing from `_serverOptions`, drops stale
        /// entries (keeps TemporaryServerDetails) and raises
        /// OnPropertyChanged("server-options") when the list changed.
        /// </summary>
        private static void SyncCore(object inst, string trigger)
        {
            var instType = inst.GetType();
            var optionsField = instType.GetField("_serverOptions",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (!(optionsField?.GetValue(inst) is List<object> opts))
                return;

            var registryField = instType.GetField("_serverRegistry",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var registry = registryField?.GetValue(inst);
            if (registry == null)
                return;

            var servers = registry.GetType().GetProperty("Servers")?.GetValue(registry) as System.Collections.IList;
            if (servers == null)
                return;

            var changed = false;
            var added = new List<string>();

            // 1. Append registry entries missing from the constructor snapshot.
            foreach (var srv in servers)
            {
                if (srv == null)
                    continue;
                if (ContainsReference(opts, srv))
                    continue;

                var name = ServerNameOf(srv);
                var sameName = false;
                foreach (var o in opts)
                {
                    if (o == null || string.IsNullOrEmpty(name))
                        continue;
                    if (ServerNameOf(o) == name)
                    {
                        sameName = true;
                        break;
                    }
                }
                if (sameName)
                    continue;

                opts.Add(srv);
                added.Add(name ?? "<null>");
                changed = true;
            }

            // 2. Drop entries that are no longer in the registry (keep temporary ones).
            for (var i = opts.Count - 1; i >= 0; i--)
            {
                var o = opts[i];
                if (o == null)
                    continue;
                if (o.GetType().Name.IndexOf("Temporary", StringComparison.Ordinal) >= 0)
                    continue;
                if (ContainsReference(servers, o))
                    continue;
                opts.RemoveAt(i);
                changed = true;
            }

            // 3. v3.2.2: keep the tile order identical to the registry order
            //    (config servers -> added servers -> Official Servers), so our
            //    "Local Together (IP)" sits BEFORE "Official Servers".
            if (opts.Count > 1)
            {
                var desired = new List<object>(opts.Count);
                foreach (var srv in servers)
                {
                    if (srv == null)
                        continue;
                    if (!ContainsReference(opts, srv))
                        continue;
                    if (ContainsReference(desired, srv))
                        continue;
                    desired.Add(srv);
                }
                foreach (var o in opts)
                {
                    if (!ContainsReference(desired, o))
                        desired.Add(o);
                }
                var same = desired.Count == opts.Count;
                if (same)
                {
                    for (var i = 0; i < opts.Count; i++)
                    {
                        if (!ReferenceEquals(opts[i], desired[i]))
                        {
                            same = false;
                            break;
                        }
                    }
                }
                if (!same)
                {
                    opts.Clear();
                    opts.AddRange(desired);
                    changed = true;
                }
            }

            if (!changed)
                return;

            // BSML binds the options list by REFERENCE: ListSettingHandler assigns the
            // same List instance to ListSetting.Values (`listSetting.Values = value2
            // .GetValueAs<IList>()`), and field bindings are not tracked by NotifyUpdater.
            // So the list content is updated in place; what is missing is a refresh.
            // Beat Together refreshes by calling OnPropertyChanged(nameof(_serverValue))
            // (SyncSelectedServer line 133) -> ListSetting.ReceiveValue() -> UpdateState().
            // Do the same: direct ReceiveValue() on the ListSetting, with the
            // BT-style PropertyChanged calls as a fallback.
            var refreshed = false;
            try
            {
                var listField = instType.GetField("_serverList",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var list = listField?.GetValue(inst);
                var receive = list?.GetType().GetMethod("ReceiveValue",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (list != null && receive != null)
                {
                    receive.Invoke(list, null);
                    refreshed = true;
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"MLH tile sync: ReceiveValue failed: {e.Message}");
            }

            var onProp = instType.GetMethod("OnPropertyChanged",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            try { onProp?.Invoke(inst, new object[] { "server-options" }); } catch { /* no-op for fields */ }
            if (!refreshed)
            {
                try { onProp?.Invoke(inst, new object[] { "_serverValue" }); } catch { /* best effort */ }
            }

            ModLog.Info($"MLH tile sync ({trigger}): added=[{string.Join(", ", added)}] " +
                        $"options=[{OptionsNames(opts)}] refreshed={refreshed}");
        }

        private static bool ContainsReference(System.Collections.IEnumerable items, object value)
        {
            foreach (var item in items)
            {
                if (ReferenceEquals(item, value))
                    return true;
            }
            return false;
        }

        private static string? ServerNameOf(object o)
        {
            try { return o.GetType().GetProperty("ServerName")?.GetValue(o)?.ToString(); }
            catch { return null; }
        }

        private static string OptionsNames(List<object> opts)
        {
            var names = new List<string>();
            foreach (var o in opts)
                names.Add(o == null ? "<null>" : (ServerNameOf(o) ?? o.ToString() ?? "<null>"));
            return string.Join(", ", names);
        }

        /// <summary>v2.4.7: names currently in the controller's `_serverOptions` (for logs).</summary>
        public static string OptionsDesc()
        {
            var c = _controller;
            if (c == null)
                return "<no controller>";
            try
            {
                var f = c.GetType().GetField("_serverOptions", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f?.GetValue(c) is List<object> opts)
                    return OptionsNames(opts);
            }
            catch (Exception e)
            {
                return $"<error: {e.Message}>";
            }
            return "<null>";
        }
    }
}
        
