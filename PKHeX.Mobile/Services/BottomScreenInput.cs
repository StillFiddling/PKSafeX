namespace PKHeX.Mobile.Services;

/// <summary>
/// 真双屏的「键盘在下屏」输入代理。
///
/// 背景：双屏掌机的上屏没有触摸、也不会弹软键盘；上屏一旦弹键盘，
/// 页面/浮层就被顶掉。所以上屏所有输入统一改成「只显示不弹键盘」，
/// 真正吃字符的是下屏页面里那个常驻代理 Entry：它在下屏窗口里拿焦点，
/// 软键盘就跟着在下屏弹出，上屏布局完全不受影响。
///
/// 三类使用方：
///   · ThDialog 输入浮层（上屏只显示值，见 Controls/ThDialog.cs）
///   · 编辑器 / 搜索框等真实 Entry（见 Services/EntryImeProxy.cs）
///   · 下屏自己的搜索框（本来就在下屏，不走这里）
/// </summary>
public static class BottomScreenInput
{
    /// <summary>一次代理输入请求：下屏据此显示输入条、选键盘类型并聚焦代理框。</summary>
    public sealed record Request(string Initial, int MaxLength, string? Label, bool Numeric);

    /// <summary>是否正在代理输入（只有 Active 时下屏的文本变化才会上抛）。</summary>
    public static bool Active { get; private set; }

    /// <summary>当前正在输入的字段名（下屏输入条左侧显示）。</summary>
    public static string? FieldLabel { get; private set; }

    /// <summary>下屏敲字 → 上屏目标刷新文字。</summary>
    public static event Action<string>? TextChanged;

    /// <summary>下屏键盘按了完成（IME 的 Done）。</summary>
    public static event Action? Done;

    /// <summary>下屏页面订阅：请显示输入条并聚焦代理框。</summary>
    internal static event Action<Request>? Requested;

    /// <summary>下屏页面订阅：输入结束，把代理框取消聚焦（顺手把软键盘收掉）。</summary>
    internal static event Action? StopRequested;

    /// <summary>下屏页面订阅：外部改了值，把代理框文字同步过去（不触发回写）。</summary>
    internal static event Action<string>? PrimeRequested;

    /// <summary>下屏代理框是否在线（下屏页面已订阅）。没在线时上屏不要关自己的键盘，否则输入彻底没了。</summary>
    public static bool HasSink => Requested is not null;

    /// <summary>开始代理输入：清空上一轮的订阅、请求下屏聚焦。</summary>
    public static void Start(string initial, int maxLength, string? label = null, bool numeric = false)
    {
        Active = true;
        FieldLabel = label;
        Requested?.Invoke(new Request(initial ?? string.Empty, maxLength, label, numeric));
    }

    /// <summary>结束代理输入（回传结果或取消时都要调）。</summary>
    public static void Stop()
    {
        Active = false;
        FieldLabel = null;
        TextChanged = null;
        Done = null;

        var handler = StopRequested;
        if (handler is null) return;
        if (MainThread.IsMainThread) handler();
        else MainThread.BeginInvokeOnMainThread(handler);
    }

    /// <summary>
    /// 目标控件被别处改了值（手柄左右步进、页面重算等）时同步给代理框，
    /// 否则下一次敲字会拿旧文字把新值覆盖回去。
    /// </summary>
    public static void SyncTarget(string text)
    {
        if (Active) PrimeRequested?.Invoke(text ?? string.Empty);
    }

    internal static void RaiseText(string text)
    {
        if (Active) TextChanged?.Invoke(text ?? string.Empty);
    }

    internal static void RaiseDone()
    {
        if (Active) Done?.Invoke();
    }
}