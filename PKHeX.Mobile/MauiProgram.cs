using PKHeX.Mobile.Services;
using SkiaSharp.Views.Maui.Controls.Hosting;

namespace PKHeX.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseSkiaSharp()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("Nunito-Regular.ttf", "Nunito");
                fonts.AddFont("Nunito-Bold.ttf", "NunitoBold");
                fonts.AddFont("Nunito-ExtraBold.ttf", "NunitoExtraBold");
                fonts.AddFont("Quicksand-Bold.ttf", "Quicksand");
                fonts.AddFont("Quicksand-ExtraBold.ttf", "QuicksandExtraBold");
                fonts.AddFont("Phosphor-Regular.ttf", "Phosphor");
                fonts.AddFont("Phosphor-Fill.ttf", "PhosphorFill");
            })
            .ConfigureMauiHandlers(handlers =>
            {
#if ANDROID
                Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
                    "EnableJavaScript", (handler, _) =>
                        handler.PlatformView.Settings.JavaScriptEnabled = true);

#endif
            });

        builder.Services.AddSingleton<IFileService, FileService>();
        builder.Services.AddSingleton<DexService>();
        builder.Services.AddSingleton<SessionState>();
        builder.Services.AddTransient<MainPage>();
        builder.Services.AddTransient<Pages.GamePage>();
        // 编辑页复用同一实例：避免每次跳转都在 UI 线程 inflate 53KB XAML（约 300ms 卡顿）
        builder.Services.AddSingleton<Pages.PkmEditorPage>();
        builder.Services.AddTransient<Pages.BankViewPage>();
        builder.Services.AddTransient<Pages.BankPage>();
        builder.Services.AddTransient<Pages.WelcomePage>();
        builder.Services.AddTransient<Pages.DexPage>();
        builder.Services.AddTransient<Pages.SettingsPage>();
        builder.Services.AddTransient<Pages.MysteryGiftDBPage>();
        builder.Services.AddTransient<Pages.BoxPage>();

#if ANDROID
        // 双屏（2026-12-07 搁置；2026-12-12 起有测试入口）：
        // 默认仍固定用空实现。设置页版本号连点 5 次打开「双屏测试模式」后重启：
        //  - 1.4.0 起测试模式走「应用内双区模拟」（SplitSecondaryDisplay），
        //    把本屏切成上/下两块，下块承载原来的副屏内容，不依赖系统副屏；
        //  - DualScreenEnabled 仍保留真机 Thor 通道（ThorSecondaryDisplay，自己探测副屏）。
        if (AppFlags.DualScreenTest)
            builder.Services.AddSingleton<ISecondaryDisplay, SplitSecondaryDisplay>();
        else if (AppFlags.DualScreenEnabled)
            builder.Services.AddSingleton<ISecondaryDisplay, Platforms.Android.ThorSecondaryDisplay>();
        else
            builder.Services.AddSingleton<ISecondaryDisplay, SingleScreenFallback>();
#else
        builder.Services.AddSingleton<ISecondaryDisplay, SingleScreenFallback>();
#endif

        return builder.Build();
    }
}
