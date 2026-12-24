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

        // 1.4.0：双屏 = 真副屏窗口（下屏由 BottomScreen 起独立 Activity），
        // 主窗口页面按单屏竖/横排版；Shell 不再统一接管页面内容。
    }
}
