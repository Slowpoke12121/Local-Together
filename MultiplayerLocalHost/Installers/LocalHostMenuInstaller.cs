using Zenject;

namespace MultiplayerLocalHost.Installers
{
    public class LocalHostMenuInstaller : Installer
    {
        public override void InstallBindings()
        {
            // v3 stage 1: our own server catalog (replaces BeatTogether.Config/ServerDetailsRegistry).
            Container.Bind<Services.ServerCatalog>().AsSingle();
            Container.BindInterfacesAndSelfTo<Services.LocalHostManager>().AsSingle().NonLazy();
            // v3 stage 7: own "Play on" list for the case when BeatTogether is not installed.
            Container.BindInterfacesAndSelfTo<UI.ServerListPanelController>().AsSingle().NonLazy();
            // v1.2.0: legacy floating panel is opt-in (UIConfig.UseLegacyFloatingPanel).
            // New full-screen page is created on demand by ServerPageViewController.EnsurePresented.
            if (MultiplayerLocalHost.UI.UIConfig.UseLegacyFloatingPanel)
            {
                // NonLazy: force-construct the panel controller at BuildGraph time so
                // the floating screen exists (hidden) and Harmony postfixes can show it
                // when the multiplayer menu opens.
                Container.BindInterfacesAndSelfTo<UI.ServerPanelController>().AsSingle().NonLazy();
            }

            // v3.6: fetch the in-game (Steam) player name for the server list / discovery beacon.
            try
            {
                var userModel = Container.Resolve<IPlatformUserModel>();
                Services.LocalHostManager.StartUserNameFetch(userModel);
            }
            catch (System.Exception e)
            {
                Services.ModLog.Warn($"UserName fetch not started: {e.Message}");
            }
        }
    }
}