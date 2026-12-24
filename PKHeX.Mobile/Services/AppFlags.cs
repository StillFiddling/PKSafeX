namespace PKHeX.Mobile.Services;

/// <summary>
/// 全局功能开关（运行时只读）。
///
/// 1.4.x 起：应用内「模拟双屏」（在单屏里自绘上下两块假屏）已整体移除。
/// 双屏只剩真机/模拟器副屏这一条路（副屏上跑独立的下屏窗口，见 <see cref="BottomScreen.IsRealDual"/>）；
/// 没有副屏就是单屏，页面按单屏竖/横布局走。
/// </summary>
public static class AppFlags
{
    /// <summary>历史开关，固定 false，仅为兼容旧调用点保留。</summary>
    public static readonly bool DualScreenEnabled = false;
}
