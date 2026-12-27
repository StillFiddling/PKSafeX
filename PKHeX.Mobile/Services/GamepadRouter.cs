#if ANDROID
using Android.Views;

namespace PKHeX.Mobile.Services;

/// <summary>
/// Static event bridge routing Android gamepad/key events from MainActivity
/// to whichever MAUI page is currently active.
/// GamePage subscribes in OnAppearing and unsubscribes in OnDisappearing.
/// </summary>
public static class GamepadRouter
{
    public static event Action<Keycode, KeyEventActions>? KeyReceived;

    /// <summary>Fired when the right stick crosses the scroll threshold. -1 = prev box, +1 = next box.</summary>
    public static event Action<int>? BoxScrollRequested;

    /// <summary>
    /// 当前页面是否允许"左右方向"由左摇杆连发。
    /// 默认允许；设置页、编辑器这种"左右=改值"的页面在 OnAppearing 置 false、
    /// OnDisappearing 恢复 true。MainActivity 只对左右连发问这个开关，上下不受影响。
    /// </summary>
    public static bool HorizontalRepeatPermitted { get; set; } = true;

    /// <summary>
    /// 模态浮层拦截器：自绘确认 / 输入浮层打开时装上，返回 true 表示这个键已被浮层吃掉，
    /// 不再分发给页面（避免按 B 变成返回上一页）。浮层关闭后必须置回 null。
    /// </summary>
    public static Func<Keycode, KeyEventActions, bool>? ModalInterceptor { get; set; }

    /// <summary>Called by MainActivity for digital button/key events.</summary>
    public static bool Dispatch(Keycode keyCode, KeyEventActions action)
    {
        // Normalise common aliases so pages only handle canonical codes
        keyCode = keyCode switch
        {
            Keycode.DpadCenter   => Keycode.ButtonA,  // D-pad click = A
            Keycode.ButtonThumbl => Keycode.ButtonA,  // left-stick click = A on some pads
            _ => keyCode,
        };

        // 模态浮层优先：打开期间所有键先给浮层，页面收不到
        if (ModalInterceptor is { } modal && modal(keyCode, action))
            return true;

        if (KeyReceived is null)
            return false;

        KeyReceived.Invoke(keyCode, action);
        return true;
    }

    /// <summary>Called by MainActivity when the right stick crosses the scroll threshold.</summary>
    public static void DispatchBoxScroll(int direction) => BoxScrollRequested?.Invoke(direction);

    // ── 徽章入口（触屏徽章＝按同一个键，不再直调页面方法）──────────────
    // 徽章只是"多一个入口"：按下/抬起都走 Dispatch，与手柄、键盘走完全同一套页面逻辑。
    // 需要长按语义的键（A：短按抓放、长按开详情）必须用 Press + Release；
    // 一次性的键（Y / B / Start / Select / X）用 Tap 即可。

    /// <summary>按下：等价于手柄按下该键（不抬起）。</summary>
    public static void Press(Keycode keyCode) => Dispatch(keyCode, KeyEventActions.Down);

    /// <summary>抬起：等价于手柄松开该键。</summary>
    public static void Release(Keycode keyCode) => Dispatch(keyCode, KeyEventActions.Up);

    /// <summary>点一下：等于按下 + 抬起。</summary>
    public static void Tap(Keycode keyCode)
    {
        Dispatch(keyCode, KeyEventActions.Down);
        Dispatch(keyCode, KeyEventActions.Up);
    }

    /// <summary>
    /// ①-04 降级方案：当前页面对这个键没有绑定动作时由页面调用。
    /// 只记诊断日志（标记为未绑定），不改变「有订阅就吞键」的既有行为。
    /// 换真实签名（Func&lt;…,bool&gt;）会牵动 11 个页面文件、12 个处理器，本轮不做。
    /// </summary>
    public static void NoteUnbound(Keycode keyCode, string page)
        => DiagLog.Add($"[KEY] unbound {keyCode} page={page}");
}
#endif
