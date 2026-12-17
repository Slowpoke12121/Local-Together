using System;
using System.Collections;
using System.Net;
using System.Reflection;
using System.Xml.Linq;
using BeatSaberMarkupLanguage;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.Components.Settings;
using HMUI;
using MultiplayerLocalHost.Services;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace MultiplayerLocalHost.UI
{
    /// <summary>
    /// v1.2.0 — full-screen "Локальный сервер" page presented on top of the
    /// Multiplayer mode-selection screen (Beat Together-style page flip).
    /// Replaces the legacy FloatingScreen panel (kept behind UIConfig.UseLegacyFloatingPanel).
    /// </summary>
    public class ServerPageViewController : ViewController
    {
        public const string IpValueId = "localhost-ip";
        public const int MaxPlayers = 16;

        public static ServerPageViewController? Instance;
        private static bool _presentInFlight;

        [UIValue(IpValueId)]
        private string _ip = "";

        [UIComponent("status-text")]
        private TextMeshProUGUI? _statusText;

        [UIComponent("ip-text")]
        private TextMeshProUGUI? _ipText;

        [UIComponent("ip-input")]
        private StringSetting? _ipInput;

        [UIComponent("btn-start")]
        private Button? _btnStart;

        [UIComponent("btn-stop")]
        private Button? _btnStop;

        [UIComponent("btn-connect")]
        private Button? _btnConnect;

        [UIComponent("btn-back")]
        private Button? _btnBack;

        private MultiplayerModeSelectionFlowCoordinator? _flowCoordinator;
        private bool _activeFlag;
        private bool _builtContent;
        private bool _updateLoopRunning;
        private bool _pendingAutoEnter;
        private LocalServerState _lastSeenState = LocalServerState.Stopped;
        private bool _managerMissingReported;

        #region Presentation

        /// <summary>
        /// Presents the page on top of the MP mode-selection screen (idempotent).
        /// Called from the Harmony postfix on DidActivate.
        /// </summary>
        public static void EnsurePresented(MultiplayerModeSelectionFlowCoordinator fc)
        {
            if (fc == null)
                return;

            var current = GetTopViewController(fc);
            if (current is ServerPageViewController)
                return;

            if (_presentInFlight)
                return;

            _presentInFlight = true;
            fc.StartCoroutine(PresentRoutine(fc));
        }

        private static IEnumerator PresentRoutine(MultiplayerModeSelectionFlowCoordinator fc)
        {
            // Let the MP screen transition finish (~0.4s)
            yield return new WaitForSeconds(0.35f);

            try
            {
                // Destroy any stale pages
                var stale = fc.GetComponentsInChildren<ServerPageViewController>(true);
                foreach (var s in stale)
                {
                    if (s != null)
                        UnityEngine.Object.Destroy(s.gameObject);
                }

                // Build the full-screen canvas under the flow coordinator
                var go = new GameObject("MLH_LocalServerPage");
                go.transform.SetParent(fc.transform, false);

                var canvas = go.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 50;

                var scaler = go.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);

                go.AddComponent<GraphicRaycaster>();

                var bg = go.AddComponent<Image>();
                bg.color = new Color(0.05f, 0.06f, 0.09f, 1f);

                var rt = go.GetComponent<RectTransform>();
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.one;
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;

                var page = go.AddComponent<ServerPageViewController>();
                page._flowCoordinator = fc;

                // Fresh valid IP BEFORE BSML parse (fixes stale "7777" garbage)
                page.SyncIpOnActivate();
                page.BuildContent();

                // Page-flip presentation on top of mode selection
                InvokeOnType(fc, "PresentViewController", new object[] { page, null, (AnimationDirection)0, false });
            }
            catch (Exception e)
            {
                LogHub.Error($"Failed to present local server page: {e}");
            }
            finally
            {
                _presentInFlight = false;
            }
        }

        #endregion

        #region ViewController overrides

        protected override void DidActivate(bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling)
        {
            base.DidActivate(firstActivation, addedToHierarchy, screenSystemEnabling);
            Instance = this;
            _activeFlag = true;

            if (!_builtContent)
            {
                SyncIpOnActivate();
                BuildContent();
            }

            if (_flowCoordinator != null)
                InvokeOnType(_flowCoordinator, "SetTitle", new object[] { "Локальный сервер", (AnimationType)1 });

            RefreshStatus();

            if (!_updateLoopRunning)
            {
                _updateLoopRunning = true;
                StartCoroutine(UpdateLoop());
            }
        }

        protected override void DidDeactivate(bool removedFromHierarchy, bool screenSystemDisabling)
        {
            _activeFlag = false;
            if (Instance == this)
                Instance = null;
            base.DidDeactivate(removedFromHierarchy, screenSystemDisabling);
        }

        #endregion

        #region Content building

        private const string PageXml = @"
<vertical spacing=""18"" child-expand-width=""true"" pad=""40 0 40 0"">
    <text text=""Локальный сервер"" size=""72"" font=""Bold"" align=""Center""/>
    <text id=""status-text"" size=""40"" align=""Center""/>
    <text id=""ip-text"" size=""44"" font=""Bold"" align=""Center""/>
    <horizontal child-expand-width=""true"">
        <string-setting id=""ip-input"" value=""localhost-ip"" apply-on-change=""true""/>
    </horizontal>
    <text text=""Друг вводит этот IP в своём моде → Quick Play"" size=""30"" align=""Center""/>
    <horizontal>
        <button id=""btn-start"" text=""Запустить сервер"" pad=""10 24""/>
        <button id=""btn-stop"" text=""Остановить сервер"" pad=""10 24""/>
    </horizontal>
    <button id=""btn-connect"" text=""Подключиться по IP"" pad=""10 24""/>
    <button id=""btn-back"" text=""← Назад"" pad=""10 24""/>
</vertical>";

        private void BuildContent()
        {
            _builtContent = true;

            var doc = XDocument.Parse(PageXml);
            var root = doc.Root!;
            BSMLParser.Instance.Parse(root, gameObject, this);

            // --- Styling (pixels!) ---
            if (_statusText != null)
            {
                _statusText.fontSize = 40;
                _statusText.color = Color.white;
            }

            if (_ipText != null)
            {
                _ipText.fontSize = 44;
                _ipText.color = new Color(1f, 0.78f, 0.2f);
            }

            // Button labels: font size + white text
            StyleButton(_btnStart, "Запустить сервер", new Color(0.2f, 0.75f, 0.3f));
            StyleButton(_btnStop, "Остановить сервер", new Color(0.8f, 0.22f, 0.2f));
            StyleButton(_btnConnect, "Подключиться по IP", new Color(0.2f, 0.5f, 0.9f));
            StyleButton(_btnBack, "← Назад", new Color(0.45f, 0.45f, 0.5f));

            // String setting label "IP"
            if (_ipInput != null)
            {
                var nameText = FindEnabledTmp(_ipInput.transform.Find("NameText"));
                if (nameText != null)
                {
                    nameText.text = "IP";
                    nameText.fontSize = 34;
                    nameText.color = Color.white;
                }
            }

            // Click handlers
            if (_btnStart != null) _btnStart.onClick.AddListener(OnStartClicked);
            if (_btnStop != null) _btnStop.onClick.AddListener(OnStopClicked);
            if (_btnConnect != null) _btnConnect.onClick.AddListener(OnConnectClicked);
            if (_btnBack != null) _btnBack.onClick.AddListener(OnBackClicked);
        }

        private static void StyleButton(Button? btn, string label, Color tint)
        {
            if (btn == null)
                return;

            var img = btn.GetComponent<Image>();
            if (img == null)
                img = btn.gameObject.AddComponent<Image>();
            img.color = tint;

            var t = FindEnabledTmp(btn.transform.Find("Content/Text"));
            if (t != null)
            {
                t.text = label;
                t.fontSize = 36;
                t.color = Color.white;
            }
        }

        /// <summary>Finds the enabled TextMeshProUGUI under a transform (BSML keeps a disabled one for localization).</summary>
        private static TextMeshProUGUI? FindEnabledTmp(Transform? t)
        {
            if (t == null)
                return null;

            foreach (var c in t.GetComponentsInChildren<TextMeshProUGUI>(true))
            {
                if (c != null && c.gameObject.activeInHierarchy)
                    return c;
            }
            return null;
        }

        #endregion

        #region Status polling (NEVER subscribe StateChanged — cross-thread)

        private IEnumerator UpdateLoop()
        {
            while (_activeFlag && gameObject != null)
            {
                yield return new WaitForSeconds(0.4f);

                var mgr = LocalHostManager.Instance;
                if (mgr == null)
                {
                    if (!_managerMissingReported)
                    {
                        _managerMissingReported = true;
                        SetStatus("Не удалось инициализировать сервис — смотри лог", null);
                        LogHub.Error("LocalHostManager.Instance is null in ServerPageViewController.UpdateLoop");
                    }
                    continue;
                }

                var st = mgr.State;
                if (st != _lastSeenState)
                {
                    _lastSeenState = st;
                    RefreshStatus();
                }

                if (_pendingAutoEnter && st == LocalServerState.Running)
                {
                    _pendingAutoEnter = false;
                    DoAutoEnter();
                }
            }
        }

        private void RefreshStatus()
        {
            var mgr = LocalHostManager.Instance;
            if (mgr == null)
                return;

            var ip = LocalHostManager.PrimaryLanIp() ?? "(нет LAN IP)";
            switch (mgr.State)
            {
                case LocalServerState.Running:
                    SetStatus("Сервер запущен ✓", $"IP для друзей: {ip}");
                    break;
                case LocalServerState.Starting:
                    SetStatus("Запускаю сервер...", null);
                    break;
                default:
                    SetStatus("Сервер не запущен", $"Мой локальный IP: {ip}");
                    break;
            }
        }

        private void SetStatus(string status, string? ipLine)
        {
            if (_statusText != null)
                _statusText.text = status;
            if (_ipText != null)
                _ipText.text = ipLine ?? "";
        }

        #endregion

        #region Button handlers

        private void OnStartClicked()
        {
            var mgr = LocalHostManager.Instance;
            if (mgr == null)
            {
                SetStatus("Не удалось инициализировать сервис — смотри лог", null);
                return;
            }

            switch (mgr.State)
            {
                case LocalServerState.Running:
                    DoAutoEnter();
                    break;
                case LocalServerState.Starting:
                    _pendingAutoEnter = true;
                    SetStatus("Сервер ещё запускается — зайдём сразу, как он поднимется", null);
                    break;
                default:
                    _pendingAutoEnter = true;
                    SetStatus("Запускаю сервер...", null);
                    mgr.StartLocalServer();
                    break;
            }
        }

        private void OnStopClicked()
        {
            var mgr = LocalHostManager.Instance;
            if (mgr == null)
                return;

            if (mgr.State == LocalServerState.Stopped)
            {
                SetStatus("Сервер не запущен", null);
                return;
            }

            _pendingAutoEnter = false;
            SetStatus("Останавливаю сервер...", null);
            mgr.StopLocalServer();
        }

        private void OnConnectClicked()
        {
            var mgr = LocalHostManager.Instance;
            if (mgr == null)
            {
                SetStatus("Не удалось инициализировать сервис — смотри лог", null);
                return;
            }

            var ip = _ip.Trim();
            if (ip.Length == 0)
            {
                SetStatus("Введи IP хоста", null);
                return;
            }

            if (!IPAddress.TryParse(ip, out _))
            {
                SetStatus("Некорректный IP", null);
                return;
            }

            if (mgr.ConnectTo(ip))
            {
                if (UIConfig.UseBtStyleJoin)
                {
                    // BT-style: hide our page, return to the vanilla MP menu so the
                    // player can immediately enter the room code / press Quick Play.
                    LogHub.Info($"Connected to {ip} (BT-style join) — dismissing page, returning to vanilla MP menu");
                    SetStatus($"Подключено к {ip} — возвращаюсь в мультиплеер...", null);
                    OnBackClicked();
                }
                else
                {
                    SetStatus($"Подключено к {ip}. Теперь введите код комнаты или жмите Quick Play", null);
                }
            }
            else
                SetStatus("Не удалось подключиться — проверьте IP", null);
        }

        private void OnBackClicked()
        {
            if (_flowCoordinator != null)
                InvokeOnType(_flowCoordinator, "DismissViewController", new object[] { this, (AnimationDirection)0, null, true });
        }

        #endregion

        #region Auto-enter (vanilla flow mirrored)

        private void DoAutoEnter()
        {
            var fc = _flowCoordinator;
            if (fc == null)
            {
                SetStatus("Не удалось войти в комнату — смотри лог", null);
                return;
            }

            var lobbyCtrl = GetMember<object>(fc, "_multiplayerLobbyConnectionController");
            var joiningVc = GetMember<JoiningLobbyViewController>(fc, "_joiningLobbyViewController");
            var ctsField = FindField(fc.GetType(), "_joiningLobbyCancellationTokenSource");

            if (lobbyCtrl == null || joiningVc == null || ctsField == null)
            {
                SetStatus("Не удалось войти в комнату — смотри лог", null);
                LogHub.Error($"DoAutoEnter: lobbyCtrl={lobbyCtrl != null} joiningVc={joiningVc != null} ctsField={ctsField != null}");
                return;
            }

            try
            {
                // Cancel old CTS + install a fresh one (vanilla behavior)
                var oldCts = ctsField.GetValue(fc) as System.Threading.CancellationTokenSource;
                try { oldCts?.Cancel(); } catch { /* best effort */ }
                ctsField.SetValue(fc, new System.Threading.CancellationTokenSource());

                var data = new CreateServerFormData
                {
                    maxPlayers = MaxPlayers,
                    netDiscoverable = true,
                    difficulties = BeatmapDifficultyMask.All,
                    modifiers = GameplayModifierMask.All,
                    songPacks = SongPackMask.all,
                    gameplayServerMode = GameplayServerMode.Managed,
                    songSelectionMode = SongSelectionMode.OwnerPicks,
                    gameplayServerControlSettings = GameplayServerControlSettings.All,
                };

                InvokeOnType(lobbyCtrl, "CreateParty", new object[] { data });
                joiningVc.Init("Создание сервера...");
                InvokeOnType(fc, "ReplaceTopViewController", new object[] { joiningVc, null, (AnimationType)1, (AnimationDirection)1 });
            }
            catch (Exception e)
            {
                SetStatus("Не удалось войти в комнату — смотри лог", null);
                LogHub.Error($"DoAutoEnter failed: {e}");
            }
        }

        #endregion

        #region IP sync

        /// <summary>
        /// Fixes the "7777" garbage: if the stored value is empty or not a valid
        /// IPv4, replace it with the primary LAN IP before BSML binds it.
        /// </summary>
        private void SyncIpOnActivate()
        {
            var ip = _ip?.Trim() ?? "";
            if (ip.Length == 0 || !IPAddress.TryParse(ip, out _))
                _ip = LocalHostManager.PrimaryLanIp() ?? "";
        }

        #endregion

        #region Reflection helpers (walk BaseType chain; fields AND properties)

        private static ViewController? GetTopViewController(MultiplayerModeSelectionFlowCoordinator fc)
        {
            var v = GetMember<ViewController>(fc, "topViewController");
            return v;
        }

        private static T? GetMember<T>(object obj, string name) where T : class
        {
            var t = obj.GetType();
            while (t != null)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (f != null)
                    return f.GetValue(obj) as T;

                var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (p != null)
                    return p.GetValue(obj) as T;

                t = t.BaseType;
            }
            return null;
        }

        private static void SetMember(object obj, string name, object? value)
        {
            var t = obj.GetType();
            while (t != null)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (f != null)
                {
                    f.SetValue(obj, value);
                    return;
                }

                var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (p != null && p.CanWrite)
                {
                    p.SetValue(obj, value);
                    return;
                }

                t = t.BaseType;
            }
        }

        private static FieldInfo? FindField(Type type, string name)
        {
            var t = type;
            while (t != null)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (f != null)
                    return f;
                t = t.BaseType;
            }
            return null;
        }

        /// <summary>
        /// Invokes a protected/private method on obj (walking the BaseType chain).
        /// Optional parameters are filled with their declared defaults.
        /// </summary>
        private static void InvokeOnType(object obj, string name, object?[] args)
        {
            var t = obj.GetType();
            while (t != null)
            {
                // Prefer an exact parameter-count match; otherwise take the first overload with enough optional tail
                MethodInfo? exact = null;
                MethodInfo? fallback = null;
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != name)
                        continue;
                    var pis = m.GetParameters();
                    if (pis.Length == args.Length)
                        exact = m;
                    else if (pis.Length > args.Length && fallback == null)
                        fallback = m;
                }

                var hit = exact ?? fallback;
                if (hit != null)
                {
                    var pis = hit.GetParameters();
                    var boxed = new object?[pis.Length];
                    for (var i = 0; i < pis.Length; i++)
                    {
                        if (i < args.Length)
                        {
                            boxed[i] = args[i];
                        }
                        else
                        {
                            boxed[i] = pis[i].HasDefaultValue ? pis[i].DefaultValue : (pis[i].ParameterType.IsValueType ? Activator.CreateInstance(pis[i].ParameterType) : null);
                        }
                    }
                    hit.Invoke(obj, boxed);
                    return;
                }

                t = t.BaseType;
            }
            LogHub.Warn($"InvokeOnType: method {name} not found on {obj.GetType().Name}");
        }

        #endregion
    }
}
