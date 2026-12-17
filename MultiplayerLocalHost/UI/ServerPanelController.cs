using System;
using System.Reflection;
using BeatSaberMarkupLanguage;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.FloatingScreen;
using HMUI;
using IPA.Utilities;
using MultiplayerLocalHost.Services;
using SiraUtil.Logging;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Zenject;

namespace MultiplayerLocalHost.UI
{
    public class ServerPanelController : IInitializable
    {
        public const string ResourcePath = "MultiplayerLocalHost.UI.ServerPanel.bsml";

        /// <summary>Set in ctor so Harmony postfix patches can reach the panel.</summary>
        public static ServerPanelController? Instance { get; private set; }

        private FloatingScreen _screen = null!;
        private bool _globalUserInteraction = true;
        private readonly LocalHostManager _manager;
        private readonly SiraLog _logger;

        [UIComponent("status-text")] private TextMeshProUGUI _statusText = null!;
        [UIComponent("btn-start")] private Button _startButton = null!;
        [UIComponent("btn-stop")] private Button _stopButton = null!;
        [UIComponent("btn-connect")] private Button _connectButton = null!;

        [UIValue("host-ip")]
        private string _hostIp = "";

        public ServerPanelController(
            LocalHostManager manager,
            SiraLog logger)
        {
            _manager = manager;
            _logger = logger;
            Instance = this;
            _logger.Info("ServerPanelController constructed");
        }

        public void Initialize()
        {
            if (_screen != null)
            {
                _logger.Info("ServerPanelController.Initialize called twice, skipping");
                return;
            }

            // createHandle: true — the user can grab and reposition this panel in VR
            _screen = FloatingScreen.CreateFloatingScreen(
                new Vector2(70, 80), true, new Vector3(1.15f, 3f, 4.35f), Quaternion.identity);
            BSMLParser.Instance.Parse(Utilities.GetResourceContent(Assembly.GetExecutingAssembly(), ResourcePath),
                _screen.gameObject, this);

            _startButton.onClick.AddListener(StartClicked);
            _stopButton.onClick.AddListener(StopClicked);
            _connectButton.onClick.AddListener(ConnectClicked);

            _manager.StateChanged += OnStateChanged;

            RefreshStatus();
            _screen.gameObject.SetActive(false);
            _logger.Info("ServerPanelController initialized, screen created and hidden");
        }

        #region Panel visibility (called from Harmony patches)

        public void ShowPanel()
        {
            _logger.Info("ShowPanel via Harmony postfix");
            if (_screen == null)
            {
                _logger.Warn("ShowPanel called but screen not created yet");
                return;
            }
            RefreshStatus();
            _screen.gameObject.SetActive(true);
        }

        public void HidePanel()
        {
            _logger.Info("HidePanel via Harmony postfix");
            if (_screen != null)
                _screen.gameObject.SetActive(false);
        }

        public void OnGlobalUserInteractionChanged(bool value)
        {
            _globalUserInteraction = value;
            RefreshButtonsInteractable();
        }

        private void RefreshButtonsInteractable()
        {
            if (_startButton == null || _stopButton == null || _connectButton == null)
                return;
            _startButton.interactable = _globalUserInteraction;
            _stopButton.interactable = _globalUserInteraction;
            _connectButton.interactable = _globalUserInteraction;
        }

        #endregion

        #region UI actions

        private void StartClicked()
        {
            _manager.StartLocalServer();
            RefreshStatus();
        }

        private void StopClicked()
        {
            _manager.StopLocalServer();
            RefreshStatus();
        }

        private void ConnectClicked()
        {
            var ip = _hostIp;
            if (string.IsNullOrWhiteSpace(ip))
            {
                SetStatus("Enter an IP first");
                return;
            }

            if (_manager.ConnectTo(ip))
                SetStatus($"Connected to {ip}");
            else
                SetStatus("Invalid IP");
        }

        private void OnStateChanged(LocalServerState state)
        {
            RefreshStatus();
        }

        private void SetStatus(string text)
        {
            _logger.Info(text);
            if (_statusText != null)
                _statusText.text = text;
        }

        private void RefreshStatus()
        {
            var ips = LocalHostManager.LanIps();
            var ipText = ips.Count > 0 ? string.Join(", ", ips) : "no LAN IP";

            switch (_manager.State)
            {
                case LocalServerState.Stopped:
                    SetStatus($"Stopped. Your LAN IP: {ipText}");
                    break;
                case LocalServerState.Starting:
                    SetStatus("Starting server...");
                    break;
                case LocalServerState.Running:
                    SetStatus($"Running! Friends connect to: {ipText}");
                    break;
            }
        }

        #endregion
    }
}