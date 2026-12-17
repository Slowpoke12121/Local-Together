using System;
using System.Reflection;
using BeatSaberMarkupLanguage;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.FloatingScreen;
using IPA.Utilities;
using MultiplayerLocalHost.Services;
using SiraUtil.Logging;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Zenject;

namespace MultiplayerLocalHost.UI
{
    /// <summary>
    /// v3 stage 7: own "Play on" server list (works without BeatTogether).
    ///
    /// Shown on the multiplayer mode-selection screen when the BeatTogether mod is
    /// NOT installed (with Beat Together installed its own "Play on" widget is used
    /// and our entry is injected into it by BeatTogetherBridge/TabDiagnosticPatch).
    ///
    /// Entries: "Local Together" (no IP in the label) and "Official Servers".
    /// </summary>
    public class ServerListPanelController : IInitializable
    {
        public const string ResourcePath = "MultiplayerLocalHost.UI.ServerListPanel.bsml";

        public static ServerListPanelController? Instance { get; private set; }

        private FloatingScreen _screen = null!;
        private readonly LocalHostManager _manager;
        private readonly SiraLog _logger;

        [UIComponent("selected-text")] private TextMeshProUGUI _selectedText = null!;
        [UIComponent("btn-local")] private Button _localButton = null!;
        [UIComponent("btn-official")] private Button _officialButton = null!;

        public ServerListPanelController(LocalHostManager manager, SiraLog logger)
        {
            _manager = manager;
            _logger = logger;
            Instance = this;
        }

        public void Initialize()
        {
            // v3.4.1: the floating screen is created LAZILY in ShowPanel() (only when
            // BeatTogether is not installed and the multiplayer menu is opened).
            // Creating it at boot showed an empty "white stick" (the FloatingScreen
            // handle) in the main menu. No handle: it is a fixed menu widget like BT's.
        }

        private void EnsureCreated()
        {
            if (_screen != null)
                return;
            _screen = FloatingScreen.CreateFloatingScreen(
                new Vector2(60, 52), false, new Vector3(0f, 3.2f, 4.35f), Quaternion.identity);
            BSMLParser.Instance.Parse(Utilities.GetResourceContent(Assembly.GetExecutingAssembly(), ResourcePath),
                _screen.gameObject, this);
            _localButton.onClick.AddListener(LocalClicked);
            _officialButton.onClick.AddListener(OfficialClicked);
            _logger.Info("ServerListPanelController screen created");
        }

        public void ShowPanel()
        {
            try
            {
                EnsureCreated();
                if (_screen == null)
                    return;
                Refresh();
                _screen.gameObject.SetActive(true);
            }
            catch (Exception e)
            {
                _logger.Warn($"ServerListPanelController.ShowPanel error: {e.Message}");
            }
        }

        public void HidePanel()
        {
            if (_screen != null)
                _screen.gameObject.SetActive(false);
        }

        private void LocalClicked()
        {
            _manager.SelectLocalTogetherFromUi();
            Refresh();
        }

        private void OfficialClicked()
        {
            _manager.SelectOfficialFromUi();
            Refresh();
        }

        private void Refresh()
        {
            try
            {
                if (_selectedText != null)
                    _selectedText.text = _manager.SelectedServerDesc();
            }
            catch { /* UI refresh must never throw */ }
        }
    }
}
