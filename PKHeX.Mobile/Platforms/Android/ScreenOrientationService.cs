using Android.Content.PM;

namespace PKHeX.Mobile.Platforms.Android;

/// <summary>
/// 屏幕方向三态开关：跟随系统 / 强制竖屏 / 强制横屏。
///
/// 以前是在清单里写死 android:screenOrientation，等于替玩家做决定；
/// 现在改为运行时 RequestedOrientation，玩家自己在设置里选，改完即时生效，不用重启。
/// 默认值是「跟随系统」——单屏手机跟随系统就是竖的，横屏掌机跟随系统就是横的；
/// 双屏机也跟随系统，双屏本身只看有没有第二块 Display，与方向无关。
///
/// 双屏时方向必须只作用在**主窗口**（上屏）：下屏窗口是独立的 Activity，
/// 一旦方向被写到它身上，就会出现「选了强制横屏、结果横的是下屏、上屏没动」。
/// 所以这里固定取 <see cref="PKHeX.Mobile.MainActivity.Current"/>，不再用 CurrentActivity。
/// </summary>
public static class ScreenOrientationService
{
    public const string KeyOrientation = "screen_orientation";

    public const string ModeAuto = "auto";
    public const string ModePortrait = "portrait";
    public const string ModeLandscape = "landscape";

    /// <summary>默认跟随系统。</summary>
    public const string DefaultMode = ModeAuto;

    public static string Current =>
        Microsoft.Maui.Storage.Preferences.Default.Get(KeyOrientation, DefaultMode);

    /// <summary>启动时按偏好应用一次。</summary>
    public static void ApplySaved() => Apply(Current);

    /// <summary>写入偏好并立刻应用。</summary>
    public static void Set(string mode)
    {
        Microsoft.Maui.Storage.Preferences.Default.Set(KeyOrientation, mode);
        Apply(mode);
    }

    /// <summary>
    /// 把方向应用到主窗口（上屏）；主窗口还没就绪时静默跳过，下次启动会补上。
    /// 下屏 Activity 从不设 RequestedOrientation，永远跟随它自己那块屏。
    /// </summary>
    public static void Apply(string mode)
    {
        var act = PKHeX.Mobile.MainActivity.Current;
        if (act is null) return;

        act.RunOnUiThread(() =>
        {
            try
            {
                act.RequestedOrientation = mode switch
                {
                    ModePortrait => ScreenOrientation.Portrait,
                    ModeLandscape => ScreenOrientation.Landscape,
                    _ => ScreenOrientation.Unspecified,   // 跟随系统，尊重玩家自己的旋转锁
                };
            }
            catch (Exception ex)
            {
                PKHeX.Mobile.Services.CrashLog.Write("ScreenOrientationService.Apply", ex);
            }
        });
    }

    /// <summary>中文显示名，给设置页用。</summary>
    public static string DisplayName(string mode) => mode switch
    {
        ModePortrait => "强制竖屏",
        ModeLandscape => "强制横屏",
        _ => "跟随系统",
    };
}
