using System.Collections.Generic;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 上屏输入框 → 下屏键盘的统一代理（1.4.x 真双屏）。
///
/// 目标：双屏掌机上「所有会弹软键盘的输入点」都统一成键盘在下屏，
/// 上屏的页面/浮层绝不因为键盘弹起被顶掉或压扁。
///
/// 为什么不能靠「聚焦上屏控件再把键盘转下屏」：
///   只要上屏有一个输入框拿到焦点，输入法就把当前输入目标绑在上屏这块显示上
///   （dumpsys input_method 里 mCurTokenDisplayId 会变成上屏的 display），
///   这时无论怎么在下屏请求，键盘都弹不出来。
///   所以双屏下上屏这些框一律**不参与焦点**：原生层关掉 focusable 与 ShowSoftInputOnFocus，
///   值照常显示、照常能被代码写进去，只是不再抢焦点。
///
/// 输入怎么走：控件被「激活」（手柄 A / 点一下）时直接开下屏代理（同 ThDialog 输入浮层那条链路，
/// 已实测键盘稳定落在下屏）：下屏顶部出现输入条（字段名 + 当前值 + 回车完成），
/// 每敲一个字符实时回写到上屏控件的 Text，页面原有 TextChanged 逻辑照旧生效。
///
/// 单屏形态完全不介入：控件保持默认可聚焦，点/选就是系统自己弹键盘。
/// </summary>
public static class EntryImeProxy
{
    private sealed class Bridge
    {
        public Entry Entry = null!;
        public string Label = "";
        public bool Numeric;
        public bool FromProxy;      // 正在把代理框文字写回目标，防止回环
        public Action<string>? OnText;
        public Action? OnDone;
    }

    private static readonly Dictionary<Entry, Bridge> Bridges = new(ReferenceEqualityComparer.Instance);
    private static Bridge? _active;

    /// <summary>给一个上屏输入框挂代理。label 是下屏输入条上显示的字段名。</summary>
    public static void Attach(Entry? entry, string label, bool numeric = false)
    {
        if (entry is null || string.IsNullOrEmpty(label)) return;
        if (Bridges.ContainsKey(entry)) return;

        var bridge = new Bridge { Entry = entry, Label = label, Numeric = numeric };
        Bridges[entry] = bridge;

        entry.HandlerChanged += (_, _) => ApplyDualFocusMode(entry);
        if (entry.Handler?.PlatformView is not null) ApplyDualFocusMode(entry);

        // 双屏时控件不可聚焦，点它就要靠手势（上屏无触摸，这里主要是给模拟器/带触屏的机型兜底）
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => Activate(entry);
        entry.GestureRecognizers.Add(tap);

        entry.TextChanged += (_, _) => OnTargetTextChanged(bridge);
    }

    /// <summary>
    /// 激活一个输入框：双屏 → 开下屏输入；单屏 → 照旧聚焦弹系统键盘。
    /// 返回 true 表示这次输入交给下屏代理了。
    /// </summary>
    public static bool Activate(Entry? entry)
    {
        if (entry is null) return false;

        if (ShouldProxy(entry) && Bridges.TryGetValue(entry, out var bridge))
        {
            Begin(bridge);
            return true;
        }

        try { entry.Focus(); } catch { }
        return false;
    }

    /// <summary>
    /// 页面离场（OnDisappearing / EndEmbedded）时调用：把还挂着的代理输入断干净，
    /// 下屏输入条收起、软键盘收掉。不可聚焦的 Entry 收不到 Unfocused，必须主动收。
    /// </summary>
    public static void EndActive()
    {
        if (_active is not null) End(_active);
    }

    /// <summary>当前是否有代理输入正在进行（上屏某个 Entry 的值正由下屏键盘输入）。</summary>
    public static bool HasActive => _active is not null;

    /// <summary>有代理输入就收掉（等同键盘「完成」，已敲的字保留）；返回是否处理了。</summary>
    public static bool TryEndActive()
    {
        if (_active is null) return false;
        End(_active);
        return true;
    }

    /// <summary>
    /// 这个控件要不要走下屏代理。控件本身就在下屏窗口里时不需要代理：
    /// 它聚焦后键盘天然落在下屏，走代理反而把输入挪到顶部的输入条里。
    /// </summary>
    private static bool ShouldProxy(Entry? entry = null)
    {
        if (!BottomScreen.IsRealDual || !BottomScreenInput.HasSink) return false;
#if ANDROID
        if (entry?.Handler?.PlatformView is Android.Views.View v)
        {
            try
            {
                var ctx = v.Context;
                while (ctx is Android.Content.ContextWrapper w && ctx is not Android.App.Activity)
                    ctx = w.BaseContext;
                if (ctx is not null && ReferenceEquals(ctx, BottomScreen.Activity)) return false;
            }
            catch { }
        }
#endif
        return true;
    }

    /// <summary>双屏：这个框不抢焦点、不弹上屏键盘；单屏/下屏控件：恢复系统默认。</summary>
    private static void ApplyDualFocusMode(Entry entry)
    {
#if ANDROID
        try
        {
            if (entry.Handler?.PlatformView is not Android.Widget.EditText et) return;

            bool dual = ShouldProxy(entry);
            et.Focusable              = !dual;
            et.FocusableInTouchMode   = !dual;
            et.ShowSoftInputOnFocus   = !dual;
        }
        catch { }
#else
        _ = entry;
#endif
    }

    private static void Begin(Bridge bridge)
    {
        if (!ShouldProxy(bridge.Entry)) return;

        ApplyDualFocusMode(bridge.Entry);
        HideTopKeyboard(bridge.Entry);

        if (_active is not null) End(_active);      // 换字段前把上一轮断干净
        _active = bridge;

        bridge.OnText ??= t => ApplyToTarget(bridge, t);
        bridge.OnDone ??= () => End(bridge);

        int max = bridge.Entry.MaxLength > 0 ? bridge.Entry.MaxLength : 0;
        BottomScreenInput.Start(bridge.Entry.Text ?? string.Empty, max, bridge.Label, bridge.Numeric);
        BottomScreenInput.TextChanged += bridge.OnText;
        BottomScreenInput.Done        += bridge.OnDone;
    }

    private static void End(Bridge bridge)
    {
        if (bridge.OnText is not null) BottomScreenInput.TextChanged -= bridge.OnText;
        if (bridge.OnDone is not null) BottomScreenInput.Done        -= bridge.OnDone;

        if (ReferenceEquals(_active, bridge))
        {
            _active = null;
            BottomScreenInput.Stop();
        }
    }

    /// <summary>下屏敲字 → 写回上屏控件。</summary>
    private static void ApplyToTarget(Bridge bridge, string text)
    {
        var entry = bridge.Entry;
        int max = entry.MaxLength > 0 ? entry.MaxLength : 0;
        if (max > 0 && text.Length > max) text = text[..max];

        if (string.Equals(entry.Text, text, StringComparison.Ordinal)) return;

        bridge.FromProxy = true;
        try
        {
            entry.Text = text;
            try
            {
                entry.CursorPosition  = text.Length;
                entry.SelectionLength = 0;
            }
            catch { /* 某些平台光标属性受限，忽略 */ }
        }
        finally
        {
            bridge.FromProxy = false;
        }
    }

    /// <summary>上屏控件被别处改值（手柄步进等）→ 同步给下屏代理框。</summary>
    private static void OnTargetTextChanged(Bridge bridge)
    {
        if (bridge.FromProxy) return;
        if (!ReferenceEquals(_active, bridge)) return;
        BottomScreenInput.SyncTarget(bridge.Entry.Text ?? string.Empty);
    }

#if ANDROID
    /// <summary>万一上屏键盘已经弹出来（切双屏前留下的），主动收掉。</summary>
    private static void HideTopKeyboard(Entry entry)
    {
        try
        {
            if (entry.Handler?.PlatformView is not Android.Widget.EditText et) return;

            var imm = et.Context?.GetSystemService(Android.Content.Context.InputMethodService)
                      as Android.Views.InputMethods.InputMethodManager;
            imm?.HideSoftInputFromWindow(et.WindowToken, Android.Views.InputMethods.HideSoftInputFlags.None);
        }
        catch { }
    }
#else
    private static void HideTopKeyboard(Entry entry) => _ = entry;
#endif
}