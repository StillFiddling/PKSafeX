namespace PKHeX.Mobile.Services;

/// <summary>
/// 真双屏（方案 A，1.4.x）：下屏内容跑在副屏上的**独立窗口**里。
///
/// 为什么不能沿用 Presentation 搬视图：MAUI 一套页面树只能属于一个窗口，把下屏宿主搬到副屏后，
/// 留在树里 → MAUI 每次 arrange 都把它抢回主屏（副屏只剩空壳）；从树里摘掉 → 主屏整页 arrange 中断、不再刷新。
/// 所以改成：副屏上单独起一个 Activity（<c>BottomDisplayActivity</c>），MAUI 为它建第二个窗口，
/// 下屏内容在这个窗口里**重新构建**，主屏窗口完全不受影响。
/// </summary>
public static partial class BottomScreen
{
    /// <summary>下屏窗口是否已经亮起来（副屏存在且 Activity 已启动）。</summary>
    public static bool IsOpen => IsOpenCore();

    /// <summary>
    /// 真双屏是否成立：这台设备确实有第二块显示面（且下屏窗口已经/即将在副屏上跑）。
    /// 各页面按它决定「主窗口只放上屏 / 按单屏布局」。
    /// 不再受任何「模拟双屏」开关影响 —— 模拟双屏已于 1.4.x 移除。
    /// 不用 <see cref="IsOpen"/> 单独判：页面可能比副屏 Activity 先布局，那一刻 Activity 还没建，
    /// 有副屏时用 <see cref="SecondaryDisplayBridge.IsAvailable"/> 兜底，避免误判成单屏。
    /// </summary>
    public static bool IsRealDual => IsOpenCore() || SecondaryDisplayBridge.IsAvailable;

    /// <summary>把下屏窗口开在副屏上；已经开着就把它提到前面。</summary>
    public static void Show() => ShowCore();

    /// <summary>收起下屏窗口（没有副屏、或退出双屏时调用）。</summary>
    public static void Hide() => HideCore();

    /// <summary>
    /// 把下屏窗口提到前台拿窗口焦点。软键盘的输入连接只有在「窗口有焦点」时才建立
    /// （view 焦点不够），上屏被触摸过之后焦点在主屏，必须显式把下屏 Activity 提
    /// 到前台，代理框才绑得上输入法。单屏无操作。
    /// </summary>
    internal static void FocusWindow() => FocusWindowCore();

    /// <summary>副屏窗口的根页面。内容由各页面通过 <see cref="BottomScreenState"/> 驱动，这里先给骨架。</summary>
    public static Page BuildPage() => new PKHeX.Mobile.Pages.BottomScreenPage();

#if ANDROID
    public static partial bool IsOpenCore();
    static partial void ShowCore();
    static partial void HideCore();
    static partial void FocusWindowCore();
#else
    static bool IsOpenCore() => false;
    static void ShowCore() { }
    static void HideCore() { }
    static void FocusWindowCore() { }
#endif
}
