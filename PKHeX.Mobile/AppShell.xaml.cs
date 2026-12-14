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
                // 1.4.0：首页 / 箱子页 / 银行页都自己按「上屏详情 + 下屏横屏页面」上下分区排版，
                // 不再交给 DualSimHost 搬内容、挂 SecondScreenView。
                // 图鉴也排除：它按自身可用宽高判横竖屏并重排，被切成上下两块后高度不够判成竖屏、
                // 重排又改尺寸，会无限来回翻转（test5 真机问题 3）。图鉴先按普通整页用。
                // 神秘礼物页也排除了：它自己用 DualScreenSinglePageHost 排上下两块，
                // 若再被 DualSimHost 接管，上半屏塞页面、下半屏塞 SecondScreenView（旧副屏的箱子视图），
                // 表现就是「礼物下屏显示半秒后被箱子模块替换」。
                if (CurrentPage is ContentPage page
                    && page is not MainPage
                    && page is not GamePage
                    && page is not BankPage
                    && page is not DexPage
                    && page is not MysteryGiftDBPage)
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
