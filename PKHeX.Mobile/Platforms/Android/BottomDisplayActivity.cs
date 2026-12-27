using Android.App;
using Android.Content.PM;

namespace PKHeX.Mobile;

/// <summary>
/// 下屏（副屏）专用 Activity（1.4.x 真双屏方案 A）。
/// 真机/模拟器有第二块显示器时，由 <c>SecondaryDisplayBridge.ShowAsActivity</c> 用
/// <c>ActivityOptions.SetLaunchDisplayId</c> 把它直接启动在副屏上；
/// MAUI 会为这个 Activity 单独建一个 Window，页面由 <c>App.CreateWindow</c> 里按类型分派。
/// 主屏与下屏因此是两套独立的窗口/视图树，互不干扰（不再跨窗口搬视图）。
/// </summary>
[Activity(
    Theme = "@style/Maui.SplashTheme",
    Exported = false,
    LaunchMode = LaunchMode.SingleInstance,
    ConfigurationChanges =
        ConfigChanges.ScreenSize |
        ConfigChanges.Orientation |
        ConfigChanges.UiMode |
        ConfigChanges.ScreenLayout |
        ConfigChanges.SmallestScreenSize |
        ConfigChanges.Density)]
public class BottomDisplayActivity : MauiAppCompatActivity
{
    /// <summary>
    /// 下屏有焦点时，手柄键也要走同一套按键逻辑：
    /// 这里只做"入口转交"（转给 GamepadRouter，和主屏 MainActivity 完全同一个分发），
    /// 不在下屏另写一份动作，避免两屏行为分叉。
    /// </summary>
    public override bool DispatchKeyEvent(Android.Views.KeyEvent? e)
    {
        if (e is not null)
        {
            // 音量键交回系统（与主屏口径一致）
            if (e.KeyCode is Android.Views.Keycode.VolumeUp or Android.Views.Keycode.VolumeDown or Android.Views.Keycode.VolumeMute)
                return base.DispatchKeyEvent(e);

            // 返回键不能交系统：下屏 Activity 没注册 OnBackPressedCallback，交系统会 finish 副屏（下屏窗口消失）。
            // 转给主屏的返回分发器，走与主屏 Back 完全相同的链路（防抖/关浮层/首页退出确认/兜底 pop）。
            if (e.KeyCode == Android.Views.Keycode.Back)
            {
                if (e.Action == Android.Views.KeyEventActions.Up)
                    MainActivity.Current?.OnBackPressedDispatcher?.OnBackPressed();
                return true;   // Down/Up 都吞掉，绝不 finish 副屏
            }

            // 与主屏同一口径：按「整个 source 位」精确判定，不能用 != 0。
            // Keyboard(0x101) 与 Gamepad(0x401) 共用低位 0x01，!= 0 会把键盘按键判成手柄。
            // 1.4 的编辑器嵌在下屏打开，按键走的就是这条路径，判错等于输入框收不到字符。
            if ((e.Source & Android.Views.InputSourceType.Gamepad) == Android.Views.InputSourceType.Gamepad
                || (e.Source & Android.Views.InputSourceType.Joystick) == Android.Views.InputSourceType.Joystick)
            {
                if (e.Action == Android.Views.KeyEventActions.Down && e.RepeatCount > 0)
                    return true;   // 长按重复只放行第一次，与主屏一致

                if (Services.GamepadRouter.Dispatch(e.KeyCode, e.Action))
                    return true;
            }
        }

        return base.DispatchKeyEvent(e);
    }

    protected override void OnCreate(Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Services.BottomScreen.Activity = this;
        Services.DiagLog.Add($"[BOTTOM] activity onCreate display={Display?.DisplayId}");
    }

    protected override void OnResume()
    {
        base.OnResume();
        Services.DiagLog.Add("[BOTTOM] activity onResume");
    }

    protected override void OnDestroy()
    {
        if (ReferenceEquals(Services.BottomScreen.Activity, this))
            Services.BottomScreen.Activity = null;
        Services.DiagLog.Add("[BOTTOM] activity onDestroy");
        base.OnDestroy();
    }
}
