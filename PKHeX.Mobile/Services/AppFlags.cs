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
}
