using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BeatSaberMarkupLanguage;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.Components.Settings;
using BeatSaberMarkupLanguage.FloatingScreen;
using HMUI;
using IPA.Utilities;
using MultiplayerLocalHost.Services;
using SiraUtil.Logging;
using UnityEngine;
using Zenject;

namespace MultiplayerLocalHost.UI
{
    /// <summary>
    /// v3.6.13: own "Playing on" server list when BeatTogether is NOT installed.
    /// Built like BeatTogether's ServerSelectionController, but the entries come from
    /// our ServerCatalog: every "Local Together (HostName)" entry first (own server
    /// and discovered hosts), "Official Servers" last. Default selection when entering
    /// the multiplayer screen is a live Local Together host if one exists.
    /// </summary>
    public class ServerListPanelController : IInitializable, INotifyPropertyChanged
    {
        public const string ResourcePath = "MultiplayerLocalHost.UI.ServerListPanel.bsml";

        public static ServerListPanelController? Instance { get; private set; }

        private FloatingScreen _screen = null!;
        private readonly LocalHostManager _manager;
        private readonly ServerCatalog _catalog;
        private readonly SiraLog _logger;
        private MultiplayerModeSelectionFlowCoordinator _flow = null!;
        private bool _globalInteraction = true;
        private SynchronizationContext? _mainCtx;
        private int _refreshQueued;
        private bool _firstActivation = true;

        [UIComponent("server-list")] private ListSetting _serverList = null!;

        // One list instance for the whole lifetime: ListSetting.Values holds its reference
        // (BSML ListSettingHandler), so the list is mutated in place and then re-synced.
        private readonly List<object> _serverOptions = new List<object>();

        [UIValue("server-options")]
        private List<object> ServerOptions => _serverOptions;

        [UIValue("server")]
        private ServerEntry? ServerValue
        {
            get => _catalog.Selected;
            set => ApplySelectedServer(value);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        public ServerListPanelController(LocalHostManager manager, ServerCatalog catalog, SiraLog logger)
        {
            _manager = manager;
            _catalog = catalog;
            _logger = logger;
            Instance = this;
        }

        private static bool ShouldUseOwnPanel =>
            UIConfig.UseOwnServerList && !Services.BeatTogetherBridge.IsLoaded();

        public void Initialize()
        {
            try
            {
                _mainCtx = SynchronizationContext.Current ?? _mainCtx;
                _catalog.SelectionChanged += ScheduleRefresh;
                _catalog.ServersChanged += ScheduleRefresh;
                if (!ShouldUseOwnPanel)
                    return;
                EnsureCreated();
                RefreshFromCatalog();
            }
            catch (Exception e)
            {
                _logger.Warn($"ServerListPanelController.Initialize error: {e.Message}");
            }
        }

        private void EnsureCreated()
        {
            if (_screen != null)
                return;
            try
            {
                // Same creation call as BeatTogether's ServerSelectionController.
                _screen = FloatingScreen.CreateFloatingScreen(
                    new Vector2(90, 90), false, new Vector3(0f, 3f, 4.35f),
                    new Quaternion(0f, 0f, 0f, 0f));
                BSMLParser.Instance.Parse(
                    Utilities.GetResourceContent(Assembly.GetExecutingAssembly(), ResourcePath),
                    _screen.gameObject, this);
                try
                {
                    (_serverList.gameObject.transform.GetChild(1) as RectTransform)!.sizeDelta = new Vector2(60, 0);
                }
                catch { /* layout tweak is best effort */ }
                try
                {
                    var curved = _screen.GetComponent<CurvedCanvasSettings>();
                    if (curved != null)
                        curved.SetRadius(140f);
                }
                catch { /* best effort */ }
                _screen.gameObject.SetActive(false);
                _logger.Info("ServerListPanelController screen created");
            }
            catch (Exception e)
            {
                _screen = null!;
                _logger.Warn($"ServerListPanelController.EnsureCreated error: {e.Message}");
            }
        }

        /// <summary>
        /// Local Together first (generic "Local Together" placeholder, then every discovered/own
        /// "Local Together (HostName)" entry), Official Servers last.
        /// </summary>
        private void RebuildOptions()
        {
            try
            {
                _catalog.EnsureGenericLocalEntry();
                var servers = _catalog.Servers;
                _serverOptions.Clear();
                for (var i = 0; i < servers.Count; i++)
                {
                    var s = servers[i];
                    if (s.Kind == ServerKind.LocalTogether && string.IsNullOrEmpty(s.ApiUrl))
                        _serverOptions.Add(s); // generic placeholder first
                }
                for (var i = 0; i < servers.Count; i++)
                {
                    var s = servers[i];
                    if (s.Kind == ServerKind.LocalTogether && !string.IsNullOrEmpty(s.ApiUrl))
                        _serverOptions.Add(s); // concrete hosts (Local Together (Nick))
                }
                for (var i = 0; i < servers.Count; i++)
                {
                    var s = servers[i];
                    if (s.IsOfficial)
                        _serverOptions.Add(s); // Official Servers last
                }
            }
            catch { /* UI list must never throw */ }
        }

        /// <summary>Rebuilds options in place and re-syncs the ListSetting (index, text, arrows).</summary>
        private void RefreshFromCatalog()
        {
            if (_screen == null)
                return;
            RebuildOptions();
            if (_serverList != null)
            {
                try
                {
                    _serverList.Values = _serverOptions;
                    _serverList.ReceiveValue();
                }
                catch (Exception e)
                {
                    _logger.Warn($"ServerListPanelController list refresh error: {e.Message}");
                }
            }
            RefreshInteractable();
        }

        /// <summary>Safe from any thread: a background catalog/discovery change is posted to the main thread.</summary>
        private void ScheduleRefresh()
        {
            var ctx = _mainCtx;
            if (ctx == null)
            {
                try { RefreshFromCatalog(); } catch { /* never throw from UI */ }
                return;
            }
            if (Interlocked.Exchange(ref _refreshQueued, 1) == 1)
                return;
            try
            {
                ctx.Post(_ =>
                {
                    Interlocked.Exchange(ref _refreshQueued, 0);
                    try { RefreshFromCatalog(); }
                    catch (Exception e) { _logger.Warn($"ServerListPanelController refresh error: {e.Message}"); }
                }, null);
            }
            catch
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
            }
        }

        private void ApplySelectedServer(ServerEntry? entry)
        {
            try
            {
                if (entry == null)
                    return;
                var current = _catalog.Selected;
                if (current != null && (ReferenceEquals(current, entry) ||
                    (current.IsOfficial == entry.IsOfficial &&
                     string.Equals(current.ApiUrl ?? string.Empty, entry.ApiUrl ?? string.Empty, StringComparison.OrdinalIgnoreCase))))
                    return; // same selection - nothing to apply (no ping-pong)

                if (entry.IsOfficial)
                    _manager.SelectOfficialFromUi();
                else
                    _manager.SelectServerFromUi(entry);
            }
            catch (Exception e)
            {
                ModLog.Warn($"ServerListPanelController select error: {e.Message}");
            }
            // keep the visible value in sync with the real selection (a failed switch snaps back)
            ScheduleRefresh();
        }


        /// <summary>DidActivate hook: default Local Together selection + refresh (no screen creation here).</summary>
        public void OnFlowActivated(MultiplayerModeSelectionFlowCoordinator flow)
        {
            try
            {
                _flow = flow;
                _mainCtx = SynchronizationContext.Current ?? _mainCtx;
                if (!ShouldUseOwnPanel)
                    return;
                try { _manager.WarmUpServerInstall(); } catch { /* best effort */ }
                try
                {
                    if (_manager.EnsureDefaultLocalSelection())
                        _logger.Info("ServerListPanel: default selection = Local Together");
                }
                catch (Exception e)
                {
                    _logger.Warn($"ServerListPanelController default selection error: {e.Message}");
                }
                // v3.6.15: like BeatTogether - first activation is shown by TopViewControllerWillChange,
                // any later activation (e.g. coming back from a lobby) must show the panel again.
                if (!_firstActivation && _screen != null)
                {
                    _screen.gameObject.SetActive(true);
                    Reposition(flow, null, flow.topViewController);
                }
                _firstActivation = false;
                RefreshFromCatalog();
            }
            catch (Exception e)
            {
                _logger.Warn($"ServerListPanelController.OnFlowActivated error: {e.Message}");
            }
        }

        /// <summary>
        /// TopViewControllerWillChange: same anchoring/scale as BeatTogether's
        /// ServerSelectionController.TopViewControllerWillChange.
        /// </summary>
        public void Reposition(MultiplayerModeSelectionFlowCoordinator flow, ViewController? oldViewController, ViewController? newViewController)
        {
            try
            {
                _flow = flow;
                _mainCtx = SynchronizationContext.Current ?? _mainCtx;
                if (!ShouldUseOwnPanel)
                {
                    HidePanel();
                    return;
                }
                if (_screen == null)
                    EnsureCreated();
                var anchor = oldViewController != null ? oldViewController : newViewController;
                if (_screen == null || anchor == null)
                    return;
                var screenContainer = anchor.transform.parent.parent;
                var screenSystem = screenContainer.parent;
                _screen.gameObject.transform.localScale = screenContainer.localScale * screenSystem.localScale.y;
                _screen.transform.position = screenContainer.position + new Vector3(0f, screenSystem.localScale.y * 1.15f, 0f);
                _screen.gameObject.SetActive(true);
                RefreshFromCatalog();
            }
            catch (Exception e)
            {
                _logger.Warn($"ServerListPanelController.Reposition error: {e.Message}");
            }
        }

        public void HidePanel()
        {
            try
            {
                if (_screen != null)
                    _screen.gameObject.SetActive(false);
            }
            catch { /* best effort */ }
        }

        public void OnGlobalUserInteractionChanged(bool value)
        {
            _globalInteraction = value;
            RefreshInteractable();
        }

        /// <summary>Same interactability rule as BeatTogether's RefreshSwitchInteractable.</summary>
        private void RefreshInteractable()
        {
            try
            {
                if (_serverList == null)
                    return;
                var top = _flow != null ? _flow.topViewController : null;
                var interactable = _globalInteraction
                                   && top is MultiplayerModeSelectionViewController
                                   && !top.isInTransition;
                _serverList.Interactable = interactable;
            }
            catch { /* UI guard must never throw */ }
        }
    }
}

