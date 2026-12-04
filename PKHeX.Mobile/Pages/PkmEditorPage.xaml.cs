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
    private bool _movesPopulated;
    private bool _heldItemsPopulated;
    private int  _currentTab = 0;
    private LegalityAnalysis? _legalityResult;

    /// <summary>载入时的 PID 文本，用来判断用户是否真的改过 PID 框。</summary>
    private string _loadedPidText = "";
    /// <summary>用户是否亲手拨过闪光开关（载入/刷新时的赋值不算）。</summary>
    private bool _shinyTouched;
    /// <summary>填充或刷新控件期间为 true，用来吞掉控件自身触发的事件。</summary>
    private bool _populating;
    /// <summary>应用改动前的拦截原因（目前只有「性别与物种不匹配」）。</summary>
    private string? _applyError;

    private int[]      _focusRow = new int[6];
    private Border[][] _tabRows  = null!;
    private CancellationTokenSource? _dpadRepeatCts;

    public string? BoxIndexParam  { set => int.TryParse(value, out _boxIndex); }
    public string? SlotIndexParam { set => int.TryParse(value, out _slotIndex); }
    public string? IsPartyParam   { set => _isParty = value == "1"; }

    private readonly ISecondaryDisplay _secondary;
    private readonly SessionState      _session;

    public PkmEditorPage(ISecondaryDisplay secondary, SessionState session)
    {
        _secondary = secondary;
        _session   = session;
        InitializeComponent();

        // Natures
        foreach (var n in _strings.natures)
            if (!string.IsNullOrWhiteSpace(n))
                NaturePicker.Items.Add(n);

        GenderPicker.Items.Add("♂");
        GenderPicker.Items.Add("♀");
        GenderPicker.Items.Add("—");

        // Languages (index == LanguageID value)
        LanguagePicker.Items.Add("无（0）");
        LanguagePicker.Items.Add("Japanese");
        LanguagePicker.Items.Add("English");
        LanguagePicker.Items.Add("French");
        LanguagePicker.Items.Add("Italian");
        LanguagePicker.Items.Add("German");
        LanguagePicker.Items.Add("—");
        LanguagePicker.Items.Add("Spanish");
        LanguagePicker.Items.Add("Korean");
        LanguagePicker.Items.Add("Chinese (S)");
        LanguagePicker.Items.Add("Chinese (T)");
        LanguagePicker.Items.Add("Spanish (LATAM)");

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
            [Row_Move1, Row_Move2, Row_Move3, Row_Move4],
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

#if ANDROID
        GamepadRouter.KeyReceived += OnGamepadKey;
        BackCoordinator.Bind(HandleBackAction);
#endif

        _secondary.Show();

        if (_session.ActiveSave is null) return;

        _pk = _isParty
            ? _session.ActiveSave.GetPartySlotAtIndex(_slotIndex)
            : _session.ActiveSave.GetBoxSlotAtIndex(_boxIndex, _slotIndex);

        // 复用同一页面实例（AddSingleton）：每次进场都要复位一次性状态
        _dirtyHooked = false;          // 填充过程不算用户改动
        SwitchTab(0);                  // 每次进场回到「能力」页，避免停在上一只的标签上
        PopulateControls();            // 先把文字/数值填好（立绘随后补，避免"进了页但空着"）
        _dirty         = false;
        _legalityResult = null;
        LegalityBadge.Text = "";
        HookDirtySignals();            // 内部只在首次真正挂钩，避免重复订阅
        RefreshSaveButton();
        SpriteCanvas.InvalidateSurface();
        UpdateRowHighlight();

        await _sprites.PreloadBoxAsync([_pk]);
        SpriteCanvas.InvalidateSurface();   // 立绘到位后重绘
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
#if ANDROID
        BackCoordinator.Unbind(HandleBackAction);
        GamepadRouter.KeyReceived -= OnGamepadKey;
#endif
        StopDpadRepeat();
        // 复用实例：清掉路由参数残留，下一次没带 party 参数时不会沿用上次的值
        _isParty   = false;
        _boxIndex  = 0;
        _slotIndex = 0;
    }

    private void StopDpadRepeat()
    {
        _dpadRepeatCts?.Cancel();
        _dpadRepeatCts = null;
    }

    private void StartDpadRepeat(int delta)
    {
        StopDpadRepeat();
        _dpadRepeatCts = new CancellationTokenSource();
        var token = _dpadRepeatCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, token);
                while (!token.IsCancellationRequested)
                {
                    MainThread.BeginInvokeOnMainThread(() => MoveFocus(delta));
                    await Task.Delay(120, token);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    // ──────────────────────────────────────────────
    //  Tab management
    // ──────────────────────────────────────────────

    private void SwitchTab(int tab)
    {
        _currentTab = tab;

        // 面板由隐藏切到显示时，MAUI 会在 Android 上重新挂载里面的输入控件，并把旧值
        // 重新灌进原生 View（setText 即使值没变也会回调 TextWatcher），于是面板里的每个
        // Entry 都会触发一次 TextChanged —— 明明没改东西也会被标成「有改动」。
        // 这里开一个很短的「重放窗口」跨过一个 layout 帧，窗口内的置脏请求一律忽略。
        _dirtySuppressUntil = DateTime.UtcNow.AddMilliseconds(120);

        StatsPanel.IsVisible  = tab == 0;
        MovesPanel.IsVisible  = tab == 1;
        MetPanel.IsVisible    = tab == 2;
        OTPanel.IsVisible     = tab == 3;
        MiscPanel.IsVisible   = tab == 4;
        LegalPanel.IsVisible  = tab == 5;

        if (tab == 1)
            EnsureMovesPopulated();
        if (tab == 4)
            EnsureHeldItemsPopulated();
        if (tab == 5)
            _ = RunLegalityAsync();

        UpdateTabHighlights();
        UpdateRowHighlight();
        _ = TabScrollView.ScrollToAsync(0, 0, false);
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
        switch (keyCode)
        {
            case Android.Views.Keycode.ButtonL1:
            case Android.Views.Keycode.Button5:
                SwitchTab((_currentTab + 5) % 6); break;

            case Android.Views.Keycode.ButtonR1:
            case Android.Views.Keycode.Button6:
                SwitchTab((_currentTab + 1) % 6); break;

            case Android.Views.Keycode.ButtonB:
                _ = ConfirmLeaveAsync(); break;

            case Android.Views.Keycode.ButtonStart:
                OnSaveClicked(this, EventArgs.Empty); break;

            case Android.Views.Keycode.DpadUp:
                MoveFocus(-1);
                StartDpadRepeat(-1);
                break;

            case Android.Views.Keycode.DpadDown:
                MoveFocus(+1);
                StartDpadRepeat(+1);
                break;

            case Android.Views.Keycode.DpadLeft:
                AdjustCurrentRow(-1); break;

            case Android.Views.Keycode.DpadRight:
                AdjustCurrentRow(+1); break;

            case Android.Views.Keycode.ButtonA:
                ActivateCurrentRow(); break;
        }
    }
#endif

    private void MoveFocus(int delta)
    {
        var rows = _tabRows[_currentTab];
        if (rows.Length == 0) return;   // 合法性页是只读的，没有可导航行
        int next = Math.Clamp(_focusRow[_currentTab] + delta, 0, rows.Length - 1);
        _focusRow[_currentTab] = next;
        UpdateRowHighlight();

        var targetRow = rows[next];
        _ = TabScrollView.ScrollToAsync(targetRow, ScrollToPosition.MakeVisible, true);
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
            "MetLevel"  => (MetLevelEntry,       0,     100),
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
        Picker? picker = field switch
        {
            "Nature"   => NaturePicker,
            "Gender"   => GenderPicker,
            "Move1"    => Move1Picker,
            "Move2"    => Move2Picker,
            "Move3"    => Move3Picker,
            "Move4"    => Move4Picker,
            "Language" => LanguagePicker,
            "HeldItem" => HeldItemPicker,
            _          => null,
        };

        if (picker is null || !picker.IsEnabled) return;
        int count = picker.Items.Count;
        if (count == 0) return;
        picker.SelectedIndex = Math.Clamp(picker.SelectedIndex + delta, 0, count - 1);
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
                    case 0:  NicknameEntry.Focus(); break;
                    case 1:  LevelEntry.Focus();    break;
                    case 2:  NaturePicker.Focus();  break;
                    case 3:  /* read-only */         break;
                    case 4:  GenderPicker.Focus();  break;
                    case 5:  ShinySwitch.IsToggled = !ShinySwitch.IsToggled; break;
                    case 6:  IvHpEntry.Focus();     break;
                    case 7:  IvAtkEntry.Focus();    break;
                    case 8:  IvDefEntry.Focus();    break;
                    case 9:  IvSpaEntry.Focus();    break;
                    case 10: IvSpdEntry.Focus();    break;
                    case 11: IvSpeEntry.Focus();    break;
                    case 12: EvHpEntry.Focus();     break;
                    case 13: EvAtkEntry.Focus();    break;
                    case 14: EvDefEntry.Focus();    break;
                    case 15: EvSpaEntry.Focus();    break;
                    case 16: EvSpdEntry.Focus();    break;
                    case 17: EvSpeEntry.Focus();    break;
                }
                break;

            case 1: // Moves
                switch (row)
                {
                    case 0: Move1Picker.Focus(); break;
                    case 1: Move2Picker.Focus(); break;
                    case 2: Move3Picker.Focus(); break;
                    case 3: Move4Picker.Focus(); break;
                }
                break;

            case 2: // Met
                if (row == 0) MetLevelEntry.Focus();
                break;

            case 3: // OT
                switch (row)
                {
                    case 0: OTNameEntry.Focus();    break;
                    case 1: TIDEntry.Focus();       break;
                    case 2: SIDEntry.Focus();       break;
                    case 3: LanguagePicker.Focus(); break;
                }
                break;

            case 4: // Misc
                switch (row)
                {
                    case 0: HappinessEntry.Focus();  break;
                    case 1: HeldItemPicker.Focus();  break;
                    case 2: PIDEntry.Focus();        break;
                }
                break;
        }
    }

    // ──────────────────────────────────────────────
    //  Legality
    // ──────────────────────────────────────────────

    private async Task RunLegalityAsync()
    {
        if (_pk is null) return;

        LegalityVerdictLabel.Text      = "Checking…";
        LegalityVerdictLabel.TextColor = Color.FromArgb("#888888");
        LegalityIssuesList.Children.Clear();

        var pk = _pk;
        var (result, report) = await Task.Run(() =>
        {
            var la = new LegalityAnalysis(pk);
            return (la, la.Report(verbose: false));
        });
        _legalityResult = result;

        bool valid = result.Valid;

        LegalityBadge.Text      = valid ? "✓" : "✗";
        LegalityBadge.TextColor = valid ? Color.FromArgb("#44EE88") : Color.FromArgb("#FF5555");

        LegalityVerdictLabel.Text      = valid ? "✓  Legal" : "✗  Illegal";
        LegalityVerdictLabel.TextColor = valid ? Color.FromArgb("#44EE88") : Color.FromArgb("#FF5555");

        if (!valid)
        {
            // report contains one issue per line (already localised by PKHeX.Core)
            foreach (var line in report.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var text = line.Trim();
                if (string.IsNullOrEmpty(text)) continue;
                LegalityIssuesList.Children.Add(new Label
                {
                    Text      = text,
                    TextColor = Color.FromArgb("#FF5555"),
                    FontSize  = 12,
                    Margin    = new Thickness(0, 1),
                });
            }

            int validCount = 0;
            foreach (var check in result.Results)
                if (check.Valid) validCount++;
            int invalidCount = result.Results.Count - validCount;

            LegalityIssuesList.Children.Add(new Label
            {
                Text      = $"  {invalidCount} issue(s) · {validCount} checks passed.",
                TextColor = Color.FromArgb("#446688"),
                FontSize  = 11,
                Margin    = new Thickness(0, 8, 0, 0),
            });
        }
        else
        {
            LegalityIssuesList.Children.Add(new Label
            {
                Text      = $"All {result.Results.Count} checks passed.",
                TextColor = Color.FromArgb("#44AA66"),
                FontSize  = 12,
                Margin    = new Thickness(0, 4),
            });
        }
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
            $"  {_strings.natures[(int)pk.Nature]}";

        // QR only supported for Gen 6 and Gen 7
        QRButton.IsEnabled = pk.Generation is 6 or 7;

        // Stats
        NicknameEntry.Text = pk.Nickname;
        LevelEntry.Text = pk.CurrentLevel.ToString();
        NaturePicker.SelectedIndex = (int)pk.Nature < NaturePicker.Items.Count
            ? (int)pk.Nature : 0;
        AbilityLabel.Text = pk.Ability < _strings.abilitylist.Length
            ? _strings.abilitylist[pk.Ability] : pk.Ability.ToString();
        GenderPicker.SelectedIndex = pk.Gender < 3 ? pk.Gender : 2;
        ShinySwitch.IsToggled = pk.IsShiny;

        IvHpEntry.Text  = pk.IV_HP.ToString();
        IvAtkEntry.Text = pk.IV_ATK.ToString();
        IvDefEntry.Text = pk.IV_DEF.ToString();
        IvSpaEntry.Text = pk.IV_SPA.ToString();
        IvSpdEntry.Text = pk.IV_SPD.ToString();
        IvSpeEntry.Text = pk.IV_SPE.ToString();

        EvHpEntry.Text  = pk.EV_HP.ToString();
        EvAtkEntry.Text = pk.EV_ATK.ToString();
        EvDefEntry.Text = pk.EV_DEF.ToString();
        EvSpaEntry.Text = pk.EV_SPA.ToString();
        EvSpdEntry.Text = pk.EV_SPD.ToString();
        EvSpeEntry.Text = pk.EV_SPE.ToString();

        // Moves — deferred until Moves tab first opened
        // Met
        MetLevelEntry.Text = pk.MetLevel.ToString();
        BallLabel.Text = pk.Ball < _strings.balllist.Length
            ? _strings.balllist[pk.Ball] : pk.Ball.ToString();
        MetLocationLabel.Text = pk.MetLocation.ToString();
        OriginGameLabel.Text = pk.Version.ToString();

        // OT
        OTNameEntry.Text = pk.OriginalTrainerName;
        TIDEntry.Text = pk.TID16.ToString();
        SIDEntry.Text = pk.SID16.ToString();
        LanguagePicker.SelectedIndex = pk.Language < LanguagePicker.Items.Count
            ? pk.Language : 0;

        // Misc
        HappinessEntry.Text = pk.CurrentFriendship.ToString();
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
        // HeldItem picker is populated lazily on tab switch

        UpdateDerivedFieldLocks(pk);
        _populating = false;
    }

    /// <summary>
    /// Gen3/4 的性格、Gen1-3 的性别是对应格式里的派生值，直接赋值会被核心静默丢弃。
    /// 与其让用户以为改成功，不如置灰并说明原因。
    /// </summary>
    private void UpdateDerivedFieldLocks(PKM pk)
    {
        var natureLocked = pk.Format is 1 or 2 or 3 or 4;
        var genderLocked = pk.Format is 1 or 2 or 3;
        NaturePicker.IsEnabled = !natureLocked;
        GenderPicker.IsEnabled = !genderLocked;
        NatureLabel.Text = natureLocked ? "性格（派生）" : "性格";
        GenderLabel.Text = genderLocked ? "性别（派生）" : "性别";
    }

    private void OnShinyToggled(object? sender, ToggledEventArgs e)
    {
        if (!_populating) _shinyTouched = true;
    }

    private void EnsureMovesPopulated()
    {
        if (_movesPopulated) return;
        _movesPopulated = true;

        var moves = _strings.movelist;
        foreach (var m in moves)
        {
            var name = string.IsNullOrWhiteSpace(m) ? "—" : m;
            Move1Picker.Items.Add(name);
            Move2Picker.Items.Add(name);
            Move3Picker.Items.Add(name);
            Move4Picker.Items.Add(name);
        }

        if (_pk is { } pk)
        {
            Move1Picker.SelectedIndex = pk.Move1 < moves.Length ? pk.Move1 : 0;
            Move2Picker.SelectedIndex = pk.Move2 < moves.Length ? pk.Move2 : 0;
            Move3Picker.SelectedIndex = pk.Move3 < moves.Length ? pk.Move3 : 0;
            Move4Picker.SelectedIndex = pk.Move4 < moves.Length ? pk.Move4 : 0;
        }
    }

    private void EnsureHeldItemsPopulated()
    {
        if (_heldItemsPopulated) return;
        _heldItemsPopulated = true;

        HeldItemPicker.Items.Add("None");
        var items = _strings.itemlist;
        for (int i = 1; i < items.Length; i++)
            HeldItemPicker.Items.Add(string.IsNullOrWhiteSpace(items[i]) ? $"#{i}" : items[i]);

        if (_pk is { } pk)
            HeldItemPicker.SelectedIndex = pk.HeldItem < HeldItemPicker.Items.Count ? pk.HeldItem : 0;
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
            await DisplayAlertAsync("二维码生成失败", ex.Message, "OK");
        }
    }

    /// <summary>底部「保存改动」按钮：写回后留在本页，按钮回到灰态。</summary>
    private async void OnSaveTapped(object? sender, TappedEventArgs e)
        => await SaveAsync(announce: true);

    /// <summary>工具栏 / 手柄的「保存」：写回成功才返回箱子页，失败留在本页不丢改动。</summary>
    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        if (!await SaveAsync(announce: true)) return;
        await Shell.Current.GoToAsync("..");
    }

    // ── 未保存改动追踪 + 保存按钮状态 ──────────────────────────────────────

    private bool _dirty;
    private bool _dirtyHooked;
    /// <summary>切换页签后的重放窗口（见 <see cref="SwitchTab"/>）：窗口内控件值重放不算改动。</summary>
    private DateTime _dirtySuppressUntil;
    /// <summary>脏标记事件是否已挂过。页面实例被复用（AddSingleton），只能挂一次。</summary>
    private bool _signalsHooked;

#if ANDROID
    /// <summary>系统返回 / 手势返回：与 B 一致 —— 有未保存改动就先问是否保存。</summary>
    private bool HandleBackAction()
    {
        if (!_dirty) return false;
        _ = ConfirmLeaveAsync();
        return true;
    }
#endif

    private void MarkDirty()
    {
        if (!_dirtyHooked || _dirty) return;
        // 刚切过页签：这是面板重新挂载导致的控件值重放，不是用户改动。
        if (DateTime.UtcNow < _dirtySuppressUntil) return;
        _dirty = true;
        RefreshSaveButton();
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
            await DisplayAlertAsync("这次没法保存", _applyError ?? "改动未能应用。", "OK");
            return false;
        }

        if (string.IsNullOrEmpty(_session.ActiveSaveFileUri))
        {
            await DisplayAlertAsync("保存失败", "找不到原文件位置，请回到首页重新加载存档后再编辑。", "OK");
            return false;
        }

        try
        {
            var isParty  = _isParty;
            var boxIndex = _boxIndex;
            var slot     = _slotIndex;
            var edited   = _pk;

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
                await DisplayAlertAsync("保存失败", "找不到原文件位置，请改用「导出存档」。", "OK");
                return false;
            }

            if (result is SaveWriteResult.StaleUnreadable)
            {
                await DisplayAlertAsync("存档已被更新",
                    "磁盘上的存档比软件里加载的更新且无法解析，本次修改未写入。请回首页重新加载存档后再编辑。",
                    "OK");
                return false;
            }

            if (result is SaveWriteResult.MergedIntoLatest)
            {
                await DisplayAlertAsync("已保存（含并最新进度）",
                    "检测到游戏里已保存过更新的存档，本次修改已合并进最新存档，游戏进度未被覆盖。",
                    "OK");
            }
            else if (announce)
            {
                Toast("已写回存档文件");
            }

            RefreshAfterSave();
            return true;
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("写回失败", ex.Message, "OK");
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

        _legalityResult    = null;
        LegalityBadge.Text = "";
        SpriteCanvas.InvalidateSurface();

        _dirty = false;
        RefreshSaveButton();

        if (_currentTab == 5) _ = RunLegalityAsync();   // 合法性结论已过期，当场重算
    }

    /// <summary>返回（含系统返回/滑动返回）：有未保存改动先问是否保存。</summary>
    private async Task<bool> ConfirmLeaveAsync()
    {
        if (_dirty)
        {
            bool save = await DisplayAlertAsync("改动尚未保存",
                "这只宝可梦的修改还没写入存档文件。是否保存？", "保存", "不保存");
            if (save && !await SaveAsync(announce: false))
                return false;   // 保存失败就留在本页，避免改动悄悄丢掉
            _dirty = false;
        }
        await Shell.Current.GoToAsync("..");
        return true;
    }

    protected override bool OnBackButtonPressed()
    {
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
        if (NaturePicker.IsEnabled && NaturePicker.SelectedIndex >= 0)
            pk.Nature = (Nature)NaturePicker.SelectedIndex;

        // Gen1-3 的性别由 PID / 个体值派生，条目已在载入时置灰。
        if (GenderPicker.IsEnabled && GenderPicker.SelectedIndex >= 0)
            pk.Gender = (byte)GenderPicker.SelectedIndex;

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

        if (_movesPopulated)
        {
            if (Move1Picker.SelectedIndex >= 0) pk.Move1 = (ushort)Move1Picker.SelectedIndex;
            if (Move2Picker.SelectedIndex >= 0) pk.Move2 = (ushort)Move2Picker.SelectedIndex;
            if (Move3Picker.SelectedIndex >= 0) pk.Move3 = (ushort)Move3Picker.SelectedIndex;
            if (Move4Picker.SelectedIndex >= 0) pk.Move4 = (ushort)Move4Picker.SelectedIndex;
        }

        if (byte.TryParse(MetLevelEntry.Text, out var metLvl))
            pk.MetLevel = metLvl;

        pk.OriginalTrainerName = OTNameEntry.Text ?? pk.OriginalTrainerName;

        if (ushort.TryParse(TIDEntry.Text, out var tid)) pk.TID16 = tid;
        if (ushort.TryParse(SIDEntry.Text, out var sid)) pk.SID16 = sid;

        if (LanguagePicker.SelectedIndex >= 0)
            pk.Language = LanguagePicker.SelectedIndex;

        // Misc
        if (TryParseRange(HappinessEntry.Text, 0, 255, out var happiness))
            pk.CurrentFriendship = (byte)happiness;

        if (_heldItemsPopulated && HeldItemPicker.SelectedIndex >= 0)
            pk.HeldItem = HeldItemPicker.SelectedIndex;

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
            if (ShinySwitch.IsToggled) pk.SetShiny();
            else pk.SetUnshiny();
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
