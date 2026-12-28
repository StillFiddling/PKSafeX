using PKHeX.Core;
using PKHeX.Drawing.Mobile.QR;
using PKHeX.Mobile.Services;
using SkiaSharp;
using SkiaSharp.Views.Maui;
using Microsoft.Maui.Graphics;
using static PKHeX.Mobile.Services.ThemeService;

namespace PKHeX.Mobile.Pages;

[QueryProperty(nameof(BoxIndexParam),  "box")]
[QueryProperty(nameof(SlotIndexParam), "slot")]
[QueryProperty(nameof(IsPartyParam),   "party")]
public partial class PkmEditorPage : ContentPage
{
    private PKM? _pk;
    private int  _boxIndex;
    private int  _slotIndex;
    private bool _isParty;
    private readonly FileSystemSpriteRenderer _sprites = new();
    private readonly GameStrings _strings = GameLang.Strings;
    private int  _currentTab = 0;

    // 招式 / 特性 / 携带道具 / 语言不再用原生 Picker：选中值由这里保存，脏判定与保存写回直接读它。
    private readonly int[] _moveSelected = new int[4];
    private readonly int[] _moveBaseline = new int[4];
    private readonly int[] _movePPSelected = new int[4];
    private readonly int[] _movePPBaseline = new int[4];
    private readonly int[] _movePPUps = new int[4];
    private readonly int[] _movePPUpsBaseline = new int[4];
    private readonly int[] _relearnSelected = new int[4];
    private readonly int[] _relearnBaseline = new int[4];
    private bool _relearnLocked;
    private int _relearnCheckEpoch;
    private List<EditorSelectEntry>? _moveEntries;
    private bool _suppressMovePpText;
    private static readonly string[] NatureStatNames = ["攻击", "防御", "特攻", "特防", "速度"];
    private int _heldItemSelected;
    private int _heldItemBaseline;
    private bool _heldItemLocked;
    private bool _statsLocked;
    private int _languageSelected;
    private int _languageBaseline;
    private int _natureSelected;
    private int _natureBaseline;
    private bool _natureLocked;
    private int _abilitySelected = -1;
    private int _abilityBaseline = -1;
    private bool _abilityLocked;
    private int _genderSelected;
    private int _genderBaseline;
    private bool _genderLocked;
    private List<EditorSelectEntry>? _heldItemEntries;
    private List<AbilityOption> _abilityOptions = [];
    private sealed record AbilityOption(int Id, string Name, string Display);
    private static readonly string[] GenderNames = ["♂", "♀", "—"];

    // 下标就是 LanguageID。
    private static readonly string[] LanguageNames =
    [
        "无（0）", "Japanese", "English", "French", "Italian", "German",
        "—", "Spanish", "Korean", "Chinese (S)", "Chinese (T)", "Spanish (LATAM)",
    ];

    /// <summary>载入时的 PID 文本，用来判断用户是否真的改过 PID 框。</summary>
    private string _loadedPidText = "";
    /// <summary>载入时的隐藏昵称状态：一键修改可能只改 IsNicknamed / 原始字节而显示文本不变。</summary>
    private bool _loadedIsNicknamed;
    private string _loadedNicknameTrash = "";
    /// <summary>用户是否亲手拨过闪光开关（载入/刷新时的赋值不算）。</summary>
    private bool _shinyTouched;
    /// <summary>填充或刷新控件期间为 true，用来吞掉控件自身触发的事件。</summary>
    private bool _populating;
    /// <summary>应用改动前的拦截原因（目前只有「性别与物种不匹配」）。</summary>
    private string? _applyError;

    private int[]      _focusRow = new int[6];
    private Border[][] _tabRows  = null!;
    /// <summary>上下键长按连发（滚到首/末行自动停）。</summary>
    private readonly KeyRepeater _dpadRepeat = new();

    private const int DpadRepeatDelayMs    = 320;
    private const int DpadRepeatIntervalMs = 90;

    public string? BoxIndexParam  { set => int.TryParse(value, out _boxIndex); }
    public string? SlotIndexParam { set => int.TryParse(value, out _slotIndex); }
    public string? IsPartyParam   { set => _isParty = value == "1"; }

    private readonly ISecondaryDisplay _secondary;
    private readonly SessionState      _session;

    static PkmEditorPage()
    {
#if ANDROID
        // Android 原生 Entry 自带上下内边距和字体留白，昵称框在 36dp 内会裁字。
        // 昵称框清零 padding/字体留白并垂直居中。
        Microsoft.Maui.Handlers.EntryHandler.Mapper.AppendToMapping("PkmEditorCenterEntry", (handler, view) =>
        {
            if (view is not Entry e || e.StyleId != "PkmEditorNicknameEntry")
                return;

            var native = handler.PlatformView;
            native.Gravity = Android.Views.GravityFlags.CenterVertical | Android.Views.GravityFlags.CenterHorizontal;
            native.SetPadding(0, 0, 0, 0);
            native.SetMinHeight(0);
            native.SetMinimumHeight(0);
            native.SetIncludeFontPadding(false);
            native.SetSingleLine(true);
        });
#endif
    }

    public PkmEditorPage(ISecondaryDisplay secondary, SessionState session)
    {
        _secondary = secondary;
        _session   = session;
        InitializeComponent();

        BuildTabRows();

        // 用户亲手拨开关才算「想改闪光」，避免载入/刷新时的赋值被当成意图。
        ShinySwitch.Toggled += OnShinyToggled;
    }

    private void BuildTabRows()
    {
        _tabRows =
        [
            [Row_Nickname, Row_Level, Row_Nature, Row_Ability, Row_Gender, Row_Shiny,
             Row_IvHp, Row_IvAtk, Row_IvDef, Row_IvSpA, Row_IvSpD, Row_IvSpe,
             Row_EvHp, Row_EvAtk, Row_EvDef, Row_EvSpA, Row_EvSpD, Row_EvSpe],
            [Row_Move1, Row_Move2, Row_Move3, Row_Move4,
             Row_Relearn1, Row_Relearn2, Row_Relearn3, Row_Relearn4],
            [Row_MetLevel, Row_Ball, Row_MetLoc, Row_OriginGame],
            [Row_OTName, Row_TID, Row_SID, Row_Language],
            [Row_Happiness, Row_HeldItem, Row_PID, Row_Markings],
            [],   // Legal tab — read-only, no navigable rows
        ];
    }

    private static Color ThemeColor(string key, string fallback)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var v) == true && v is Color c)
            return c;
        return Color.FromArgb(fallback);
    }

    private void UpdateRowHighlight()
    {
        var rows = _tabRows[_currentTab];
        var focusedBg     = ThemeColor("ThSettingsRowFocus", "#182845");
        var focusedStroke = ThemeColor("ThAccent",           "#3B8BFF");
        var normalBg      = ThemeColor("ThSettingsRow",      "#111827");

        for (int i = 0; i < rows.Length; i++)
        {
            bool focused = i == _focusRow[_currentTab];
            rows[i].BackgroundColor = focused ? focusedBg : normalBg;
            rows[i].Stroke          = focused ? focusedStroke : Colors.Transparent;
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        SubscribeEditorInput();
        _secondary.Show();

        // 页面单例复用：进场先复位选择框的打开状态。
        // 若上一次是「点开选择框后没选就返回」，IsOpen 会被 MAUI 一直留在 true 上，
        // 处理器重建时 MapIsOpen 就会把选择框再弹一次。
        ResetPickerDialogs();
        // 1.3.4：选择项改成自绘浮层（原生 Picker 已从 XAML 移除），进场把它关掉。
        CloseSelectOverlay();

        await LoadCurrentSlotAsync();

        ApplyDualLayout();
        PushBottomEditor();
    }

    // ──────────────────────────────────────────────
    //  真双屏 1.4：合法报告与「返回 · 保存」常驻下屏
    // ──────────────────────────────────────────────

    /// <summary>当前是不是「双屏把按钮和合法报告放去下屏」的布局。</summary>
    private bool _dualLayout;

    /// <summary>双屏时上屏标签数（隐藏 ⚖，只剩 5 个）；单屏仍是 6 个。</summary>
    private int TabCount => _dualLayout ? 5 : 6;

    private static readonly string[] TabNames = ["数值", "招式", "相遇", "初训家", "其他", "⚖ 合法"];

    // 合法性结论快照：RunLegalityAsync 里填，PushBottomEditor 只负责搬给下屏
    private string _legalVerdictText    = "";
    private string _legalVerdictColor   = "#8892B5";
    private string _legalEncounterText  = "";
    private readonly List<BottomEditorLine> _legalIssueLines = [];

    /// <summary>改动后重新判定的防抖计数：连续改值时只让最后一次真正跑。</summary>
    private int _legalityEpoch;

    /// <summary>
    /// 按是否有真双屏切换布局：双屏把「← 返回」「保存」按钮和 ⚖ 标签从手机上屏拿掉，
    /// 改由下屏承载；单屏一切照旧（项目规则：单屏双屏功能一致，只是入口不同）。
    /// </summary>
    private void ApplyDualLayout()
    {
        bool dual = Services.BottomScreen.IsRealDual;

        // 底栏提示跟着布局走：双屏下返回/保存都在下屏，上屏不能再写「▶ 保存」。
        if (BottomHintLabel is not null)
            BottomHintLabel.Text = dual ? UiText.EditorHintDual : UiText.EditorHint;

        if (_dualLayout == dual)
        {
            if (dual) PushBottomEditor();
            return;
        }
        _dualLayout = dual;

        BackButton.IsVisible = !dual;
        SaveButton.IsVisible = !dual;
        TabLegal.IsVisible   = !dual;

        // 标签栏列数跟着变：双屏 5 列，单屏 6 列
        TabBar.ColumnDefinitions.Clear();
        for (int i = 0; i < (dual ? 5 : 6); i++)
            TabBar.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        if (dual && _currentTab > 4) SwitchTab(4);
        if (dual) PushBottomEditor();
    }

    /// <summary>把合法性结论与当前标签推给下屏（单屏直接返回，什么都不做）。</summary>
    private void PushBottomEditor()
    {
        if (!_dualLayout || !Services.BottomScreen.IsRealDual) return;

        var tabName = TabNames[Math.Clamp(_currentTab, 0, TabNames.Length - 1)];
        var title   = _pk is null
            ? "编辑器"
            : $"{SpeciesLabel.Text}  {SubtitleLabel.Text}".Trim();

        Services.BottomScreenState.ToEditor(new BottomEditorModel
        {
            Title           = title,
            Subtitle        = tabName,
            VerdictText     = _legalVerdictText,
            VerdictColorHex = _legalVerdictColor,
            IssueLines      = _legalIssueLines.ToArray(),
            EncounterText   = _legalEncounterText,
            AllLines        = _legalityDetail
                .Select(r => new BottomEditorLine
                {
                    Text     = (r.Bad ? "✗ " : "✓ ") + r.Text,
                    ColorHex = r.Bad ? "#FF7A7A" : "#7A88AA",
                })
                .ToArray(),
            AllExpanded     = _legalityDetailExpanded,
            Dirty           = _dirty,
            OnBack          = () => _ = ConfirmLeaveAsync(),
            OnSave          = () => _ = SaveAsync(announce: true),
            OnToggleAll     = ToggleLegalityDetailFromBottom,
        });
    }

    /// <summary>下屏点「查看全部检测项」或手柄 X：展开/收起，两处共用一份状态。</summary>
    private void ToggleLegalityDetailFromBottom()
    {
        if (_legalityDetail.Count == 0) return;
        OnLegalityDetailTapped(null, null!);
        PushBottomEditor();
    }

    /// <summary>
    /// 按 <see cref="_pk"/> 重刷页头摘要（编号 + 名字、等级 / 闪光 / 性格）。
    /// 载入时由 PopulateControls 写，改动后由 ScheduleLegalityRefresh 写，两处口径一致。
    /// </summary>
    private void RefreshSummaryLabels()
    {
        if (_pk is null) return;
        var pk = _pk;
        var speciesName = pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species] : pk.Species.ToString();

        SpeciesLabel.Text = $"#{pk.Species:000} {speciesName}";
        SubtitleLabel.Text = $"Lv.{pk.CurrentLevel}" +
            (pk.IsShiny ? " ★" : "") +
            $"  {GameLang.GetNatureName(pk, _strings.natures)}";
    }

    /// <summary>
    /// 改动停下来后重跑一次合法性，并把新结论 / 页头摘要刷到下屏。
    /// 1.4：双屏下「⚖ 合法」标签是隐藏的，改动后不重跑就会一直挂着进页时的旧结论。
    /// 单屏同样生效（功能一致，只是结论还额外显示在本页）。
    /// </summary>
    private async void ScheduleLegalityRefresh()
    {
        var epoch = ++_legalityEpoch;
        try { await Task.Delay(150); }
        catch (TaskCanceledException) { return; }
        if (epoch != _legalityEpoch) return;   // 期间又改了，交给最新那次
        if (_pk is null || _populating) return;

        // 界面上的值要先落进 _pk，否则判定读到的还是旧值。
        // 返回 false 说明这组值有算不出的组合（如性别与闪光冲突），保留上一次结论，等保存时再报错。
        if (!TryApplyChanges()) return;

        RefreshSummaryLabels();
        // announce: false —— 已经有结论时不再推「检测中…」，避免每次改值下屏都闪一下。
        await RunLegalityAsync(announce: false, pushBottom: false);
        // 下屏这时可能正挂着浮层（比如按了返回弹的「改动尚未保存」），
        // 往里推结论会把浮层顶掉，所以只在不是浮层时才刷新编辑器层。
        if (Services.BottomScreenState.Kind != BottomKind.Sheet) PushBottomEditor();
    }

    /// <summary>
    /// 双屏的「改动尚未保存」确认：弹在下屏（BottomKind.Sheet），
    /// 与放生确认同一套自绘浮层；单屏仍用上屏 ThDialog。
    /// 默认高亮落在「保存」——「不保存」会丢改动，不占默认位。
    /// </summary>
    private async Task<Controls.ThConfirmResult> ConfirmLeaveOnBottomAsync()
    {
        var tcs = new TaskCompletionSource<Controls.ThConfirmResult>();

        void Finish(Controls.ThConfirmResult result)
        {
            PushBottomEditor();        // 浮层底下就是编辑器层，关掉要还原
            tcs.TrySetResult(result);
        }

        Services.BottomScreenState.ToSheet(new BottomSheetModel
        {
            Title = "改动尚未保存",
            Note  = "这只宝可梦的修改还没写入存档文件。是否保存？",
            Rows  =
            [
                new BottomSheetRow { Text = "保存" },
                new BottomSheetRow { Text = "不保存" },
            ],
            Cursor    = 0,
            OnPick    = i => Finish(i == 0 ? Controls.ThConfirmResult.Accepted : Controls.ThConfirmResult.Cancelled),
            OnDismiss = () => Finish(Controls.ThConfirmResult.Dismissed),
        });

        return await tcs.Task;
    }

    private void SubscribeEditorInput()
    {
#if ANDROID
        // 先 - 再 +：编辑器是单例页面，复用进场时不能挂上第二份订阅
        GamepadRouter.KeyReceived -= OnGamepadKey;
        GamepadRouter.KeyReceived += OnGamepadKey;
        // 本页左右是 AdjustCurrentRow（改值），不允许摇杆左右连发，否则等级/招式会一路滚
        GamepadRouter.HorizontalRepeatPermitted = false;
        BackCoordinator.Bind(HandleBackAction);
#endif
    }

private void UnsubscribeEditorInput()
    {
#if ANDROID
        BackCoordinator.Unbind(HandleBackAction);
        GamepadRouter.KeyReceived -= OnGamepadKey;
        GamepadRouter.HorizontalRepeatPermitted = true;
#endif
        StopDpadRepeat();
        ResetPickerDialogs();
    }

    /// <summary>
    /// 按当前 _boxIndex/_slotIndex/_isParty 把那只宝可梦载进来。
    /// 整页进场（OnAppearing）与双屏嵌入下屏（LoadEmbeddedAsync）共用这一份。
    /// </summary>
    private async Task LoadCurrentSlotAsync()
    {
        if (_session.ActiveSave is null) return;

        _pk = _isParty
            ? _session.ActiveSave.GetPartySlotAtIndex(_slotIndex)
            : _session.ActiveSave.GetBoxSlotAtIndex(_boxIndex, _slotIndex);

        // 复用同一页面实例（AddSingleton）：每次进场都要复位一次性状态
        _dirtyHooked = false;          // 填充过程不算用户改动
        SwitchTab(0);                  // 每次进场回到「能力」页，避免停在上一只的标签上
        PopulateControls();            // 先把文字/数值填好（立绘随后补，避免"进了页但空着"）
        _dirty         = false;
        LegalityBadge.Text = "";
        EncounterTypeLabel.Text = "—";
        LegalityDetailToggle.IsVisible = false;
        LegalityDetailList.IsVisible   = false;
        LegalityDetailList.Children.Clear();
        _legalityDetail.Clear();
        HookDirtySignals();            // 内部只在首次真正挂钩，避免重复订阅
        AttachImeProbe();              // 1.4.0 输入探针：只记日志，不改任何输入行为
        AttachInputProxy();            // 1.4.x 真双屏：本页所有输入框的键盘统一放到下屏
        RefreshSaveButton();
        SpriteCanvas.InvalidateSurface();
        UpdateRowHighlight();
        ScheduleRelearnLegalityCheck();

        await _sprites.PreloadBoxAsync([_pk]);
        SpriteCanvas.InvalidateSurface();   // 立绘到位后重绘

        // 1.4 双屏：合法性结论常驻下屏——进页就先跑一次，
        // 不再依赖切到「⚖ 合法」（双屏下该标签已隐藏）或「相遇」页才触发。
        _ = RunLegalityAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        UnsubscribeEditorInput();
        // 下屏代理输入还挂着就收掉（不可聚焦的 Entry 收不到 Unfocused，必须主动收）
        EntryImeProxy.EndActive();
        // 离开时把 IsOpen 复位：MAUI 关闭选择框时不会重置它，
        // 留着 true 会让下次进入本页时处理器重建又把选择框弹出来。
        ResetPickerDialogs();
        // 1.3.4：自绘选择浮层同样要关，否则下次进页它还在。
        CloseSelectOverlay();
        // 复用实例：清掉路由参数残留，下一次没带 party 参数时不会沿用上次的值
        _isParty   = false;
        _boxIndex  = 0;
        _slotIndex = 0;
    }

// ──────────────────────────────────────────────
    //  双屏嵌入模式（1.4.0）：只占下屏，不再是整页路由
    // ──────────────────────────────────────────────

    /// <summary>当前是否以「嵌在下屏」的方式工作（不自管路由、返回走回调）。</summary>
    public bool IsEmbedded { get; private set; }

    /// <summary>嵌入模式下要关闭时通知宿主（箱子页）把下屏收回详情卡。</summary>
    public event EventHandler? EmbeddedCloseRequested;

    /// <summary>嵌入模式下写回存档成功后通知宿主刷新网格。</summary>
    public event EventHandler? EmbeddedSaved;

    /// <summary>由宿主调用：载入指定格并进入嵌入模式。</summary>
    public async Task LoadEmbeddedAsync(int boxIndex, int slotIndex, bool party)
    {
        IsEmbedded = true;
        _boxIndex  = boxIndex;
        _slotIndex = slotIndex;
        _isParty   = party;

        SubscribeEditorInput();
        ResetPickerDialogs();
        CloseSelectOverlay();   // 1.3.4：嵌入模式同样要复位自绘选择浮层
        await LoadCurrentSlotAsync();
    }

    /// <summary>由宿主调用：收起编辑器时做一次离场清理（不会走 OnDisappearing）。</summary>
    public void EndEmbedded()
    {
        IsEmbedded = false;
        UnsubscribeEditorInput();
        EntryImeProxy.EndActive();   // 嵌入收起同样要把下屏代理输入断干净
        CloseSelectOverlay();
        _isParty   = false;
        _boxIndex  = 0;
        _slotIndex = 0;
    }

    private void CloseEmbedded()
    {
        EmbeddedCloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 把所有 <see cref="Picker"/> 的 <see cref="Picker.IsOpen"/> 复位为 false。
    ///
    /// MAUI（10.0.20）的 PickerHandler 只在 OnClick 里把 IsOpen 置 true，
    /// 关闭对话框时只把 IsFocused 置 false，<b>从不把 IsOpen 写回 false</b>
    /// （对比 DatePicker/TimePicker 都有对应的 HidePickerDialog）。
    /// 而 IsOpen 属于属性映射键，处理器每次重建都会跑一遍全量映射，
    /// MapIsOpen 看到 true 就调 ShowDialog —— 于是「点开过一次选择框」之后，
    /// 每次进入本页都会自动弹出同一个 Picker 的选择框（内容取自当前数据）。
    /// 页面是单例复用的，IsOpen 会一直挂在 true 上，所以必须由我们复位。
    /// </summary>
    private void ResetPickerDialogs()
    {
        var nodes = new Stack<IVisualTreeElement>();
        nodes.Push(this);
        while (nodes.Count > 0)
        {
            var el = nodes.Pop();
            if (el is Picker picker)
            {
                try
                {
                    if (picker.IsOpen) picker.IsOpen = false;
                }
                catch { /* 控件可能已脱离视图树，忽略 */ }
            }
            foreach (var child in el.GetVisualChildren())
                nodes.Push(child);
        }
    }

    private void StopDpadRepeat() => _dpadRepeat.Stop();

    /// <summary>
    /// 按住上下键连续移动焦点。走统一的 <see cref="KeyRepeater"/>：
    /// 首延迟 320ms、之后每 90ms 一行，移动到头（MoveFocus 返回 false）就自己停。
    /// </summary>
    private void StartDpadRepeat(int delta)
        => _dpadRepeat.Start(DpadRepeatDelayMs, DpadRepeatIntervalMs, () => MoveFocus(delta));

    // ──────────────────────────────────────────────
    //  Tab management
    // ──────────────────────────────────────────────

    private void SwitchTab(int tab)
    {
        _currentTab = tab;

        // 面板显示/隐藏会让系统在 layout 阶段重放控件值（setText 即使值没变也会回调
        // TextWatcher），这类回放不是用户改动。同步阶段的回放直接在闸门里吞掉；
        // 拖到 layout 之后才到的回放由 MarkDirty 的「按真实值复核」兜住。
        var hookedWas = _dirtyHooked;
        _dirtyHooked = false;
        try
        {
            StatsPanel.IsVisible  = tab == 0;
            MovesPanel.IsVisible  = tab == 1;
            MetPanel.IsVisible    = tab == 2;
            OTPanel.IsVisible     = tab == 3;
            MiscPanel.IsVisible   = tab == 4;
            LegalPanel.IsVisible  = tab == 5;

            if (tab == 5)
                _ = RunLegalityAsync();
            if (tab == 1)
                ScheduleRelearnLegalityCheck();
            // 「相遇」页要显示「相遇方式」，它由判定算出；进该页顺手算一次，避免停在「—」
            if (tab == 2)
                _ = RunLegalityAsync();

            UpdateTabHighlights();
            UpdateRowHighlight();
            _ = TabScrollView.ScrollToAsync(0, 0, false);
        }
        finally
        {
            _dirtyHooked = hookedWas;
            // 切完按真实值复核一次：布局回放若已同步到控件，这里就能立刻纠正。
            RefreshDirtyNow();
        }
    }

    private void UpdateTabHighlights()
    {
        var selected   = ThemeColor("ThAccent",         "#3B8BFF");
        var unselected = ThemeColor("ThNavBtnBg",        "#1A2040");
        var selText    = ThemeColor("ThTextPrimary",     "#EDF0FF");
        var unselText  = ThemeColor("ThTextSecondary",   "#8892B5");

        TabStats.BackgroundColor  = _currentTab == 0 ? selected : unselected;
        TabMoves.BackgroundColor  = _currentTab == 1 ? selected : unselected;
        TabMet.BackgroundColor    = _currentTab == 2 ? selected : unselected;
        TabOT.BackgroundColor     = _currentTab == 3 ? selected : unselected;
        TabMisc.BackgroundColor   = _currentTab == 4 ? selected : unselected;
        TabLegal.BackgroundColor  = _currentTab == 5 ? selected : unselected;

        TabStats.TextColor  = _currentTab == 0 ? selText : unselText;
        TabMoves.TextColor  = _currentTab == 1 ? selText : unselText;
        TabMet.TextColor    = _currentTab == 2 ? selText : unselText;
        TabOT.TextColor     = _currentTab == 3 ? selText : unselText;
        TabMisc.TextColor   = _currentTab == 4 ? selText : unselText;
        TabLegal.TextColor  = _currentTab == 5 ? selText : unselText;
    }

    private void OnTabClicked(object sender, EventArgs e)
    {
        int tab = sender == TabStats  ? 0
                : sender == TabMoves  ? 1
                : sender == TabMet    ? 2
                : sender == TabOT     ? 3
                : sender == TabMisc   ? 4
                : 5;
        SwitchTab(tab);
    }

    // ──────────────────────────────────────────────
    //  Gamepad input
    // ──────────────────────────────────────────────

#if ANDROID
    private void OnGamepadKey(Android.Views.Keycode keyCode, Android.Views.KeyEventActions action)
    {
        if (action == Android.Views.KeyEventActions.Up)
        {
            if (keyCode is Android.Views.Keycode.DpadUp or Android.Views.Keycode.DpadDown)
                MainThread.BeginInvokeOnMainThread(StopDpadRepeat);
            return;
        }
        if (action != Android.Views.KeyEventActions.Down) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        // 双屏：下屏浮层（未保存确认）开着时由它独占手柄键，与其它页面同一套语义
        if (Services.BottomScreen.IsRealDual && Services.BottomScreenState.Kind == BottomKind.Sheet)
        {
            Services.BottomScreenState.HandleSheetKey(keyCode);
            return;
        }

        if (_selectOverlayOpen)
        {
            HandleSelectOverlayKey(keyCode);
            return;
        }

        // 双屏代理输入进行中：B＝收掉本次输入（已敲的字保留，不退页面）；
        // A＝正在输入这个字段，忽略；其余动作键先收输入再照常执行，
        // 避免一边打字一边换行/改值把代理写串。
        if (EntryImeProxy.HasActive)
        {
            if (keyCode == Android.Views.Keycode.ButtonA) return;
            EntryImeProxy.TryEndActive();
            if (keyCode == Android.Views.Keycode.ButtonB) return;
        }

        switch (keyCode)
        {
            case Android.Views.Keycode.ButtonL1:
            case Android.Views.Keycode.Button5:
                SwitchTab((_currentTab + TabCount - 1) % TabCount); break;

            case Android.Views.Keycode.ButtonR1:
            case Android.Views.Keycode.Button6:
                SwitchTab((_currentTab + 1) % TabCount); break;

            case Android.Views.Keycode.ButtonX:
                // 双屏：合法报告在下屏，X = 展开 / 收起全部检测项；单屏这颗键仍不绑定
                if (_dualLayout) { ToggleLegalityDetailFromBottom(); break; }
                GamepadRouter.NoteUnbound(keyCode, nameof(PkmEditorPage));
                break;

            case Android.Views.Keycode.ButtonB:
                _ = ConfirmLeaveAsync(); break;

            case Android.Views.Keycode.ButtonStart:
                OnSaveClicked(this, EventArgs.Empty); break;

            case Android.Views.Keycode.DpadUp:
                if (MoveFocus(-1)) StartDpadRepeat(-1);   // 已在首行就不用起连发
                break;

            case Android.Views.Keycode.DpadDown:
                if (MoveFocus(+1)) StartDpadRepeat(+1);
                break;

            case Android.Views.Keycode.DpadLeft:
                AdjustCurrentRow(-1); break;

            case Android.Views.Keycode.DpadRight:
                AdjustCurrentRow(+1); break;

            case Android.Views.Keycode.ButtonA:
                ActivateCurrentRow(); break;

            default:
                GamepadRouter.NoteUnbound(keyCode, nameof(PkmEditorPage));
                break;
        }
    }
#endif

    /// <summary>
    /// 移动焦点行。返回 false 表示已经到头（或本页没有可导航行），连发器据此停止。
    ///
    /// 滚动不再带动画：连发间隔 90ms，带动画的 ScrollToAsync 上一次还没走完就被下一条打断，
    /// 视口会越拖越落后——这正是「长按到不了底」的原因。
    /// </summary>
    private bool MoveFocus(int delta)
    {
        var rows = _tabRows[_currentTab];
        if (rows.Length == 0) return false;   // 合法性页是只读的，没有可导航行
        int next = Math.Clamp(_focusRow[_currentTab] + delta, 0, rows.Length - 1);
        if (next == _focusRow[_currentTab]) return false;   // 已经在首/末行
        _focusRow[_currentTab] = next;
        UpdateRowHighlight();

        var targetRow = rows[next];
        _ = TabScrollView.ScrollToAsync(targetRow, ScrollToPosition.MakeVisible, false);
        return true;
    }

    private void AdjustCurrentRow(int delta)
    {
        var rows = _tabRows[_currentTab];
        if (rows.Length == 0) return;   // 合法性页没有可调整的控件
        var row = rows[Math.Clamp(_focusRow[_currentTab], 0, rows.Length - 1)];
        var tag = row.StyleId;
        if (string.IsNullOrEmpty(tag)) return;

        if (tag.StartsWith("Step:"))
            DoStep(tag[5..], delta);
        else if (tag.StartsWith("Pick:"))
            DoPick(tag[5..], delta);
    }

    private void DoStep(string field, int delta)
    {
        if (_statsLocked && (field.StartsWith("IV_", StringComparison.Ordinal)
                          || field.StartsWith("EV_", StringComparison.Ordinal)))
            return;

        // 空 setter / 位宽受限字段：与 UpdateDerivedFieldLocks、TryApplyChanges 同口径拦截。
        if (_pk is { Format: <= 2 } && field == "SID") return;
        if (_pk is { Format: <= 1 } && field is "Happiness" or "MetLevel") return;
        int metLevelMax = _pk?.Format == 2 ? 63 : 100;

        (Entry? entry, int min, int max) = field switch
        {
            "Level"   => ((Entry?)LevelEntry,    1,     100),
            "IV_HP"   => (IvHpEntry,             0,     31),
            "IV_ATK"  => (IvAtkEntry,            0,     31),
            "IV_DEF"  => (IvDefEntry,            0,     31),
            "IV_SPA"  => (IvSpaEntry,            0,     31),
            "IV_SPD"  => (IvSpdEntry,            0,     31),
            "IV_SPE"  => (IvSpeEntry,            0,     31),
            "EV_HP"   => (EvHpEntry,             0,     252),
            "EV_ATK"  => (EvAtkEntry,            0,     252),
            "EV_DEF"  => (EvDefEntry,            0,     252),
            "EV_SPA"  => (EvSpaEntry,            0,     252),
            "EV_SPD"  => (EvSpdEntry,            0,     252),
            "EV_SPE"  => (EvSpeEntry,            0,     252),
            "MetLevel"  => (MetLevelEntry,       0,     metLevelMax),
            "TID"       => (TIDEntry,            0,     65535),
            "SID"       => (SIDEntry,            0,     65535),
            "Happiness" => (HappinessEntry,      0,     255),
            _           => (null,                0,     0),
        };

        if (entry is null) return;
        int v = int.TryParse(entry.Text, out var x) ? x : min;
        entry.Text = Math.Clamp(v + delta, min, max).ToString();
    }

    private void DoPick(string field, int delta)
    {
        if (field.StartsWith("Move", StringComparison.Ordinal)
            && int.TryParse(field[4..], out var moveNo) && moveNo is >= 1 and <= 4)
        {
            AdjustMove(moveNo - 1, delta);
            return;
        }

        if (field == "HeldItem")
        {
            AdjustHeldItem(delta);
            return;
        }

        if (field == "Language")
        {
            AdjustLanguage(delta);
            return;
        }

        if (field == "Nature")
        {
            AdjustNature(delta);
            return;
        }

        if (field == "Ability")
        {
            AdjustAbility(delta);
            return;
        }

        if (field == "Gender")
        {
            AdjustGender(delta);
            return;
        }
    }

    private void ActivateCurrentRow()
    {
        int tab = _currentTab;
        int row = _focusRow[tab];

        switch (tab)
        {
            case 0: // Stats
                switch (row)
                {
                    case 0:  EntryImeProxy.Activate(NicknameEntry); break;
                    case 1:  EntryImeProxy.Activate(LevelEntry);    break;
                    case 2:  if (!_natureLocked) OpenNatureOverlay(); break;
                    case 3:  if (!_abilityLocked) OpenAbilityOverlay(); break;
                    case 4:  if (!_genderLocked) OpenGenderOverlay(); break;
                    case 5:  ShinySwitch.IsToggled = !ShinySwitch.IsToggled; break;
                    case 6:  EntryImeProxy.Activate(IvHpEntry);     break;
                    case 7:  EntryImeProxy.Activate(IvAtkEntry);    break;
                    case 8:  EntryImeProxy.Activate(IvDefEntry);    break;
                    case 9:  EntryImeProxy.Activate(IvSpaEntry);    break;
                    case 10: EntryImeProxy.Activate(IvSpdEntry);    break;
                    case 11: EntryImeProxy.Activate(IvSpeEntry);    break;
                    case 12: EntryImeProxy.Activate(EvHpEntry);     break;
                    case 13: EntryImeProxy.Activate(EvAtkEntry);    break;
                    case 14: EntryImeProxy.Activate(EvDefEntry);    break;
                    case 15: EntryImeProxy.Activate(EvSpaEntry);    break;
                    case 16: EntryImeProxy.Activate(EvSpdEntry);    break;
                    case 17: EntryImeProxy.Activate(EvSpeEntry);    break;
                }
                break;

            case 1: // Moves
                switch (row)
                {
                    case 0: OpenMoveOverlay(0); break;
                    case 1: OpenMoveOverlay(1); break;
                    case 2: OpenMoveOverlay(2); break;
                    case 3: OpenMoveOverlay(3); break;
                    case 4: OpenRelearnOverlay(0); break;
                    case 5: OpenRelearnOverlay(1); break;
                    case 6: OpenRelearnOverlay(2); break;
                    case 7: OpenRelearnOverlay(3); break;
                }
                break;

            case 2: // Met
                if (row == 0) EntryImeProxy.Activate(MetLevelEntry);
                break;

            case 3: // OT
                switch (row)
                {
                    case 0: EntryImeProxy.Activate(OTNameEntry);    break;
                    case 1: EntryImeProxy.Activate(TIDEntry);       break;
                    case 2: EntryImeProxy.Activate(SIDEntry);       break;
                    case 3: OpenLanguageOverlay();  break;
                }
                break;

            case 4: // Misc
                switch (row)
                {
                    case 0: EntryImeProxy.Activate(HappinessEntry);  break;
                    case 1: OpenHeldItemOverlay();   break;
                    case 2: EntryImeProxy.Activate(PIDEntry);        break;
                }
                break;
        }
    }

    // ──────────────────────────────────────────────
    //  Legality
    // ──────────────────────────────────────────────

    private bool _legalityDetailExpanded;
    private List<LegalityRow> _legalityDetail = [];

    /// <summary>
    /// 明细一行。Copy 非空时在这一行末尾挂「复制」和修改按钮。
    /// 普通昵称非法时一键改回种类默认名；固定昵称配信/交换时改回模板自带的固定昵称。
    /// </summary>
    private sealed record LegalityRow(bool Bad, string Text, string? Copy = null, bool FixedNickname = false);

    /// <summary>一次判定要显示的全部内容（在后台线程算好，回 UI 线程只做渲染）。</summary>
    private sealed record LegalityView(
        bool Valid,
        int InvalidCount,
        int PassedCount,
        string EncounterKind,
        string EncounterDetail,
        IReadOnlyList<LegalityRow> Failures,
        IReadOnlyList<LegalityRow> All);

    /// <param name="announce">
    /// true（进页 / 切到「⚖ 合法」）：先把「检测中…」显示出来再出结果；
    /// false（改动后刷新）：保留上一次结论，等新结果算完直接替换，避免每改一次值下屏都闪一下。
    /// </param>
    /// <param name="pushBottom">算完是否把结论推给下屏。改动刷新传 false，由调用方看下屏是否正挂着浮层再决定。</param>
    private async Task RunLegalityAsync(bool announce = true, bool pushBottom = true)
    {
        if (_pk is null) return;

        if (announce)
        {
            LegalityVerdictLabel.Text      = "检测中…";
            LegalityVerdictLabel.TextColor = Color.FromArgb("#888888");
            LegalityEncounterLabel.Text = "";

            // 双屏：先把「检测中…」推给下屏，结果出来再覆盖
            _legalVerdictText   = "检测中…";
            _legalVerdictColor  = "#888888";
            _legalEncounterText = "";
            _legalIssueLines.Clear();
            PushBottomEditor();
        }

        var pk = _pk;
        var view = await Task.Run(() => Analyze(pk));

        // 渲染结果前统一清空（announce 与否都要清，否则改动刷新会把旧条目越攒越多）
        LegalityIssuesList.Children.Clear();
        LegalityDetailList.Children.Clear();
        LegalityDetailToggle.IsVisible = false;
        LegalityDetailList.IsVisible   = false;
        _legalityDetailExpanded        = false;
        _legalityDetail.Clear();
        _legalIssueLines.Clear();

        bool valid = view.Valid;

        LegalityBadge.Text      = valid ? "✓" : "✗";
        LegalityBadge.TextColor = valid ? Color.FromArgb("#44EE88") : Color.FromArgb("#FF5555");

        LegalityVerdictLabel.Text      = valid ? "✓  合法" : "✗  非法";
        LegalityVerdictLabel.TextColor = valid ? Color.FromArgb("#44EE88") : Color.FromArgb("#FF5555");
        _legalVerdictText  = valid ? "✓  合法" : "✗  非法";
        _legalVerdictColor = valid ? "#44EE88" : "#FF5555";
        _legalIssueLines.Clear();

        if (valid)
        {
            _legalIssueLines.Add(new BottomEditorLine
            {
                Text     = $"全部 {view.PassedCount} 项检测通过。",
                ColorHex = "#44AA66",
            });
            LegalityIssuesList.Children.Add(new Label
            {
                Text      = $"全部 {view.PassedCount} 项检测通过。",
                TextColor = Color.FromArgb("#44AA66"),
                FontSize  = 12,
                Margin    = new Thickness(0, 4),
            });
        }
        else
        {
            foreach (var row in view.Failures)
            {
                _legalIssueLines.Add(new BottomEditorLine
                {
                    Text     = row.Text,
                    ColorHex = "#FF5555",
                });
                var line = new Label
                {
                    Text      = row.Text,
                    TextColor = Color.FromArgb("#FF5555"),
                    FontSize  = 12,
                    Margin    = new Thickness(0, 1),
                };

                if (string.IsNullOrEmpty(row.Copy))
                {
                    LegalityIssuesList.Children.Add(line);
                    continue;
                }

                var actions = new HorizontalStackLayout { Spacing = 6 };
                actions.Add(CreateCopyChip(row.Copy!, 12));
                actions.Add(CreateModifyNicknameChip(row.Copy!, 12, row.FixedNickname));

                var rowLayout = new VerticalStackLayout { Spacing = 2 };
                rowLayout.Add(line);
                rowLayout.Add(actions);
                LegalityIssuesList.Children.Add(rowLayout);
            }
            LegalityIssuesList.Children.Add(new Label
            {
                Text      = $"  {view.InvalidCount} 项问题 · {view.PassedCount} 项通过",
                TextColor = Color.FromArgb("#446688"),
                FontSize  = 11,
                Margin    = new Thickness(0, 8, 0, 0),
            });
        }

        // 相遇方式：判定结果里最有用的一条，⚖ 页和「相遇」页都显示
        LegalityEncounterLabel.Text = view.EncounterDetail.Length == 0
            ? $"相遇方式：{view.EncounterKind}"
            : $"相遇方式：{view.EncounterKind} · {view.EncounterDetail}";
        EncounterTypeLabel.Text = view.EncounterKind;

        // 全部检测项（含通过项），点开才展开
        _legalityDetail.AddRange(view.All);
        LegalityDetailToggle.IsVisible      = _legalityDetail.Count > 0;
        LegalityDetailToggleLabel.Text      = $"查看全部检测项（{_legalityDetail.Count}）";

        // 双屏：相遇说明 + 汇总行也搬过去
        _legalEncounterText = LegalityEncounterLabel.Text;
        if (!valid)
        {
            _legalIssueLines.Add(new BottomEditorLine
            {
                Text     = $"  {view.InvalidCount} 项问题 · {view.PassedCount} 项通过",
                ColorHex = "#446688",
            });
        }
        // 改动刷新时不在这里推：那时下屏可能正挂着「改动尚未保存」浮层，
        // 直接推会把浮层顶掉（调用方负责在不是浮层时再推）。
        if (pushBottom) PushBottomEditor();
    }

    /// <summary>
    /// 后台线程里跑一次判定，并把报告按简体中文逐条展开（含「通过」项）。
    /// PKHeX.Core 自带 legality_zh-hans.json，这里直接用它的本地化上下文，
    /// 不用自己再维护一份翻译表；万一本地化加载失败，退回内部代号，保证页面不空白。
    /// </summary>
    private LegalityView Analyze(PKM pk)
    {
        var la = new LegalityAnalysis(pk);
        var fixedNicknameEncounter = IsFixedNicknameEncounter(la.EncounterOriginal, pk);
        var fixedNickname = fixedNicknameEncounter ? GetFixedNickname(la.EncounterOriginal, pk) : null;

        var failures = new List<LegalityRow>();
        var all      = new List<LegalityRow>(la.Results.Count);

        var localized = false;
        try
        {
            var ctx = LegalityLocalizationContext.Create(la, "zh-Hans");
            foreach (var chk in la.Results)
            {
                string text;
                try { text = ctx.Humanize(chk, verbose: false); }
                catch (Exception) { text = $"{chk.Identifier}: {chk.Result}"; }

                string? copy = null;
                if (!chk.Valid && chk.Identifier == CheckIdentifier.Nickname)
                {
                    if (fixedNicknameEncounter)
                    {
                        text = AppendFixedNicknameDetail(text, fixedNickname);
                        copy = fixedNickname;
                    }
                    else
                    {
                        text = AppendNicknameDetail(text, pk);
                        copy = ExpectedNickname(pk);
                    }
                }
                if (!chk.Valid && chk.Identifier == CheckIdentifier.Encounter)
                    text = AppendEncounterDetail(text, pk, la.EncounterMatch);

                var row = new LegalityRow(!chk.Valid, text, copy, fixedNicknameEncounter);
                all.Add(row);
                if (!chk.Valid) failures.Add(row);
            }
            localized = true;
        }
        catch (Exception)
        {
            localized = false;
        }

        if (!localized)
        {
            all.Clear();
            failures.Clear();
            foreach (var chk in la.Results)
            {
                var text = $"{chk.Identifier}: {chk.Result}";
                string? copy = null;
                if (!chk.Valid && chk.Identifier == CheckIdentifier.Nickname)
                {
                    if (fixedNicknameEncounter)
                    {
                        text = AppendFixedNicknameDetail(text, fixedNickname);
                        copy = fixedNickname;
                    }
                    else
                    {
                        copy = ExpectedNickname(pk);
                    }
                }
                var row = new LegalityRow(!chk.Valid, text, copy, fixedNicknameEncounter);
                all.Add(row);
                if (!chk.Valid) failures.Add(row);
            }
        }

        var enc = la.EncounterMatch;
        var kind = DescribeEncounterKind(enc, pk);
        var detail = enc is EncounterInvalid
            ? ""
            : $"Lv{enc.LevelMin} · 地点{enc.Location} · {VersionDisplay(enc.Version)}";

        return new LegalityView(la.Valid, failures.Count, all.Count - failures.Count, kind, detail, failures, all);
    }

    private static string AppendFixedNicknameDetail(string text, string? expected)
    {
        var detail = string.IsNullOrWhiteSpace(expected)
            ? "固定昵称配信/交换遭遇：不能按种类默认名一键修改，请恢复为配信/交换的原始固定昵称"
            : $"固定昵称配信/交换遭遇：正确昵称为「{expected}」，不能按种类默认名一键修改，请恢复为配信/交换的原始固定昵称";
        return text.TrimEnd('。', ' ') + $"（{detail}）。";
    }

    /// <summary>
    /// 「昵称与种类名不一致」通常只说现象，看不出是"语言和昵称对不上"。
    /// 这里补上实际值：pk 的语言、当前昵称、该语言该世代的默认名。
    /// 最主要的一类来源是游戏汉化：语言字节仍是日语/英语，昵称却被写成中文。
    /// </summary>
    private string AppendNicknameDetail(string text, PKM pk)
    {
        var lang = ResolveNicknameLanguage(pk);
        var langName = (uint)lang < (uint)_strings.languageNames.Length
                       && !string.IsNullOrWhiteSpace(_strings.languageNames[lang])
            ? _strings.languageNames[lang]
            : lang > 0 ? lang.ToString() : "未知";

        var expect = ExpectedNickname(pk);
        if (expect is null)
            return text;

        var current = string.IsNullOrWhiteSpace(pk.Nickname) ? "空" : pk.Nickname;
        var body = $"（语言 {langName} · 昵称「{current}」，应为「{expect}」；汉化版产物常见于此）";
        return text.TrimEnd('。', ' ') + body + "。";
    }

    /// <summary>
    /// 昵称应当使用的语言：Gen1/2 的 pk.Language 由昵称反推（昵称为空时为 0），
    /// 所以改用当前存档语言；Gen3+ 以 pk 自身语言为准。只接受当前世代确实支持的语言/字库，
    /// 不跨语言兜底，防止把现代中文名或英文名写进老世代。
    /// </summary>
    private int ResolveNicknameLanguage(PKM pk)
    {
        var format = pk.Format;
        if (format <= 2)
        {
            // 昵称能反推出有效语言时以它为准（用户切换语言后写入的默认名也能被识别）；
            // 空昵称/自定义昵称反推为 0 时回落到当前存档语言。
            var pkLang = pk.Language;
            if (IsLanguageSupportedForFormat(pkLang, format))
                return pkLang;
            var saveLang = _session.ActiveSave?.Language ?? 0;
            return IsLanguageSupportedForFormat(saveLang, format) ? saveLang : 0;
        }

        var lang = pk.Language;
        if (IsLanguageSupportedForFormat(lang, format))
            return lang;

        var fallback = _session.ActiveSave?.Language ?? 0;
        return IsLanguageSupportedForFormat(fallback, format) ? fallback : 0;
    }

    private static bool IsLanguageSupportedForFormat(int lang, byte format)
    {
        if (lang <= 0)
            return false;
        if (format <= 2)
        {
            return lang is (int)LanguageID.Japanese or (int)LanguageID.English
                or (int)LanguageID.French or (int)LanguageID.Italian
                or (int)LanguageID.German or (int)LanguageID.Spanish
                || (format == 2 && lang == (int)LanguageID.Korean);
        }
        if (format <= 6)
        {
            return lang is (int)LanguageID.Japanese or (int)LanguageID.English
                or (int)LanguageID.French or (int)LanguageID.Italian
                or (int)LanguageID.German or (int)LanguageID.Spanish
                || (format >= 4 && lang == (int)LanguageID.Korean);
        }
        if (format <= 8)
        {
            return lang is (int)LanguageID.Japanese or (int)LanguageID.English
                or (int)LanguageID.French or (int)LanguageID.Italian
                or (int)LanguageID.German or (int)LanguageID.Spanish
                or (int)LanguageID.Korean or (int)LanguageID.ChineseS
                or (int)LanguageID.ChineseT;
        }
        return lang is (int)LanguageID.Japanese or (int)LanguageID.English
            or (int)LanguageID.French or (int)LanguageID.Italian
            or (int)LanguageID.German or (int)LanguageID.Spanish
            or (int)LanguageID.Korean or (int)LanguageID.ChineseS
            or (int)LanguageID.ChineseT or (int)LanguageID.SpanishL;
    }

    /// <summary>该 pk 按当前世代与正确语言应当使用的默认昵称；取不到时返回 null，不跨语言兜底。</summary>
    private string? ExpectedNickname(PKM pk)
    {
        var species = (ushort)pk.Species;
        var lang = ResolveNicknameLanguage(pk);
        if (lang <= 0)
            return null;

        var expect = species == 0
            ? SpeciesName.GetEggName(lang, pk.Format)
            : SpeciesName.GetSpeciesNameGeneration(species, lang, pk.Format);

        return string.IsNullOrWhiteSpace(expect) ? null : expect;
    }

    /// <summary>
    /// 判定相遇是否属于「固定昵称配信/交换」：这类宝可梦必须保留模板/交换自带的昵称，
    /// 不能按种类默认名一键修改。对应 PKHeX 的 IFixedNickname 以及各配信模板的固定昵称字段。
    /// </summary>
    private bool IsFixedNicknameEncounter(IEncounterable? enc, PKM pk)
    {
        if (enc is null or EncounterInvalid)
            return false;

        // 游戏内交换、EncounterGift9a：PKHeX 通过 IFixedNickname 校验固定昵称
        if (enc is IFixedNickname { IsFixedNickname: true })
            return true;

        // Gen4~7 配信模板：模板中带有预设昵称即视为固定昵称配信
        switch (enc)
        {
            case WC7 wc:
                return !string.IsNullOrWhiteSpace(wc.Nickname);
            case WC6 wc:
                return !string.IsNullOrWhiteSpace(wc.Nickname);
            case PGF pgf:
                return !string.IsNullOrWhiteSpace(pgf.Nickname);
            case PCD pcd:
                return pcd.Gift.PK.IsNicknamed && !string.IsNullOrWhiteSpace(pcd.Gift.PK.Nickname);
            case PGT pgt:
                return pgt.PK.IsNicknamed && !string.IsNullOrWhiteSpace(pgt.PK.Nickname);
        }

        // Gen7 LGPE / Gen8 / Gen9 配信模板：昵称按语言存放在模板中
        var lang = pk.Language;
        if (lang <= 0)
            lang = ResolveNicknameLanguage(pk);
        if (lang <= 0)
            return false;

        return enc switch
        {
            WC8 wc => !string.IsNullOrWhiteSpace(wc.GetNickname(lang)),
            WC9 wc => !string.IsNullOrWhiteSpace(wc.GetNickname(lang)),
            WB8 wb => !string.IsNullOrWhiteSpace(wb.GetNickname(lang)),
            WA8 wa => !string.IsNullOrWhiteSpace(wa.GetNickname(lang)),
            WA9 wa => !string.IsNullOrWhiteSpace(wa.GetNickname(lang)),
            WB7 wb => !string.IsNullOrWhiteSpace(wb.GetNickname(lang)),
            _ => false,
        };
    }

    /// <summary>
    /// 取固定昵称遭遇真正应该填写的昵称，供合法性提示和「恢复固定昵称」使用。
    /// 不能退回种类默认名；Gen1/2 的 pk.Language 是从可编辑昵称反推的，昵称改坏后
    /// 必须遍历各语言候选并交给模板的 IsNicknameMatch 校验，才能找回原始固定昵称的语言。
    /// </summary>
    private string? GetFixedNickname(IEncounterable? enc, PKM pk)
    {
        if (enc is null or EncounterInvalid)
            return null;

        if (enc is IFixedNickname { IsFixedNickname: true } fn)
        {
            var preferred = ResolveNicknameLanguage(pk);
            string? fallback = null;

            string? TryLanguage(int lang)
            {
                if (!IsLanguageSupportedForFormat(lang, pk.Format))
                    return null;
                var candidate = fn.GetNickname(lang);
                if (string.IsNullOrWhiteSpace(candidate))
                    return null;
                candidate = candidate.Trim();
                fallback ??= candidate;
                return fn.IsNicknameMatch(pk, candidate, lang) ? candidate : null;
            }

            var matched = TryLanguage(preferred);
            if (matched is not null)
                return matched;

            for (int lang = 1; lang < LanguageNames.Length; lang++)
            {
                if (lang == preferred)
                    continue;
                matched = TryLanguage(lang);
                if (matched is not null)
                    return matched;
            }
            return fallback;
        }

        var fixedName = enc switch
        {
            WC7 wc => wc.Nickname,
            WC6 wc => wc.Nickname,
            PGF pgf => pgf.Nickname,
            PCD pcd => pcd.Gift.PK.IsNicknamed ? pcd.Gift.PK.Nickname : null,
            PGT pgt => pgt.PK.IsNicknamed ? pgt.PK.Nickname : null,
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(fixedName))
            return fixedName.Trim();

        var lang2 = pk.Language > 0 && IsLanguageSupportedForFormat(pk.Language, pk.Format)
            ? pk.Language
            : ResolveNicknameLanguage(pk);
        if (lang2 <= 0)
            return null;

        fixedName = enc switch
        {
            WC8 wc => wc.GetNickname(lang2),
            WC9 wc => wc.GetNickname(lang2),
            WB8 wb => wb.GetNickname(lang2),
            WA8 wa => wa.GetNickname(lang2),
            WA9 wa => wa.GetNickname(lang2),
            WB7 wb => wb.GetNickname(lang2),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(fixedName) ? null : fixedName.Trim();
    }

    private static readonly GameVersion[] Gen5Versions =
        [GameVersion.W, GameVersion.B, GameVersion.W2, GameVersion.B2];

    /// <summary>
    /// 「无法匹配来源游戏中的遭遇」最常见的成因：文件里的版本和这张配信卡允许接收的版本对不上。
    /// 页面顶部的相遇方式那行显示的是"卡的版本"，不是"文件的版本"，很容易被误读成矛盾。
    /// 这里把两边版本点名；PGF（Gen5 配信卡）还能算出这张卡只允许哪几个版本接收。
    /// </summary>
    private string AppendEncounterDetail(string text, PKM pk, IEncounterable? enc)
    {
        if (enc is null || enc is EncounterInvalid)
            return text;
        if (enc.Version == pk.Version)
            return text; // 版本一致，不是这条成因，别添噪音

        var fileVer = VersionDisplay(pk.Version);
        var cardVer = VersionDisplay(enc.Version);
        var allowed = enc is PGF pgf ? DescribeGen5Receivable(pgf) : string.Empty;

        var body = allowed.Length == 0
            ? $"（文件版本「{fileVer}」，这张卡是「{cardVer}」，版本对不上）"
            : $"（文件版本「{fileVer}」，这张卡仅限「{allowed}」接收，版本对不上）";
        return text.TrimEnd('。', ' ') + body + "。";
    }

    private static string DescribeGen5Receivable(PGF pgf)
    {
        var list = new List<string>(Gen5Versions.Length);
        foreach (var v in Gen5Versions)
        {
            if (pgf.CanBeReceivedByVersion(v))
                list.Add(VersionDisplay(v));
        }
        return string.Join("／", list);
    }

    /// <summary>
    /// 来源游戏显示表：显式枚举键 → 中文名。
    /// 刻意不用「枚举值 = 简中文本行号」的裸索引：上游若在枚举中间插入新版本、
    /// 文本表没同步，裸索引会静默显示成别的游戏名；显式键最坏只退回英文代号。
    /// 复合组（DPPt / ORAS / SV 等，枚举值 69 起）不在 58 行简中表内，在此单列。
    /// </summary>
    private static readonly Dictionary<GameVersion, string> VersionNames = new()
    {
        [GameVersion.Any] = "任意",
        // Gen3
        [GameVersion.S]    = "蓝宝石",
        [GameVersion.R]    = "红宝石",
        [GameVersion.E]    = "绿宝石",
        [GameVersion.FR]   = "火红",
        [GameVersion.LG]   = "叶绿",
        [GameVersion.CXD]  = "圆形竞技场／XD",
        [GameVersion.BATREV] = "对战革命",
        // Gen4 / Gen5
        [GameVersion.HG]   = "心金",
        [GameVersion.SS]   = "魂银",
        [GameVersion.D]    = "钻石",
        [GameVersion.P]    = "珍珠",
        [GameVersion.Pt]   = "白金",
        [GameVersion.W]    = "白",
        [GameVersion.B]    = "黑",
        [GameVersion.W2]   = "白2",
        [GameVersion.B2]   = "黑2",
        // Gen6 / Gen7
        [GameVersion.X]    = "X",
        [GameVersion.Y]    = "Y",
        [GameVersion.OR]   = "欧米伽红宝石",
        [GameVersion.AS]   = "阿尔法蓝宝石",
        [GameVersion.SN]   = "太阳",
        [GameVersion.MN]   = "月亮",
        [GameVersion.US]   = "究极之日",
        [GameVersion.UM]   = "究极之月",
        [GameVersion.GO]   = "GO",
        // VC / Gen1 / Gen2
        [GameVersion.RBY]  = "红／绿／蓝／皮卡丘",
        [GameVersion.GSC]  = "金／银／水晶",
        [GameVersion.RD]   = "红",
        [GameVersion.GN]   = "蓝［国际］／绿［日］",
        [GameVersion.BU]   = "蓝［日］",
        [GameVersion.YW]   = "皮卡丘",
        [GameVersion.GD]   = "金",
        [GameVersion.SI]   = "银",
        [GameVersion.C]    = "水晶",
        // Gen8 / Gen9
        [GameVersion.GP]   = "Let's Go！皮卡丘",
        [GameVersion.GE]   = "Let's Go！伊布",
        [GameVersion.SW]   = "剑",
        [GameVersion.SH]   = "盾",
        [GameVersion.PLA]  = "传说 阿尔宙斯",
        [GameVersion.BD]   = "晶灿钻石",
        [GameVersion.SP]   = "明亮珍珠",
        [GameVersion.SL]   = "朱",
        [GameVersion.VL]   = "紫",
        [GameVersion.ZA]   = "传说 Z-A",
        [GameVersion.WI]   = "风",
        [GameVersion.WA]   = "波",
        [GameVersion.FRX]  = "火红［NX］",
        [GameVersion.LGX]  = "叶绿［NX］",
        // 复合组（旧世代汇总版本，没有单一中文名）
        [GameVersion.DPPt] = "钻石／珍珠／白金",
        [GameVersion.HGSS] = "心金／魂银",
        [GameVersion.BW]   = "黑／白",
        [GameVersion.B2W2] = "黑2／白2",
        [GameVersion.XY]   = "X／Y",
        [GameVersion.ORASDEMO] = "欧米伽红宝石／阿尔法蓝宝石（体验版）",
        [GameVersion.ORAS] = "欧米伽红宝石／阿尔法蓝宝石",
        [GameVersion.SM]   = "太阳／月亮",
        [GameVersion.USUM] = "究极之日／究极之月",
        [GameVersion.SV]   = "朱／紫",
        // 世代复合组（配信卡自带的通用版本值，例如 WC6 写的 Gen6）
        [GameVersion.Gen1]  = "第一世代",
        [GameVersion.Gen2]  = "第二世代",
        [GameVersion.Gen3]  = "第三世代",
        [GameVersion.Gen4]  = "第四世代",
        [GameVersion.Gen5]  = "第五世代",
        [GameVersion.Gen6]  = "第六世代",
        [GameVersion.Gen7]  = "第七世代",
        [GameVersion.Gen7b] = "第七世代 Let's Go",
        [GameVersion.Gen8]  = "第八世代",
        [GameVersion.Gen9]  = "第九世代",
    };

    /// <summary>来源游戏显示：中文名（代号），查不到就只显示代号。</summary>
    private static string VersionDisplay(GameVersion version)
    {
        var code = version.ToString();
        if (!VersionNames.TryGetValue(version, out var name) || string.IsNullOrEmpty(name) || name == code)
            return code;
        return $"{name}（{code}）";
    }

    /// <summary>
    /// 把 EncounterMatch 翻成中文类别；类名留在括号里便于对照 PKHeX。
    /// 先按 PKHeX 给的 <see cref="IEncounterable.Name"/> 归类（配信礼物在各世代叫法不同，
    /// 实体类名也不统一：WC6 / PCD / EncounterGift3 …），再按类型名前缀兜底。
    /// </summary>
    private static string DescribeEncounterKind(IEncounterable enc, PKM pk)
    {
        if (enc is EncounterInvalid)
            return "未匹配到相遇";

        var typeName = enc.GetType().Name;
        var label = ClassifyEncounter(enc.Name, typeName);
        // 非蛋的宝可梦即使被遭遇枚举误配成蛋遭遇（如《金》《银》初始宝可梦），
        // 也只按定点遭遇显示；真正的蛋（pk.IsEgg）仍显示“孵化”。
        if (label == "孵化" && !pk.IsEgg)
            label = "静默遭遇";
        return $"{label}（{typeName}）";
    }

    private static string ClassifyEncounter(string name, string typeName)
    {
        static bool Has(string text, string value)
            => text.StartsWith(value, StringComparison.Ordinal);

        // 配信礼物：Event Gift / Gift Encounter / GB Era Event Gift / PCJP Gift / PCNY Gift
        // 以及 WC1~WC9、PCD、PGT 等实体类名
        if (Has(name, "Event Gift") || Has(name, "Gift Encounter") || Has(name, "Gift")
            || Has(name, "PCJP Gift") || Has(name, "PCNY Gift")
            || Has(typeName, "MysteryGift") || Has(typeName, "WC")
            || Has(typeName, "PCD") || Has(typeName, "PGT"))
            return "配信礼物";

        if (name == "Egg" || Has(name, "Egg"))
            return "孵化";
        if (Has(name, "Wild Encounter"))
            return "野生遭遇";
        if (Has(name, "Static Encounter"))
            return "静默遭遇";
        if (Has(name, "N's Pok"))
            return "N的宝可梦";
        if (Has(name, "Dream Radar"))
            return "梦境雷达";
        if (Has(name, "Entree Forest"))
            return "梦境世界森林";
        if (Has(name, "Pokéwalker") || Has(name, "Pokewalker"))
            return "计步器";
        if (name.Contains("Shadow Encounter", StringComparison.Ordinal))
            return "暗黑宝可梦";

        // 类型名兜底
        if (Has(typeName, "EncounterEgg"))      return "孵化";
        if (Has(typeName, "EncounterSlot"))     return "野生遭遇";
        if (Has(typeName, "EncounterStatic"))   return "静默遭遇";
        if (Has(typeName, "EncounterTrade"))    return "游戏内交换";
        if (Has(typeName, "EncounterLink"))     return "联动传送";
        if (Has(typeName, "EncounterOutbreak")) return "大量发生";
        if (Has(typeName, "EncounterMisc"))     return "特殊遭遇";
        if (name.Contains("Trade", StringComparison.Ordinal)) return "游戏内交换";

        return name;    // 认不出就保留原样，至少不会显示错误信息
    }

    /// <summary>点「查看全部检测项」展开/收起明细；明细常驻内存，反复切换不重算。</summary>
    private void OnLegalityDetailTapped(object? sender, TappedEventArgs e)
    {
        if (_legalityDetail.Count == 0)
            return;

        _legalityDetailExpanded = !_legalityDetailExpanded;

        if (_legalityDetailExpanded && LegalityDetailList.Children.Count == 0)
        {
            foreach (var row in _legalityDetail)
            {
                // 复制/一键修改按钮只保留在上方问题列表，明细这里不再重复挂
                LegalityDetailList.Children.Add(new Label
                {
                    Text      = (row.Bad ? "✗ " : "✓ ") + row.Text,
                    TextColor = row.Bad ? Color.FromArgb("#FF5555") : Color.FromArgb("#7A88AA"),
                    FontSize  = 11,
                    Margin    = new Thickness(0, 1),
                });
            }
        }

        LegalityDetailList.IsVisible = _legalityDetailExpanded;
        LegalityDetailToggleLabel.Text = _legalityDetailExpanded
            ? $"收起检测明细（{_legalityDetail.Count}）"
            : $"查看全部检测项（{_legalityDetail.Count}）";
    }

    /// <summary>生成「复制正确内容」小按钮；目前用于昵称错误时一键复制应有的默认昵称。</summary>
    private static Border CreateCopyChip(string copy, double fontSize)
    {
        var chipLabel = new Label
        {
            Text      = $"复制「{copy}」",
            TextColor = Color.FromArgb("#8FB4FF"),
            FontSize  = fontSize,
        };
        var chip = new Border
        {
            BackgroundColor = Color.FromArgb("#22304F"),
            StrokeThickness = 0,
            StrokeShape     = new Microsoft.Maui.Controls.Shapes.RoundRectangle
            {
                CornerRadius = new CornerRadius(4),
            },
            Padding         = new Thickness(6, 2),
            VerticalOptions = LayoutOptions.Start,
            Content         = chipLabel,
        };
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) =>
        {
            try { await Microsoft.Maui.ApplicationModel.DataTransfer.Clipboard.Default.SetTextAsync(copy); }
            catch (Exception) { return; }
            chipLabel.Text = "已复制";
            await Task.Delay(1200);
            chipLabel.Text = $"复制「{copy}」";
        };
        chip.GestureRecognizers.Add(tap);
        return chip;
    }

    /// <summary>
    /// 生成修改按钮：普通昵称非法项改回该存档语言/世代的默认名；
    /// 固定昵称配信/交换只恢复模板原始的固定昵称，不能用种类默认名。
    /// </summary>
    private Border CreateModifyNicknameChip(string expected, double fontSize, bool fixedNickname = false)
    {
        var chipLabel = new Label
        {
            Text      = fixedNickname ? "恢复固定昵称" : "一键修改",
            TextColor = Color.FromArgb("#8FE0A0"),
            FontSize  = fontSize,
        };
        var chip = new Border
        {
            BackgroundColor = Color.FromArgb("#1F3A2C"),
            StrokeThickness = 0,
            StrokeShape     = new Microsoft.Maui.Controls.Shapes.RoundRectangle
            {
                CornerRadius = new CornerRadius(4),
            },
            Padding         = new Thickness(6, 2),
            VerticalOptions = LayoutOptions.Start,
            Content         = chipLabel,
        };
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => ApplyNicknameFix(expected, fixedNickname);
        chip.GestureRecognizers.Add(tap);
        return chip;
    }

    private void ApplyNicknameFix(string expected, bool fixedNickname = false)
    {
        if (_pk is null)
            return;

        var pk = _pk;
        if (fixedNickname)
        {
            // 固定昵称不是种类默认名：直接写回模板值，不能用 SetNotNicknamed（那会写回种类名）。
            pk.SetNickname(expected);
        }
        else
        {
            var lang = ResolveNicknameLanguage(pk);

            // Gen1/2 的 Nickname setter 依赖 pk.Language（空昵称时为 0），直接赋值可能写不进字库；
            // 用 SetNotNicknamed(存档语言) 按指定语言写入该种类的默认名，同时清掉“已改名”状态。
            if (pk.Format <= 2 && pk is GBPKM gb && lang > 0)
                gb.SetNotNicknamed(lang);
            else
            {
                pk.Nickname = expected;
                // Gen4~9 的“已改名”是独立标志位，改回种类默认名时需同步清除，否则合法性仍会报非法。
                if (pk.Format >= 3)
                    pk.IsNicknamed = false;
            }
        }

        var applied = string.IsNullOrWhiteSpace(pk.Nickname) ? expected : pk.Nickname;

        _populating = true;
        try { NicknameEntry.Text = applied; }
        finally { _populating = false; }

        MarkDirty();
        Toast(fixedNickname
            ? $"已恢复固定昵称「{applied}」，保存后写回存档"
            : $"已改为「{applied}」，保存后写回存档");
        _ = RunLegalityAsync();
    }

    // ──────────────────────────────────────────────
    //  Unified self-drawn selection overlay (moves / held item / nature / ability / gender / language)
    // ──────────────────────────────────────────────

    private enum SelectTarget { Move, RelearnMove, MovePPUps, HeldItem, Nature, Ability, Gender, Language }

    private bool _selectOverlayOpen;
    private SelectTarget _selectTarget;
    private int  _selectSlot;
    private int  _selectCursor;
    private bool _suppressSelectSearch;
    private bool _selectShowSearch;
    private List<EditorSelectEntry> _selectEntries = [];
    private List<EditorSelectRow>   _selectVisible = [];

    private sealed record EditorSelectEntry(int Id, string Display, string SearchText)
    {
        public EditorSelectRow? Row { get; set; }
        public FormattedString? TrailingFormattedText { get; init; }
    }

    public sealed class EditorSelectRow : System.ComponentModel.INotifyPropertyChanged
    {
        public int Id { get; init; }
        public string Display { get; init; } = "";
        public FormattedString? TrailingFormattedText { get; init; }
        public bool HasTrailing => TrailingFormattedText is not null;
        private Color _background = Colors.Transparent;
        private Color _stroke = Colors.Transparent;
        private Color _text = Colors.White;
        public Color BackgroundColor
        {
            get => _background;
            set { if (_background != value) { _background = value; PropertyChanged?.Invoke(this, new(nameof(BackgroundColor))); } }
        }
        public Color StrokeColor
        {
            get => _stroke;
            set { if (_stroke != value) { _stroke = value; PropertyChanged?.Invoke(this, new(nameof(StrokeColor))); } }
        }
        public Color TextColor
        {
            get => _text;
            set { if (_text != value) { _text = value; PropertyChanged?.Invoke(this, new(nameof(TextColor))); } }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private void OnSelectTargetTapped(object? sender, TappedEventArgs e)
    {
        if (sender == Move1Box) OpenMoveOverlay(0);
        else if (sender == Move2Box) OpenMoveOverlay(1);
        else if (sender == Move3Box) OpenMoveOverlay(2);
        else if (sender == Move4Box) OpenMoveOverlay(3);
        else if (sender == Move1PPUpsBox) OpenMovePPUpsOverlay(0);
        else if (sender == Move2PPUpsBox) OpenMovePPUpsOverlay(1);
        else if (sender == Move3PPUpsBox) OpenMovePPUpsOverlay(2);
        else if (sender == Move4PPUpsBox) OpenMovePPUpsOverlay(3);
        else if (sender == Relearn1Box) { if (!_relearnLocked) OpenRelearnOverlay(0); }
        else if (sender == Relearn2Box) { if (!_relearnLocked) OpenRelearnOverlay(1); }
        else if (sender == Relearn3Box) { if (!_relearnLocked) OpenRelearnOverlay(2); }
        else if (sender == Relearn4Box) { if (!_relearnLocked) OpenRelearnOverlay(3); }
        else if (sender == HeldItemBox) OpenHeldItemOverlay();
        else if (sender == NatureBox) { if (!_natureLocked) OpenNatureOverlay(); }
        else if (sender == AbilityBox) { if (!_abilityLocked) OpenAbilityOverlay(); }
        else if (sender == GenderBox) { if (!_genderLocked) OpenGenderOverlay(); }
        else if (sender == LanguageBox) OpenLanguageOverlay();
    }

    private List<EditorSelectEntry> GetMoveEntries()
    {
        if (_moveEntries is not null) return _moveEntries;

        var zh = _strings.movelist;
        var en = GameLang.English.movelist;
        // Gen1/2 的招式 ID 是单字节存储：初代上限 165、二代 251。
        // 不过滤会让用户选到后续世代招式，保存时被截断成另一个招式。
        int max = _pk?.MaxMoveID ?? zh.Length - 1;
        int last = Math.Min(max, zh.Length - 1);
        var entries = new List<EditorSelectEntry>(last + 1);
        for (int id = 0; id <= last; id++)
        {
            var name = string.IsNullOrWhiteSpace(zh[id]) ? (id == 0 ? "—" : $"#{id}") : zh[id];
            var enName = id < en.Length ? en[id] : "";
            entries.Add(new EditorSelectEntry(id, name, $"{name} {enName} {id}"));
        }
        // 兜底：当前已携带的越界招式（非法数据）仍要能显示出来，便于改成合法招式。
        foreach (var id in _moveSelected)
        {
            if (id <= last || id >= zh.Length) continue;
            if (entries.Exists(e => e.Id == id)) continue;
            var name = string.IsNullOrWhiteSpace(zh[id]) ? $"#{id}" : zh[id];
            var enName = id < en.Length ? en[id] : "";
            entries.Add(new EditorSelectEntry(id, name + "（越界）", $"{name} {enName} {id}"));
        }
        _moveEntries = entries;
        return entries;
    }

    private void OpenMoveOverlay(int slot)
    {
        if (_pk is null) return;
        OpenSelectOverlay(SelectTarget.Move, $"选择招式 {slot + 1}", GetMoveEntries(), _moveSelected[slot],
            showSearch: true, placeholder: "搜索招式名（中文 / 英文）", slot: slot);
    }

    private void OpenRelearnOverlay(int slot)
    {
        if (_pk is null || _relearnLocked || slot is < 0 or > 3) return;
        OpenSelectOverlay(SelectTarget.RelearnMove, $"选择回忆招式 {slot + 1}", GetMoveEntries(), _relearnSelected[slot],
            showSearch: true, placeholder: "搜索招式名（中文 / 英文）", slot: slot);
    }

    private void OpenMovePPUpsOverlay(int slot)
    {
        if (_pk is null || slot is < 0 or > 3) return;
        if (!IsMovePPUpAllowed(slot)) return;
        var entries = new List<EditorSelectEntry>(4);
        for (int id = 0; id <= 3; id++)
            entries.Add(new EditorSelectEntry(id, id.ToString(), id.ToString()));
        OpenSelectOverlay(SelectTarget.MovePPUps, $"招式 {slot + 1} PP 提升", entries,
            Math.Clamp(_movePPUps[slot], 0, 3), showSearch: false, placeholder: "", slot: slot);
    }

    private List<EditorSelectEntry> GetHeldItemEntries()
    {
        if (_heldItemEntries is not null) return _heldItemEntries;
        var pk = _pk;
        if (pk is null) return [];

        var zh = _strings.GetItemStrings(pk.Context, pk.Version);
        var en = GameLang.English.GetItemStrings(pk.Context, pk.Version);
        var ids = new SortedSet<int> { 0 };

        if (_session.ActiveSave is { } sav)
        {
            foreach (var item in sav.HeldItems)
            {
                if (item > 0) ids.Add(item);
            }
        }
        // 当前值兜底：非法/跨代道具也要能看到并原样保留，不能被列表吞掉。
        if (pk.HeldItem > 0) ids.Add(pk.HeldItem);

        var entries = new List<EditorSelectEntry>(ids.Count);
        foreach (var id in ids)
        {
            var name = id == 0 ? "无"
                : (uint)id < (uint)zh.Length && !string.IsNullOrWhiteSpace(zh[id]) ? zh[id] : $"#{id}";
            var enName = (uint)id < (uint)en.Length && !string.IsNullOrWhiteSpace(en[id]) ? en[id] : "";
            entries.Add(new EditorSelectEntry(id, name, $"{name} {enName} {id}"));
        }
        _heldItemEntries = entries;
        return entries;
    }

    private void OpenHeldItemOverlay()
    {
        if (_pk is null || _heldItemLocked) return;
        OpenSelectOverlay(SelectTarget.HeldItem, "选择携带道具", GetHeldItemEntries(),
            _heldItemSelected, showSearch: true, placeholder: "搜索道具名（中文 / 英文 / 编号）");
    }

    private void OpenNatureOverlay()
    {
        if (_pk is null || _natureLocked) return;
        var names = _strings.natures;
        var entries = new List<EditorSelectEntry>(names.Length);
        var textColor = ThemeColor("ThTextPrimary", "#EDF0FF");
        for (int id = 0; id < names.Length; id++)
        {
            if (string.IsNullOrWhiteSpace(names[id])) continue;
            var effect = GetNatureEffectText(id);
            entries.Add(new EditorSelectEntry(id, names[id], $"{names[id]} {effect}")
            {
                TrailingFormattedText = BuildNatureEffectFormatted(effect, textColor),
            });
        }
        OpenSelectOverlay(SelectTarget.Nature, "选择性格", entries, _natureSelected,
            showSearch: false, placeholder: "");
    }

    /// <summary>性格效果文本：提升箭头红色、下降箭头绿色，其余文字跟随主题主文本色。</summary>
    private static FormattedString BuildNatureEffectFormatted(string effect, Color textColor)
    {
        var upColor = Color.FromArgb("#FF5555");
        var downColor = Color.FromArgb("#4CAF50");
        var formatted = new FormattedString();
        foreach (var ch in effect)
        {
            var arrowColor = ch == '↑' ? upColor : ch == '↓' ? downColor : (Color?)null;
            formatted.Spans.Add(new Span
            {
                Text = ch.ToString(),
                TextColor = arrowColor ?? textColor,
                FontAttributes = arrowColor is null ? FontAttributes.None : FontAttributes.Bold,
            });
        }
        return formatted;
    }

    /// <summary>把性格效果转成简短文本，例如「攻击↑ 特攻↓」；平衡性格显示「无变化」。</summary>
    private static string GetNatureEffectText(int id)
    {
        if (id < 0 || id >= 25) return "";
        var amps = NatureAmp.GetAmps((Nature)id);
        string up = "", down = "";
        for (int i = 0; i < amps.Length && i < NatureStatNames.Length; i++)
        {
            if (amps[i] > 0) up = NatureStatNames[i];
            else if (amps[i] < 0) down = NatureStatNames[i];
        }
        if (up.Length == 0 && down.Length == 0) return "无变化";
        if (up.Length == 0) return $"{down}↓";
        if (down.Length == 0) return $"{up}↑";
        return $"{up}↑ {down}↓";
    }

    private void OpenAbilityOverlay()
    {
        if (_pk is null || _abilityLocked || _abilityOptions.Count == 0) return;
        var entries = new List<EditorSelectEntry>(_abilityOptions.Count);
        foreach (var option in _abilityOptions)
            entries.Add(new EditorSelectEntry(option.Id, option.Display, option.Display));
        OpenSelectOverlay(SelectTarget.Ability, "选择特性", entries, _abilitySelected,
            showSearch: false, placeholder: "");
    }

    private void OpenGenderOverlay()
    {
        if (_pk is null || _genderLocked) return;
        var entries = new List<EditorSelectEntry>(GenderNames.Length);
        for (int id = 0; id < GenderNames.Length; id++)
            entries.Add(new EditorSelectEntry(id, GenderNames[id], GenderNames[id]));
        OpenSelectOverlay(SelectTarget.Gender, "选择性别", entries, _genderSelected,
            showSearch: false, placeholder: "");
    }

    private void OpenLanguageOverlay()
    {
        if (_pk is null) return;
        var allowed = GetAllowedLanguageIds(_pk);
        var entries = new List<EditorSelectEntry>(allowed.Count);
        foreach (var id in allowed)
        {
            if (id < 0 || id >= LanguageNames.Length) continue;
            entries.Add(new EditorSelectEntry(id, LanguageNames[id], LanguageNames[id]));
        }
        OpenSelectOverlay(SelectTarget.Language, "选择语言", entries, _languageSelected,
            showSearch: false, placeholder: "");
    }

    private void OpenSelectOverlay(SelectTarget target, string title, List<EditorSelectEntry> entries, int currentId,
        bool showSearch, string placeholder, int slot = 0)
    {
        _selectTarget = target;
        _selectSlot = slot;
        _selectShowSearch = showSearch;
        _selectEntries = entries.ToList();
        foreach (var e in entries)
            e.Row = new EditorSelectRow
            {
                Id = e.Id,
                Display = e.Display,
                TrailingFormattedText = e.TrailingFormattedText,
            };

        _selectOverlayOpen = true;
        EditorSelectTitle.Text = title;
        EditorSelectSearchBox.IsVisible = showSearch;
        EditorSelectSearchEntry.Placeholder = placeholder;
        _suppressSelectSearch = true;
        EditorSelectSearchEntry.Text = "";
        _suppressSelectSearch = false;

        _selectVisible = _selectEntries.Select(e => e.Row!).ToList();
        int currentIndex = _selectVisible.FindIndex(r => r.Id == currentId);
        _selectCursor = currentIndex >= 0 ? currentIndex : 0;
        EditorSelectList.ItemsSource = _selectVisible;
        UpdateSelectRowColors();
        EditorSelectCountLabel.Text = $"共 {_selectVisible.Count} 项";
        ResizeSelectListToContent();

        EditorSelectOverlay.Opacity = 0;
        EditorSelectPanel.TranslationY = 48;
        EditorSelectOverlay.IsVisible = true;
        _ = EditorSelectOverlay.FadeToAsync(1, 150);
        _ = EditorSelectPanel.TranslateToAsync(0, 0, 150, Easing.CubicOut);
        if (_selectCursor > 0)
            EditorSelectList.ScrollTo(_selectCursor, position: ScrollToPosition.Center, animate: false);
    }

    private void OnSelectSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressSelectSearch || !_selectOverlayOpen) return;
        ApplySelectFilter();
    }

    private void ApplySelectFilter()
    {
        var query = EditorSelectSearchEntry.Text?.Trim() ?? "";
        if (query.Length == 0)
        {
            _selectVisible = _selectEntries.Select(e => e.Row!).ToList();
        }
        else
        {
            _selectVisible = _selectEntries
                .Where(e => e.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Row!)
                .ToList();
        }
        _selectCursor = 0;
        EditorSelectList.ItemsSource = _selectVisible;
        UpdateSelectRowColors();
        EditorSelectCountLabel.Text = _selectVisible.Count > 0
            ? $"共 {_selectVisible.Count} 项"
            : "没有匹配的选项";
        ResizeSelectListToContent();
    }

    /// <summary>
    /// 选择浮层高度规则：少量选项按内容收缩，长列表（招式/道具等）到上限后内部滚动。
    /// </summary>
    private void ResizeSelectListToContent()
    {
        if (EditorSelectList is null) return;

        const double itemHeight = 48;
        const double maxListHeight = 360;
        int count = _selectVisible.Count;
        double contentHeight = count <= 0 ? 56 : count * itemHeight;

        // 页面高度减去标题、搜索框、底部按钮、内外边距等固定占用，再与列表上限取较小值
        double pageHeight = Height > 0 ? Height : 720;
        double chrome = 146 + (_selectShowSearch ? 52 : 0);
        double maxByScreen = Math.Max(144, pageHeight - chrome);
        double maxHeight = Math.Min(maxListHeight, maxByScreen);

        EditorSelectList.HeightRequest = Math.Min(contentHeight, maxHeight);
    }

    private void OnSelectRowTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Border { BindingContext: EditorSelectRow row }) return;
        _selectCursor = _selectVisible.IndexOf(row);
        if (_selectCursor >= 0) SelectCurrentRow();
    }

    private void SelectCurrentRow()
    {
        if (!_selectOverlayOpen || _selectCursor < 0 || _selectCursor >= _selectVisible.Count) return;
        int id = _selectVisible[_selectCursor].Id;
        switch (_selectTarget)
        {
            case SelectTarget.Move:
                _moveSelected[_selectSlot] = id;
                UpdateMoveLabel(_selectSlot);
                ClampMovePPToMax(_selectSlot);
                break;
            case SelectTarget.RelearnMove:
                _relearnSelected[_selectSlot] = id;
                UpdateRelearnLabel(_selectSlot);
                break;
            case SelectTarget.MovePPUps:
                SetMovePPUps(_selectSlot, id);
                break;
            case SelectTarget.HeldItem:
                _heldItemSelected = id;
                UpdateHeldItemLabel();
                break;
            case SelectTarget.Nature:
                _natureSelected = id;
                UpdateNatureValueLabel();
                break;
            case SelectTarget.Ability:
                _abilitySelected = id;
                UpdateAbilityValueLabel();
                break;
            case SelectTarget.Gender:
                _genderSelected = id;
                UpdateGenderValueLabel();
                break;
            case SelectTarget.Language:
                _languageSelected = id;
                UpdateLanguageLabel();
                break;
        }
        CloseSelectOverlay();
        RefreshDirtyNow();
        if (_selectTarget is SelectTarget.Move or SelectTarget.MovePPUps or SelectTarget.RelearnMove)
            ScheduleRelearnLegalityCheck();
    }

    private void MoveSelectCursor(int delta)
    {
        if (!_selectOverlayOpen || _selectVisible.Count == 0) return;
        int next = Math.Clamp(_selectCursor + delta, 0, _selectVisible.Count - 1);
        if (next == _selectCursor) return;
        _selectCursor = next;
        UpdateSelectRowColors();
        EditorSelectList.ScrollTo(_selectCursor, position: ScrollToPosition.Center, animate: false);
    }

    private void UpdateSelectRowColors()
    {
        var normalBg     = ThemeColor("ThSettingsRow",      "#111827");
        var normalStroke = ThemeColor("ThDivider",          "#2A3550");
        var focusBg      = ThemeColor("ThSettingsRowFocus", "#182845");
        var focusStroke  = ThemeColor("ThAccent",           "#3B8BFF");
        var primaryText  = ThemeColor("ThTextPrimary",      "#EDF0FF");
        for (int i = 0; i < _selectVisible.Count; i++)
        {
            var row = _selectVisible[i];
            bool focus = i == _selectCursor;
            row.BackgroundColor = focus ? focusBg : normalBg;
            row.StrokeColor = focus ? focusStroke : normalStroke;
            row.TextColor = primaryText;
        }
    }

    private void HandleSelectOverlayKey(Android.Views.Keycode keyCode)
    {
        switch (keyCode)
        {
            case Android.Views.Keycode.DpadUp:   MoveSelectCursor(-1); break;
            case Android.Views.Keycode.DpadDown: MoveSelectCursor(+1); break;
            case Android.Views.Keycode.ButtonA:  SelectCurrentRow(); break;
            case Android.Views.Keycode.ButtonB:  CloseSelectOverlay(); break;
        }
    }

    private void OnSelectOverlayDismissTapped(object? sender, TappedEventArgs e) => CloseSelectOverlay();
    private void OnSelectCancelTapped(object? sender, TappedEventArgs e) => CloseSelectOverlay();

    private void CloseSelectOverlay()
    {
        _selectOverlayOpen = false;
        // 浮层里有搜索框（EditorSelectSearchEntry 挂了下屏代理输入）：关浮层必须一并断开代理，
        // 否则双屏下屏的输入条 / 键盘会留在那儿，后续按键还会被它吃掉。
        EntryImeProxy.EndActive();
        if (EditorSelectOverlay is null) return;
        EditorSelectOverlay.IsVisible = false;
        EditorSelectOverlay.Opacity = 1;
        EditorSelectPanel.TranslationY = 0;
        EditorSelectList.ItemsSource = null;
        EditorSelectList.HeightRequest = -1;
        _selectVisible.Clear();
        _selectEntries = [];
    }

    private void OnStepDec(object sender, EventArgs e)
    {
        if (sender is Button b && b.StyleId is { Length: > 5 } t) DoStep(t[5..], -1);
    }

    private void OnStepInc(object sender, EventArgs e)
    {
        if (sender is Button b && b.StyleId is { Length: > 5 } t) DoStep(t[5..], +1);
    }

    private void OnPickerDec(object sender, EventArgs e)
    {
        if (sender is Button b && b.StyleId is { Length: > 5 } t) DoPick(t[5..], -1);
    }

    private void OnPickerInc(object sender, EventArgs e)
    {
        if (sender is Button b && b.StyleId is { Length: > 5 } t) DoPick(t[5..], +1);
    }

    // ──────────────────────────────────────────────
    //  Data population
    // ──────────────────────────────────────────────

    private void PopulateControls()
    {
        var pk = _pk!;
        _populating   = true;
        _shinyTouched = false;
        var speciesName = pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species] : pk.Species.ToString();

        SpeciesLabel.Text = $"#{pk.Species:000} {speciesName}";
        SubtitleLabel.Text = $"Lv.{pk.CurrentLevel}" +
            (pk.IsShiny ? " ★" : "") +
            $"  {GameLang.GetNatureName(pk, _strings.natures)}";

        // QR only supported for Gen 6 and Gen 7
        QRButton.IsEnabled = pk.Generation is 6 or 7;

        // Stats
        _loadedIsNicknamed = pk.IsNicknamed;
        _loadedNicknameTrash = Convert.ToHexString(pk.NicknameTrash);
        NicknameEntry.Text = pk.Nickname;
        LevelEntry.Text = pk.CurrentLevel.ToString();
        _natureSelected = (int)pk.Nature >= 0 && (int)pk.Nature < _strings.natures.Length
            ? (int)pk.Nature : 0;
        _natureBaseline = _natureSelected;
        UpdateNatureValueLabel();
        LoadAbilityOptions(pk);
        _genderSelected = pk.Gender < 3 ? pk.Gender : 2;
        _genderBaseline = _genderSelected;
        UpdateGenderValueLabel();
        ShinySwitch.IsToggled = pk.IsShiny;

        // Gen1/2 无标准个体值/努力值，数值统一显示横杠（区块标题已标「该世代不支持」）。
        string StatText(int v) => pk.Format <= 2 ? "—" : v.ToString();
        IvHpEntry.Text  = StatText(pk.IV_HP);
        IvAtkEntry.Text = StatText(pk.IV_ATK);
        IvDefEntry.Text = StatText(pk.IV_DEF);
        IvSpaEntry.Text = StatText(pk.IV_SPA);
        IvSpdEntry.Text = StatText(pk.IV_SPD);
        IvSpeEntry.Text = StatText(pk.IV_SPE);

        EvHpEntry.Text  = StatText(pk.EV_HP);
        EvAtkEntry.Text = StatText(pk.EV_ATK);
        EvDefEntry.Text = StatText(pk.EV_DEF);
        EvSpaEntry.Text = StatText(pk.EV_SPA);
        EvSpdEntry.Text = StatText(pk.EV_SPD);
        EvSpeEntry.Text = StatText(pk.EV_SPE);

        // Moves — deferred until Moves tab first opened
        // Met
        // 相遇等级：初代无此字段（PK1.MetLevel 恒 0）；二代只有水晶存 CaughtData，
        // 金/银个体 CaughtData 恒 0，读出来也是 0 —— 都不是真值，显示横杠。
        MetLevelEntry.Text = pk switch
        {
            { Format: <= 1 } => "—",
            PK2 { HasOriginalMetLocation: false } => "—",
            _ => pk.MetLevel.ToString(),
        };
        // 球种：初/二代 Ball 恒 0（结构里没有球种），取表第 0 项会显示「无」，与游戏页/银行页口径不一致。
        BallLabel.Text = pk.Ball > 0 && pk.Ball < _strings.balllist.Length
            ? _strings.balllist[pk.Ball] : "—";
        // 相遇地点：初代不记录；二代仅水晶记捕获数据，编号按 Gen2 地名表显示。
        MetLocationLabel.Text = pk switch
        {
            { Format: <= 1 } => "无记录（初代）",
            PK2 { HasOriginalMetLocation: true } p2 when _strings.Gen2.GetLocationName(p2.MetLocation) is { Length: > 0 } loc2 => loc2,
            { Format: 2 } => "无记录",
            _ => pk.MetLocation.ToString(),
        };
        OriginGameLabel.Text = VersionDisplay(pk.Version);

        // OT
        OTNameEntry.Text = pk.OriginalTrainerName;
        TIDEntry.Text = pk.TID16.ToString();
        // 初/二代没有里 ID（GBPKM.SID16 恒 0），显示 0 会让人以为真有个里 ID。
        SIDEntry.Text = pk.Format <= 2 ? "—" : pk.SID16.ToString();
        var allowedLangs = GetAllowedLanguageIds(pk);
        var initialLang = pk.Language;
        if (!allowedLangs.Contains(initialLang))
        {
            // Gen1/2 空昵称时 pk.Language 反推为 0；选项默认改成当前存档语言
            var saveLang = _session.ActiveSave?.Language ?? 0;
            if (allowedLangs.Contains(saveLang))
                initialLang = saveLang;
            else if (allowedLangs.Count > 0)
                initialLang = allowedLangs[0];
        }
        _languageSelected = initialLang >= 0 && initialLang < LanguageNames.Length
            ? initialLang : 0;
        _languageBaseline = _languageSelected;
        UpdateLanguageLabel();

        // Misc
        // 亲密度：初代 PK1.CurrentFriendship 恒 0（结构里没有），别显示成 0。
        HappinessEntry.Text = pk.Format <= 1 ? "—" : pk.CurrentFriendship.ToString();
        _loadedPidText = pk.PID.ToString("X8");
        PIDEntry.Text  = _loadedPidText;
        if (pk is IAppliedMarkings7 m7)
        {
            MarkCircle.IsChecked   = m7.MarkingCircle   != MarkingColor.None;
            MarkTriangle.IsChecked = m7.MarkingTriangle != MarkingColor.None;
            MarkSquare.IsChecked   = m7.MarkingSquare   != MarkingColor.None;
            MarkHeart.IsChecked    = m7.MarkingHeart    != MarkingColor.None;
            MarkStar.IsChecked     = m7.MarkingStar     != MarkingColor.None;
            MarkDiamond.IsChecked  = m7.MarkingDiamond  != MarkingColor.None;
        }
        else if (pk is IAppliedMarkings4 m4)
        {
            MarkCircle.IsChecked   = m4.MarkingCircle;
            MarkTriangle.IsChecked = m4.MarkingTriangle;
            MarkSquare.IsChecked   = m4.MarkingSquare;
            MarkHeart.IsChecked    = m4.MarkingHeart;
            MarkStar.IsChecked     = m4.MarkingStar;
            MarkDiamond.IsChecked  = m4.MarkingDiamond;
        }
        else if (pk is IAppliedMarkings3 m3)
        {
            MarkCircle.IsChecked   = m3.MarkingCircle;
            MarkTriangle.IsChecked = m3.MarkingTriangle;
            MarkSquare.IsChecked   = m3.MarkingSquare;
            MarkHeart.IsChecked    = m3.MarkingHeart;
            MarkStar.IsChecked     = false;
            MarkDiamond.IsChecked  = false;
        }
        // 招式 / 携带道具 / 语言都走自绘选择，选中值不依赖页签是否打开过。
        _heldItemLocked = pk.Format <= 1;
        _heldItemEntries = null;         // 按当前宝可梦的世代/本作合法表重建
        _moveEntries = null;             // 招式表按本世代 MaxMoveID 重建（页面实例被复用）
        _heldItemSelected = pk.HeldItem >= 0 ? pk.HeldItem : 0;
        _heldItemBaseline = _heldItemSelected;
        UpdateHeldItemLabel();
        SetMoveSelection(pk);

        UpdateDerivedFieldLocks(pk);
        _populating = false;
        CaptureBaseline();               // 此刻的控件值就是「原始状态」，之后一切以它为准
    }

    private void SetMoveSelection(PKM pk)
    {
        var count = _strings.movelist.Length;
        _moveSelected[0] = pk.Move1 < count ? pk.Move1 : 0;
        _moveSelected[1] = pk.Move2 < count ? pk.Move2 : 0;
        _moveSelected[2] = pk.Move3 < count ? pk.Move3 : 0;
        _moveSelected[3] = pk.Move4 < count ? pk.Move4 : 0;
        _movePPUps[0] = Math.Clamp(pk.Move1_PPUps, 0, 3);
        _movePPUps[1] = Math.Clamp(pk.Move2_PPUps, 0, 3);
        _movePPUps[2] = Math.Clamp(pk.Move3_PPUps, 0, 3);
        _movePPUps[3] = Math.Clamp(pk.Move4_PPUps, 0, 3);
        _movePPSelected[0] = pk.Move1_PP;
        _movePPSelected[1] = pk.Move2_PP;
        _movePPSelected[2] = pk.Move3_PP;
        _movePPSelected[3] = pk.Move4_PP;
        for (int i = 0; i < 4; i++)
        {
            if (!IsMovePPUpAllowed(i))
                _movePPUps[i] = 0;
        }
        Array.Copy(_moveSelected, _moveBaseline, 4);
        Array.Copy(_movePPUps, _movePPUpsBaseline, 4);
        for (int i = 0; i < 4; i++)
        {
            _movePPSelected[i] = Math.Clamp(_movePPSelected[i], 0, GetMoveMaxPP(i));
            UpdateMoveLabel(i);
            UpdateMovePPUI(i);
        }
        Array.Copy(_movePPSelected, _movePPBaseline, 4);

        _relearnLocked = pk.Format < 6;
        if (_relearnLocked)
        {
            Array.Clear(_relearnSelected);
        }
        else
        {
            _relearnSelected[0] = pk.RelearnMove1;
            _relearnSelected[1] = pk.RelearnMove2;
            _relearnSelected[2] = pk.RelearnMove3;
            _relearnSelected[3] = pk.RelearnMove4;
        }
        Array.Copy(_relearnSelected, _relearnBaseline, 4);
        UpdateRelearnUI();
    }

    private Entry GetMovePpEntry(int slot) => slot switch
    {
        0 => Move1PpEntry, 1 => Move2PpEntry, 2 => Move3PpEntry, _ => Move4PpEntry,
    };

    private Label GetMovePPUpsLabel(int slot) => slot switch
    {
        0 => Move1PPUpsLabel, 1 => Move2PPUpsLabel, 2 => Move3PPUpsLabel, _ => Move4PPUpsLabel,
    };

    private Border GetMovePPUpsBox(int slot) => slot switch
    {
        0 => Move1PPUpsBox, 1 => Move2PPUpsBox, 2 => Move3PPUpsBox, _ => Move4PPUpsBox,
    };

    /// <summary>该格式 / 招式是否允许 PP 提升（PA8/PA9、变身、复活祝福不允许）。</summary>
    private bool IsMovePPUpAllowed(int slot)
    {
        if (_pk is null || slot is < 0 or > 3) return false;
        int id = _moveSelected[slot];
        if (id <= 0) return false;
        return Legal.IsPPUpAvailable(_pk) && Legal.IsPPUpAvailable((ushort)id);
    }

    /// <summary>PA9 等格式的 PP 在游戏里不消耗，合法性要求默认满 PP，不允许随意改消耗值。</summary>
    private bool IsMovePPUnused => _pk is not null && Legal.IsPPUnused(_pk);

    /// <summary>招式在指定 PP 提升次数下允许的最大 PP；未选招式时为 0。</summary>
    private int GetMoveAllowedPP(int slot, int ups)
    {
        if (_pk is null || slot is < 0 or > 3) return 0;
        int id = _moveSelected[slot];
        if (id <= 0) return 0;
        int allowedUps = IsMovePPUpAllowed(slot) ? Math.Clamp(ups, 0, 3) : 0;
        return Math.Max(0, _pk.GetMovePP((ushort)id, allowedUps));
    }

    /// <summary>PP 输入上限：可提升时按 3 次 PP 提升后的理论上限，不允许提升时按基础 PP。</summary>
    private int GetMoveMaxPP(int slot) => GetMoveAllowedPP(slot, IsMovePPUpAllowed(slot) ? 3 : 0);

    private void UpdateMovePPUI(int slot)
    {
        if (slot is < 0 or > 3) return;
        if (!IsMovePPUpAllowed(slot))
            _movePPUps[slot] = 0;
        var entry = GetMovePpEntry(slot);
        int max = GetMoveMaxPP(slot);
        _suppressMovePpText = true;
        try { entry.Text = _movePPSelected[slot].ToString(); }
        finally { _suppressMovePpText = false; }
        bool hasMove = _moveSelected[slot] > 0 && max > 0;
        bool ppEnabled = hasMove && !IsMovePPUnused;
        entry.IsEnabled = ppEnabled;
        entry.Opacity = ppEnabled ? 1 : 0.45;
        GetMovePPUpsLabel(slot).Text = IsMovePPUpAllowed(slot) ? Math.Clamp(_movePPUps[slot], 0, 3).ToString() : "0";
        var upsBox = GetMovePPUpsBox(slot);
        bool upsEnabled = hasMove && IsMovePPUpAllowed(slot);
        upsBox.Opacity = upsEnabled ? 1 : 0.45;
        upsBox.InputTransparent = !upsEnabled;
    }

    private void UpdateMovePPUpsUI(int slot)
    {
        if (slot is < 0 or > 3) return;
        GetMovePPUpsLabel(slot).Text = IsMovePPUpAllowed(slot) ? Math.Clamp(_movePPUps[slot], 0, 3).ToString() : "0";
    }

    /// <summary>当前 PP 超过所选提升次数支持值时，自动抬高提升次数，避免保存出非法 PP。</summary>
    private void EnsureMovePPUpsForPP(int slot)
    {
        if (_pk is null || slot is < 0 or > 3) return;
        if (!IsMovePPUpAllowed(slot))
        {
            _movePPUps[slot] = 0;
            return;
        }
        int needed = Math.Clamp(_movePPUps[slot], 0, 3);
        while (needed < 3 && GetMoveAllowedPP(slot, needed) < _movePPSelected[slot])
            needed++;
        _movePPUps[slot] = needed;
    }

    private void ClampMovePPToMax(int slot)
    {
        if (slot is < 0 or > 3) return;
        int max = GetMoveMaxPP(slot);
        if (IsMovePPUnused)
            _movePPSelected[slot] = max;
        else
            _movePPSelected[slot] = Math.Clamp(_movePPSelected[slot], 0, max);
        if (_moveSelected[slot] <= 0)
            _movePPUps[slot] = 0;
        else
            EnsureMovePPUpsForPP(slot);
        UpdateMovePPUI(slot);
    }

    private void SetMovePPUps(int slot, int ups)
    {
        if (_pk is null || slot is < 0 or > 3) return;
        int value = IsMovePPUpAllowed(slot) ? Math.Clamp(ups, 0, 3) : 0;
        _movePPUps[slot] = value;
        int allowed = GetMoveAllowedPP(slot, value);
        _movePPSelected[slot] = IsMovePPUnused
            ? allowed
            : Math.Clamp(_movePPSelected[slot], 0, allowed);
        UpdateMovePPUI(slot);
    }

    private int GetMovePpSlot(object? sender) =>
        sender == Move1PpEntry ? 0 :
        sender == Move2PpEntry ? 1 :
        sender == Move3PpEntry ? 2 :
        sender == Move4PpEntry ? 3 : -1;

    private void OnMovePpTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressMovePpText || _populating || _pk is null) return;
        int slot = GetMovePpSlot(sender);
        if (slot < 0) return;
        if (IsMovePPUnused) return;
        int max = GetMoveMaxPP(slot);
        var text = e.NewTextValue?.Trim() ?? "";
        int value = int.TryParse(text, out var parsed) ? parsed : 0;
        value = Math.Clamp(value, 0, max);
        int raw = int.TryParse(text, out var rawParsed) ? rawParsed : value;
        if (raw != value || raw < 0)
        {
            var entry = GetMovePpEntry(slot);
            _suppressMovePpText = true;
            try
            {
                entry.Text = value.ToString();
                entry.CursorPosition = entry.Text.Length;
            }
            finally { _suppressMovePpText = false; }
        }
        _movePPSelected[slot] = value;
        EnsureMovePPUpsForPP(slot);
        UpdateMovePPUpsUI(slot);
        RefreshDirtyNow();
    }

    private void OnMovePpUnfocused(object? sender, FocusEventArgs e)
    {
        int slot = GetMovePpSlot(sender);
        if (slot < 0) return;
        _movePPSelected[slot] = Math.Clamp(_movePPSelected[slot], 0, GetMoveMaxPP(slot));
        EnsureMovePPUpsForPP(slot);
        UpdateMovePPUpsUI(slot);
        var entry = GetMovePpEntry(slot);
        if (entry.Text == _movePPSelected[slot].ToString()) return;
        _suppressMovePpText = true;
        try { entry.Text = _movePPSelected[slot].ToString(); }
        finally { _suppressMovePpText = false; }
    }

    private void UpdateMoveLabel(int slot)
    {
        var label = slot switch { 0 => Move1Label, 1 => Move2Label, 2 => Move3Label, _ => Move4Label };
        int id = _moveSelected[slot];
        label.Text = FormatMoveName(id);
    }

    private string FormatMoveName(int id)
    {
        var moves = _strings.movelist;
        return id > 0 && id < moves.Length && !string.IsNullOrWhiteSpace(moves[id])
            ? moves[id]
            : id == 0 ? "—" : $"#{id}";
    }

    private void AdjustMove(int slot, int delta)
    {
        if (slot is < 0 or > 3 || _pk is null) return;
        int max = _strings.movelist.Length - 1;
        if (max <= 0) return;
        int next = Math.Clamp(_moveSelected[slot] + delta, 0, max);
        if (next == _moveSelected[slot]) return;
        _moveSelected[slot] = next;
        UpdateMoveLabel(slot);
        ClampMovePPToMax(slot);
        RefreshDirtyNow();
        ScheduleRelearnLegalityCheck();
    }

    private Label GetRelearnLabel(int slot) => slot switch
    {
        0 => Relearn1Label, 1 => Relearn2Label, 2 => Relearn3Label, _ => Relearn4Label,
    };

    private Label GetRelearnBadge(int slot) => slot switch
    {
        0 => Relearn1Badge, 1 => Relearn2Badge, 2 => Relearn3Badge, _ => Relearn4Badge,
    };

    private void UpdateRelearnLabel(int slot)
    {
        if (slot is < 0 or > 3) return;
        GetRelearnLabel(slot).Text = FormatMoveName(_relearnSelected[slot]);
    }

    private void UpdateRelearnUI()
    {
        for (int i = 0; i < 4; i++)
        {
            UpdateRelearnLabel(i);
            GetRelearnBadge(i).Text = "";
        }
        RelearnBadge.Text = "";
        RelearnLockedHint.IsVisible = _relearnLocked;
        double opacity = _relearnLocked ? 0.45 : 1;
        Row_Relearn1.Opacity = opacity;
        Row_Relearn2.Opacity = opacity;
        Row_Relearn3.Opacity = opacity;
        Row_Relearn4.Opacity = opacity;
    }

    /// <summary>
    /// 按当前编辑中的招式 / 回忆招式跑一次 PKHeX 合法性分析，只取 Info.Relearn 四项给回忆招式行标红 ✗。
    /// 不过滤候选、不阻止保存，只做和合法性页一致的提示。
    /// </summary>
    private void ScheduleRelearnLegalityCheck()
    {
        var pk = _pk;
        if (pk is null) return;
        if (pk.Format < 6)
        {
            _relearnCheckEpoch++;
            ClearRelearnBadges();
            return;
        }

        var moves = (int[])_moveSelected.Clone();
        var pp = (int[])_movePPSelected.Clone();
        var ups = (int[])_movePPUps.Clone();
        var relearn = (int[])_relearnSelected.Clone();
        int epoch = ++_relearnCheckEpoch;

        _ = Task.Run(async () =>
        {
            try { await Task.Delay(120); }
            catch (TaskCanceledException) { return; }
            if (epoch != _relearnCheckEpoch) return;

            bool[] bad = new bool[4];
            bool any = false;
            try
            {
                var candidate = pk.Clone();
                ApplyMoveValues(candidate, moves, pp, ups, relearn);
                var la = new LegalityAnalysis(candidate);
                if (!la.Parsed) return;
                for (int i = 0; i < 4; i++)
                {
                    bad[i] = !la.Info.Relearn[i].Valid;
                    any |= bad[i];
                }
            }
            catch (Exception)
            {
                return;
            }
            if (epoch != _relearnCheckEpoch) return;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (epoch != _relearnCheckEpoch) return;
                ApplyRelearnBadges(bad, any);
            });
        });
    }

    private void ClearRelearnBadges()
    {
        if (RelearnBadge is null) return;
        RelearnBadge.Text = "";
        for (int i = 0; i < 4; i++)
            GetRelearnBadge(i).Text = "";
    }

    private void ApplyRelearnBadges(bool[] bad, bool any)
    {
        RelearnBadge.Text = any ? "✗" : "";
        RelearnBadge.TextColor = Color.FromArgb("#FF5555");
        for (int i = 0; i < 4; i++)
        {
            var badge = GetRelearnBadge(i);
            badge.Text = bad[i] ? "✗" : "";
            badge.TextColor = Color.FromArgb("#FF5555");
        }
    }

    private static void ApplyMoveValues(PKM pk, ReadOnlySpan<int> moves, ReadOnlySpan<int> pp, ReadOnlySpan<int> ups, ReadOnlySpan<int> relearn)
    {
        pk.Move1 = (ushort)moves[0];
        pk.Move2 = (ushort)moves[1];
        pk.Move3 = (ushort)moves[2];
        pk.Move4 = (ushort)moves[3];
        int u0 = GetAllowedPPUps(pk, pk.Move1, ups[0]);
        int u1 = GetAllowedPPUps(pk, pk.Move2, ups[1]);
        int u2 = GetAllowedPPUps(pk, pk.Move3, ups[2]);
        int u3 = GetAllowedPPUps(pk, pk.Move4, ups[3]);
        pk.Move1_PPUps = u0;
        pk.Move2_PPUps = u1;
        pk.Move3_PPUps = u2;
        pk.Move4_PPUps = u3;
        pk.Move1_PP = Math.Clamp(pp[0], 0, pk.GetMovePP(pk.Move1, u0));
        pk.Move2_PP = Math.Clamp(pp[1], 0, pk.GetMovePP(pk.Move2, u1));
        pk.Move3_PP = Math.Clamp(pp[2], 0, pk.GetMovePP(pk.Move3, u2));
        pk.Move4_PP = Math.Clamp(pp[3], 0, pk.GetMovePP(pk.Move4, u3));
        pk.RelearnMove1 = (ushort)relearn[0];
        pk.RelearnMove2 = (ushort)relearn[1];
        pk.RelearnMove3 = (ushort)relearn[2];
        pk.RelearnMove4 = (ushort)relearn[3];
        // 与 PKHeX 官方 PreparePKx 一致：空招式前移补洞，空槽 PP/提升清零。
        pk.FixMoves();
    }

    /// <summary>写回时按格式 / 招式兜底 PP 提升次数：不允许提升的对象一律写 0。</summary>
    private static int GetAllowedPPUps(PKM pk, ushort move, int ups)
        => move > 0 && Legal.IsPPUpAvailable(pk) && Legal.IsPPUpAvailable(move)
            ? Math.Clamp(ups, 0, 3)
            : 0;

    private void LoadAbilityOptions(PKM pk)
    {
        _abilityOptions.Clear();

        if (pk.Format < 3 || pk.Ability < 0)
        {
            _abilityLocked = true;
            _abilitySelected = -1;
            _abilityBaseline = -1;
            UpdateAbilityValueLabel();
            return;
        }

        _abilityLocked = false;
        var pi = pk.PersonalInfo;
        var seen = new HashSet<int>();
        for (int i = 0; i < pi.AbilityCount; i++)
        {
            int id = pi.GetAbilityAtIndex(i);
            if (id <= 0 || !seen.Add(id)) continue;
            var name = id < _strings.abilitylist.Length ? _strings.abilitylist[id] : $"#{id}";
            var suffix = i == 2 ? "（隐藏特性）" : $"（特性{i + 1}）";
            _abilityOptions.Add(new AbilityOption(id, name, name + suffix));
        }

        // 非法/跨世代传来的特性也要能显示出来并允许改成合法特性
        if (_abilityOptions.All(o => o.Id != pk.Ability))
        {
            var name = pk.Ability < _strings.abilitylist.Length ? _strings.abilitylist[pk.Ability] : $"#{pk.Ability}";
            _abilityOptions.Insert(0, new AbilityOption(pk.Ability, name, name + "（当前）"));
        }

        _abilitySelected = pk.Ability;
        _abilityBaseline = _abilitySelected;
        UpdateAbilityValueLabel();
    }

    private void UpdateNatureValueLabel()
    {
        if (_pk is { Format: <= 2 })
        {
            NatureValueLabel.Text = "—";
            return;
        }
        NatureValueLabel.Text = _natureSelected >= 0 && _natureSelected < _strings.natures.Length
            ? _strings.natures[_natureSelected] : "—";
    }

    private void AdjustNature(int delta)
    {
        if (_natureLocked) return;
        int max = _strings.natures.Length - 1;
        if (max < 0) return;
        int next = Math.Clamp(_natureSelected + delta, 0, max);
        if (next == _natureSelected) return;
        _natureSelected = next;
        UpdateNatureValueLabel();
        RefreshDirtyNow();
    }

    private void UpdateAbilityValueLabel()
    {
        if (_abilityLocked || _abilitySelected < 0)
        {
            AbilityValueLabel.Text = "—";
            return;
        }
        var option = _abilityOptions.FirstOrDefault(o => o.Id == _abilitySelected);
        AbilityValueLabel.Text = option?.Name ?? $"#{_abilitySelected}";
    }

    private void AdjustAbility(int delta)
    {
        if (_abilityLocked || _abilityOptions.Count == 0) return;
        int index = _abilityOptions.FindIndex(o => o.Id == _abilitySelected);
        if (index < 0) index = 0;
        int next = Math.Clamp(index + delta, 0, _abilityOptions.Count - 1);
        if (next == index && _abilityOptions[next].Id == _abilitySelected) return;
        var id = _abilityOptions[next].Id;
        if (id == _abilitySelected) return;
        _abilitySelected = id;
        UpdateAbilityValueLabel();
        RefreshDirtyNow();
    }

    private void UpdateGenderValueLabel()
    {
        GenderValueLabel.Text = _genderSelected >= 0 && _genderSelected < GenderNames.Length
            ? GenderNames[_genderSelected] : "—";
    }

    private void AdjustGender(int delta)
    {
        if (_genderLocked) return;
        int next = Math.Clamp(_genderSelected + delta, 0, GenderNames.Length - 1);
        if (next == _genderSelected) return;
        _genderSelected = next;
        UpdateGenderValueLabel();
        RefreshDirtyNow();
    }

    private void UpdateHeldItemLabel()
    {
        if (_heldItemLocked)
        {
            // 初代结构里没有携带道具（PK1.HeldItem 恒 0），值位统一横杠。
            HeldItemLabel.Text = "—";
            return;
        }
        if (_pk is null)
        {
            HeldItemLabel.Text = "—";
            return;
        }
        var items = _strings.GetItemStrings(_pk.Context, _pk.Version);
        int id = _heldItemSelected;
        HeldItemLabel.Text = id >= 0 && (uint)id < (uint)items.Length
            ? (id == 0 ? "无" : string.IsNullOrWhiteSpace(items[id]) ? $"#{id}" : items[id])
            : $"#{id}";
    }

    private void AdjustHeldItem(int delta)
    {
        if (_pk is null || _heldItemLocked) return;
        var entries = GetHeldItemEntries();
        if (entries.Count <= 1) return;
        int index = entries.FindIndex(e => e.Id == _heldItemSelected);
        if (index < 0) index = 0;
        int next = Math.Clamp(index + delta, 0, entries.Count - 1);
        int id = entries[next].Id;
        if (id == _heldItemSelected) return;
        _heldItemSelected = id;
        UpdateHeldItemLabel();
        RefreshDirtyNow();
    }

    private void UpdateLanguageLabel()
    {
        LanguageLabel.Text = _languageSelected >= 0 && _languageSelected < LanguageNames.Length
            ? LanguageNames[_languageSelected] : "—";
    }

    private void AdjustLanguage(int delta)
    {
        if (_pk is null) return;
        var allowed = GetAllowedLanguageIds(_pk);
        if (allowed.Count == 0) return;
        int index = allowed.IndexOf(_languageSelected);
        if (index < 0) index = 0;
        int next = Math.Clamp(index + delta, 0, allowed.Count - 1);
        int nextId = allowed[next];
        if (nextId == _languageSelected) return;
        _languageSelected = nextId;
        UpdateLanguageLabel();
        RefreshDirtyNow();
    }

    /// <summary>
    /// 当前 pk 实际可持久化的语言选项。Gen1/2 没有独立语言字段，日/韩版编码由存档本体固定，
    /// 国际版只能从西文语种里选择；不展示「无（0）」避免保存后又回到 0。
    /// </summary>
    private static List<int> GetAllowedLanguageIds(PKM pk)
    {
        if (pk.Format <= 2 && pk is GBPKM gb)
        {
            if (gb.Japanese) return [(int)LanguageID.Japanese];
            if (gb.Korean) return [(int)LanguageID.Korean];
            return
            [
                (int)LanguageID.English, (int)LanguageID.French, (int)LanguageID.Italian,
                (int)LanguageID.German, (int)LanguageID.Spanish,
            ];
        }
        return Enumerable.Range(0, LanguageNames.Length).ToList();
    }

    /// <summary>
    /// Gen3/4 的性格、Gen1-3 的性别是对应格式里的派生值，直接赋值会被核心静默丢弃。
    /// 与其让用户以为改成功，不如置灰并说明原因。
    /// </summary>
    private void UpdateDerivedFieldLocks(PKM pk)
    {
        _natureLocked = pk.Format is 1 or 2 or 3 or 4;
        _genderLocked = pk.Format is 1 or 2 or 3;
        _heldItemLocked = pk.Format <= 1;
        _statsLocked = pk.Format <= 2;
        var pidLocked = pk.Format <= 2;
        NatureBox.IsEnabled = !_natureLocked;
        NatureBox.Opacity = _natureLocked ? 0.45 : 1;
        AbilityBox.IsEnabled = !_abilityLocked;
        AbilityBox.Opacity = _abilityLocked ? 0.45 : 1;
        GenderBox.IsEnabled = !_genderLocked;
        GenderBox.Opacity = _genderLocked ? 0.45 : 1;
        Row_HeldItem.IsEnabled = !_heldItemLocked;
        Row_HeldItem.Opacity = _heldItemLocked ? 0.45 : 1;

        // 初代/二代没有 IV/EV：显示只读的 DV / Stat EXP，禁止修改和写回。
        Border[] statRows =
        [
            Row_IvHp, Row_IvAtk, Row_IvDef, Row_IvSpA, Row_IvSpD, Row_IvSpe,
            Row_EvHp, Row_EvAtk, Row_EvDef, Row_EvSpA, Row_EvSpD, Row_EvSpe,
        ];
        foreach (var row in statRows)
        {
            row.IsEnabled = !_statsLocked;
            row.InputTransparent = _statsLocked;
            row.Opacity = _statsLocked ? 0.45 : 1;
        }
        Entry[] statEntries =
        [
            IvHpEntry, IvAtkEntry, IvDefEntry, IvSpaEntry, IvSpdEntry, IvSpeEntry,
            EvHpEntry, EvAtkEntry, EvDefEntry, EvSpaEntry, EvSpdEntry, EvSpeEntry,
        ];
        foreach (var entry in statEntries)
            entry.IsEnabled = !_statsLocked;
        IvSectionLabel.Text = _statsLocked ? "个体值（该世代不支持）" : "个体值（0–31）";
        EvSectionLabel.Text = _statsLocked ? "努力值（该世代不支持）" : "努力值（0–252）";
        PIDEntry.IsEnabled = !pidLocked;
        if (pidLocked)
        {
            _loadedPidText = "";
            PIDEntry.Text = "";
        }
        PIDEntry.Placeholder = pidLocked ? "该世代无 PID" : "";
        NatureLabel.Text = pk.Format <= 2 ? "性格"
            : _natureLocked ? "性格（派生）" : "性格";
        GenderLabel.Text = _genderLocked ? "性别（派生）" : "性别";

        // 空 setter 字段置灰：Gen1/2 无里 ID；初代不记录相遇等级、无亲密度。
        // 这些字段写回会被核心静默丢弃，不能让用户以为改成功了。
        LockRow(Row_SID, SIDEntry, pk.Format <= 2);
        LockRow(Row_MetLevel, MetLevelEntry, pk.Format <= 1);
        LockRow(Row_Happiness, HappinessEntry, pk.Format <= 1);
        SIDEntry.Placeholder = pk.Format <= 2 ? "该世代无里 ID" : "";
        MetLevelEntry.Placeholder = pk.Format <= 1 ? "初代不记录" : "";
        HappinessEntry.Placeholder = pk.Format <= 1 ? "初代无亲密度" : "";
    }

    private static void LockRow(Border row, Entry entry, bool locked)
    {
        row.IsEnabled = !locked;
        row.InputTransparent = locked;
        row.Opacity = locked ? 0.45 : 1;
        entry.IsEnabled = !locked;
    }

    private void OnShinyToggled(object? sender, ToggledEventArgs e)
    {
        if (!_populating) _shinyTouched = true;
    }

    
    private void OnSpritePaint(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (_pk is null) return;
        var sprite = _sprites.GetSprite(_pk);
        canvas.DrawBitmap(sprite, SKRect.Create(0, 0, e.Info.Width, e.Info.Height));
    }

    private async void OnQRClicked(object sender, EventArgs e)
    {
        if (_pk is null) return;
        try
        {
            var message = QRMessageUtil.GetMessage(_pk);
            var png = QRGenerator.GeneratePng(message);
            var path = Path.Combine(FileSystem.CacheDirectory, $"qr_{_pk.Species}.png");
            await File.WriteAllBytesAsync(path, png);
            await Share.Default.RequestAsync(new ShareFileRequest
            {
                Title = "二维码",
                File = new ShareFile(path, "image/png"),
            });
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("二维码生成失败", ex.Message, "确定");
        }
    }

    /// <summary>底部「保存改动」按钮：写回后留在本页，按钮回到灰态。</summary>
    private async void OnSaveTapped(object? sender, TappedEventArgs e)
        => await SaveAsync(announce: true);

    /// <summary>工具栏 / 手柄的「保存」：写回成功才返回箱子页，失败留在本页不丢改动。</summary>
    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        if (!await SaveAsync(announce: true)) return;
        if (IsEmbedded) { CloseEmbedded(); return; }   // 双屏：编辑器只占下屏，收回下屏即可
        await Shell.Current.GoToAsync("..");
    }

    // ── 未保存改动追踪 + 保存按钮状态 ──────────────────────────────────────

    private bool _dirty;
    private bool _dirtyHooked;
    /// <summary>脏标记事件是否已挂过。页面实例被复用（AddSingleton），只能挂一次。</summary>
    private bool _signalsHooked;
    /// <summary>载入时的控件值基线：脏不脏以「当前值和基线比」为准，不靠事件推断。</summary>
    private readonly Dictionary<object, string> _baseline = new();
    /// <summary>复核序号，用来丢弃过期的延迟复核。</summary>
    private int _dirtyEpoch;

#if ANDROID
    /// <summary>系统返回 / 手势返回：与 B 一致 —— 有未保存改动就先问是否保存。</summary>
    private bool HandleBackAction()
    {
        if (_selectOverlayOpen)
        {
            CloseSelectOverlay();
            return true;
        }
        // 代理输入进行中：系统返回先收输入，不动页面
        if (EntryImeProxy.TryEndActive()) return true;
        RefreshDirtyNow();
        if (!_dirty)
        {
            // 双屏嵌入：没有未保存改动时，返回＝收起下屏编辑器，不 pop 页面
            if (IsEmbedded) { CloseEmbedded(); return true; }
            return false;
        }
        _ = ConfirmLeaveAsync();
        return true;
    }
#endif

    /// <summary>
    /// 只表示「收到了一个可能来自用户的改动信号」。真正的脏判定交给
    /// <see cref="RefreshDirtyNow"/>：控件值必须与载入基线不同，才算改过。
    /// 这样无论系统在什么时候重放控件值，都不会误报，按钮也不会闪。
    /// </summary>
    private void MarkDirty()
    {
        if (!_dirtyHooked || _populating) return;
        ScheduleDirtyRecheck();
    }

    /// <summary>等改动停下来再判定；布局重放引发的假信号会在这一步被忽略。</summary>
    private async void ScheduleDirtyRecheck()
    {
        var epoch = ++_dirtyEpoch;
        try { await Task.Delay(150); }
        catch (TaskCanceledException) { return; }
        if (epoch != _dirtyEpoch) return;   // 期间又有新信号，交给最新那次
        RefreshDirtyNow();
    }

    /// <summary>按「控件当前值 vs 载入基线」重新判定脏状态，并同步按钮外观。</summary>
    private void RefreshDirtyNow()
    {
        if (!_dirtyHooked || _populating) return;
        var changed = HasRealChanges();
        if (changed != _dirty)
        {
            _dirty = changed;
            RefreshSaveButton();
        }
        // 1.4：只要还有真实改动（不论脏状态有没有翻转），就防抖重跑一次合法性 ——
        // 双屏下结论常驻下屏，改完必须跟着变；单屏同样受益。
        if (changed) ScheduleLegalityRefresh();
    }

    /// <summary>当前控件值或隐藏昵称状态是否真的与载入基线不同。</summary>
    private bool HasRealChanges()
    {
        if (_pk is null || _baseline.Count == 0) return false;

        // 一键改昵称在 Gen4~9 会清 IsNicknamed、Gen1/2 可能只重写原始昵称字节；
        // 显示文本没变时也必须算改动，否则保存按钮不亮、返回也不会提示保存。
        if (_pk.IsNicknamed != _loadedIsNicknamed
            || Convert.ToHexString(_pk.NicknameTrash) != _loadedNicknameTrash)
            return true;

        for (int i = 0; i < 4; i++)
        {
            if (_moveSelected[i] != _moveBaseline[i]
                || _movePPSelected[i] != _movePPBaseline[i]
                || _movePPUps[i] != _movePPUpsBaseline[i]
                || _relearnSelected[i] != _relearnBaseline[i])
                return true;
        }
        if (_heldItemSelected != _heldItemBaseline
            || _languageSelected != _languageBaseline
            || _natureSelected != _natureBaseline
            || _abilitySelected != _abilityBaseline
            || _genderSelected != _genderBaseline)
            return true;

        var nodes = new Stack<IVisualTreeElement>();
        nodes.Push(this);
        while (nodes.Count > 0)
        {
            var el = nodes.Pop();
            // 选择器被系统重置成「未选中」(-1) 不算用户意图：延迟填充期间本来就没有选中项，
            // 重放时也可能短暂回到 -1。真正的用户操作一定落在 0 或以上。
            if (el is Picker np && np.SelectedIndex < 0) { /* 跳过比较 */ }
            else if (el is Entry or Editor or Picker or Switch or CheckBox)
            {
                if (_baseline.TryGetValue(el, out var before)
                    && !string.Equals(before, ReadControlValue(el), StringComparison.Ordinal))
                    return true;
            }
            foreach (var child in el.GetVisualChildren())
                nodes.Push(child);
        }
        return false;
    }

    private static string ReadControlValue(object el) => el switch
    {
        Entry e    => e.Text ?? "",
        Editor ed  => ed.Text ?? "",
        Picker p   => p.SelectedIndex.ToString(),
        Switch s   => s.IsToggled ? "1" : "0",
        CheckBox b => b.IsChecked ? "1" : "0",
        _          => "",
    };

    /// <summary>把当前所有输入控件的值记为基线（在填充完成之后调用）。</summary>
    private void CaptureBaseline()
    {
        _baseline.Clear();
        var nodes = new Stack<IVisualTreeElement>();
        nodes.Push(this);
        while (nodes.Count > 0)
        {
            var el = nodes.Pop();
            if (el is Entry or Editor or Picker or Switch or CheckBox)
                _baseline[el] = ReadControlValue(el);
            foreach (var child in el.GetVisualChildren())
                nodes.Push(child);
        }
        _dirtyEpoch++;   // 旧基线上排队的复核作废
    }

    /// <summary>只刷指定控件的基线（延迟填充的选择器用：填完把当前选中项算作原始值）。</summary>
    private void RecaptureBaseline(params View[] controls)
    {
        foreach (var c in controls)
            _baseline[c] = ReadControlValue(c);
    }

    /// <summary>有改动时按钮点亮成蓝色「保存改动」，没有改动显示灰态「已保存」。</summary>
    private void RefreshSaveButton()
    {
        if (SaveButton is null || SaveButtonLabel is null) return;
        bool light = ThemeService.Current == PkTheme.Light;
        SaveButtonLabel.Text = _dirty ? "保存改动" : "已保存";
        SaveButtonLabel.TextColor = _dirty
            ? Color.FromArgb("#FFFFFF")
            : Color.FromArgb(light ? "#555E78" : "#778BAA");
        SaveButton.BackgroundColor = _dirty
            ? Color.FromArgb("#3B8BFF")
            : Color.FromArgb(light ? "#F4F6FB" : "#0C1120");
        SaveButton.Stroke = Color.FromArgb(_dirty ? "#3B8BFF" : (light ? "#E0E4EC" : "#1AFFFFFF"));
        PushBottomEditor();   // 双屏：下屏那颗保存按钮跟着亮/暗
    }

    /// <summary>给所有输入控件挂「一改就置 dirty」的监听；PopulateControls 期间先关掉。</summary>
    private void HookDirtySignals()
    {
        if (!_signalsHooked)
        {
            HookDirtySignalsRecursive(this);
            _signalsHooked = true;
        }
        // 事件只挂一次（页面实例复用），但「闸门」每次进场都要重新打开，
        // 否则第二次进编辑器起，所有改动都不会再置脏。
        _dirtyHooked = true;
    }

    /// <summary>
    /// 1.4.0 输入探针：在双屏掌机上排查「软键盘弹出来但数值改不了」。
    /// 只挂事件、只写日志，不读存档也不改输入；字段名用于在日志里对照是哪个框。
    /// 该探针不影响任何输入/保存行为，确认问题后可整段删除。
    /// </summary>
    private void AttachImeProbe()
    {
        ImeProbe.Attach(NicknameEntry, "昵称");
        ImeProbe.Attach(LevelEntry,    "等级");

        ImeProbe.Attach(IvHpEntry,  "个体_HP");
        ImeProbe.Attach(IvAtkEntry, "个体_攻击");
        ImeProbe.Attach(IvDefEntry, "个体_防御");
        ImeProbe.Attach(IvSpaEntry, "个体_特攻");
        ImeProbe.Attach(IvSpdEntry, "个体_特防");
        ImeProbe.Attach(IvSpeEntry, "个体_速度");

        ImeProbe.Attach(EvHpEntry,  "努力_HP");
        ImeProbe.Attach(EvAtkEntry, "努力_攻击");
        ImeProbe.Attach(EvDefEntry, "努力_防御");
        ImeProbe.Attach(EvSpaEntry, "努力_特攻");
        ImeProbe.Attach(EvSpdEntry, "努力_特防");
        ImeProbe.Attach(EvSpeEntry, "努力_速度");

        ImeProbe.Attach(Move1PpEntry, "招式1_PP");
        ImeProbe.Attach(Move2PpEntry, "招式2_PP");
        ImeProbe.Attach(Move3PpEntry, "招式3_PP");
        ImeProbe.Attach(Move4PpEntry, "招式4_PP");

        ImeProbe.Attach(MetLevelEntry, "相遇等级");
        ImeProbe.Attach(OTNameEntry,   "初训家名");
        ImeProbe.Attach(TIDEntry,      "表ID");
        ImeProbe.Attach(SIDEntry,      "里ID");
        ImeProbe.Attach(HappinessEntry,"亲密度");
        ImeProbe.Attach(PIDEntry,      "PID");

        // 自绘浮层里的搜索框：同一套软键盘路径，也一起记，便于对照。
        ImeProbe.Attach(EditorSelectSearchEntry, "浮层搜索");
    }

    /// <summary>
    /// 1.4.x 真双屏：本页所有输入框统一「键盘在下屏」。
    /// 双屏时输入框只负责显示值与持有焦点，关掉自己的软键盘，字符由下屏代理框收
    /// （见 Services/EntryImeProxy.cs）；单屏时该代理完全不介入，行为与以前一致。
    /// label 是下屏输入条左侧显示的字段名。
    /// </summary>
    private void AttachInputProxy()
    {
        EntryImeProxy.Attach(NicknameEntry, "昵称");
        EntryImeProxy.Attach(LevelEntry,    "等级",   numeric: true);

        EntryImeProxy.Attach(IvHpEntry,  "个体·体力", numeric: true);
        EntryImeProxy.Attach(IvAtkEntry, "个体·攻击", numeric: true);
        EntryImeProxy.Attach(IvDefEntry, "个体·防御", numeric: true);
        EntryImeProxy.Attach(IvSpaEntry, "个体·特攻", numeric: true);
        EntryImeProxy.Attach(IvSpdEntry, "个体·特防", numeric: true);
        EntryImeProxy.Attach(IvSpeEntry, "个体·速度", numeric: true);

        EntryImeProxy.Attach(EvHpEntry,  "努力·体力", numeric: true);
        EntryImeProxy.Attach(EvAtkEntry, "努力·攻击", numeric: true);
        EntryImeProxy.Attach(EvDefEntry, "努力·防御", numeric: true);
        EntryImeProxy.Attach(EvSpaEntry, "努力·特攻", numeric: true);
        EntryImeProxy.Attach(EvSpdEntry, "努力·特防", numeric: true);
        EntryImeProxy.Attach(EvSpeEntry, "努力·速度", numeric: true);

        EntryImeProxy.Attach(Move1PpEntry, "招式1 PP", numeric: true);
        EntryImeProxy.Attach(Move2PpEntry, "招式2 PP", numeric: true);
        EntryImeProxy.Attach(Move3PpEntry, "招式3 PP", numeric: true);
        EntryImeProxy.Attach(Move4PpEntry, "招式4 PP", numeric: true);

        EntryImeProxy.Attach(MetLevelEntry,  "相遇等级", numeric: true);
        EntryImeProxy.Attach(OTNameEntry,    "初训家名");
        EntryImeProxy.Attach(TIDEntry,       "表ID",     numeric: true);
        EntryImeProxy.Attach(SIDEntry,       "里ID",     numeric: true);
        EntryImeProxy.Attach(HappinessEntry, "亲密度",   numeric: true);
        EntryImeProxy.Attach(PIDEntry,       "PID");

        // 自绘选择浮层里的搜索框：它在浮层里，键盘一弹整个浮层就没地方了，必须一起转下屏。
        EntryImeProxy.Attach(EditorSelectSearchEntry, "搜索");
    }

    private void HookDirtySignalsRecursive(IVisualTreeElement el)
    {
        // 只挂「值会变」的控件。以前连 Button 也挂，结果点页签、点返回都算改动，
        // 明明没改东西也会弹「改动尚未保存」，还会白写一次存档。
        // ± 按钮不需要单独挂：它们改的是 Entry/Picker，已经由下面的事件接住。
        if (el is Entry entry)         entry.TextChanged           += (_, _) => MarkDirty();
        else if (el is Editor editor)  editor.TextChanged          += (_, _) => MarkDirty();
        else if (el is Picker picker)  picker.SelectedIndexChanged += (_, _) => MarkDirty();
        else if (el is Switch sw)      sw.Toggled                  += (_, _) => MarkDirty();
        else if (el is CheckBox box)   box.CheckedChanged          += (_, _) => MarkDirty();

        foreach (var child in el.GetVisualChildren())
            HookDirtySignalsRecursive(child);
    }

    /// <summary>写回这只宝可梦（带冲突保护：游戏里存过新档时只合并这一格）。</summary>
    private async Task<bool> SaveAsync(bool announce)
    {
        if (_pk is null || _session.ActiveSave is null) return false;
        if (!TryApplyChanges())
        {
            await DisplayAlertAsync("这次没法保存", _applyError ?? "改动未能应用。", "确定");
            return false;
        }

        if (string.IsNullOrEmpty(_session.ActiveSaveFileUri))
        {
            await DisplayAlertAsync("保存失败", "找不到原文件位置，请回到首页重新加载存档后再编辑。", "确定");
            return false;
        }

        try
        {
            var isParty  = _isParty;
            var boxIndex = _boxIndex;
            var slot     = _slotIndex;
            var edited   = _pk;

            // 队伍槽带预计算战斗数值：改了等级/DV/Stat EXP 后旧值会残留
            //（SetPartyValues 见 PartyStatsPresent 就跳过重算）。这里主动重算，
            // 并保留当前损血与异常状态，避免保存顺手把宝可梦治好了。
            if (isParty)
            {
                int hpLost = Math.Max(0, edited.Stat_HPMax - edited.Stat_HPCurrent);
                bool fainted = edited.Stat_HPCurrent == 0;
                int status = edited.Status_Condition;
                edited.ResetPartyStats();
                edited.Status_Condition = status;
                edited.Stat_HPCurrent = fainted ? 0
                    : Math.Clamp(edited.Stat_HPMax - hpLost, 1, edited.Stat_HPMax);
            }

            // 安全写回：若游戏已在软件之后保存过，只把「修改这只」合并到最新存档，
            // 不会用软件里的旧快照覆盖玩家自己的进度。
            var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
            {
                if (isParty)
                    s.SetPartySlotAtIndex(edited, slot);
                else
                    s.SetBoxSlotAtIndex(edited, boxIndex, slot);
            });

            if (result is SaveWriteResult.NoUri)
            {
                await DisplayAlertAsync("保存失败", "找不到原文件位置，请改用「导出存档」。", "确定");
                return false;
            }

            if (result is SaveWriteResult.StaleUnreadable)
            {
                await DisplayAlertAsync("存档已被更新",
                    "磁盘上的存档比软件里加载的更新且无法解析，本次修改未写入。请回首页重新加载存档后再编辑。",
                    "确定");
                return false;
            }

            if (result is SaveWriteResult.MergedIntoLatest)
            {
                await DisplayAlertAsync("已保存（含并最新进度）",
                    "检测到游戏里已保存过更新的存档，本次修改已合并进最新存档，游戏进度未被覆盖。",
                    "确定");
            }
            else if (announce)
            {
                Toast("已写回存档文件");
            }

            RefreshAfterSave();
            if (IsEmbedded) EmbeddedSaved?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("写回失败", ex.Message, "确定");
            return false;
        }
    }

    /// <summary>
    /// 写回成功后回读控件：闪光开关、PID 文本、个体值（Gen1-2 闪光会改写 DV）、
    /// 标题与立绘都按真实值重画，别让用户以为改动没生效。
    /// </summary>
    private void RefreshAfterSave()
    {
        var wasHooked = _dirtyHooked;
        _dirtyHooked = false;          // 重填控件不算用户改动
        try { PopulateControls(); }
        finally { _dirtyHooked = wasHooked; }

        LegalityBadge.Text = "";
        EncounterTypeLabel.Text = "—";
        LegalityDetailToggle.IsVisible = false;
        LegalityDetailList.IsVisible   = false;
        LegalityDetailList.Children.Clear();
        _legalityDetail.Clear();
        _legalityDetailExpanded = false;
        SpriteCanvas.InvalidateSurface();

        _dirty = false;
        RefreshSaveButton();

        // 合法性结论已过期，当场重算。
        // 1.4：这里原来只在「相遇 / ⚖ 合法」标签才算，可双屏下「合法」标签是被隐藏的，
        // 停在数值页保存后就再也不补：明细被上面清空、下屏「查看全部检测项」按钮跟着消失。
        // 所以改成保存后一律轻量重算一次（announce:false 不推「检测中…」，重算完顺带把明细推回下屏）。
        _ = RunLegalityAsync(announce: false);
        if (_currentTab == 1) ScheduleRelearnLegalityCheck();
    }

    /// <summary>返回（含系统返回/滑动返回）：有未保存改动先问是否保存。</summary>
    private async Task<bool> ConfirmLeaveAsync()
    {
        RefreshDirtyNow();   // 以真实控件值为准，不信事件留下的标记
        if (_dirty)
        {
            // 双屏：返回/保存按钮在下屏，确认也弹在下屏，不让提示落在没人看的那块屏上
            var choice = _dualLayout
                ? await ConfirmLeaveOnBottomAsync()
                : await Controls.ThDialog.ConfirmChoiceAsync(this, "改动尚未保存",
                    "这只宝可梦的修改还没写入存档文件。是否保存？", "保存", "不保存", defaultAccept: true);
            // B 只关浮层：留在本页，改动不丢
            if (choice == Controls.ThConfirmResult.Dismissed) return false;
            bool save = choice == Controls.ThConfirmResult.Accepted;
            if (save && !await SaveAsync(announce: false))
                return false;   // 保存失败就留在本页，避免改动悄悄丢掉
            _dirty = false;
        }
        if (IsEmbedded) { CloseEmbedded(); return true; }   // 双屏：只收回下屏
        await Shell.Current.GoToAsync("..");
        return true;
    }

    protected override bool OnBackButtonPressed()
    {
        if (_selectOverlayOpen)
        {
            CloseSelectOverlay();
            return true;
        }
        RefreshDirtyNow();
        if (_dirty)
        {
            _ = ConfirmLeaveAsync();
            return true;
        }
        return base.OnBackButtonPressed();
    }

    private void Toast(string text)
    {
#if ANDROID
        Android.Widget.Toast.MakeText(Android.App.Application.Context, text,
            Android.Widget.ToastLength.Short)?.Show();
#endif
    }

    private async void OnBackClicked(object sender, EventArgs e)
        => await ConfirmLeaveAsync();

    /// <summary>
    /// 把界面上的值写进 <see cref="_pk"/>。返回 false 表示这次改动不能安全应用
    /// （目前只有「性别与物种不匹配、又要求生成闪光」这一种），原因在 <see cref="_applyError"/>。
    /// </summary>
    private bool TryApplyChanges()
    {
        var pk = _pk!;
        _applyError = null;

        pk.Nickname = NicknameEntry.Text ?? pk.Nickname;

        if (byte.TryParse(LevelEntry.Text, out var lvl) && lvl is >= 1 and <= 100)
            pk.CurrentLevel = lvl;

        // Gen3/4 的性格由 PID 派生（PID % 25），条目已在载入时置灰；这里再兜一层。
        if (!_natureLocked && _natureSelected >= 0 && _natureSelected < _strings.natures.Length)
            pk.Nature = (Nature)_natureSelected;

        // Gen1-3 的性别由 PID / 个体值派生，条目已在载入时置灰。
        if (!_genderLocked && _genderSelected is >= 0 and <= 2)
            pk.Gender = (byte)_genderSelected;

        if (!_statsLocked)
        {
            if (TryParseRange(IvHpEntry.Text,  0, 31, out var v)) pk.IV_HP  = v;
            if (TryParseRange(IvAtkEntry.Text, 0, 31, out v))     pk.IV_ATK = v;
            if (TryParseRange(IvDefEntry.Text, 0, 31, out v))     pk.IV_DEF = v;
            if (TryParseRange(IvSpaEntry.Text, 0, 31, out v))     pk.IV_SPA = v;
            if (TryParseRange(IvSpdEntry.Text, 0, 31, out v))     pk.IV_SPD = v;
            if (TryParseRange(IvSpeEntry.Text, 0, 31, out v))     pk.IV_SPE = v;

            if (TryParseRange(EvHpEntry.Text,  0, 252, out v)) pk.EV_HP  = v;
            if (TryParseRange(EvAtkEntry.Text, 0, 252, out v)) pk.EV_ATK = v;
            if (TryParseRange(EvDefEntry.Text, 0, 252, out v)) pk.EV_DEF = v;
            if (TryParseRange(EvSpaEntry.Text, 0, 252, out v)) pk.EV_SPA = v;
            if (TryParseRange(EvSpdEntry.Text, 0, 252, out v)) pk.EV_SPD = v;
            if (TryParseRange(EvSpeEntry.Text, 0, 252, out v)) pk.EV_SPE = v;
        }

        ApplyMoveValues(pk, _moveSelected, _movePPSelected, _movePPUps, _relearnSelected);

        // 相遇等级：初代不记录（setter 为空）；二代只有 6 位（0–63），超范围会被截断。
        if (pk.Format > 1)
        {
            int metMax = pk.Format == 2 ? 63 : 100;
            if (TryParseRange(MetLevelEntry.Text, 0, metMax, out var metLvl))
                pk.MetLevel = (byte)metLvl;
        }

        pk.OriginalTrainerName = OTNameEntry.Text ?? pk.OriginalTrainerName;

        if (ushort.TryParse(TIDEntry.Text, out var tid)) pk.TID16 = tid;
        // Gen1/2 没有里 ID（SID16 setter 为空），不写回。
        if (pk.Format > 2 && ushort.TryParse(SIDEntry.Text, out var sid)) pk.SID16 = sid;

        if (pk.Format <= 2 && pk is GBPKM gb)
        {
            // Gen1/2 没有独立语言字段，直接写 pk.Language 在已改名/日韩版上会被忽略。
            // 用户主动切换语言时按所选语言重写默认种类名，重进页面即可反推出正确语言。
            if (_languageSelected != _languageBaseline && _languageSelected > 0)
            {
                gb.SetNotNicknamed(_languageSelected);
                if (!string.IsNullOrWhiteSpace(gb.Nickname))
                    NicknameEntry.Text = gb.Nickname;
            }
        }
        else
        {
            pk.Language = _languageSelected;
        }

        // Misc：初代没有亲密度（setter 为空），不写回。
        if (pk.Format > 1 && TryParseRange(HappinessEntry.Text, 0, 255, out var happiness))
            pk.CurrentFriendship = (byte)happiness;

        if (!_heldItemLocked)
            pk.HeldItem = _heldItemSelected;

        // PID：只有用户真的改过这个文本框才写入。载入值不算改动 —— 否则会把
        // SetShiny() 刚算出的闪光 PID 又覆盖回旧值（1.2.0 里「闪光改不动」就是这么产生的）。
        var pidText = (PIDEntry.Text ?? string.Empty).Trim();
        uint pid = 0;
        var pidParsed = pidText.Length > 0
                        && uint.TryParse(pidText, System.Globalization.NumberStyles.HexNumber, null, out pid);
        var pidEdited = pidParsed
                        && !string.Equals(pidText, _loadedPidText, StringComparison.OrdinalIgnoreCase);
        if (pk.Format <= 2)
            pidEdited = false;   // Gen1-2 没有真正的 PID（读写都是空实现），这个框只是摆设
        if (pidEdited)
            pk.PID = pid;

        // 特性：只在用户真的改过时写入，避免无意义地重算 Gen3-5 的 PID。
        if (!_abilityLocked
            && _abilitySelected >= 0
            && _abilityOptions.Any(o => o.Id == _abilitySelected))
        {
            var abilityId = _abilitySelected;
            if (abilityId >= 0 && abilityId != pk.Ability)
                pk.SetAbility(abilityId);
        }

        // 闪光放在最后：它依赖 PID / TID / SID，Gen1-2 还依赖个体值 DV。
        // 只在用户亲手拨过开关时应用；手动改过 PID 时以 PID 为准，不重算，
        // 避免两个入口互相覆盖。
        if (!pidEdited && _shinyTouched && ShinySwitch.IsToggled != pk.IsShiny)
        {
            if (!CanRerollShiny(pk))
            {
                _applyError = "这只宝可梦的性别显示为「—」，但该物种是有性别的。"
                            + "闪光需要按性别重算 PID，这种组合算不出来，请先把性别改回 ♂ 或 ♀ 再保存。";
                return false;
            }
            if (ShinySwitch.IsToggled)
            {
                pk.SetShiny();
            }
            else if (pk.Format <= 2)
            {
                // Gen1/2 的 PID setter 是空实现、闪光由 DV 决定：
                // SetUnshiny() 的「重掷 PID 直到不闪」循环永远不会退出（卡死）。
                // 闪光要求防御 DV 恰为 10，翻转最低位即可稳定去闪，且不影响性别（性别看攻击 DV）。
                pk.IV_DEF ^= 1;
            }
            else
            {
                pk.SetUnshiny();
            }
        }

        if (pk is IAppliedMarkings7 wm7)
        {
            wm7.MarkingCircle   = MarkCircle.IsChecked   ? MarkingColor.Blue : MarkingColor.None;
            wm7.MarkingTriangle = MarkTriangle.IsChecked ? MarkingColor.Blue : MarkingColor.None;
            wm7.MarkingSquare   = MarkSquare.IsChecked   ? MarkingColor.Blue : MarkingColor.None;
            wm7.MarkingHeart    = MarkHeart.IsChecked    ? MarkingColor.Blue : MarkingColor.None;
            wm7.MarkingStar     = MarkStar.IsChecked     ? MarkingColor.Blue : MarkingColor.None;
            wm7.MarkingDiamond  = MarkDiamond.IsChecked  ? MarkingColor.Blue : MarkingColor.None;
        }
        else if (pk is IAppliedMarkings4 wm4)
        {
            wm4.MarkingCircle   = MarkCircle.IsChecked;
            wm4.MarkingTriangle = MarkTriangle.IsChecked;
            wm4.MarkingSquare   = MarkSquare.IsChecked;
            wm4.MarkingHeart    = MarkHeart.IsChecked;
            wm4.MarkingStar     = MarkStar.IsChecked;
            wm4.MarkingDiamond  = MarkDiamond.IsChecked;
        }
        else if (pk is IAppliedMarkings3 wm3)
        {
            wm3.MarkingCircle   = MarkCircle.IsChecked;
            wm3.MarkingTriangle = MarkTriangle.IsChecked;
            wm3.MarkingSquare   = MarkSquare.IsChecked;
            wm3.MarkingHeart    = MarkHeart.IsChecked;
        }

        return true;
    }

    /// <summary>
    /// Gen1-2 的闪光由个体值决定（不走 PID 循环），Gen6+ 直接随机取 PID；
    /// 只有 Gen3-5 的重掷循环要求「性别与物种匹配」，性别填成「—」时会永远排不出结果。
    /// </summary>
    private static bool CanRerollShiny(PKM pk)
    {
        if (pk.Format <= 2) return true;
        if (pk.Version is 0 || pk.Version >= GameVersion.X) return true;
        var gt = PersonalTable.B2W2[pk.Species].Gender;
        if (PersonalInfo.IsSingleGender(gt)) return true;
        return pk.Gender != 2;
    }

    private static bool TryParseRange(string? text, int min, int max, out int value)
    {
        if (int.TryParse(text, out value) && value >= min && value <= max)
            return true;
        value = 0;
        return false;
    }
}
