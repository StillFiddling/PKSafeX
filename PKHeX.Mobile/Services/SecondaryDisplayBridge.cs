namespace PKHeX.Mobile.Services;

/// <summary>
/// 真副屏探测通道（1.4.x）：设备上有第二块显示器时（Thor 类双屏掌机、
/// 或模拟器里用 <c>settings put global overlay_display_devices</c> 造出来的辅助显示设备），
/// 下屏由 <see cref="BottomScreen"/> 起独立窗口投到那块屏上；
/// 没有副屏时完全不介入，各页面按普通单屏走。
///
/// 应用内「单屏自绘上下两框」的模拟与旧的 Presentation 投屏通道都已移除。
/// </summary>
public static partial class SecondaryDisplayBridge
{
    /// <summary>总开关（排查用）。</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>当前这台设备/这台模拟器上有没有第二块显示器。</summary>
    public static bool IsAvailable => Enabled && HasSecondaryCore();

    /// <summary>
    /// 副屏可用的内容尺寸（dp）：真机上就是那块副屏自己的像素 ÷ 它自己的密度。
    /// 拿不到返回 false，调用方退回主屏尺寸。
    /// </summary>
    public static bool TryGetSecondarySize(out double widthDp, out double heightDp)
    {
        widthDp = 0;
        heightDp = 0;
        if (!IsAvailable) return false;
        if (!TryGetSecondarySizeCore(out widthDp, out heightDp)) return false;
        return widthDp > 0 && heightDp > 0;
    }

#if ANDROID
    public static partial bool HasSecondaryCore();
    public static partial bool TryGetSecondarySizeCore(out double widthDp, out double heightDp);
#else
    static bool HasSecondaryCore() => false;
    static bool TryGetSecondarySizeCore(out double widthDp, out double heightDp)
    {
        widthDp = 0;
        heightDp = 0;
        return false;
    }
#endif
}
