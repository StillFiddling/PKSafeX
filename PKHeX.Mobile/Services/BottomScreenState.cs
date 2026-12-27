using PKHeX.Core;
using PKHeX.Mobile.Controls;

namespace PKHeX.Mobile.Services;

/// <summary>下屏当前该显示哪一屏。</summary>
public enum BottomKind
{
    Home,       // 首页：存档列表 + 5 个功能键
    Dex,        // 图鉴：已捕获统计 + 当前宝可梦
    Gift,       // 神秘礼物：礼物库信息 + 导入/已领取
    Box,        // 箱子：6×5 格子（或双屏 1.4 的控件区）
    Bank,       // 银行：6×5 格子（或双屏 1.4 的控件区）
    Detail,     // 双屏 1.4：宝可梦详情态的下屏动作区（Y 叫声 / X 存入 / 放生 / 编辑 或 银行页的取出/抓取）
    Settings,   // 设置：二级菜单
    Sheet,      // 下屏浮层：Start 操作菜单 / 银行管理菜单 / 存档切换 / 放生确认 / 已领取礼物
    Editor,     // 编辑器（真双屏 1.4）：合法性报告 +「返回 · 保存」常驻下屏
}

/// <summary>属性小胶囊（图鉴下屏用）。</summary>
public sealed class BottomPill
{
    public required string Text  { get; init; }
    public Color           Color { get; init; } = Colors.Gray;
}

/// <summary>
/// 底栏的一枚按键徽章。
/// 直接包住主屏用的 <see cref="HintSpec"/>：键名、配色、文案、动作全部沿用主屏那一份，
/// 下屏只是把它画成同一个 <c>HintChips</c> 徽章、放到 512 宽的版式里。
/// </summary>
public sealed class BottomHint
{
    public required HintSpec Spec { get; init; }
}

/// <summary>图鉴下屏的数据快照。</summary>
public sealed class BottomDexModel
{
    public required string      Title       { get; init; }
    public string               Caught      { get; init; } = "";
    public string               Note        { get; init; } = "";
    public string               SpeciesName { get; init; } = "???";
    public string               SpeciesNum  { get; init; } = "";
    public IReadOnlyList<BottomPill> Pills  { get; init; } = Array.Empty<BottomPill>();
    public string               SaveChip    { get; init; } = "";   // 左列底部存档 chip（Kami · Pokémon Y）
    // 存档入口三件套：名字 / 副信息 / 头像，下屏用单屏同一颗 SaveChipView 画
    public string               SaveName    { get; init; } = "";
    public string               SaveMeta    { get; init; } = "";
    public Microsoft.Maui.Controls.ImageSource? SaveIcon { get; init; }
    public Action?              OnSaveChip  { get; init; }   // 点存档 chip / 点物种块 → 打开存档切换
    public Action?              OnBack      { get; init; }
}

/// <summary>礼物页下屏的数据快照。</summary>
public sealed class BottomGiftModel
{
    public required string Title        { get; init; }
    public string          Count        { get; init; } = "";
    public string          PrimaryText  { get; init; } = "";
    public string          SecondaryText{ get; init; } = "";
    public string          StatusText   { get; init; } = "";
    public bool            HasSearch    { get; init; }
    public string          SearchText   { get; init; } = "";
    public string          SearchHint   { get; init; } = UiText.SearchSpecies;
    public Action<string>? OnSearch     { get; init; }
    public Action?         OnClearSearch{ get; init; }
    public IReadOnlyList<BottomHint> Hints { get; init; } = Array.Empty<BottomHint>();
    // 存档入口（与箱子 / 银行 / 图鉴同一颗 SaveChipView，底栏左侧）
    public string          SaveName    { get; init; } = "";
    public string          SaveMeta    { get; init; } = "";
    public Microsoft.Maui.Controls.ImageSource? SaveIcon { get; init; }
    public Action?         OnSaveChip  { get; init; }
    public Action?         OnPrimary    { get; init; }
    public Action?         OnSecondary  { get; init; }
    public Action?         OnBack       { get; init; }
}

/// <summary>6×5 格子（箱子 / 银行共用）下屏的数据快照。</summary>
public sealed class BottomGridModel
{
    public required string Title      { get; init; }   // 箱子 3 / 31  |  银行 1 / 5
    public required string BoxName    { get; init; }
    public required PKM?[] Slots      { get; init; }
    public int             Cursor     { get; set; }
    public int             Selected   { get; set; } = -1;
    /// <summary>「抓起中」的格子（搬运/放入模式）：下屏把它画成半透明 + 绿框，跟主屏一致；-1 = 没抓起。</summary>
    public int             Grab       { get; set; } = -1;
    public required Action<int> OnSlot { get; init; }
    /// <summary>长按 350ms（＝主屏长按/长按 A 打开详情）。搬移、搜索态下页面里自己判空。</summary>
    public Action<int>? OnHold { get; init; }
    public required Action<int> OnStep { get; init; }   // +1 下一箱，-1 上一箱

    // 搜索栏（箱子有、银行没有）
    public bool            HasSearch    { get; init; }
    public string          SearchText   { get; init; } = "";
    public string          SearchHint   { get; init; } = UiText.SearchSpecies;
    public Action<string>? OnSearch     { get; init; }
    public Action?         OnClearSearch{ get; init; }

    // 信息条 / 底栏（信息条三行：编号 / 名字 / 等级，浮在格子区左下、存档胶囊正上方）
    public string          InfoNum     { get; init; } = "";
    public string          InfoName    { get; init; } = "";
    public string          InfoLevel   { get; init; } = "";
    public int             InfoTypeId1 { get; init; } = -1;
    public int             InfoTypeId2 { get; init; } = -1;
    public string          SaveChip    { get; init; } = "";
    // 存档入口三件套（名字 / 副信息 / 头像），与箱子里那颗同一个控件同一份样式
    public string          SaveName    { get; init; } = "";
    public string          SaveMeta    { get; init; } = "";
    public Microsoft.Maui.Controls.ImageSource? SaveIcon { get; init; }
    public string          Banner      { get; init; } = "";
    public string          NavRight    { get; init; } = "";
    public IReadOnlyList<BottomHint> Hints { get; init; } = Array.Empty<BottomHint>();
    public Action?         OnSaveChip  { get; init; }
    public Action?         OnNavRight  { get; init; }
    public Action?         OnBack     { get; init; }
    public string          HintSlot   { get; init; } = UiText.HintSelectPlace;

    /// <summary>
    /// 双屏 1.4：上屏显示格子、下屏只显示控件区（换箱行 + 整行搜索 + 底栏存档/徽章/右侧导航），
    /// 不再重画 6×5 格子和信息条。格子页（Box/Bank）在双屏分支统一传 true。
    /// </summary>
    public bool            ControlsOnly { get; init; }
}

/// <summary>双屏 1.4 详情态下屏动作区的一枚动作按钮。</summary>
public sealed class BottomDetailAction
{
    public required string Key       { get; init; }   // 按键名：Y / X / A / -
    public required string Text      { get; init; }
    public string          ColorHex  { get; init; } = "#EDF0FF";
    public required Action OnTap     { get; init; }
}

/// <summary>
/// 双屏 1.4：宝可梦详情按需打开时的下屏动作区快照。
/// 详情内容（立绘/招式/能力/详情 2×2）画在上屏，下屏只放动作按钮（可触屏 + 十字上下 + A 激活），
/// 底部徽章显示 B 返回 / L1 R1 切换。
/// </summary>
public sealed class BottomDetailModel
{
    public required string Title    { get; init; }   // 名字 · Lv.xx
    public string          Subtitle { get; init; } = "";
    public IReadOnlyList<BottomDetailAction> Actions { get; init; } = Array.Empty<BottomDetailAction>();
    public IReadOnlyList<BottomHint> Hints { get; init; } = Array.Empty<BottomHint>();
    public Action?         OnBack   { get; init; }
    /// <summary>十字上下高亮 / 触屏焦点与 A 激活用的行号（0 起）。</summary>
    public int             Cursor   { get; set; }
}

/// <summary>
/// 编辑器（真双屏 1.4）下屏快照：合法性报告 + 底部一行「返回 · 保存」。
/// 只能放字符串与回调 —— 下屏是独立窗口的 BottomScreenPage，不能引用上屏控件。
/// </summary>
public sealed class BottomEditorModel
{
    public required string Title    { get; init; }   // 名字 · Lv.
    public string          Subtitle { get; init; } = "";   // 当前标签名（数值 / 招式 / …）
    public string          VerdictText { get; init; } = "";                 // ✓ 合法 / ✗ 非法 / 检测中…
    public string          VerdictColorHex { get; init; } = "#8892B5";
    /// <summary>失败项（或「全部 N 项检测通过」那一行）。</summary>
    public IReadOnlyList<BottomEditorLine> IssueLines { get; init; } = Array.Empty<BottomEditorLine>();
    public string          EncounterText { get; init; } = "";
    /// <summary>全部检测项（点开才铺出来）。</summary>
    public IReadOnlyList<BottomEditorLine> AllLines { get; init; } = Array.Empty<BottomEditorLine>();
    public bool            AllExpanded { get; init; }
    public bool            Dirty { get; init; }       // true = 有未保存改动（保存按钮高亮）
    public Action?         OnBack { get; init; }
    public Action?         OnSave { get; init; }
    public Action?         OnToggleAll { get; init; }
}

/// <summary>下屏编辑器里的一行文字（带颜色，不引用上屏控件）。</summary>
public sealed class BottomEditorLine
{
    public required string Text { get; init; }
    public string ColorHex { get; init; } = "#8892B5";
}

/// <summary>下屏浮层的一行：主文字 + 副文字 + 右侧标记（如「当前」）。</summary>
public sealed class BottomSheetRow
{
    public required string Text { get; init; }
    public string?         Sub  { get; init; }
    public string?         Tag  { get; init; }
}

/// <summary>
/// 下屏居中浮层：箱子 Start 操作菜单、银行管理菜单、存档切换、已领取礼物都走这一份。
/// 定稿口径是这些弹窗落在下屏，真双屏下屏是独立窗口、搬不过去视图，所以在下屏窗口里按数据重建。
/// </summary>
public sealed class BottomSheetModel
{
    public required string Title { get; init; }
    public string?        Note  { get; init; }
    public IReadOnlyList<BottomSheetRow> Rows { get; init; } = Array.Empty<BottomSheetRow>();
    public required Action<int> OnPick { get; init; }
    public Action?        OnDismiss { get; init; }

    /// <summary>
    /// 手柄十字高亮行。默认 -1 = 打开时不高亮任何一行（A 不执行任何行，按方向键才落到首/末行）。
    /// 需要打开即高亮某一行时在构造处显式赋值。改完由 <see cref="BottomScreenState.MoveSheetCursor"/> 通知下屏只重画高亮。
    /// </summary>
    public int            Cursor { get; set; } = -1;
}

/// <summary>设置页下屏的二级菜单快照。</summary>
public sealed class BottomMenuModel
{
    public required string   Title   { get; init; }
    public required string[] Items   { get; init; }
    public int               Cursor  { get; init; }
    public required Action<int> OnPick { get; init; }
    public Action?           OnBack    { get; init; }
}

/// <summary>
/// 下屏内容的唯一驱动源：各页面在「进场 / 状态变了 / 离开」时推一份快照过来，
/// 副屏窗口里的 <see cref="PKHeX.Mobile.Pages.BottomScreenPage"/> 只负责照着画。
///
/// 不搬视图、不跨窗口引用控件，只传数据和回调 —— 这是方案 A（副屏独立窗口）能成立的前提。
/// 回调都是「点一下等于主屏点一下」，由页面自己保证在 UI 线程上执行。
/// </summary>
public static class BottomScreenState
{
    public static BottomKind Kind    { get; private set; } = BottomKind.Home;
    public static object?    Payload { get; private set; }

    /// <summary>
    /// 浮层下面的那一页（Sheet 打开前的内容）。下屏弹窗是「浮在当前页面之上」的，
    /// 打开弹窗时底页要留着，所以单独记一份最近的非 Sheet 快照。
    /// </summary>
    public static BottomKind BaseKind    { get; private set; } = BottomKind.Home;
    public static object?    BasePayload { get; private set; }

    /// <summary>下屏内容变化通知（下屏窗口订阅）。</summary>
    public static event Action? Changed;

    private static void Set(BottomKind kind, object? payload)
    {
        if (kind != BottomKind.Sheet)
        {
            BaseKind    = kind;
            BasePayload = payload;
        }
        Kind    = kind;
        Payload = payload;
        Raise();
    }

    /// <summary>同一份快照、数据变了重画一次（光标移动、格子加载完成等）。</summary>
    public static void Refresh() => Raise();

    /// <summary>格子页只挪光标/选中框：不换快照，下屏原地重画。</summary>
    public static void MoveGridCursor(int cursor, int selected, int grab = -1)
    {
        if (Payload is BottomGridModel g)
        {
            g.Cursor   = cursor;
            g.Selected = selected;
            g.Grab     = grab;
        }
        Raise();
    }

    private static void Raise()
    {
        var handler = Changed;
        if (handler is null) return;
        if (MainThread.IsMainThread)
        {
            handler();
            return;
        }
        MainThread.BeginInvokeOnMainThread(handler);
    }

    public static void ToHome()     => Set(BottomKind.Home, null);
    public static void ToDex(BottomDexModel m)   => Set(BottomKind.Dex, m);
    public static void ToGift(BottomGiftModel m) => Set(BottomKind.Gift, m);
    public static void ToBox(BottomGridModel m)  => Set(BottomKind.Box, m);
    public static void ToBank(BottomGridModel m) => Set(BottomKind.Bank, m);
    public static void ToSettings(BottomMenuModel m) => Set(BottomKind.Settings, m);
    public static void ToDetail(BottomDetailModel m) => Set(BottomKind.Detail, m);
    public static void ToSheet(BottomSheetModel m)   => Set(BottomKind.Sheet, m);
    public static void ToEditor(BottomEditorModel m) => Set(BottomKind.Editor, m);

    /// <summary>详情动作区：十字上下挪高亮、A 激活（只改快照里的 Cursor，下屏原地重画高亮）。</summary>
    public static bool MoveDetailCursor(int delta)
    {
        if (Kind != BottomKind.Detail || Payload is not BottomDetailModel d || d.Actions.Count == 0) return false;
        int next = Math.Clamp(d.Cursor + delta, 0, d.Actions.Count - 1);
        if (next == d.Cursor) return false;
        d.Cursor = next;
        Raise();
        return true;
    }

    public static bool ActivateDetailAction()
    {
        if (Kind != BottomKind.Detail || Payload is not BottomDetailModel d || d.Actions.Count == 0) return false;
        d.Actions[Math.Clamp(d.Cursor, 0, d.Actions.Count - 1)].OnTap();
        return true;
    }

    // ── 下屏浮层的手柄导航（真双屏）：浮层就是模态，十字选行、A 执行、B 关闭 ─────────────

    /// <summary>浮层里十字上下挪高亮行（到边界返回 false）。只改快照里的 Cursor 再通知下屏重画高亮，不重建底页。</summary>
    public static bool MoveSheetCursor(int delta)
    {
        if (Kind != BottomKind.Sheet || Payload is not BottomSheetModel s || s.Rows.Count == 0) return false;
        // 打开时没有高亮行（Cursor = -1）：第一次按方向键落到首行（下）或末行（上）
        int next = s.Cursor < 0
            ? (delta > 0 ? 0 : s.Rows.Count - 1)
            : Math.Clamp(s.Cursor + delta, 0, s.Rows.Count - 1);
        if (next == s.Cursor) return false;
        s.Cursor = next;
        Raise();
        return true;
    }

    /// <summary>
    /// 浮层里 A：选当前高亮行（走浮层自己的 OnPick，与触屏点这一行同出口）。
    /// 没有高亮行时吞掉 A、不执行任何一行（这类浮层不该一打开就被一次 A 触发）。
    /// </summary>
    public static bool ActivateSheetRow()
    {
        if (Kind != BottomKind.Sheet || Payload is not BottomSheetModel s || s.Rows.Count == 0) return false;
        if (s.Cursor < 0) return true;   // 无高亮：吃掉按键，什么都不执行
        s.OnPick(Math.Clamp(s.Cursor, 0, s.Rows.Count - 1));
        return true;
    }

    /// <summary>浮层里 B / 返回：关浮层（走浮层自己的 OnDismiss，与点空白处同出口）。</summary>
    public static bool DismissSheet()
    {
        if (Kind != BottomKind.Sheet || Payload is not BottomSheetModel s) return false;
        s.OnDismiss?.Invoke();
        return true;
    }

#if ANDROID
    /// <summary>
    /// 真双屏：下屏浮层（切换存档 / Start 编辑菜单 / 银行管理 / 我接收的礼物）开着时由它独占手柄键 ——
    /// 十字上下移高亮、A 选中、B 关闭，其余键一律吃掉（浮层是最上层模态，不许穿透到底下页面：
    /// 原来浮层开着时按 B 会直接回上一页、按 A/十字会操作底下的格子）。
    /// 各页面在 OnGamepadKey 最前面调它；返回 true 表示这颗键已被浮层消费。
    /// </summary>
    public static bool HandleSheetKey(Android.Views.Keycode keyCode)
    {
        if (Kind != BottomKind.Sheet || Payload is not BottomSheetModel) return false;
        switch (keyCode)
        {
            case Android.Views.Keycode.DpadUp:   MoveSheetCursor(-1); return true;
            case Android.Views.Keycode.DpadDown: MoveSheetCursor(+1); return true;
            case Android.Views.Keycode.ButtonA:  ActivateSheetRow();  return true;
            case Android.Views.Keycode.ButtonB:  DismissSheet();      return true;
            default: return true;   // 其余键全吃
        }
    }
#endif

    /// <summary>页面离开时收尾：只有当前仍停在这一屏才回首页，避免误清别人的状态。</summary>
    public static void Leave(BottomKind kind)
    {
        if (Kind == kind) ToHome();
    }
}
