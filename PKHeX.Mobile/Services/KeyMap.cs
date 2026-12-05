#if ANDROID
using Android.Views;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 一个逻辑动作对应的物理按键（含提示条上显示的键名）。
/// </summary>
public readonly struct KeyBinding
{
    public readonly Keycode Code;
    public readonly string Glyph;

    public KeyBinding(Keycode code, string glyph)
    {
        Code = code;
        Glyph = glyph;
    }
}

/// <summary>
/// 全应用按键映射的唯一入口：需要改键（或换手柄/掌机）时只改这个文件。
/// 方向键与 A/B 属通用约定，页面仍直接判断 DpadUp/Down/Left/Right、ButtonA/ButtonB；
/// 其余动作（叫声、进出银行、抓取、菜单…）统一从这里取。
/// </summary>
public static class KeyMap
{
    // ── 键码（常量，可直接用于 switch case）──
    public const Keycode ConfirmKey = Keycode.ButtonA;
    public const Keycode CancelKey  = Keycode.ButtonB;
    public const Keycode AltKey     = Keycode.ButtonX;

    /// <summary>抓取/落子：1.3.0 定稿起与 A 合并，长按 A 才开详情。</summary>
    public const Keycode GrabKey    = Keycode.ButtonA;

    /// <summary>叫声：R3 → R1 → 1.3.0 定稿改为 Y（R1 让给「下一箱」）。</summary>
    public const Keycode CryKey = Keycode.ButtonY;

    /// <summary>进银行 / 出银行：跨域搬运的两个方向（L2 回箱子、R2 去银行）。</summary>
    public const Keycode BankInKey = Keycode.ButtonR2;
    public const Keycode BankOutKey = Keycode.ButtonL2;

    public const Keycode MenuKey   = Keycode.ButtonStart;
    public const Keycode SelectKey = Keycode.ButtonSelect;

    /// <summary>同级上一个 / 下一个：箱子页换箱、银行页换银行箱都用这一对。</summary>
    public const Keycode PrevBoxKey = Keycode.ButtonL1;
    public const Keycode NextBoxKey = Keycode.ButtonR1;

    // ── 带提示键名的绑定（底部提示条用）──
    public static readonly KeyBinding Confirm = new(ConfirmKey, "A");
    public static readonly KeyBinding Cancel  = new(CancelKey, "B");
    public static readonly KeyBinding Alt     = new(AltKey, "X");
    public static readonly KeyBinding Grab    = new(GrabKey, "A");
    public static readonly KeyBinding Cry     = new(CryKey, "Y");
    public static readonly KeyBinding BankIn  = new(BankInKey, "R2");
    public static readonly KeyBinding BankOut = new(BankOutKey, "L2");
    public static readonly KeyBinding Menu    = new(MenuKey, "≡");
    public static readonly KeyBinding Select  = new(SelectKey, "Select");
    public static readonly KeyBinding PrevBox = new(PrevBoxKey, "L1");
    public static readonly KeyBinding NextBox = new(NextBoxKey, "R1");
}
#else
namespace PKHeX.Mobile.Services;

public readonly struct KeyBinding
{
    public readonly string Glyph;
    public KeyBinding(string glyph) => Glyph = glyph;
}

public static class KeyMap
{
    public static readonly KeyBinding Confirm = new("A");
    public static readonly KeyBinding Cancel  = new("B");
    public static readonly KeyBinding Grab    = new("A");
    public static readonly KeyBinding Cry     = new("Y");
    public static readonly KeyBinding PrevBox = new("L1");
    public static readonly KeyBinding NextBox = new("R1");
}
#endif
