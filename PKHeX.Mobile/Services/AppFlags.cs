namespace PKHeX.Mobile.Services;

/// <summary>
/// 全局功能开关（运行时只读：改一行即可整体切换，且不会让编译器折叠代码分支）。
/// </summary>
public static class AppFlags
{
    /// <summary>
    /// 双屏（Thor 类双屏掌机）提示开关。
    /// 目前设为 false：单屏版不启用副屏，主屏按单屏横屏跑，并提示一次「暂不支持双屏」。
    /// 注意（2026-12-07 双屏剥离后）：它已不再控制副屏注册 —— MauiProgram 固定注册
    /// SingleScreenFallback，改 true 只会关掉那条提示，不会恢复双屏。
    /// 要恢复双屏需单开双屏分支，把标了「双屏（搁置，2026-12-07）」的注释段还原：
    /// MauiProgram 的注册段、MainActivity 的 OnStop / OnWindowFocusChanged、SecondScreenPage 的两个订阅。
    /// （用 static readonly 而不是 const：const 会让 if 里的注册代码变成不可达，产生 CS0162。）
    /// </summary>
    public static readonly bool DualScreenEnabled = false;

    /// <summary>
    /// 双屏测试模式（1.4.0）：设置页版本号连点 5 次切换，写 Preferences 持久化，默认关闭。
    /// 它只放宽「启动时注册谁」——打开即注册 ThorSecondaryDisplay，把副屏通道放出来；
    /// IsAvailable 仍由 DisplayManager 真实探测，没有副屏的设备照样走单屏，不会出现空白或崩溃。
    /// MauiProgram 在启动时读一次，所以切换后需重启 App 生效。
    /// </summary>
    public const string KeyDualScreenTest = "dual_screen_test";

    public static bool DualScreenTest
    {
        get
        {
            try { return Microsoft.Maui.Storage.Preferences.Default.Get(KeyDualScreenTest, false); }
            catch { return false; }
        }
    }
}
