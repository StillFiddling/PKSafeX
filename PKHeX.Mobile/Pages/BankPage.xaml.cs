using Microsoft.Maui.Controls.Shapes;
using PKHeX.Core;
using PKHeX.Mobile.Controls;
using PKHeX.Mobile.Services;
using SkiaSharp;
using SkiaSharp.Views.Maui;
using static PKHeX.Mobile.Services.ThemeService;

namespace PKHeX.Mobile.Pages;

public partial class BankPage : ContentPage
{
    private const int Columns = 6;
    private const int Rows    = 5;

    private readonly ISecondaryDisplay        _secondary;
    private readonly SessionState             _session;
    private readonly BankService              _bank    = BankService.Instance;
    private readonly FileSystemSpriteRenderer _sprites = new();
    private readonly GameStrings              _strings = GameLang.Strings;

    private PKM?[] _currentSlots = new PKM?[BankService.SlotsPerBox];
    private int    _boxIndex;
    private int    _cursorSlot;
    private int    _selectedSlot = -1;

    // Move state (withdraw: grabbed from bank; deposit: arrived from game)
    private bool _moveMode;   // true = grabbed from bank (withdraw grab)
    private PKM? _movePk;
    private int  _moveSourceBox;
    private int  _moveSourceSlot;

    // Detail overlay state (same layout as GamePage PhoneDetailSheet)
    private PKM? _detailPk;
    private int  _detailSlot = -1;
    private bool _detailVisible;

    /// <summary>银行详情卡上下键连发器（长按一路滚到底）。</summary>
    private readonly Services.KeyRepeater _detailRepeat = new();
    /// <summary>存档浮层上下键连发器（长按一路滚，与详情卡同手感）。</summary>
    private readonly Services.KeyRepeater _saveRepeat = new();
    /// <summary>银行详情卡的滚动目标值，自维护（不读 ScrollY，动画期间它是旧值）。</summary>
    private double _detailScrollTarget;

    // 最近一次绘制使用的几何（像素），仅用于诊断日志
    private float _paintCanvasH, _paintOffY, _paintSlot, _paintGridH;
    private int _paintLogN;     // 诊断（临时）：记录本次出现后的前几次绘制
    // 进场首帧画布尺寸尚未定型（实测 546.6dp，稳定后 518.9dp），此时绘制会让网格
    // 比稳定位置低 49px 再向上跳。布局定型前只铺底色，不画网格。
    private bool _paintReady;
    private bool _isLandscape;
    private bool _layoutApplied;

    // Start 管理菜单（2026-12-06 起与箱子页 Start 编辑菜单同款浮层，不再用系统 ActionSheet）
    private bool _menuOpen;
    private int  _menuCursor;   // 与 BankPage.xaml 的 BankMenuItem_* 顺序一致：0 整箱取出 / 1 重命名 / 2 新建 / 3 删除 / 4 移除当前格

    // ── 双屏 1.4：银行页整行搜索（下屏控件区）─────────────────────────
    private bool   _bankSearchMode;
    private string _bankSearchText = "";
    private readonly List<(int Box, int Slot, PKM Pk)> _bankHits = new();
    private PKM?[] _bankHitSlots = new PKM?[BankService.SlotsPerBox];
    private bool   _dualBankDetailLayout;

    private PKM?[] BankVisibleSlots => _bankSearchMode ? _bankHitSlots : _currentSlots;

    internal void BottomSearchChanged(string text)
    {
        if (_bankSearchText == text) return;
        _bankSearchText = text ?? "";
        ApplyBankSearch(_bankSearchText);
    }

    internal void BottomClearSearch()
    {
        if (_bankSearchText.Length == 0) return;
        _bankSearchText = "";
        ApplyBankSearch("");
    }

    private void ApplyBankSearch(string query)
    {
        var q = (query ?? "").Trim();
        _bankSearchMode = q.Length > 0;
        _bankHits.Clear();
        _bankHitSlots = new PKM?[BankService.SlotsPerBox];

        if (_bankSearchMode)
        {
            // 口径对齐箱子页 UpdateSearchAsync：遍历各箱格子、按物种名匹配（不区分大小写）
            for (int b = 0; b < _bank.Boxes.Count && _bankHits.Count < BankService.SlotsPerBox; b++)
            {
                var data = _bank.GetBoxData(b);
                for (int s = 0; s < data.Length && _bankHits.Count < BankService.SlotsPerBox; s++)
                {
                    var pk = data[s];
                    if (pk is null || pk.Species == 0) continue;
                    var name = pk.Species < _strings.specieslist.Length
                        ? _strings.specieslist[pk.Species] : pk.Species.ToString();
                    if (name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        _bankHits.Add((b, s, pk));
                        _bankHitSlots[_bankHits.Count - 1] = pk;
                    }
                }
            }
        }

        _cursorSlot   = 0;
        _selectedSlot = -1;
        BankCanvas.InvalidateSurface();
        UpdateHoverLabel();
        PushBottomBank(newSlots: false, refreshInfo: true);
    }

    private void ClearBankSearchSilent()
    {
        if (!_bankSearchMode && _bankSearchText.Length == 0) return;
        _bankSearchMode = false;
        _bankSearchText = "";
        _bankHits.Clear();
        _bankHitSlots = new PKM?[BankService.SlotsPerBox];
    }

    private async Task NavigateToBankHitAsync(int index)
    {
        if ((uint)index >= (uint)_bankHits.Count) return;
        var hit = _bankHits[index];
        _bankSearchMode = false;
        _bankSearchText = "";
        _bankHits.Clear();
        _bankHitSlots = new PKM?[BankService.SlotsPerBox];
        _boxIndex = hit.Box;
        if (_boxIndex >= 0 && _boxIndex < _bank.Boxes.Count)
        {
            _currentSlots = _bank.GetBoxData(_boxIndex);
            BankNameLabel.Text = LocalizeBankName(_boxIndex < _bank.Boxes.Count ? _bank.Boxes[_boxIndex].Name : $"银行 {_boxIndex + 1}");
        }
        _cursorSlot   = hit.Slot;
        _selectedSlot = -1;
        BankCanvas.InvalidateSurface();
        UpdateHoverLabel();
        UpdateDualBankInfo();
        PushBottomBank(newSlots: true);
        await ShowDetailAsync(hit.Pk);
    }

    /// <summary>双屏 1.4 上屏左侧 3 行信息条（编号 / 名字 / 等级）。</summary>
    private void UpdateDualBankInfo()
    {
        if (DualInfoCol is null) return;
        var slots = BankVisibleSlots;
        PKM? pk = !_bankSearchMode && _cursorSlot >= 0 && _cursorSlot < slots.Length ? slots[_cursorSlot] : null;
        if (_bankSearchMode)
        {
            DualInfoNum.Text   = "";
            DualInfoName.Text  = $"搜索结果 {_bankHits.Count}";
            DualInfoLevel.Text = "";
            return;
        }
        if (pk?.Species > 0)
        {
            var name = pk.Species < _strings.specieslist.Length
                ? _strings.specieslist[pk.Species] : pk.Species.ToString();
            DualInfoNum.Text   = $"#{pk.Species:000}";
            DualInfoName.Text  = name;
            DualInfoLevel.Text = $"Lv.{pk.CurrentLevel}";
        }
        else
        {
            DualInfoNum.Text   = "";
            DualInfoName.Text  = "空位";
            DualInfoLevel.Text = "";
        }
    }

    public BankPage(ISecondaryDisplay secondary, SessionState session)
    {
        _secondary = secondary;
        _session   = session;
        InitializeComponent();

        // 详情卡手指滑动后同步滚动目标值（否则再按方向键会从旧位置跳）
        DetailSheetScroll.Scrolled += OnDetailSheetScrolled;

        // 竖屏底部的存档胶囊：统一控件，点击弹同一个存档切换浮层
        BankSaveChip.Tapped += (_, _) => _ = OpenSaveSwitcherAsync();
        LsSaveChip.Tapped   += (_, _) => _ = OpenSaveSwitcherAsync();
    }

    /// <summary>
    /// 横屏单栏 / 竖屏切换：横屏时隐藏顶部存档大条与信息条，改由底部一行承载
    /// （左下当前存档、右下按键徽章），把竖向空间全部让给格子。
    /// </summary>
    private void ApplyResponsiveLayout(bool landscape)
    {
        _isLandscape = landscape;
        _layoutApplied = true;

        // 真双屏（有副屏）：上屏 = 当前选中那只的详情（横屏详情常驻），
        // 下屏 = 副屏窗口里那整页（换箱导航 + 银行网格 + 底栏徽章，功能全保留）。
        // 版式完全复用横屏那一套，不另写双屏操作逻辑。
        bool dual = Services.BottomScreen.IsRealDual;

        if (landscape || dual)
        {
            HeaderRow.IsVisible    = false;     // 横屏整页不占存档大条
            BoxTopSpacer.IsVisible = false;
            BankInfoBar.IsVisible  = false;     // 悬停信息走画布内提示，不占行
            LsBottomBar.IsVisible  = true;
            NavRow.Padding         = new Thickness(12, 2, 12, 2);

            // 模式横幅：横屏不占行，搬进画布行做左上角浮层（照箱子页搜索栏的做法：
            // 挂在 Row4 + ZIndex，不参与行测量；Row3 此时只剩隐藏的占位 → Auto 高度归 0，画布变高）。
            // test11 问题6/S1：靠左，与 ◀ 箭头左沿对齐（12dp，同箱子页搜索栏口径）；
            // HeightRequest 放开为自动高度，避免固定 24dp 把两行文字裁掉（S2）。
            Grid.SetRow(ModeBanner, 2);
            ModeBanner.ZIndex            = 12;
            ModeBanner.InputTransparent  = true;               // 不吃画布点击
            ModeBanner.HorizontalOptions = LayoutOptions.Start;
            ModeBanner.VerticalOptions   = LayoutOptions.Start;
            ModeBanner.HeightRequest     = -1;
            ModeBanner.Margin            = new Thickness(12, 2, 0, 0);

            FillSaveHeader();
            BuildLandscapeHints();
        }
        else
        {
            HeaderRow.IsVisible    = true;
            BoxTopSpacer.IsVisible = true;
            BankInfoBar.IsVisible  = true;
            LsBottomBar.IsVisible  = false;
            NavRow.Padding         = new Thickness(16, 12, 16, 8);

            // 竖屏还原：回到 Row3 行内、叠在 44dp 占位里（与原设计一致）
            Grid.SetRow(ModeBanner, 1);
            ModeBanner.ZIndex            = 0;
            ModeBanner.InputTransparent  = false;
            ModeBanner.HorizontalOptions = LayoutOptions.Fill;
            ModeBanner.VerticalOptions   = LayoutOptions.Center;
            ModeBanner.HeightRequest     = -1;
            ModeBanner.Margin            = new Thickness(12, 0, 12, 6);
        }

        // 行划分：5 行（换箱导航 / 空白占位 / 画布 / 存档胶囊 / 徽章行）
        RootGrid.RowDefinitions[0].Height = GridLength.Auto;
        RootGrid.RowDefinitions[1].Height = GridLength.Auto;
        RootGrid.RowDefinitions[2].Height = GridLength.Star;
        RootGrid.RowDefinitions[3].Height = GridLength.Auto;
        RootGrid.RowDefinitions[4].Height = GridLength.Auto;
        Grid.SetRow(BankInfoBar, 4);
        BankInfoBar.VerticalOptions = LayoutOptions.Fill;

        if (dual)
        {
            // 双屏 1.4：上屏 = 银行 6×5 格子（BankCanvas）+ 左侧 3 行信息条；
            // 下屏（副屏窗口控件区）承接 换箱 / 整行搜索 / 存档入口 / 箱子入口 / 底部徽章。
            // 详情不再常驻，长按 / 下屏长按按需打开（上屏左右 1/2 分栏 + 下屏动作区）。
            ShellGrid.RowDefinitions.Clear();
            ShellGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });

            Grid.SetRow(BankMenuOverlay, 0);
            Grid.SetRowSpan(BankMenuOverlay, 1);

            RootGrid.IsVisible = true;
            Grid.SetRow(RootGrid, 0);

            NavRow.IsVisible       = false;
            LsBottomBar.IsVisible  = false;  // 底栏（存档胶囊/徽章/箱子入口）归下屏控件区，上屏不重复显示
            ModeBanner.Opacity     = 0;      // 文本仍由 UpdateModeBanner 维护（下屏 Banner 用），上屏不显示
            DualInfoCol.IsVisible  = false;

            DetailOverlay.IsVisible        = false;
            DetailOverlay.InputTransparent = true;
            DualDetailTapCatcher.IsVisible = false;
            DetailScrim.IsVisible          = false;
            DetailScrim.Opacity            = 0;
            DetailPanel.Opacity            = 0;
            _detailVisible = false;
            _detailPk      = null;
            ApplyDualBankDetailLayout(false);
            UpdateDualBankInfo();
        }
        else
        {
            ApplyDualBankDetailLayout(false);
            NavRow.IsVisible      = true;
            ModeBanner.Opacity    = 1;
            DualInfoCol.IsVisible = false;
            RootGrid.IsVisible = true;
            ShellGrid.RowDefinitions.Clear();
            ShellGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
            Grid.SetRow(RootGrid, 0);
            Grid.SetRow(DetailOverlay, 0);
            Grid.SetRowSpan(BankMenuOverlay, 1);
            ShellGrid.BackgroundColor     = null;   // XAML 未设背景（透明）
            DetailScrim.IsVisible         = true;
            DualDetailTapCatcher.IsVisible = false;
            DetailPanel.Margin            = default;
            DetailPanel.HorizontalOptions = LayoutOptions.Center;
            DetailPanel.VerticalOptions   = LayoutOptions.Center;
            if (!_detailVisible) DetailOverlay.IsVisible = false;
        }

        // 横幅的可视状态依赖 _isLandscape（旧代码在 OnAppearing 里早于布局调用，横屏进场会闪一帧）
        UpdateModeBanner();
        BankCanvas.InvalidateSurface();

        // 详情浮层开着时转屏：先填内容再量高（否则量到旧内容）
        if (_detailVisible && _detailPk is { } detailPk)
        {
            if (dual)
            {
                ApplyDualBankDetailLayout(true);
                UpdateDetailContent(detailPk);
            }
            else
            {
                ApplyDetailSheetSize();
                UpdateDetailContent(detailPk);
                ApplyDetailMovesReserve();
                ApplyDetailSheetHeight();
            }
        }
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width <= 0 || height <= 0) return;
        bool landscape = width > height;
        if (!_layoutApplied || landscape != _isLandscape)
            ApplyResponsiveLayout(landscape);

        // 版式变了画布尺寸也变，布局稳定后重画一次，避免网格停在旧位置
        BankCanvas.InvalidateSurface();
    }

    private void SyncLandscapeBottomBar()
    {
        LsSaveChip.SetSave(_trainerName, _metaText, _iconSource);
    }

    /// <summary>
    /// 银行页底栏徽章的唯一一份定义：横屏底栏 + 下屏（副屏）底栏都从这里取，
    /// 键名用 KeyMap 的真实键位，动作就是页面里那几个真入口。
    /// </summary>
    internal HintSpec[] PageHintSpecs() => new[]
    {
        new HintSpec(KeyMap.Confirm.Glyph, HintPalette.AccentConfirm, UiText.HintGrabPlace,
                     onPress:   () => GamepadRouter.Press(KeyMap.ConfirmKey),
                     onRelease: () => GamepadRouter.Release(KeyMap.ConfirmKey)),
        new HintSpec(KeyMap.Cry.Glyph,     HintPalette.AccentCry,     UiText.HintCry,    () => GamepadRouter.Tap(KeyMap.CryKey)),
        new HintSpec(KeyMap.Cancel.Glyph,  HintPalette.AccentCancel,  UiText.HintBack,   () => GamepadRouter.Tap(KeyMap.CancelKey)),
        new HintSpec(KeyMap.Menu.Glyph,    HintPalette.AccentSave,    UiText.HintManage, () => GamepadRouter.Tap(KeyMap.MenuKey)),
    };

    private void BuildLandscapeHints()
    {
        if (LsHints.Count > 0) return;

        // 与竖屏 HintBar 完全同一套键位与出口：A / Y / B 返回 / Select 管理
        HintChips.Fill(LsHints, PageHintSpecs());
        // L2「返回」徽章：2026-12-06 按用户要求去掉（L2 键功能保留，仍回箱子页）
        // R1「下一箱」徽章按用户反馈取消：箱切换由上方 ◀▶ 箭头承担，底栏不再重复
    }

    // ──────────────────────────────────────────────
    //  存档切换（竖屏点顶部条 / 横屏点左下存档名）
    // ──────────────────────────────────────────────

    private SaveSwitcherSheet? _saveSwitcher;

    // 存档身份缓存：竖屏底部存档胶囊 / 横屏底栏共用
    private string _trainerName = "";
    private string _gameName    = "";
    private string _metaText    = "";
    private ImageSource? _iconSource;

    private void OnSaveChipTapped(object sender, TappedEventArgs e) => _ = OpenSaveSwitcherAsync();

    private async Task OpenSaveSwitcherAsync()
    {
        if (_session.SaveWriteBusy)
        {
            await DisplayAlertAsync("正在写入存档", "等这次写入完成再切换，避免写进错的存档。", "好");
            return;
        }
        if (_moveMode || _session.PendingMove is not null)
        {
            await DisplayAlertAsync("先结束手上的移动",
                "正在搬动宝可梦。切存档会取消这次移动（宝可梦不会丢在错的地方），先按 B 结束再切。", "好");
            return;
        }

        // 真双屏：存档切换浮层定稿落「下屏」，按下屏数据重建一份
        if (TryPushSaveSwitcherSheet()) return;

        if (_saveSwitcher is null)
        {
            _saveSwitcher = new SaveSwitcherSheet(_session, OnSavePickedAsync, UiText.BankSwitchNote);
            Grid.SetRow(_saveSwitcher, 0);
            Grid.SetColumn(_saveSwitcher, 0);
            Grid.SetRowSpan(_saveSwitcher, 2);
            Grid.SetColumnSpan(_saveSwitcher, 2);

            if (Content is Grid host) host.Add(_saveSwitcher);
        }

        await _saveSwitcher.ShowAsync();
    }

    /// <summary>
    /// 真双屏：把「切换存档」推成下屏浮层（标题/行文案/副标题/「当前」标记与上屏同一份口径）。
    /// 下屏是独立窗口，视图搬不过去，只能在那边重建；选中原样回 <see cref="OnSavePickedAsync"/>。
    /// </summary>
    private bool TryPushSaveSwitcherSheet()
    {
        if (!Services.BottomScreen.IsRealDual || _session.LoadedSaves.Count == 0) return false;

        var saves = _session.LoadedSaves.ToList();
        var rows  = new List<BottomSheetRow>(saves.Count);
        foreach (var e in saves)
        {
            var parts = new List<string>(4);
            var verText = PKHeX.Mobile.Services.SaveVersionResolver.DisplayCode(e.Version, e.Japanese);
            if (!string.IsNullOrWhiteSpace(verText)) parts.Add(verText);
            if (!string.IsNullOrWhiteSpace(e.TrainerID))           parts.Add(e.TrainerID);
            if (!string.IsNullOrWhiteSpace(e.PlayTime))            parts.Add(e.PlayTime);
            if (e.BoxCount > 0)                                    parts.Add($"{e.BoxCount}箱");

            rows.Add(new BottomSheetRow
            {
                Text = string.IsNullOrWhiteSpace(e.TrainerName) ? e.FileName : e.TrainerName,
                Sub  = parts.Count <= 1 ? e.FileName : string.Join(" · ", parts),
                Tag  = e.FileUri == _session.ActiveSaveFileUri ? "当前" : null,
            });
        }

        BottomScreenState.ToSheet(new BottomSheetModel
        {
            Title = "切换存档",
            Note   = UiText.BankSwitchNote,
            Cursor = 0,
            Rows   = rows,
            OnPick = i =>
            {
                PushBottomBank(newSlots: false, refreshInfo: true);   // 先把下屏还原成银行格子
                if ((uint)i >= (uint)saves.Count) return;
                if (saves[i].FileUri == _session.ActiveSaveFileUri) return;
                _ = OnSavePickedAsync(saves[i]);
            },
            OnDismiss = () => PushBottomBank(newSlots: false, refreshInfo: true),
        });
        return true;
    }

    private async Task OnSavePickedAsync(SaveEntry entry)
    {
        var err = await SaveSwitchService.SwitchAsync(_session, entry);
        if (err is not null)
        {
            await DisplayAlertAsync("切换失败", err, "确定");
            return;
        }

        _selectedSlot = -1;
        _moveMode     = false;
        _movePk       = null;
        _detailVisible = false;
        if (Services.BottomScreen.IsRealDual)
        {
            DetailOverlay.IsVisible = false;
            DetailOverlay.InputTransparent = true;
            DetailPanel.Opacity = 0;
            _detailPk = null;
            _detailSlot = -1;
        }

        FillSaveHeader();
        _session.RescanNeeded = false;
        LoadBox(_boxIndex);
        BankCanvas.InvalidateSurface();
    }

    //  画布顶边/底边不再用代码推算：XAML 里用一个与箱子页搜索行同高同边距的透明占位
    //  （44 高 + Margin 12,0,12,6）补齐银行页缺失的那一行，画布直接填满 `*` 行，
    //  两页顶部块与底部信息条结构一致，位置自然对齐，无迭代、无首帧跳变。
    // ──────────────────────────────────────────────
    //  Lifecycle
    // ──────────────────────────────────────────────

    protected override async void OnAppearing()
    {
        base.OnAppearing();
#if ANDROID
        GamepadRouter.KeyReceived        -= OnGamepadKey;
        GamepadRouter.KeyReceived        += OnGamepadKey;
        GamepadRouter.BoxScrollRequested -= OnBoxScroll;
        GamepadRouter.BoxScrollRequested += OnBoxScroll;
#endif
        ThemeService.ThemeChanged -= OnThemeChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
        BackCoordinator.Bind(HandleBackAction);
        // Slide in the inner grid (not `this`) so hit-testing is always correct
        RootGrid.TranslationX = _session.BankSlideDir < 0 ? -500 : 500;
        await RootGrid.TranslateToAsync(0, 0, 260, Easing.CubicInOut);

        // Warn once if bank.json was corrupt on load (backup saved alongside it)
        var backupPath = BankService.TakeCorruptionWarning();
        if (backupPath is not null)
            await DisplayAlertAsync("银行数据已损坏",
                $"Your bank file was unreadable and has been reset. A backup was saved to:\n{backupPath}",
                "确定");

        UpdateModeBanner();
        FillSaveHeader();
        if (Width > 0 && Height > 0)
            ApplyResponsiveLayout(Width > Height);
        // 副屏切到银行网格（与箱子页一样把主屏网格镜像到副屏）；单屏设备全是空实现
        _secondary.Show();
        LoadBox(_boxIndex);
        BuildHintBar();

        // 存入模式进场（箱子页按 X 带宝可梦过来）：光标先落到本箱第一个空格，
        // 直接按 A 就是往第一个空位放，不用自己找。满箱不动，交给 A 的占位提示。
        if (_session.PendingMove != null && !_session.PendingFromBank)
            MoveCursorToFirstEmpty();

        // 双屏 1.4：详情不再常驻，默认上屏就是银行格子；长按 / 下屏长按才打开详情（见 ShowCursorDetail）

        // 布局定型后再开始绘制网格：等两帧布局 + 少量延时，
        // 避开首帧画布 546.6dp / 稳定后 518.9dp 的跳变。
        _paintReady = false;
        Dispatcher.Dispatch(async () =>
        {
            await Task.Delay(80);
            _paintReady = true;
            BankCanvas.InvalidateSurface();
        });

#if ANDROID
        // 诊断（临时）：银行页两个时间点的行高，与箱子页比对
        _paintLogN = 0;
        Services.DiagLog.Add("bank appear enter");
        void LogOnce(string when)
        {
            int absY = -1;
#if ANDROID
            if (BankCanvas.Handler?.PlatformView is Android.Views.View pv)
            {
                var loc = new int[2];
                pv.GetLocationOnScreen(loc);
                absY = loc[1];
            }
#endif
            Services.DiagLog.Add($"bank {when} page={Height:0.0} root={RootGrid.Height:0.0}/{RootGrid.Frame.Y:0.0} header={HeaderRow.Height:0.0} nav={NavRow.Height:0.0} banner={ModeBanner.Height:0.0}/{ModeBanner.IsVisible} spacer={BoxTopSpacer.Height:0.0} canvas={BankCanvas.Height:0.0} canvasY={BankCanvas.Frame.Y:0.0} absY={absY} gridAbsY={(absY < 0 ? -1 : absY + _paintOffY):0} info={BankInfoBar.Height:0.0} infoY={BankInfoBar.Frame.Y:0.0} draw=cH{_paintCanvasH:0} offY{_paintOffY:0.0} slot{_paintSlot:0.0} gridH{_paintGridH:0.0}");
        }
        Dispatcher.Dispatch(async () =>
        {
            await Task.Delay(700);  LogOnce("t700");
            await Task.Delay(900);  LogOnce("t1600");
        });
#endif
    }

    // 竖屏底部「当前存档」胶囊（与箱子页、图鉴、礼物同一控件）
    private void FillSaveHeader()
    {
        var sav = _session.ActiveSave;
        if (sav is null)
        {
            _trainerName = "";
            _gameName    = "";
            _iconSource  = null;
            BankSaveMetaLabel.Text = "";
            BankSaveChip.SetSave(null, null, null);
            SyncLandscapeBottomBar();
            return;
        }

        _trainerName = SaveChipView.NameFor(sav);
        _gameName    = UiText.GameName(Services.SaveVersionResolver.DisplayCode(sav.Version, Services.SaveVersionResolver.IsJapanese(sav)));
        _iconSource  = SaveChipView.IconFor(sav);
        _metaText    = SaveChipView.MetaFor(sav);
        BankSaveMetaLabel.Text = UiText.SaveMeta((int)sav.TrainerTID7, (int)sav.TrainerSID7, sav.BoxCount);

        BankSaveChip.SetSave(_trainerName, _metaText, _iconSource);

        SyncLandscapeBottomBar();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
#if ANDROID
        GamepadRouter.KeyReceived        -= OnGamepadKey;
        GamepadRouter.BoxScrollRequested -= OnBoxScroll;
#endif
        ThemeService.ThemeChanged -= OnThemeChanged;
        // 副屏的箱子管理菜单属于本页：离开时必须关掉，否则回到箱子页它仍挂在副屏上，
        // 而且 SecondScreenPage 的按键订阅还开着，会继续吃掉方向键/A。
        _secondary.HideBankManageMenu();
        // Start 菜单属于本页：离场时强制收起，避免下次进场看见残留浮层
        _menuOpen = false;
        BankMenuOverlay.IsVisible = false;
        BankMenuOverlay.Opacity   = 1;
        BankMenuPanel.TranslationY = 0;
        _netLoop.Cancel();
        BackCoordinator.Unbind(HandleBackAction);
#if ANDROID
        CryService.Stop();     // 离开银行页停声：修掉播放器从不释放与切页残留
#endif
        _paintReady = false;   // 下次进场重新等布局定型
    }

    /// <summary>系统返回 / 手势返回：与 B 完全同源（同一个方法，不再各写一套）。</summary>
    private bool HandleBackAction() => HandleCancelOrBack();

    /// <summary>
    /// 银行页「B / 系统返回」的唯一出口，实体键与底部 B 徽章都走这里：
    /// 菜单浮层 → 关菜单；详情浮层 → 关卡片；页内抓取中 → 只取消抓取（留在本页）；
    /// 存入中 → 取消存入并回箱子页；空闲 → 回上一页。
    /// 判定口径：B 取消的是「上一个动作」——页内抓取只取消、不换页；跨页搬运才连带返回。
    /// </summary>
    private bool HandleCancelOrBack()
    {
        // 存档浮层开着：B / 系统返回只关浮层（它是最上层模态），不许落到「空闲 → 回上一页」。
        if (_saveSwitcher is { IsOpen: true })
        {
            _saveRepeat.Stop();
            _ = _saveSwitcher.HideAsync();
            return true;
        }

        if (_menuOpen)
        {
            _ = CloseBankMenuAsync();
            return true;
        }

        // 双屏 1.4：详情按需打开，所以 B 先退出详情（回到上屏格子 + 下屏控件区），再按层级返回。
        if (Services.BottomScreen.IsRealDual)
        {
            if (_detailVisible) { _ = HideDetailAsync(); DeselectSlot(); return true; }
            if (_moveMode) { CancelMoveMode(); return true; }
            if (_selectedSlot >= 0) { DeselectSlot(); return true; }
            LeaveBank();
            return true;
        }

        if (_detailVisible)
        {
            _ = HideDetailAsync();
            DeselectSlot();     // 清选中态，避免关卡片后格子里还留描边
            return true;
        }

        // 银行页自己抓起来的（页内换位）：B 只取消抓取、留在本页，绝不换页。
        // 只有「跨区搬运」——存入中（从箱子页带过来）或空闲——才在 B 时返回上一页。
        if (_moveMode)
        {
            CancelMoveMode();
            return true;
        }

        if (_selectedSlot >= 0)
        {
            DeselectSlot();
            return true;
        }

        // 存入中（箱子页带过来的待放入）：取消存入，宝可梦原样留在箱子原位，然后回箱子页
        LeaveBank();
        return true;
    }

    /// <summary>
    /// 离开银行页回上一页（B / 系统返回 / L2 共用语义中的「返回」部分）：弹一层。
    /// 来自箱子页就回箱子页，来自首页就回首页；顺手清掉存入模式残留的待放入，
    /// 避免它挂到下一个页面里（以前 L2 只弹页、不清 pending，会留下「存入中」幽灵状态）。
    /// </summary>
    private void LeaveBank()
    {
        // 走到这里说明既没开详情、也没在搬运、也没有选中：手上不可能还有合法待搬运的宝可梦。
        // 无条件清四件套，避免任何残留（存入中 / 上次取出失败的幽灵 pending）挂到下一个页面。
        if (_session.PendingMove != null)
        {
            ClearPendingDeposit();
            UpdateModeBanner();
        }
        _ = SwapToGame();
    }

    private void OnThemeChanged() =>
        MainThread.BeginInvokeOnMainThread(() => BankCanvas.InvalidateSurface());

    // ──────────────────────────────────────────────
    //  Box loading
    // ──────────────────────────────────────────────

    private readonly SpritePreloadLoop _netLoop = new();
    // 每补好一只就重绘一次，200ms 合并
    private Action? _throttledRepaint;
    private Action ThrottledRepaint
        => _throttledRepaint ??= SpritePreloadLoop.Coalesce(() =>
        {
            BankCanvas.InvalidateSurface();
            _secondary.InvalidateBankCanvas();   // 副屏镜像跟着补图重绘
        });

    private async void LoadBox(int box)
    {
        _boxIndex      = box;
        _currentSlots  = _bank.GetBoxData(box);
        BankNameLabel.Text  = LocalizeBankName(box < _bank.Boxes.Count ? _bank.Boxes[box].Name : $"银行 {box + 1}");

        // 先出本地图（磁盘已有 + 内置），网络补图放后台，切箱不再等下载链
        BankCanvas.InvalidateSurface();
        // 副屏镜像同一份网格（Mode C 只读）；单屏设备空实现
        _secondary.ShowBankGrid(_currentSlots, _cursorSlot, BankNameLabel.Text, box, _bank.Boxes.Count);
        UpdateHoverLabel();
        var slots = _currentSlots.Select(p => p ?? CreateBlankPKM()).ToArray();
        await _sprites.PreloadLocalAsync(slots);
        if (box != _boxIndex) return;
        BankCanvas.InvalidateSurface();

        PushBottomBank(newSlots: true);

        StartNetworkPrefetch(box, slots);
    }

    // ──────────────────────────────────────────────
    //  副屏（方案 A / 下屏窗口）门面
    // ──────────────────────────────────────────────

    /// <summary>把当前银行箱推给下屏。<paramref name="newSlots"/> = true 表示整箱换了数据。</summary>
    /// <summary>下屏要画「抓起中」的格子（与主屏同一个搬运状态）。</summary>
    private int BottomGrabSlot() => _moveMode && _moveSourceBox == _boxIndex ? _moveSourceSlot : -1;

    // ── 双屏 1.4 详情：上屏左右 1/2 分栏 + 下屏动作区 ────────────────────

    /// <summary>银行详情动作区当前高亮行；-1 = 还没手动挪过，打开时落到「A」主操作那一项。</summary>
    private int _dualBankDetailCursor = -1;

    /// <summary>打开详情时的高亮行：没挪过就落「A」键那一项（取出到箱子），挪过就保持上次位置。</summary>
    private int ResolveDualBankDetailCursor(BottomDetailAction[] actions)
    {
        if (_dualBankDetailCursor >= 0) return Math.Clamp(_dualBankDetailCursor, 0, actions.Length - 1);
        for (int i = 0; i < actions.Length; i++)
            if (actions[i].Key == "A") return i;
        return 0;
    }

    private void ApplyDualBankDetailLayout(bool on)
    {
        if (on == _dualBankDetailLayout)
        {
            if (on) ArrangeDualBankDetailContent();
            return;
        }
        _dualBankDetailLayout = on;

        if (on)
        {
            // 左右 1/2 对分，中间留分隔余量（ColumnSpacing）；左栏仅 Header 垂直居中，右栏招式+能力+详情自上而下
            DetailRoot.ColumnDefinitions.Clear();
            DetailRoot.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            DetailRoot.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            DetailRoot.ColumnSpacing = 28;
            DetailRoot.RowDefinitions.Clear();
            DetailRoot.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            DetailRoot.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            Grid.SetColumn(DetailHeader, 0);
            Grid.SetRow(DetailHeader, 0);
            Grid.SetRowSpan(DetailHeader, 2);
            Grid.SetColumnSpan(DetailHeader, 1);
            DetailHeader.VerticalOptions = LayoutOptions.Center;
            DetailHeader.Margin          = new Thickness(0);

            if (DetailSheetInfoView.Parent is Layout oldParent && !ReferenceEquals(oldParent, DetailSheetContent))
                oldParent.Remove(DetailSheetInfoView);
            if (!DetailSheetContent.Children.Contains(DetailSheetInfoView))
                DetailSheetContent.Children.Add(DetailSheetInfoView);
            DetailSheetInfoView.VerticalOptions   = LayoutOptions.Start;
            DetailSheetInfoView.HorizontalOptions = LayoutOptions.Fill;
            DetailSheetInfoView.Margin            = new Thickness(0);

            Grid.SetColumn(DetailSheetScroll, 1);
            Grid.SetRow(DetailSheetScroll, 0);
            Grid.SetRowSpan(DetailSheetScroll, 2);
            DetailSheetScroll.VerticalOptions   = LayoutOptions.Fill;
            DetailSheetScroll.HorizontalOptions = LayoutOptions.Fill;
            DetailSheetScroll.Margin            = new Thickness(0);

            DetailActionCol.IsVisible = false;
            ArrangeDualBankDetailContent();
        }
        else
        {
            DetailRoot.ColumnDefinitions.Clear();
            DetailRoot.ColumnSpacing = 0;
            DetailRoot.RowDefinitions.Clear();
            DetailRoot.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            DetailRoot.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            Grid.SetColumn(DetailHeader, 0);
            Grid.SetRow(DetailHeader, 0);
            Grid.SetRowSpan(DetailHeader, 1);
            Grid.SetColumnSpan(DetailHeader, 3);
            DetailHeader.VerticalOptions = LayoutOptions.Fill;

            if (DetailSheetInfoView.Parent is Layout p && !ReferenceEquals(p, DetailSheetContent))
                p.Remove(DetailSheetInfoView);
            if (!DetailSheetContent.Children.Contains(DetailSheetInfoView))
                DetailSheetContent.Children.Add(DetailSheetInfoView);
            Grid.SetColumn(DetailSheetInfoView, 0);
            Grid.SetRow(DetailSheetInfoView, 2);
            Grid.SetColumnSpan(DetailSheetInfoView, 1);

            Grid.SetColumn(DetailSheetMovesView, 0);
            Grid.SetRow(DetailSheetMovesView, 0);
            DetailSheetContent.RowDefinitions.Clear();
            DetailSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            DetailSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            DetailSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetColumn(DetailSheetStatsView, 0);
            Grid.SetRow(DetailSheetStatsView, 1);

            Grid.SetColumn(DetailSheetScroll, 0);
            Grid.SetRow(DetailSheetScroll, 1);
            Grid.SetRowSpan(DetailSheetScroll, 1);
            DetailSheetScroll.VerticalOptions   = LayoutOptions.Fill;
            DetailSheetScroll.Margin            = new Thickness(0);
            DetailSheetInfoView.VerticalOptions = LayoutOptions.Fill;
            DetailSheetInfoView.Margin          = new Thickness(0);

            DetailActionCol.IsVisible = true;
        }
    }

    private void ArrangeDualBankDetailContent()
    {
        // 右栏自上而下：招式 2×2 → 能力 6 项 → 详情 2×2
        if (DetailSheetInfoView.Parent is Layout p && !ReferenceEquals(p, DetailSheetContent))
            p.Remove(DetailSheetInfoView);
        if (!DetailSheetContent.Children.Contains(DetailSheetInfoView))
            DetailSheetContent.Children.Add(DetailSheetInfoView);

        DetailSheetContent.ColumnDefinitions.Clear();
        DetailSheetContent.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        DetailSheetContent.RowDefinitions.Clear();
        DetailSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        DetailSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        DetailSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        View[] views = [DetailSheetMovesView, DetailSheetStatsView, DetailSheetInfoView];
        for (int i = 0; i < views.Length; i++)
        {
            Grid.SetColumn(views[i], 0);
            Grid.SetRow(views[i], i);
            views[i].IsVisible = true;
            views[i].VerticalOptions = LayoutOptions.Start;
        }
        DetailSheetMovesGrid.MinimumHeightRequest = 0;
        _ = DetailSheetScroll.ScrollToAsync(0, 0, false);
    }

    /// <summary>双屏 1.4：把银行页详情动作区推给下屏（Y 叫声 / A 取出到箱子 / 抓取 全部保留）。</summary>
    private void PushBottomBankDetail(PKM pk)
    {
        if (!Services.BottomScreen.IsRealDual || pk is null) return;

        var speciesName = pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species] : pk.Species.ToString();
        var natureName = GameLang.GetNatureName(pk, _strings.natures);
        var boxName = _bank.Boxes.Count > _boxIndex ? _bank.Boxes[_boxIndex].Name : $"银行 {_boxIndex + 1}";

        var actions = new[]
        {
            new BottomDetailAction { Key = "Y", Text = "叫声",       ColorHex = "#60C0FF", OnTap = PlayDetailCry },
            new BottomDetailAction { Key = "A", Text = "取出到箱子", ColorHex = "#9BE07A", OnTap = () => _ = WithdrawFromDetailAsync() },
            new BottomDetailAction { Key = "-", Text = "抓取",       ColorHex = "#6BABFF", OnTap = () => _ = GrabFromDetailAsync() },
        };

        BottomScreenState.ToDetail(new BottomDetailModel
        {
            Title    = $"{speciesName}{(pk.IsShiny ? "  ✦" : "")}  Lv.{pk.CurrentLevel}",
            Subtitle = $"{boxName} · 第 {_detailSlot + 1} 格 · {natureName}",
            Actions  = actions,
            Cursor   = ResolveDualBankDetailCursor(actions),
            // 详情态底部徽章：左 L1（上一只） / 中 B（返回） / 右 R1（下一只）
            Hints    = new[]
            {
                new BottomHint { Spec = new HintSpec("L1", HintPalette.AccentSave,   "上一只", () => GamepadRouter.Tap(Android.Views.Keycode.ButtonL1)) },
                new BottomHint { Spec = new HintSpec("B",  HintPalette.AccentCancel, UiText.HintBack, () => GamepadRouter.Tap(KeyMap.CancelKey)) },
                new BottomHint { Spec = new HintSpec("R1", HintPalette.AccentSave,   "下一只", () => GamepadRouter.Tap(Android.Views.Keycode.ButtonR1)) },
            },
        });
    }

    private void SyncDualBankDetailCursor()
        => _dualBankDetailCursor = (BottomScreenState.Payload as BottomDetailModel)?.Cursor ?? _dualBankDetailCursor;

    /// <summary>双屏详情态 L1/R1：在当前银行箱（或搜索结果）里循环切到上一只 / 下一只非空宝可梦。</summary>
    private void DualBankDetailStep(int delta)
    {
        if (_bankSearchMode)
        {
            if (_bankHits.Count == 0) return;
            int next = ((_cursorSlot + delta) % _bankHits.Count + _bankHits.Count) % _bankHits.Count;
            _cursorSlot = next;
            _dualBankDetailCursor = -1;
            _ = NavigateToBankHitAsync(next);
            return;
        }
        if (_currentSlots.Length == 0) return;
        int n = _currentSlots.Length;
        for (int step = 1; step < n; step++)
        {
            int idx = ((_cursorSlot + delta * step) % n + n) % n;
            var pk = _currentSlots[idx];
            if (pk is null || pk.Species == 0) continue;
            _cursorSlot = idx; _selectedSlot = idx;
            _dualBankDetailCursor = -1;
            BankCanvas.InvalidateSurface();
            UpdateHoverLabel();
            _ = ShowDetailAsync(pk);
            return;
        }
    }

    private void PushBottomBank(bool newSlots, bool refreshInfo = false)
    {
        if (!Services.BottomScreen.IsRealDual) return;

        if (!newSlots && !refreshInfo && BottomScreenState.Kind == BottomKind.Bank)
        {
            BottomScreenState.MoveGridCursor(_cursorSlot, _selectedSlot, BottomGrabSlot());
            return;
        }

        var info = BottomInfoTriple();
        BottomScreenState.ToBank(new BottomGridModel
        {
            Title       = _bankSearchMode ? $"搜索结果 {_bankHits.Count}"
                                           : $"银行 {_boxIndex + 1} / {_bank.Boxes.Count}",
            BoxName     = _bankSearchMode ? "搜索结果"
                                         : (_bank.Boxes.Count > _boxIndex ? _bank.Boxes[_boxIndex].Name : $"银行 {_boxIndex + 1}"),
            Slots       = _bankSearchMode ? _bankHitSlots : _currentSlots,
            Cursor      = _cursorSlot,
            Selected    = _selectedSlot,
            Grab        = BottomGrabSlot(),
            OnSlot      = BottomTapSlot,
            OnHold      = BottomHoldSlot,
            OnStep      = BottomStepBox,
            HasSearch     = true,
            SearchText    = _bankSearchText,
            OnSearch      = BottomSearchChanged,
            OnClearSearch = BottomClearSearch,
            HintSlot    = UiText.HintSelectPlace,
            InfoNum     = info.Num,
            InfoName    = info.Name,
            InfoLevel   = info.Level,
            InfoTypeId1 = info.T1,
            InfoTypeId2 = info.T2,
            SaveChip    = _session.ActiveSave is { } sav ? $"{sav.OT} · {Services.SaveVersionResolver.DisplayCode(sav.Version, Services.SaveVersionResolver.IsJapanese(sav))}" : UiText.NoSaveLoaded,
            SaveName    = Controls.SaveChipView.NameFor(_session.ActiveSave),
            SaveMeta    = Controls.SaveChipView.MetaFor(_session.ActiveSave),
            SaveIcon    = Controls.SaveChipView.IconFor(_session.ActiveSave),
            Banner      = ModeBanner.IsVisible ? (ModeLabel.Text ?? "") : "",
            NavRight    = UiText.BoxArrow,
            OnSaveChip  = BottomSaveChipTap,
            OnNavRight  = BottomOpenBox,
            Hints       = PageHintSpecs().Select(s => new BottomHint { Spec = s }).ToArray(),
            ControlsOnly = Services.BottomScreen.IsRealDual,
        });
    }

    /// <summary>下屏点存档胶囊 → 银行页的存档切换浮层。</summary>
    internal void BottomSaveChipTap() => _ = OpenSaveSwitcherAsync();

    /// <summary>
    /// 下屏点「箱子 ▸」→ 与上屏同一出口：从箱子页来的弹回箱子页，从首页来的 push 箱子页。
    /// 早期这里直接 SwapToGame 弹一层，从首页进银行时就会退回首页（单屏时代已修过的老问题）。
    /// </summary>
    internal void BottomOpenBox() => _ = GoToBoxPage();

    internal void BottomStepBox(int delta)
    {
        if (delta == 0) return;
        if (delta > 0) OnNextBox(this, EventArgs.Empty);
        else           OnPrevBox(this, EventArgs.Empty);
    }

    /// <summary>下屏轻点格子＝主屏触屏轻点（<see cref="HandleActivate"/>）：抓取 / 放入。</summary>
    internal void BottomTapSlot(int index)
    {
        if ((uint)index >= (uint)_currentSlots.Length) return;

        _cursorSlot = index;
        UpdateHoverLabel();
        BankCanvas.InvalidateSurface();
        HandleActivate();
        PushBottomBank(newSlots: false, refreshInfo: true);
    }

    /// <summary>下屏长按 350ms＝主屏触屏长按（<see cref="ShowCursorDetail"/>）：打开详情；搬移中不响应。</summary>
    internal void BottomHoldSlot(int index)
    {
        if ((uint)index >= (uint)_currentSlots.Length || _moveMode) return;

        _cursorSlot = index;
        UpdateHoverLabel();
        BankCanvas.InvalidateSurface();
        ShowCursorDetail();
        PushBottomBank(newSlots: false, refreshInfo: true);
    }

    /// <summary>后台补 HOME 图；断网进场后中途联网也能补回来（失败按 10/20/40/60 秒重试）。</summary>
    private void StartNetworkPrefetch(int box, PKM[] slots)
    {
        var keys = slots.Select(p => ((ushort)p.Species, p.Form, p.IsShiny)).ToArray();
        // 用户从首页重新点进来 = 主动重试：清掉上次失败留下的 10 秒退避，立刻再试一次
        HomeSpriteCacheService.ResetBackoff(keys);
        _netLoop.Start(
            fetch:         () => _sprites.PreloadBoxAsync(slots, ThrottledRepaint),
            stillRelevant: () => box == _boxIndex,
            stillMissing:  () => HomeSpriteCacheService.HasMissing(keys),
            onUpdated:     () => BankCanvas.InvalidateSurface());
    }

    private static PKM CreateBlankPKM() => new PK9();

    // ──────────────────────────────────────────────
    //  Box navigation
    // ──────────────────────────────────────────────

    private void OnPrevBoxTapped(object? sender, TappedEventArgs e) => OnPrevBox(sender, EventArgs.Empty);
    private void OnNextBoxTapped(object? sender, TappedEventArgs e) => OnNextBox(sender, EventArgs.Empty);

    private void OnPrevBox(object? sender, EventArgs e)
    {
        if (_boxIndex <= 0) return;
        _boxIndex--;
        ClearBankSearchSilent();
        DeselectSlot();
        LoadBox(_boxIndex);
    }

    private void OnNextBox(object? sender, EventArgs e)
    {
        if (_boxIndex >= _bank.Boxes.Count - 1) return;
        _boxIndex++;
        ClearBankSearchSilent();
        DeselectSlot();
        LoadBox(_boxIndex);
    }

#if ANDROID
    private void OnBoxScroll(int dir)
        => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (dir < 0) OnPrevBox(this, EventArgs.Empty);
            else         OnNextBox(this, EventArgs.Empty);
        });
#endif

    // ──────────────────────────────────────────────
    //  Rendering
    // ──────────────────────────────────────────────

    private void OnBankPaintSurface(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        // 与页面背景同色：整页只保留一层底色，画布区域不再出现单独的色带
        canvas.Clear(ThemeService.PageBg);
        if (_currentSlots.Length == 0 && !_bankSearchMode) return;
        // 首帧布局未定型（画布高度会是 1913px 而非 1816px），此时不画网格，
        // 否则网格会先低位再上跳 49px。等布局稳定后由 Dispatcher 触发重绘。
        if (!_paintReady) return;

        const float gap    = 6f;
        const float padX   = 14f, padY = 4f;
        const float radius = 10f;

        float availW   = e.Info.Width  - padX * 2 - gap * (Columns - 1);
        float availH   = e.Info.Height - padY * 2 - gap * (Rows - 1);
        float slotSize = MathF.Min(availW / Columns, availH / Rows);
        float gridW    = slotSize * Columns + gap * (Columns - 1);
        float gridH    = slotSize * Rows    + gap * (Rows - 1);
        float offX     = (e.Info.Width  - gridW) / 2f;
        float offY     = (e.Info.Height - gridH) / 2f;
        offX = MathF.Floor(offX);   // 与箱子页同样取整到整像素，避免 0.5px 亚像素差
        offY = MathF.Floor(offY);

        _paintCanvasH = e.Info.Height;
        _paintOffY    = offY;
        _paintSlot    = slotSize;
        _paintGridH   = gridH;
#if ANDROID
        // 诊断（临时）：记录出现后的前几次绘制尺寸，用于捕捉进场瞬间的尺寸跳变
        if (_paintLogN < 8)
            Services.DiagLog.Add($"bank paint#{++_paintLogN} cW={e.Info.Width} cH={e.Info.Height} offY={offY:0.0}");
#endif

        var visible = _bankSearchMode ? _bankHitSlots : _currentSlots;
        for (int i = 0; i < BankService.SlotsPerBox; i++)
        {
            int   col = i % Columns, row = i / Columns;
            float x   = offX + col * (slotSize + gap);
            float y   = offY + row * (slotSize + gap);
            var   rect = new SKRect(x, y, x + slotSize, y + slotSize);
            var   pk   = i < visible.Length ? visible[i] : null;

            bool isCursor   = i == _cursorSlot;
            bool isSelected = i == _selectedSlot;
            bool isSource   = _moveMode && _boxIndex == _moveSourceBox && i == _moveSourceSlot;
            bool filled     = pk?.Species > 0;

            // Slot background
            var bgColor = filled ? ThemeService.SlotFilled : ThemeService.SlotEmpty;
            using var bgPaint = new SKPaint { Color = bgColor, IsAntialias = true };
            canvas.DrawRoundRect(rect, radius, radius, bgPaint);

            using var borderPaint = new SKPaint
            {
                Color = ThemeService.SlotBorder,
                Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true,
            };
            canvas.DrawRoundRect(rect, radius, radius, borderPaint);

        // Sprite ghost opacity at source slot
            if (filled)
            {
                var sprite = _sprites.GetSprite(pk!);
                float scale = isCursor ? 0.75f : 0.70f;
                float inner = slotSize * scale;
                float aspect = sprite.Width > 0 ? (float)sprite.Width / sprite.Height : 1f;
                float drawW, drawH;
                if (aspect >= 1f) { drawW = inner; drawH = inner / aspect; }
                else              { drawH = inner; drawW = inner * aspect; }
                float sx = rect.MidX - drawW / 2f;
                float sy = rect.MidY - drawH / 2f;
                byte alpha = isSource ? (byte)70 : (byte)255;
                using var spritePaint = new SKPaint { Color = SKColors.White.WithAlpha(alpha) };
                canvas.DrawBitmap(sprite, SKRect.Create(sx, sy, drawW, drawH), spritePaint);
            }

            // Ghost of pending deposit at cursor
            if (isCursor && _session.PendingMove != null && !_session.PendingFromBank && _movePk == null)
            {
                var ghost = _sprites.GetSprite(_session.PendingMove);
                float inner = slotSize * 0.70f;
                float aspect = ghost.Width > 0 ? (float)ghost.Width / ghost.Height : 1f;
                float drawW, drawH;
                if (aspect >= 1f) { drawW = inner; drawH = inner / aspect; }
                else              { drawH = inner; drawW = inner * aspect; }
                float sx = rect.MidX - drawW / 2f, sy = rect.MidY - drawH / 2f;
                using var ghostPaint = new SKPaint { Color = SKColors.White.WithAlpha(110) };
                canvas.DrawBitmap(ghost, SKRect.Create(sx, sy, drawW, drawH), ghostPaint);
            }

            // Ghost of grabbed Pokémon in withdraw move mode
            if (isCursor && _moveMode && _movePk != null && !isSource)
            {
                var ghost = _sprites.GetSprite(_movePk);
                float inner = slotSize * 0.70f;
                float aspect = ghost.Width > 0 ? (float)ghost.Width / ghost.Height : 1f;
                float drawW, drawH;
                if (aspect >= 1f) { drawW = inner; drawH = inner / aspect; }
                else              { drawH = inner; drawW = inner * aspect; }
                float sx = rect.MidX - drawW / 2f, sy = rect.MidY - drawH / 2f;
                using var ghostPaint = new SKPaint { Color = SKColors.White.WithAlpha(110) };
                canvas.DrawBitmap(ghost, SKRect.Create(sx, sy, drawW, drawH), ghostPaint);
            }

            // Cursor outline
            if (isCursor)
            {
                var color = _moveMode
                    ? new SKColor(60, 220, 110, 230)
                    : _session.PendingMove != null
                    ? new SKColor(60, 200, 255, 230)
                    : new SKColor(80, 160, 255, 200);
                using var p = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = 3f, IsAntialias = true };
                canvas.DrawRoundRect(rect, radius, radius, p);
            }

            if (isSelected)
            {
                using var p = new SKPaint { Color = new SKColor(200, 170, 80, 160), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, IsAntialias = true };
                canvas.DrawRoundRect(rect, radius, radius, p);
            }

            if (isSource)
            {
                using var p = new SKPaint { Color = new SKColor(220, 80, 60, 190), Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
                canvas.DrawRoundRect(rect, radius, radius, p);
            }
        }
    }

    // ──────────────────────────────────────────────
    //  Touch input
    // ──────────────────────────────────────────────

    // 触屏与手柄 A 同一套语义：轻点＝抓取/放入，长按＝详情（1.3.0 定稿 §2.2 / §2.4）
    private const int HoldMs = 350;
    private const double TapSlopDp = 8d;
    private Point _tapDownPt;
    private bool _tapPressed, _tapMoved, _tapHoldFired;
    // 每次按下发一个序号：连点时上一次按压残留的 450ms 定时器会发现自己过期，直接放弃。
    private int _tapSeq;
    private int _tapDownIdx = -1;

    private void OnBankTouch(object? sender, SkiaSharp.Views.Maui.SKTouchEventArgs e)
    {
        // 双屏详情态：上屏详情覆盖整屏，触摸不穿透到银行格子（否则会把下屏详情顶回控件区）
        if (Services.BottomScreen.IsRealDual && _detailVisible)
        {
            e.Handled = true;
            return;
        }
        float density = (float)DeviceDisplay.MainDisplayInfo.Density;
        if (density <= 0f) density = 1f;
        var dp = new Point(e.Location.X / density, e.Location.Y / density);

        switch (e.ActionType)
        {
            case SkiaSharp.Views.Maui.SKTouchAction.Pressed:
                _tapPressed   = true;
                _tapMoved     = false;
                _tapHoldFired = false;
                _tapDownPt    = dp;
                int seq = ++_tapSeq;
                {
                    int idx = HitSlotAt(dp);
                    _tapDownIdx = idx;
                    if (idx >= 0) { _cursorSlot = idx; BankCanvas.InvalidateSurface(); UpdateHoverLabel(); }
                }
                Dispatcher.StartTimer(TimeSpan.FromMilliseconds(HoldMs), () =>
                {
                    if (seq != _tapSeq) return false;                       // 已经有下一次按压了
                    if (!_tapPressed || _tapMoved || _tapHoldFired) return false;
                    _tapHoldFired = true;
                    ShowCursorDetail();
                    return false;
                });
                e.Handled = true;
                break;

            case SkiaSharp.Views.Maui.SKTouchAction.Moved:
                if (_tapPressed)
                {
                    double dx = dp.X - _tapDownPt.X, dy = dp.Y - _tapDownPt.Y;
                    if (dx * dx + dy * dy > TapSlopDp * TapSlopDp) _tapMoved = true;
                }
                break;

            case SkiaSharp.Views.Maui.SKTouchAction.Released:
            {
                bool tap = _tapPressed && !_tapMoved && !_tapHoldFired;
                _tapPressed = false;
                _tapSeq++;                       // 作废本次按压残留的定时器
                if (tap)
                {
                    int idx = HitSlotAt(dp);
                    if (idx < 0) idx = _tapDownIdx;   // 落在格子缝隙里就用按下时的格子
                    if (idx >= 0) { _cursorSlot = idx; HandleActivate(); }
                }
                e.Handled = true;
                break;
            }

            case SkiaSharp.Views.Maui.SKTouchAction.Cancelled:
                _tapPressed = false;
                _tapSeq++;
                break;
        }
    }

    private int HitSlotAt(Point dp)
    {
        if (BankCanvas.Width <= 0 || BankCanvas.Height <= 0) return -1;

        float slotSize = (float)Math.Min(BankCanvas.Width / Columns, BankCanvas.Height / Rows);
        if (slotSize <= 0f) return -1;
        float offX = (float)(BankCanvas.Width  - slotSize * Columns) / 2f;
        float offY = (float)(BankCanvas.Height - slotSize * Rows)    / 2f;

        int col = (int)((dp.X - offX) / slotSize);
        int row = (int)((dp.Y - offY) / slotSize);
        if (col < 0 || col >= Columns || row < 0 || row >= Rows) return -1;

        int index = row * Columns + col;
        return (uint)index < (uint)BankService.SlotsPerBox ? index : -1;
    }

    // ──────────────────────────────────────────────
    //  Gamepad input
    // ──────────────────────────────────────────────

#if ANDROID
    // A 的「短按＝抓取/放入、长按＝详情」需要 Down/Up 配对
    private bool _aHolding, _aHoldFired;
    private int _aSeq;

    private void OnGamepadKey(Android.Views.Keycode keyCode, Android.Views.KeyEventActions action)
    {
        // 真双屏：下屏浮层（切换存档 / 银行管理菜单）开着时它是模态 —— 十字选、A 执行、B 关闭，其余键全吃。
        // 不拦的话按键会穿透到底下的银行页（B 直接回上一页、A/十字操作底下的格子）。
        // 单屏的存档浮层分支在双屏下不会命中（双屏走 TryPushSaveSwitcherSheet 推下屏），所以互不干扰。
        if (Services.BottomScreen.IsRealDual && BottomScreenState.Kind == BottomKind.Sheet)
        {
            if (action == Android.Views.KeyEventActions.Down)
                MainThread.BeginInvokeOnMainThread(() => BottomScreenState.HandleSheetKey(keyCode));
            return;
        }

        // 存档浮层（Select 打开）是最上层模态：十字选、A 切换、B 关闭，其余键全吃掉。
        // 必须放在最前面，否则 A 会被长按详情逻辑截走、B 会落到页面的「空闲 → 回上一页」
        // —— 就是之前按 B 直接回首页的来路。
        if (_saveSwitcher is { IsOpen: true })
        {
            if (action == Android.Views.KeyEventActions.Up)
            {
                if (keyCode is Android.Views.Keycode.DpadUp or Android.Views.Keycode.DpadDown)
                    MainThread.BeginInvokeOnMainThread(() => _saveRepeat.Stop());
                return;
            }

            if (action != Android.Views.KeyEventActions.Down) return;

            switch (keyCode)
            {
                case Android.Views.Keycode.DpadUp:
                    MainThread.BeginInvokeOnMainThread(() => SaveSwitchMove(-1));
                    return;
                case Android.Views.Keycode.DpadDown:
                    MainThread.BeginInvokeOnMainThread(() => SaveSwitchMove(+1));
                    return;
                case Android.Views.Keycode.ButtonA:
                    MainThread.BeginInvokeOnMainThread(() => _ = _saveSwitcher.ActivateAsync());
                    return;
                case Android.Views.Keycode.ButtonB:
                case KeyMap.MenuKey:
                    MainThread.BeginInvokeOnMainThread(() => _ = _saveSwitcher.HideAsync());
                    return;
                default:
                    return;   // 其余键全吃
            }
        }

        // 菜单浮层里不需要「长按 A 看详情」，直接按 Down 分发，避免长按逻辑吃掉这次按压
        if (_menuOpen)
        {
            if (action != Android.Views.KeyEventActions.Down) return;
            MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
            return;
        }

        if (keyCode == KeyMap.ConfirmKey)
        {
            // 双屏 1.4：详情态按 A = 立即激活下屏当前高亮的动作（不参与长按 A 开详情）
            if (_detailVisible && Services.BottomScreen.IsRealDual)
            {
                if (action == Android.Views.KeyEventActions.Down)
                    MainThread.BeginInvokeOnMainThread(() => BottomScreenState.ActivateDetailAction());
                return;
            }
            if (action == Android.Views.KeyEventActions.Down) { ArmHoldA(); return; }
            if (action == Android.Views.KeyEventActions.Up)   { ReleaseA(); return; }
            return;
        }

        if (action != Android.Views.KeyEventActions.Down)
        {
            // 上下键松手就停连发（详情卡的滚动）
            if (action == Android.Views.KeyEventActions.Up &&
                keyCode is Android.Views.Keycode.DpadUp or Android.Views.Keycode.DpadDown)
                MainThread.BeginInvokeOnMainThread(() => _detailRepeat.Stop());
            return;
        }

        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    /// <summary>存档浮层的上下移动：先走一格，停住就长按连滚（到边界连发器自停）。</summary>
    private void SaveSwitchMove(int delta)
    {
        if (_saveSwitcher is not { IsOpen: true } sheet) return;
        if (!sheet.MoveCursor(delta)) return;

        _saveRepeat.Start(DetailRepeatDelayMs, DetailRepeatIntervalMs, () => sheet.MoveCursor(delta));
    }

    private void ArmHoldA()
    {
        if (_aHolding) return;
        _aHolding   = true;
        _aHoldFired = false;
        int seq = ++_aSeq;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Dispatcher.StartTimer(TimeSpan.FromMilliseconds(HoldMs), () =>
            {
                if (seq != _aSeq) return false;                 // 已经有下一次按压了
                if (!_aHolding || _aHoldFired) return false;
                _aHoldFired = true;
                ShowCursorDetail();
                return false;
            });
        });
    }

    private void ReleaseA()
    {
        if (!_aHolding) return;
        bool fired = _aHoldFired;
        _aHolding   = false;
        _aHoldFired = false;
        _aSeq++;                        // 作废本次按压残留的定时器
        if (fired) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(KeyMap.ConfirmKey));
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        // 存档浮层打开时页面不吃任何键（方向/A/B 已由 OnGamepadKey 交给浮层）
        if (_saveSwitcher is { IsOpen: true }) return;

        // Start 管理菜单是模态浮层：十字选、A 执行、B/Start 关闭，其余键全吃掉（同箱子页编辑菜单）
        if (_menuOpen)
        {
            switch (keyCode)
            {
                case Android.Views.Keycode.DpadUp:
                    // Cursor = -1 表示打开时不落任何行：第一次按方向键才落到末行/首行
                    if (_menuCursor < 0) { _menuCursor = 4; UpdateBankMenuHighlight(); Haptic(); }
                    else if (_menuCursor > 0) { _menuCursor--; UpdateBankMenuHighlight(); Haptic(); }
                    return;
                case Android.Views.Keycode.DpadDown:
                    if (_menuCursor < 0) { _menuCursor = 0; UpdateBankMenuHighlight(); Haptic(); }
                    else if (_menuCursor < 4) { _menuCursor++; UpdateBankMenuHighlight(); Haptic(); }
                    return;
                case Android.Views.Keycode.ButtonA:
                    if (_menuCursor < 0) return;   // 还没落行：A 不执行任何一项
                    _ = ActivateBankMenuItemAsync();
                    return;
                case Android.Views.Keycode.ButtonB:
                case KeyMap.MenuKey:
                    _ = CloseBankMenuAsync();
                    return;
                default:
                    return;
            }
        }

        // 双屏 1.4 详情态按键全归详情 —— 十字上下在动作按钮间移动、A 激活、B 退出回银行格子、
        // L1/R1 切换上一只/下一只宝可梦（银行页动作全部保留：Y 叫声 / A 取出到箱子 / 抓取）
        if (_detailVisible && Services.BottomScreen.IsRealDual)
        {
            switch (keyCode)
            {
                case Android.Views.Keycode.DpadUp:
                    BottomScreenState.MoveDetailCursor(-1); SyncDualBankDetailCursor(); return;
                case Android.Views.Keycode.DpadDown:
                    BottomScreenState.MoveDetailCursor(+1); SyncDualBankDetailCursor(); return;
                case Android.Views.Keycode.ButtonA:
                    BottomScreenState.ActivateDetailAction(); return;
                case Android.Views.Keycode.ButtonB:
                    _ = HideDetailAsync(); DeselectSlot(); return;
                case Android.Views.Keycode.ButtonL1:
                    DualBankDetailStep(-1); return;
                case Android.Views.Keycode.ButtonR1:
                    DualBankDetailStep(+1); return;
                default:
                    GamepadRouter.NoteUnbound(keyCode, "BankPage(detail)");
                    return;
            }
        }

        // 详情浮层（§2.4）：A 取出到箱子页、B 关闭、Y 叫声；X 显式留空（取出已由 A 承担，避免一键两用）
        if (_detailVisible)
        {
            switch (keyCode)
            {
                case Android.Views.Keycode.DpadUp:
                    if (ScrollDetailSheet(down: false))
                        _detailRepeat.Start(DetailRepeatDelayMs, DetailRepeatIntervalMs,
                                            () => ScrollDetailSheet(down: false));
                    return;
                case Android.Views.Keycode.DpadDown:
                    if (ScrollDetailSheet(down: true))
                        _detailRepeat.Start(DetailRepeatDelayMs, DetailRepeatIntervalMs,
                                            () => ScrollDetailSheet(down: true));
                    return;
                case Android.Views.Keycode.ButtonA:
                    _ = WithdrawFromDetailAsync(); return;
                case Android.Views.Keycode.ButtonB:
                    _ = HideDetailAsync();
                    DeselectSlot();   // 与箱子页一致：关卡片就清选中，别留描边让人再按一次 B
                    return;
                case KeyMap.CryKey:
                    PlayDetailCry(); return;
                case KeyMap.AltKey:
                    return;   // X：定稿在银行详情卡里没有可独占的动作，显式留空
                default:
                    GamepadRouter.NoteUnbound(keyCode, "BankPage(detail)");
                    return;
            }
        }
        switch (keyCode)
        {
            case Android.Views.Keycode.DpadUp:    MoveCursor(-Columns); break;
            case Android.Views.Keycode.DpadDown:  MoveCursor(+Columns); break;
            case Android.Views.Keycode.DpadLeft:  MoveCursor(-1);       break;
            case Android.Views.Keycode.DpadRight: MoveCursor(+1);       break;

            // 定稿 §2.2：A ＝ 抓取 / 放入
            case Android.Views.Keycode.ButtonA:
                HandleActivate(); break;

            // 定稿 §2.2（2026-12-06 修订）：B ＝ 取消 / 返回。
            // 详情 → 关卡片；搬运 → 取消搬运；有选中 → 清选中；存入 → 取消存入并回箱子页；空闲 → 回上一页。
            // 与系统返回、底部 B 徽章同一个出口（HandleCancelOrBack），不再各写一套。
            case Android.Views.Keycode.ButtonB:
                HandleCancelOrBack(); break;

            // 定稿 §2.2：X ＝ 取出银行（带回箱子页）
            case KeyMap.AltKey:
                WithdrawCursorToGame(); break;

            // 定稿 §2.2：Y ＝ 叫声
            case KeyMap.CryKey:
                PlayCurrentSlotCry(); break;

            // 定稿 §2.2：L1/R1 ＝ 上一 / 下一银行箱
            case Android.Views.Keycode.ButtonL1: OnPrevBox(this, EventArgs.Empty); break;
            case Android.Views.Keycode.ButtonR1: OnNextBox(this, EventArgs.Empty); break;

            // 定稿 §2.2：L2 ＝ 回箱子页（功能保留，2026-12-06 起底部不再有 L2 徽章，只作手柄快捷键）。
            // 与 B 的「返回」不同：L2 是一键直觉去箱子页，不做逐步取消。
            case KeyMap.BankOutKey: _ = GoToBoxPage(); break;

            // 定稿 §2.2（2026-12-06 二次修订）：Start ＝ 管理菜单（与箱子页 Start 编辑菜单同款浮层）
            case KeyMap.MenuKey:
                OpenBankMenu(); break;

            // 定稿 §2.2（2026-12-06 三次修订）：Select ＝ 存档切换（与箱子页同一个方法，点击顶部存档条同源）
            case Android.Views.Keycode.ButtonSelect:
                _ = OpenSaveSwitcherAsync();
                return;

            default:
                GamepadRouter.NoteUnbound(keyCode, nameof(BankPage));
                break;
        }
    }

#endif

    private void MoveCursor(int delta)
    {
        if (delta == -1 && _cursorSlot % Columns == 0)           return;
        if (delta == +1 && _cursorSlot % Columns == Columns - 1) return;
        int next = _cursorSlot + delta;
        if ((uint)next >= BankService.SlotsPerBox) return;
        _cursorSlot = next;
        BankCanvas.InvalidateSurface();
        _secondary.UpdateBankCursor(_cursorSlot);   // 副屏镜像光标
        UpdateHoverLabel();
    }

    // ──────────────────────────────────────────────
    //  Actions
    // ──────────────────────────────────────────────

    /// <summary>定稿 §2.2：A / 触屏轻点 ＝ 抓取 / 放入（详情改由长按触发）。</summary>
    private async void HandleActivate()
    {
        // 双屏 1.4 银行搜索态：轻点搜索结果 = 跳到对应银行箱那一格并打开详情
        if (_bankSearchMode)
        {
            if ((uint)_cursorSlot < (uint)_bankHits.Count)
                await NavigateToBankHitAsync(_cursorSlot);
            return;
        }

        // Deposit mode: arriving from game with a Pokémon to place
        if (_session.PendingMove != null && !_session.PendingFromBank)
        {
            await ConfirmDepositAsync();
            return;
        }

        // Withdraw move mode: drop grabbed Pokémon (swap with slot contents)
        // test11 问题5：银行页内部换位不再弹确认，按 A 直接生效（与箱子页内部换位一致）。
        // 银行槽存的只是原始字节、不碰存档，换错位置再换回来即可。
        if (_moveMode && _movePk != null)
        {
            await ExecuteWithdrawDrop();
            return;
        }

        // 正常模式：抓起光标格这只
        if (_cursorSlot < _currentSlots.Length && _currentSlots[_cursorSlot]?.Species > 0)
        {
            EnterWithdrawMode();
            return;
        }

        // 空白格只清选中，不弹「不能新建」提示
        DeselectSlot();
    }

    /// <summary>定稿 §2.4：长按 A / 长按格子 ＝ 打开详情。</summary>
    private async void ShowCursorDetail()
    {
        if (_session.PendingMove != null && !_session.PendingFromBank) return;
        if (_moveMode) return;
        if (_detailVisible) return;

        // 双屏 1.4 银行搜索态：长按搜索结果 = 跳到那只并打开详情
        if (_bankSearchMode)
        {
            if ((uint)_cursorSlot < (uint)_bankHits.Count)
                await NavigateToBankHitAsync(_cursorSlot);
            return;
        }

        if (_cursorSlot >= _currentSlots.Length) return;

        var pk = _currentSlots[_cursorSlot];
        if (pk is null || pk.Species == 0) return;

        SelectSlot(_cursorSlot);
        await ShowDetailAsync(pk);
    }

    /// <summary>定稿 §2.2：X ＝ 把光标格这只取出到箱子页（不改存档，只带走待放入）。</summary>
    private async void WithdrawCursorToGame()
    {
        if (_detailVisible || _moveMode) return;
        if (_cursorSlot >= _currentSlots.Length) return;

        var pk = _currentSlots[_cursorSlot];
        if (pk is null || pk.Species == 0) return;

        Haptic();
        DeselectSlot();

        // 若手上还挂着「待存入」的那只，先放弃存入（它仍在箱子原位，不会丢），再换成这次取出的
        ClearPendingDeposit();

        _session.PendingMove       = pk.Clone();
        _session.PendingFromBank   = true;
        _session.PendingSourceBox  = _boxIndex;
        _session.PendingSourceSlot = _cursorSlot;
        _session.BankSlideDir      = -1;

        await GoToBoxPage();
    }

    // ──────────────────────────────────────────────
    //  确认弹窗 + 两阶段提交（先写目标，再清来源）
    // ──────────────────────────────────────────────

    private bool _confirmingDeposit;

    private string SpeciesNameOf(PKM pk)
        => pk.Species > 0 && pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species]
            : "?";

    private string MoveNamesOf(IReadOnlyList<int> ids)
        => string.Join("、", ids.Select(id =>
            id > 0 && id < _strings.movelist.Length ? _strings.movelist[id] : $"招式 {id}"));

    /// <summary>
    /// 从箱子页带一只宝可梦来银行：确认前不动任何数据。
    /// 确认 → 先写银行并落盘，再清空箱子原格并写回存档；写回失败整笔回滚。
    /// 取消 → 宝可梦原样留在箱子里（只在内存中），返回箱子页。
    /// </summary>
    private async Task ConfirmDepositAsync()
    {
        if (_confirmingDeposit) return;

        var pk = _session.PendingMove;
        if (pk is null) return;

        var occ = _cursorSlot >= 0 && _cursorSlot < _currentSlots.Length ? _currentSlots[_cursorSlot] : null;

        // 问题3【严重】目标格已有宝可梦：直接拦下，绝不覆盖。
        // 旧逻辑无条件 Deposit 并立刻落盘，被顶掉的宝可梦在银行之外没有任何去处；
        // 若它的世代高于当前存档，连 EntityConverter 都转不过来，等于彻底消失。
        if (occ is not null && occ.Species > 0)
        {
            await WarnSlotOccupiedAsync(SpeciesNameOf(occ), party: false);
            return;
        }

        var target = $"银行 {_boxIndex + 1} 第 {_cursorSlot + 1} 格";

        var msg = $"{SpeciesNameOf(pk)} Lv.{pk.CurrentLevel} 将存入 {target}。";
        msg += "\n\n确认后：写入银行 → 清空箱子原格并写回存档。\n取消后：宝可梦原样留在箱子，不做任何改动。";

        _confirmingDeposit = true;
        bool ok;
        try
        {
            ok = await Controls.ThDialog.ConfirmAsync(this, "确认存入？", msg, "确认存入", "取消存入", defaultAccept: true);
        }
        finally
        {
            _confirmingDeposit = false;
        }

        if (!ok)
        {
            // 取消存入：清掉待存入状态，原格不动，停留在银行页
            ClearPendingDeposit();
            UpdateModeBanner();
            LoadBox(_boxIndex);
            RefreshCanvasAfterDialog();
            return;
        }

        var sav        = _session.ActiveSave;
        var sourceBox  = _session.PendingSourceBox;
        var sourceSlot = _session.PendingSourceSlot;
        var prevOcc    = occ?.Clone();
        bool bankWritten = false;
        bool merged = false;

        try
        {
            _session.SaveWriteBusy = true;
            // 阶段 1：写银行（先落盘，才允许清箱子）
            _bank.Deposit(_boxIndex, _cursorSlot, pk, persist: false);

            // 1.1.1 R1：银行没落盘就绝不能清箱子源格，否则宝可梦只在内存里，
            // 重启后消失。失败时只撤销本次这一格（不 reload，免得和即发即忘的
            // Save() 抢内存），然后交给专用 catch 提示。
            if (!await _bank.TrySaveAsync())
            {
                if (prevOcc is not null && prevOcc.Species > 0)
                    _bank.Deposit(_boxIndex, _cursorSlot, prevOcc, persist: false);
                else
                    _bank.ClearSlot(_boxIndex, _cursorSlot, persist: false);

                throw new BankSaveFailedException(_bank.LastError);
            }

            bankWritten = true;

            // 阶段 2：清空箱子来源并写回存档。
            // 若检测到游戏已保存过（磁盘比内存新），只把「清空这一格」合并到最新存档上，
            // 不会把软件里的旧快照整份覆盖回去。
            if (sav is not null)
            {
                // 1.3.3：写盘前回读校验。
                // Gen1/2 按「清掉的正好是待存这只，其余宝可梦顺序/内容完全不变」校验，不能再只比数量，
                // 否则压缩槽位错位时会复制待存那只并误删后面的宝可梦。
                // Gen3+ 槽位固定，保持原有判定。
                var beforeOccupied = sourceBox >= 0 ? SaveSyncService.CountBoxOccupied(sav, sourceBox) : 0;
                Func<SaveFile, bool> verify;
                if (sav.Generation is 1 or 2 && sourceBox >= 0)
                {
                    var beforeSlots = SaveSyncService.GetBoxSlotKeys(sav, sourceBox);
                    var expected = new List<string>();
                    string sourceKey = sourceSlot >= 0 && sourceSlot < beforeSlots.Length ? beforeSlots[sourceSlot] : "";
                    bool sourceOk = sourceKey.Length > 0 && sourceKey == SaveSyncService.EntityKey(pk);
                    for (int i = 0; i < beforeSlots.Length; i++)
                    {
                        if (i != sourceSlot && beforeSlots[i].Length > 0)
                            expected.Add(beforeSlots[i]);
                    }
                    verify = s => sourceOk && SaveSyncService.KeysEqual(
                        SaveSyncService.CompactKeys(SaveSyncService.GetBoxSlotKeys(s, sourceBox)), expected);
                }
                else if (sav.Generation is 1 or 2 && sourceBox == -2)
                {
                    var beforeSlots = SaveSyncService.GetPartySlotKeys(sav);
                    var expected = new List<string>();
                    string sourceKey = sourceSlot >= 0 && sourceSlot < beforeSlots.Length ? beforeSlots[sourceSlot] : "";
                    bool sourceOk = sourceKey.Length > 0 && sourceKey == SaveSyncService.EntityKey(pk);
                    for (int i = 0; i < beforeSlots.Length; i++)
                    {
                        if (i != sourceSlot && beforeSlots[i].Length > 0)
                            expected.Add(beforeSlots[i]);
                    }
                    verify = s => sourceOk && SaveSyncService.KeysEqual(
                        SaveSyncService.CompactKeys(SaveSyncService.GetPartySlotKeys(s)), expected);
                }
                else
                {
                    verify = s => sourceBox == -2
                        ? s.PartyCount == sourceSlot
                        : sourceBox < 0 || SaveSyncService.CountBoxOccupied(s, sourceBox) == beforeOccupied - 1;
                }

                var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
                {
                    if (sourceBox == -2)
                        s.SetPartySlotAtIndex(s.BlankPKM, sourceSlot);
                    else if (sourceBox >= 0)
                        s.SetBoxSlotAtIndex(s.BlankPKM, sourceBox, sourceSlot);
                }, verify);

                if (result is SaveWriteResult.NoUri or SaveWriteResult.StaleUnreadable)
                    throw new InvalidOperationException(result == SaveWriteResult.NoUri
                        ? "找不到原存档文件位置，请改用「导出」。"
                        : "存档已被游戏更新且无法解析，请回首页重新加载存档后再试。");

                merged = result == SaveWriteResult.MergedIntoLatest;
            }

            ClearPendingDeposit();
            UpdateModeBanner();
            LoadBox(_boxIndex);

            if (merged)
            {
                // test11 问题7：合并改轻提示，不再弹窗打断
                await ShowTipAsync("已合并到最新存档");
                RefreshCanvasAfterDialog();
            }
            else
                RefreshCanvasAfterDialog();
        }
        catch (BankSaveFailedException ex)
        {
            // 银行没写进磁盘：存档一字未动，宝可梦仍在箱子里；银行内存已在上面回滚。
            // 文案要跟「存档写失败」分开，否则用户无法判断到底是哪边出了问题。
            ClearPendingDeposit();
            UpdateModeBanner();
            LoadBox(_boxIndex);

            var reason = string.IsNullOrWhiteSpace(ex.Message) ? "" : $"\n\n原因：{ex.Message}";
            await DisplayAlertAsync("存入失败",
                $"软件的宝可梦仓库（bank.json）没能写入磁盘，宝可梦仍留在箱子里，存档没有任何改动。{reason}\n\n请确认手机存储空间充足后重试。",
                "确定");

            RefreshCanvasAfterDialog();
        }
        catch (Exception ex)
        {
            // 回滚：银行槽恢复原样。
            // 箱子来源格由 SaveSyncService 的事务快照负责还原（内存存档已回滚，
            // 这里不需要也不应再改 _session.ActiveSave，避免出现两套回滚互相覆盖）。
            if (bankWritten)
            {
                if (prevOcc is not null && prevOcc.Species > 0)
                    _bank.Deposit(_boxIndex, _cursorSlot, prevOcc, persist: false);
                else
                    _bank.ClearSlot(_boxIndex, _cursorSlot, persist: false);
                await _bank.TrySaveAsync();   // 尽力回滚；失败只记诊断，不再静默
            }

            // 问题1：失败等价于"取消存入"——先清掉待存入状态再弹窗，
            // 否则弹窗关掉后仍显示「存入中」，A 键还能再次触发确认。
            ClearPendingDeposit();
            UpdateModeBanner();
            LoadBox(_boxIndex);

            await DisplayAlertAsync("存入失败，已回退",
                $"写回存档失败，宝可梦仍留在箱子里，银行未做改动。\n\n{ex.Message}", "确定");

            RefreshCanvasAfterDialog();
        }
        finally
        {
            // 写入结束（成功或失败）都要放开切档闸门，避免一次失败把切换永久锁死
            _session.SaveWriteBusy = false;
        }
    }

    /// <summary>清掉待存入状态四件套（存入成功/取消/失败统一走这里）。</summary>
    private void ClearPendingDeposit()
    {
        _session.PendingMove       = null;
        _session.PendingFromBank   = false;
        _session.PendingSourceBox  = -1;
        _session.PendingSourceSlot = -1;
    }

    /// <summary>
    /// 弹窗遮罩撤下后补一次重绘：LoadBox 的 InvalidateSurface 发生在弹窗还盖着的时候，
    /// 遮罩撤走时 Skia 不会自动重画，会留下半截格子的残影（下一帧再补一次更稳）。
    /// </summary>
    private void RefreshCanvasAfterDialog()
    {
        BankCanvas.InvalidateSurface();
        Dispatcher.Dispatch(async () =>
        {
            await Task.Delay(40);
            BankCanvas.InvalidateSurface();
        });
    }

    /// <summary>
    /// 问题3：目标位置已有宝可梦的统一拦截。提示后把光标跳到本箱第一个空格，
    /// 让用户直接换个位置按 A，不用自己找。
    /// </summary>
    private async Task WarnSlotOccupiedAsync(string occupantName, bool party)
    {
        var hint = party ? "请更换一个位置" : "请更换一个空格";
        await DisplayAlertAsync("这个位置已有宝可梦",
            $"当前位置已有 {occupantName}，{hint}", "好");

        if (party) return;

        var empty = _bank.FindFirstEmpty(_boxIndex);
        if (empty >= 0 && empty < _currentSlots.Length &&
            (_currentSlots[empty] is null || _currentSlots[empty]!.Species == 0) &&
            empty != _cursorSlot)
        {
            // S3：光标跳格后，原来的选中/详情浮层还指着旧格子，先清掉再跳
            if (_detailVisible) _ = HideDetailAsync();
            DeselectSlot();

            _cursorSlot = empty;
            UpdateHoverLabel();
            Haptic();   // S4：跳格给一次触觉反馈，避免光标无声瞬移
        }

        RefreshCanvasAfterDialog();
    }

    // ──────────────────────────────────────────────
    //  银行内部移动（换位）：test11 问题5 起改为无感交换，不再弹确认
    // ──────────────────────────────────────────────

    private void EnterWithdrawMode()
    {
        _movePk         = _currentSlots[_cursorSlot]!.Clone();
        _moveSourceBox  = _boxIndex;
        _moveSourceSlot = _cursorSlot;
        _moveMode       = true;
        BankCanvas.InvalidateSurface();
        UpdateModeBanner();
        PushBottomBank(false);   // 下屏同步画「抓起中」的格子
    }

    private async Task ExecuteWithdrawDrop()
    {
        // 把手上这只放到光标格；源格（可能在其他箱）清空或与目标格互换。
        var destPk = _currentSlots[_cursorSlot];

        // 原地放回：源格 == 目标格，什么都不用做，直接退出换位模式
        if (_moveSourceBox == _boxIndex && _moveSourceSlot == _cursorSlot)
        {
            CancelMoveMode();
            LoadBox(_boxIndex);
            return;
        }

        if (destPk?.Species > 0)
            _bank.Deposit(_moveSourceBox, _moveSourceSlot, destPk, persist: false);   // 目标格那只换回源格
        else
            _bank.ClearSlot(_moveSourceBox, _moveSourceSlot, persist: false);         // 源格腾空

        _bank.Deposit(_boxIndex, _cursorSlot, _movePk!, persist: false);              // 手上这只落到目标格
        await _bank.SaveAsync();                                                      // 一次落盘，避免中间态
        CancelMoveMode();
        LoadBox(_boxIndex);
    }

    private void CancelMoveMode()
    {
        _moveMode       = false;
        _movePk         = null;
        _moveSourceBox  = -1;
        _moveSourceSlot = -1;
        BankCanvas.InvalidateSurface();
        UpdateModeBanner();
        PushBottomBank(false);
    }

    private void SelectSlot(int slot)
    {
        _selectedSlot = slot;
        BankCanvas.InvalidateSurface();
        PushBottomBank(newSlots: false);
    }

    private void DeselectSlot()
    {
        _selectedSlot = -1;
        BankCanvas.InvalidateSurface();
        PushBottomBank(newSlots: false);
    }

    // ──────────────────────────────────────────────
        // Bank -> Game swap
    // ──────────────────────────────────────────────

    /// <summary>
    /// 去箱子页（L2 / 顶部「箱子 ▸」/ 取出 X / 银行详情卡 A 共用同一个出口）。
    /// 目的地永远是箱子页；pop 还是 push 只看真实导航栈：
    /// 栈下面就是箱子页（从箱子页进银行的搬运形态）→ 弹回去，搬运中的宝可梦由
    /// SwapToGame 转成 PendingMove 带过去；其余形态（首页 → 银行 等）→ 直接压入箱子页，
    /// 银行页留在栈下面，不靠会话标志位判断去向。
    /// </summary>
    private async Task GoToBoxPage()
    {
        // 存入中却没有真正放入 → 视为取消存入（宝可梦原样留在箱子原位），
        // 否则「存入中」会跟着用户挂到箱子页去。
        if (_session.PendingMove != null && !_session.PendingFromBank)
        {
            ClearPendingDeposit();
            UpdateModeBanner();
        }

        if (GameIsBeneath())
        {
            await SwapToGame();
            return;
        }

        if (_session.ActiveSave is null)
        {
            // 没有存档就没有箱子页可去：留在银行页，别把手上那只弄丢。
            // 取出（PendingFromBank）也要一起清：否则这只幽灵 pending 会在下次进箱子页时
            // 变成一次"用户没要求的搬运"，还会去清银行源格。
            ClearPendingDeposit();
            UpdateModeBanner();
            await ShowTipAsync(UiText.NeedSaveFirst);
            RefreshCanvasAfterDialog();
            return;
        }

        Services.DiagLog.Add("bank exit -> GamePage (push)");

        // 2026-12-06 用户定稿：不再用 "../GamePage" 这种「弹掉银行页 + 压入箱子页」的组合路由。
        // 那条路会先 pop 本页 → 首页 OnAppearing 重新扫存档/重建卡片（就是那 0.5 秒卡顿），
        // pop/fragment 拆除那一帧还会露出中间画面（"先闪一下银行页/重新进一遍银行"）。
        // 改为直接 push 箱子页，银行页安静留在栈下面：
        // 箱子页空手按 B 就 pop 回本页（用户已确认接受这个栈形态），再按 B 才回首页。
        // 这里也不做滑出动画：push 是瞬时换页，滑出只会多等 260ms 且看不见。
        StashMoveToPending();

        try
        {
            await Shell.Current.GoToAsync(nameof(GamePage), false);
        }
        catch (Exception ex)
        {
            // 没走成：留在银行页，把手上那只还回来，别让用户以为已经带过去了
            CrashLog.Write("Bank:GoToBoxPagePush", ex);
            if (_session.PendingFromBank)
            {
                // PendingMove 是 StashMoveToPending 刚放进去的，撤销它
                _session.PendingMove       = null;
                _session.PendingSourceBox  = -1;
                _session.PendingSourceSlot = -1;
                _session.PendingFromBank   = false;
            }
            ClearPendingDeposit();
            UpdateModeBanner();
            await ShowTipAsync("跳转箱子页失败，请从首页进入");
        }
    }

    /// <summary>
    /// 取出中的宝可梦转成 PendingMove 交给箱子页（跨页搬运中）。
    /// 来自箱子页的 SwapToGame 与来自首页的 push 都要走这一步，否则 push 之后
    /// 银行页虽然还在栈里，箱子页也看不见手上那只。
    /// </summary>
    private void StashMoveToPending()
    {
        if (!_moveMode || _movePk is null) return;

        _session.PendingMove       = _movePk;
        _session.PendingSourceBox  = _boxIndex;
        _session.PendingSourceSlot = _moveSourceSlot;
        _session.PendingFromBank   = true;
        _moveMode = false;
        _movePk   = null;
    }

    /// <summary>
    /// 光标落到本箱第一个空格（存入模式进场用）。满箱就原位不动，
    /// 让 A 的「这个位置已有宝可梦」拦截图把选择交给用户。
    /// </summary>
    private void MoveCursorToFirstEmpty()
    {
        var empty = _bank.FindFirstEmpty(_boxIndex);
        if (empty < 0 || empty >= _currentSlots.Length) return;
        if (_currentSlots[empty] is { Species: > 0 }) return;
        if (empty == _cursorSlot) return;

        DeselectSlot();
        _cursorSlot = empty;
        _secondary.UpdateBankCursor(_cursorSlot);
        UpdateHoverLabel();
        Haptic();
    }

    private async Task SwapToGame(int exitDir = 0)
    {
        // If in withdraw move mode, carry Pokémon to game
        StashMoveToPending();

        if (exitDir != 0) _session.BankSlideDir = exitDir;

        double exitX = _session.BankSlideDir < 0 ? -500 : 500;
        Services.DiagLog.Add($"bank exit begin dir={exitDir}");
        // 同 GoToBoxPage：滑出后不复位，pop 那一帧若把画面挪回原位就会看见银行页闪回；
        // 下次进场由 OnAppearing 重新设 ±500 再滑入。
        await RootGrid.TranslateToAsync(exitX, 0, 260, Easing.CubicInOut);
        try
        {
            await Shell.Current.GoToAsync("..", false);
        }
        catch (Exception ex)
        {
            // 弹栈失败：留在本页，把画面挪回原位
            CrashLog.Write("Bank:SwapToGame", ex);
            RootGrid.TranslationX = 0;
        }

        // 同上兜底：导航被静默丢弃时本页不能停在屏幕外
        Dispatcher.StartTimer(TimeSpan.FromMilliseconds(300), () =>
        {
            if (Shell.Current?.CurrentPage == this) RootGrid.TranslationX = 0;
            return false;
        });
    }

    /// <summary>栈下面那一页是不是箱子页（Shell 导航栈倒数第二页）。</summary>
    private static bool GameIsBeneath()
    {
        try
        {
            var stack = Shell.Current?.Navigation?.NavigationStack;
            return stack is { Count: >= 2 } && stack[stack.Count - 2] is GamePage;
        }
        catch { return false; }
    }

    // ──────────────────────────────────────────────
    //  UI helpers
    // ──────────────────────────────────────────────

    private void UpdateModeBanner()
    {
        if (_session.PendingMove != null && !_session.PendingFromBank)
        {
            var name = _session.PendingMove.Species < _strings.specieslist.Length
                ? _strings.specieslist[_session.PendingMove.Species] : "?";
            ModeLabel.Text      = $"存入中：{name}  Lv.{_session.PendingMove.CurrentLevel}  - 按 A 放入";
            ModeLabel.TextColor = HintPalette.AccentConfirm;
            ModeBanner.IsVisible = true;
        }
        else if (_moveMode && _movePk != null)
        {
            var name = _movePk.Species < _strings.specieslist.Length
                ? _strings.specieslist[_movePk.Species] : "?";
            ModeLabel.Text      = $"取出中：{name}  Lv.{_movePk.CurrentLevel}  - 用 L1/R1 带到箱子页，B 取消";
            ModeLabel.TextColor = HintPalette.AccentSave;
            ModeBanner.IsVisible = true;
        }
        else
        {
            ModeBanner.IsVisible = false;
        }
    }

    /// <summary>下屏信息条三行（编号 / 名字 / 等级）；对标主屏 HoverLabel 那一行文字，拆成三份。</summary>
    private (string Num, string Name, string Level, int T1, int T2) BottomInfoTriple()
    {
        if (_bankSearchMode)
            return ("", $"搜索结果 {_bankHits.Count}", "", -1, -1);
        var pk = _cursorSlot < _currentSlots.Length ? _currentSlots[_cursorSlot] : null;
        if (pk?.Species > 0)
        {
            var name = pk.Species < _strings.specieslist.Length ? _strings.specieslist[pk.Species] : "?";
            int t1 = pk.PersonalInfo.Type1;
            int t2 = pk.PersonalInfo.Type2;
            if (t2 == t1) t2 = -1;
            return ($"#{pk.Species:000}", name, $"Lv.{pk.CurrentLevel}", t1, t2);
        }
        return ("", "空格子", "", -1, -1);
    }

    private void UpdateHoverLabel()
    {
        if (_bankSearchMode)
        {
            HoverLabel.Text = $"搜索结果 {_bankHits.Count}";
            UpdateDualBankInfo();
            return;
        }
        var pk = _cursorSlot < _currentSlots.Length ? _currentSlots[_cursorSlot] : null;
        if (pk?.Species > 0)
        {
            var name = pk.Species < _strings.specieslist.Length ? _strings.specieslist[pk.Species] : "?";
            HoverLabel.Text = $"#{pk.Species:000} {name}  Lv.{pk.CurrentLevel}";
        }
        else
        {
            HoverLabel.Text = "空格子";
        }
        UpdateDualBankInfo();
    }

    // ──────────────────────────────────────────────────────────────────────────
    //  Bank box management menu
    // ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 银行管理菜单的唯一入口（**Start 键** / 底部 Start 徽章 / 点顶部箱子名，三处同源）。
    /// 2026-12-06 二次修订：不再用系统 ActionSheet，改成和箱子页 Start「导出 / 道具」
    /// 完全同款的自绘浮层（同一套 ThActionMenu* 主题资源、同样的圆角/描边/光标高亮）。
    /// </summary>
    private async void OpenBankMenu()
    {
        if (_detailVisible) { await HideDetailAsync(); DeselectSlot(); }
        if (_menuOpen) return;

        _menuOpen   = true;
        _menuCursor = -1;   // 打开时不落任何行（与双屏下屏浮层默认「不落行」一致），方向键按了才落

        // 真双屏：管理菜单定稿落「下屏」—— 在上屏不可见（下屏是独立窗口），
        // 所以在下屏窗口按下屏数据重建一份，五项顺序/点击处理与上屏完全一致。
        if (Services.BottomScreen.IsRealDual)
        {
            BottomScreenState.ToSheet(new BottomSheetModel
            {
                Title = "管理银行",
                Rows  =
                [
                    new BottomSheetRow { Text = BankMenuLabel_WithdrawBox.Text },
                    new BottomSheetRow { Text = BankMenuLabel_Rename.Text },
                    new BottomSheetRow { Text = BankMenuLabel_Add.Text },
                    new BottomSheetRow { Text = BankMenuLabel_Delete.Text },
                    new BottomSheetRow { Text = BankMenuLabel_RemoveSlot.Text },
                ],
                OnPick = i =>
                {
                    _ = CloseBankMenuAsync();
                    _ = ActivateBankMenuItemAsync(i);
                },
                OnDismiss = () => { _ = CloseBankMenuAsync(); },
            });
            return;
        }

        // DynamicResource 在隐藏元素上不刷新，主题色在这里手动铺一遍（照 GamePage.OpenActionMenu）
        BankMenuPanel.BackgroundColor = ThemeColor("ThActionMenuPanel", "#0D1528");
        BankMenuPanel.Stroke          = ThemeColor("ThActionMenuStroke", "#2A3F70");
        var textPrimary = ThemeColor("ThTextPrimary", "#EDF0FF");
        foreach (var label in new[] { BankMenuLabel_RemoveSlot, BankMenuLabel_Rename, BankMenuLabel_Add, BankMenuLabel_Delete, BankMenuLabel_WithdrawBox })
            label.TextColor = textPrimary;

        BankMenuOverlay.Opacity       = 0;
        BankMenuPanel.TranslationY    = 48;
        BankMenuOverlay.IsVisible     = true;
        UpdateBankMenuHighlight();
        _ = BankMenuOverlay.FadeToAsync(1, 180, Easing.CubicOut);
        _ = BankMenuPanel.TranslateToAsync(0, 0, 180, Easing.CubicOut);
    }

    private async Task CloseBankMenuAsync()
    {
        if (!_menuOpen) return;
        _menuOpen = false;

        // 真双屏：下屏浮层收起 → 下屏还原成当前银行格子
        if (Services.BottomScreen.IsRealDual && BottomScreenState.Kind == BottomKind.Sheet)
        {
            PushBottomBank(newSlots: false, refreshInfo: true);
            return;
        }

        await Task.WhenAll(
            BankMenuOverlay.FadeToAsync(0, 130, Easing.CubicIn),
            BankMenuPanel.TranslateToAsync(0, 36, 130, Easing.CubicIn));

        BankMenuOverlay.IsVisible    = false;
        BankMenuOverlay.Opacity      = 1;
        BankMenuPanel.TranslationY   = 0;
    }

    private void UpdateBankMenuHighlight()
    {
        var normalBg = ThemeColor("ThSettingsRow",      "#111827");
        var focusBg  = ThemeColor("ThSettingsRowFocus", "#182845");
        var accent   = ThemeColor("ThAccent",           "#3B8BFF");

        var items = new[] { BankMenuItem_WithdrawBox, BankMenuItem_Rename, BankMenuItem_Add, BankMenuItem_Delete, BankMenuItem_RemoveSlot };
        for (int i = 0; i < items.Length; i++)
        {
            items[i].BackgroundColor = i == _menuCursor ? focusBg : normalBg;
            items[i].Stroke          = i == _menuCursor ? accent  : Colors.Transparent;
        }
    }

    /// <summary>A / 点按某一行：先收菜单再执行（弹窗类操作不能在菜单动画中途抢焦点）。</summary>
    private async Task ActivateBankMenuItemAsync()
    {
        int item = _menuCursor;
        await CloseBankMenuAsync();
        switch (item)
        {
            case 0: await WithdrawWholeBoxAsync();  break;
            case 1: await PromptRenameBox();        break;
            case 2: AddBox();                       break;
            case 3: await PromptRemoveBox();        break;
            case 4: await RemoveCurrentSlotAsync(); break;
        }
    }

    private async Task ActivateBankMenuItemAsync(int item)
    {
        _menuCursor = item;
        await ActivateBankMenuItemAsync();
    }

    private void AddBox()
    {
        _bank.CreateBox($"银行 {_bank.Boxes.Count + 1}");
        _boxIndex = _bank.Boxes.Count - 1;
        LoadBox(_boxIndex);
    }

    private void OnBankMenuOverlayTapped(object? sender, TappedEventArgs e) => _ = CloseBankMenuAsync();
    private void OnBankMenuRemoveSlotTapped(object? sender, TappedEventArgs e) => _ = ActivateBankMenuItemAsync(4);
    private void OnBankMenuRenameTapped(object? sender, TappedEventArgs e)     => _ = ActivateBankMenuItemAsync(1);
    private void OnBankMenuAddTapped(object? sender, TappedEventArgs e)        => _ = ActivateBankMenuItemAsync(2);
    private void OnBankMenuDeleteTapped(object? sender, TappedEventArgs e)     => _ = ActivateBankMenuItemAsync(3);
    private void OnBankMenuWithdrawBoxTapped(object? sender, TappedEventArgs e) => _ = ActivateBankMenuItemAsync(0);

    private static Color ThemeColor(string key, string fallback)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var v) == true && v is Color c)
            return c;
        return Color.FromArgb(fallback);
    }

    // ──────────────────────────────────────────────
    //  整箱取出到游戏箱（Start 菜单第 5 项）
    // ──────────────────────────────────────────────

    /// <summary>
    /// 把当前显示的银行箱整箱搬回游戏存档：槽位按同一序号对齐，只搬非空格。
    /// 用户 2026-12-07 定稿：银行箱可以稀疏；目标游戏箱必须整箱为空（没有空箱就拒绝，绝不覆盖）。
    /// 用户 2026-12-21 补充：GEN1/2 整箱取出最多 20 只且只能对应前 20 格；目标游戏箱必须整页
    /// （该世代全部实际槽位，而非银行固定 30 格）全部为空才能取出。
    /// 两阶段：先写回存档 → 成功后才清空银行这批格子。
    /// </summary>
    private async Task WithdrawWholeBoxAsync()
    {
        var sav = _session.ActiveSave;
        if (sav is null)
        {
            await ShowTipAsync(UiText.NeedSaveFirst);
            return;
        }

        var moves = new List<(int Slot, PKM Pk)>();
        for (int i = 0; i < _currentSlots.Length; i++)
        {
            var pk = _currentSlots[i];
            if (pk is null || pk.Species == 0) continue;
            moves.Add((i, pk));
        }
        if (moves.Count == 0)
        {
            await DisplayAlertAsync("整箱取出", $"银行箱 {_boxIndex + 1} 是空的，没有可取出的宝可梦。", "好");
            return;
        }

        bool isGen12 = sav.Generation is 1 or 2;
        int slotLimit = GetWholeBoxWithdrawSlotLimit(sav);
        if (moves.Count > slotLimit)
        {
            string limitMessage = isGen12
                ? $"GEN1/2 整箱取出最多 {slotLimit} 只，当前银行箱有 {moves.Count} 只，无法整箱取出。\n请先单只取出或整理银行箱后再试。"
                : $"当前银行箱有 {moves.Count} 只，超出目标箱子的槽位上限（{slotLimit} 格），无法整箱取出。\n请先单只取出或整理银行箱后再试。";
            await DisplayAlertAsync("整箱取出", limitMessage + "\n（银行未做任何改动）", "好");
            return;
        }

        var outOfRange = moves.FirstOrDefault(m => m.Slot >= slotLimit);
        if (outOfRange.Pk is not null)
        {
            string rangeMessage = isGen12
                ? $"银行箱第 {outOfRange.Slot + 1} 格超出 GEN1/2 整箱取出范围：只支持前 {slotLimit} 格（最多 {slotLimit} 只）按序号对应取出。\n请先调整该宝可梦到前 {slotLimit} 格，或改为单只取出。"
                : $"银行箱第 {outOfRange.Slot + 1} 格超出当前存档箱子的槽位范围（{slotLimit} 格），无法整箱取出。\n请先调整该宝可梦的位置，或改为单只取出。";
            await DisplayAlertAsync("整箱取出", rangeMessage + "\n（银行未做任何改动）", "好");
            return;
        }

        int targetBox = FindFirstEmptyGameBox(sav);
        if (targetBox < 0)
        {
            await DisplayAlertAsync("整箱取出",
                "当前存档没有整页全部为空的箱子。整箱取出只能放进整页空箱，请先清空一整页箱子再试。\n（银行未做任何改动）",
                "好");
            return;
        }

        // 形态转换预检（1.3.3）：任一只转不过来就整批中止，银行与存档都不动；
        // 需要确认的（蛋要孵化 / Gen1 没有的招式要清掉）汇总成一次弹窗，取消则整批不动。
        var targets = new List<(int Slot, PKM Pk)>(moves.Count);
        var confirmLines = new List<string>();
        foreach (var (slot, pk) in moves)
        {
            var plan = BankService.PlanWithdrawConvert(pk, sav);
            if (plan.Error is not null)
            {
                await DisplayAlertAsync("无法整箱取出",
                    $"第 {slot + 1} 格（{SpeciesNameOf(pk)}，{pk.GetType().Name}）\n\n{plan.Error}",
                    "好");
                return;
            }
            if (plan.HatchedEgg)
                confirmLines.Add($"第 {slot + 1} 格 {SpeciesNameOf(pk)}：是蛋，将先孵化（昵称变为种类名）再传入");
            if (plan.ClearedMoves.Count > 0)
                confirmLines.Add($"第 {slot + 1} 格 {SpeciesNameOf(pk)}：将清除第一世代不存在的招式 {MoveNamesOf(plan.ClearedMoves)} 后传入");
            targets.Add((slot, plan.Target!));
        }

        if (confirmLines.Count > 0)
        {
            bool okConvert = await Controls.ThDialog.ConfirmAsync(this, "整箱取出需确认",
                string.Join("\n", confirmLines)
              + "\n\n确认后：按上述方式处理后整箱取出。\n取消后：银行与存档都不做改动。",
                "按提示处理并取出", "取消", defaultAccept: true);
            if (!okConvert) return;
        }

        string bankName = _boxIndex < _bank.Boxes.Count ? _bank.Boxes[_boxIndex].Name : $"银行 {_boxIndex + 1}";

        bool ok = await Controls.ThDialog.ConfirmAsync(this, "整箱取出到游戏箱？",
            $"{bankName} 的 {targets.Count} 只将取出到箱子 {targetBox + 1}（该箱当前为空）。\n\n"
          + "确认后：先写回存档，成功后才清空银行这批格子。\n"
          + "取消后：银行与存档都不做改动。",
            "确认取出", "取消", defaultAccept: true);
        if (!ok) return;

        _session.SaveWriteBusy = true;
        bool saveWritten = false;
        try
        {
            // 阶段 1：写回存档（按槽位一次提交，与单只取出同一条 ApplyAndWriteAsync 路径）
            // 1.3.3：写盘前回读校验——落盘字节重新解析后目标箱非空只数必须等于本次取出的只数
            // （按只数不按槽位：Gen1/2 重打包会前移；目标箱写入前已按实际槽位确认整页为空）。
            var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
            {
                if (!IsGameBoxCompletelyEmpty(s, targetBox))
                    throw new InvalidOperationException(
                        $"箱子 {targetBox + 1} 已不是整页空箱，已中止整箱取出（银行与存档均未改动）。");
                foreach (var (slot, pk) in targets)
                    s.SetBoxSlotAtIndex(pk, targetBox, slot);
            }, s => SaveSyncService.CountBoxOccupied(s, targetBox) == targets.Count);

            if (result is SaveWriteResult.NoUri or SaveWriteResult.StaleUnreadable)
                throw new InvalidOperationException(result == SaveWriteResult.NoUri
                    ? "找不到原存档文件位置，请改用「导出」。"
                    : "存档已被游戏更新且无法解析，请回首页重新加载存档后再试。");

            saveWritten = true;

            // 阶段 2：存档已落盘，才清空银行来源格
            foreach (var (slot, _) in targets)
                _bank.ClearSlot(_boxIndex, slot, persist: false);

            LoadBox(_boxIndex);

            if (!await _bank.TrySaveAsync())
            {
                // 存档已经拿到这批宝可梦，bank.json 没落盘只会留下副本，不会丢数据
                await DisplayAlertAsync("银行清理未落盘",
                    $"宝可梦已写进箱子 {targetBox + 1}，但 bank.json 没能写入磁盘，银行里可能还留着这批副本（不会丢失）。\n请稍后再操作一次或重启 APP 后再清。",
                    "确定");
            }

            RefreshCanvasAfterDialog();
            await ShowTipAsync($"{targets.Count} 只已取出到箱子 {targetBox + 1}");
        }
        catch (Exception ex)
        {
            // saveWritten 为 false 时存档未变、银行未清，两边都是原样
            LoadBox(_boxIndex);
            await DisplayAlertAsync("整箱取出失败",
                saveWritten
                    ? $"存档已写入但后续步骤出错，请回首页重新加载存档后确认。\n\n{ex.Message}"
                    : $"写回存档失败，银行与存档都没有改动。\n\n{ex.Message}",
                "确定");
            RefreshCanvasAfterDialog();
        }
        finally
        {
            _session.SaveWriteBusy = false;
        }
    }

    /// <summary>整箱取出的槽位上限：GEN1/2 固定最多 20 只（前 20 格），其他世代不超过箱子实际容量。</summary>
    private static int GetWholeBoxWithdrawSlotLimit(SaveFile sav)
    {
        int capacity = Math.Min(sav.BoxSlotCount, BankService.SlotsPerBox);
        return sav.Generation is 1 or 2 ? Math.Min(20, capacity) : capacity;
    }

    /// <summary>目标箱子的整页实际槽位是否全部为空（按 sav.BoxSlotCount，不按银行固定 30 格）。</summary>
    private static bool IsGameBoxCompletelyEmpty(SaveFile sav, int box)
    {
        if (box < 0 || box >= sav.BoxCount)
            return false;
        for (int s = 0; s < sav.BoxSlotCount; s++)
        {
            var pk = sav.GetBoxSlotAtIndex(box, s);
            if (pk is not null && pk.Species != 0)
                return false;
        }
        return true;
    }

    /// <summary>当前存档里第一个整页为空的箱子；没有则 -1。</summary>
    private static int FindFirstEmptyGameBox(SaveFile sav)
    {
        for (int b = 0; b < sav.BoxCount; b++)
        {
            if (IsGameBoxCompletelyEmpty(sav, b))
                return b;
        }
        return -1;
    }

    /// <summary>点顶部箱子名 → 同一个管理菜单（以前单屏专用，现在 Thor 也走这里）。</summary>
    private void OnBoxHeaderTapped(object? sender, TappedEventArgs e) => OpenBankMenu();

    /// <summary>
    /// 菜单「移除当前格」：把光标格这只从银行删掉。只清 bank.json，不动游戏存档，不可恢复。
    /// （原来只有副屏 Y 键能做，现在挪进 Select 菜单，主副屏一致。）
    /// </summary>
    private async Task RemoveCurrentSlotAsync()
    {
        if ((uint)_cursorSlot >= (uint)_currentSlots.Length) return;

        var pk = _currentSlots[_cursorSlot];
        if (pk is null || pk.Species == 0)
        {
            await ShowTipAsync("这一格是空的");
            return;
        }

        bool ok = await Controls.ThDialog.ConfirmAsync(this, "从银行移除",
            $"移除「{SpeciesNameOf(pk)} Lv.{pk.CurrentLevel}」？\n\n只从银行删除，不改动游戏存档；此操作不可恢复。",
            "移除", "取消");
        if (!ok) return;

        _bank.ClearSlot(_boxIndex, _cursorSlot);
        await _bank.SaveAsync();

        DeselectSlot();
        UpdateModeBanner();
        LoadBox(_boxIndex);
        RefreshCanvasAfterDialog();
    }

    private async Task PromptRemoveBox()
    {
        if (_bank.Boxes.Count <= 1)
        {
            await DisplayAlertAsync("无法删除", "至少要保留一个箱子。", "确定");
            return;
        }

        bool isEmpty = _bank.IsBoxEmpty(_boxIndex);
        string boxName = _bank.Boxes[_boxIndex].Name;

        if (!isEmpty)
        {
            bool confirmed = await Controls.ThDialog.ConfirmAsync(this,
                "删除箱子",
                $"「{boxName}」里有宝可梦，删除箱子会连带永久删除它们，确定继续吗？",
                "删除", "取消");
            if (!confirmed) return;
        }

        _bank.RemoveBox(_boxIndex);
        _boxIndex = Math.Max(0, _boxIndex - 1);
        LoadBox(_boxIndex);
    }

    private async Task PromptRenameBox()
    {
        var current = _boxIndex < _bank.Boxes.Count ? _bank.Boxes[_boxIndex].Name : "";
        var name = await Controls.ThDialog.PromptAsync(this, "重命名箱子", "输入新箱子名称：", current, 24);
        if (name is null) return;
        _bank.RenameBox(_boxIndex, name.Trim().Length > 0 ? name.Trim() : current);
        BankNameLabel.Text = _bank.Boxes[_boxIndex].Name;
    }

    // 老版本保存下来的箱名是 "Bank N"，显示时统一转成中文
    internal static string LocalizeBankName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw ?? string.Empty;
        if (raw.StartsWith("Bank ")) return "银行 " + raw.Substring(5);
        return raw;
    }

}
