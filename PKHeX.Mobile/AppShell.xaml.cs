using PKHeX.Mobile.Pages;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute(nameof(GamePage), typeof(GamePage));
        Routing.RegisterRoute(nameof(BankPage),     typeof(BankPage));
        Routing.RegisterRoute(nameof(BankViewPage), typeof(BankViewPage));
        Routing.RegisterRoute(nameof(PkmEditorPage), typeof(PkmEditorPage));
        Routing.RegisterRoute(nameof(SettingsPage), typeof(SettingsPage));
        Routing.RegisterRoute(nameof(MysteryGiftDBPage), typeof(MysteryGiftDBPage));
        Routing.RegisterRoute(nameof(FolderManagerPage), typeof(FolderManagerPage));
        Routing.RegisterRoute(nameof(SpriteSourcePage), typeof(SpriteSourcePage));
        Routing.RegisterRoute(nameof(WelcomePage), typeof(WelcomePage));
        Routing.RegisterRoute(nameof(DexPage),     typeof(DexPage));
        // 副屏内容已抽成 SecondScreenView（ContentView）：真机由 ThorSecondaryDisplay 包一层
        // ContentPage 送进 Presentation；双屏测试模式由 DualSimHost 挂到当前页下半屏。均不需要路由。

        // 双屏测试（应用内双区模拟，1.4.0）：每次导航后把当前页切成上/下两区。
        Navigated += (_, _) => SyncDualSimHost();
        Loaded    += (_, _) => SyncDualSimHost();
    }

    private void SyncDualSimHost()
    {
        if (!AppFlags.DualScreenTest) return;

        void Sync()
        {
            try
            {
                // 首页（1.4.0）：自己按「上屏 Hero / 下屏存档卡片+功能键+徽章」上下分区排版，
                // 不再交给 DualSimHost 搬内容、挂 SecondScreenView。其余页暂沿用旧挂载逻辑。
                if (CurrentPage is ContentPage page && page is not MainPage)
                    DualSimHost.Attach(page);
                else
                    DualSimHost.Detach();
            }
            catch (Exception ex)
            {
                DiagLog.Add($"[DUAL] shell sync FAIL: {ex.Message}");
            }
        }

        var dispatcher = Dispatcher;
        if (dispatcher is null) { Sync(); return; }
        dispatcher.Dispatch(Sync);
    }
}
