using PKHeX.Mobile.Pages;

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
        // 双屏（搁置，2026-12-07）：SecondScreenPage 属于副屏 Presentation，不注册路由、不参与导航。
        // 单开双屏分支时由 ThorSecondaryDisplay 直接 new，仍不需要路由。
    }
}
