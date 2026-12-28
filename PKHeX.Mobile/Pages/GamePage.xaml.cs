using System.Diagnostics;
using Microsoft.Maui.Controls.Shapes;
using PKHeX.Core;
using PKHeX.Mobile.Controls;
using PKHeX.Mobile.Models;
using PKHeX.Mobile.Services;
using PKHeX.Mobile.Theme;
using SkiaSharp;
using SkiaSharp.Views.Maui;
using static PKHeX.Mobile.Services.ThemeService;

namespace PKHeX.Mobile.Pages;

public partial class GamePage : ContentPage, ISecondaryInputSink
{
    private const int Columns = 6;
    private const int Rows    = 5;

    private readonly FileSystemSpriteRenderer _sprites = new();
    private readonly SpritePreloadLoop _netLoop = new();
    // 每补好一只就重绘一次，200ms 合并
    private Action? _throttledRepaint;
    private Action ThrottledRepaint
        => _throttledRepaint ??= SpritePreloadLoop.Coalesce(() => BoxCanvas.InvalidateSurface());
    private readonly GameStrings _strings = GameLang.Strings;

    private SaveFile? _sav;

    // 存档身份缓存：竖屏底部存档胶囊 / 横屏底栏都从这里取，避免依赖已删除的旧控件
    private string _trainerName = "";
    private string _gameName    = "";
    private string _metaText    = "";
    private ImageSource? _iconSource;
    private PKM[] _currentBox = [];
    private int _boxIndex;
    private int _cursorSlot;
    private int _selectedSlot = -1;   // selected outline (A-confirmed), -1 = none
    private PKM? _previewPk;          // Pokémon shown in top panel (follows cursor)
    private int  _previewSpecies = -1; // debounce WebView reloads
    private CancellationTokenSource _loadBoxCts = new();
    private bool   _spriteWebViewReady; // true after first full HTML load
    private bool   _spriteHasCurrent;   // 当前预览对象是否真的有动图（Thor 预览栏用）
    private bool   _sheetWebViewReady;  // 手机详情卡动图是否已加载过 HTML
    private bool   _sheetHasCurrent;    // 当前详情卡对象是否真的有动图
    private int    _sheetAnimKey = -1;  // 详情卡当前动图对应的对象键（同种同形态同闪光则跳过重载）
    private bool   _sheetStaticSuppressed; // 动图已占位时为 true，静态图不再绘制，防止叠加
    private int    _sheetAnimSeq;       // 详情卡动图请求序号，防竞态
    private int    _boxLoadSeq;         // 箱子加载序号，防旧预加载回写
    private double _canvasW, _canvasH;  // cached after first layout (TopSelectedPanel is invisible during initial layout pass)
    private bool _showLegalityBadges;
    private bool?[] _legalityCache = [];

    // X-toggle: false = info+radar (default), true = moves+compat
    private bool _detailToggled;

    // Landscape-phone cycle view: 0 = Sprite, 1 = Moves, 2 = Stats
    private int _landscapeDetailView;

    // Action menu (Start button)
    private bool _menuOpen;
    private int  _menuCursor; // 0 = Export, 1 = Items

    // Move mode
    private bool _moveMode;
    private PKM? _movePk;
    private int  _moveSourceBox;
    private int  _moveSourceSlot;

    // 箱内整理（box↔box / box↔party 交换）后置位；离开页面 / 页面内写盘前统一落盘
    private bool _boxDirty;

    // Cursor pulse animation
    private readonly Stopwatch _cursorTimer = Stopwatch.StartNew();
    private IDispatcherTimer? _pulseTimer;

    // Bounce animation: slot that just received the cursor
    private int  _bounceSlot   = -1;
    private long _bounceStartMs;

    // Box slide direction (-1 = prev box, +1 = next box, 0 = no slide)
    private int _boxSlideDir;

#if ANDROID
    // Pokémon cry playback（播放器与下载统一交给 CryService，这里只保留防抖）
    private string _lastCrySlug = "";
#endif

    // Items tab
    private bool _itemsTabActive;
    private PlayerBag? _bag;
    private SaveFile? _bagOwner;     // _bag 绑定的存档实例；_sav 一旦被替换，旧副本必须作废
    private int _activePouchIndex;
    private int _itemCursor = -1;
    private bool _itemEditMode;
    private List<ItemRow> _itemRows    = [];
    private List<ItemRow> _allItemRows = [];
    private string _itemSearchText    = "";
    private readonly List<Border> _pocketTabBorders = [];

    // Pre-built type badge views — updated in-place instead of recreated per cursor move
    private readonly Border[] _typeBadges       = CreateTypeBadgePool();
    private readonly Border[] _phoneTypeBadges  = CreateTypeBadgePool();

    // Search / filter
    private bool _searchMode = false;
    private record struct SearchSlot(int Box, int Slot, PKM Pk);
    private SearchSlot[] _searchResults = [];
    private PKM? CursorPk => _searchMode
        ? (_cursorSlot < _searchResults.Length ? _searchResults[_cursorSlot].Pk : null)
        : (_cursorSlot < _currentBox.Length    ? _currentBox[_cursorSlot]       : null);

    // Pre-computed grid layout (recalculated on canvas size change)
    private SKRect[] _slotRects = [];
    private float _gridSlotSize;
    private float _gridOffsetX;
    private float _gridOffsetY;
    private int _lastCanvasW;
    private int _lastCanvasH;
    private int _paintLogN;     // 诊断（临时）：记录本次出现后的前几次绘制

    // Radar animation
    private float[]                  _radarCurrent = new float[6];
    private float                    _radarVisMax  = 255f;
    private CancellationTokenSource? _radarAnimCts;

    private readonly ISecondaryDisplay _secondary;
    private readonly SessionState _session;
    private bool _isPhone;
    private bool _isLandscapePhone;
    private PKM? _phoneSheetPk;
    private bool _phoneSheetVisible;

    /// <summary>详情浮层显隐序号：每次 Show/Hide 自增，收尾动画校验序号避免清掉新卡片。</summary>
    private int PhoneSheetSeq;
    /// <summary>竖屏卡片高度上限（min(0.94 屏, 760)），由 ApplySheetSize 计算。</summary>
    private double _sheetMaxH;
    /// <summary>当前卡片实际高度（横屏固定值，竖屏为实测后 clamp 的结果）。</summary>
    private double _sheetCardH;
    /// <summary>详情浮层上下键连发器：长按能一路滚到底。</summary>
    private readonly KeyRepeater _sheetRepeat = new();
    /// <summary>存档浮层上下键连发器（长按一路滚，与详情浮层同手感）。</summary>
    private readonly KeyRepeater _saveRepeat = new();
    /// <summary>详情浮层的滚动目标值。程序自己维护，不读 <c>ScrollY</c>——动画/连发时它是旧值。</summary>
    private double _sheetScrollTarget;

    public GamePage(ISecondaryDisplay secondary, SessionState session)
    {
        _secondary = secondary;
        _session   = session;
        InitializeComponent();

        BottomHost = this;   // 下屏（副屏窗口）通过它拿箱子状态、转发动作

        // Seed the type badge pools into their containers once.
        // UpdateTypeBadges / UpdatePhoneSheetContent update them in-place from here on.
        foreach (var b in _typeBadges)      TypeBadgeRow.Children.Add(b);
        foreach (var b in _phoneTypeBadges) PhoneSheetTypeBadges.Children.Add(b);

        // 竖屏底部的存档胶囊：统一控件，点击弹同一个存档切换浮层
        PhoneSaveChip.Tapped += (_, _) => _ = OpenSaveSwitcherAsync();
        LsSaveChip.Tapped    += (_, _) => _ = OpenSaveSwitcherAsync();

        // 详情卡动图：先让静态图垫在下面，等 WebView 真正完成导航再隐藏，
        // 避免"动图还没渲染出来、静态图也没了"的空白。
        PhoneSheetWebView.Navigated += (_, _) =>
        {
            if (_sheetHasCurrent)
            {
                _sheetStaticSuppressed = true;
                PhoneSheetCanvas.IsVisible = false;
            }
        };

        // Keep the radar frosted-glass box square regardless of row height.
        RadarBorder.SizeChanged += (_, _) =>
        {
            if (RadarBorder.Width > 0)
                RadarBorder.HeightRequest = RadarBorder.Width;
        };

        // Cache canvas bounds after first layout — TopSelectedPanel is invisible
        // during the initial layout pass so Width/Height are -1 until it shows.
        PreviewCanvas.SizeChanged += (_, _) =>
        {
            if (PreviewCanvas.Width > 0) _canvasW = PreviewCanvas.Width;
            if (PreviewCanvas.Height > 0) _canvasH = PreviewCanvas.Height;
        };

        // 记录箱子网格顶边在整页中的比例，供银行页把自己的网格摆到同一垂直区间。
        SizeChanged       += (_, _) => UpdateBoxGridTopRatio();
        BoxCanvas.SizeChanged += (_, _) => UpdateBoxGridTopRatio();

        // 详情卡手指滑动后同步滚动目标值（否则再按方向键会从旧位置跳）
        PhoneSheetScroll.Scrolled += OnPhoneSheetScrolled;
    }

    /// <summary>箱子网格画布顶边占整页高度的比例（0~1）；银行页用它对齐网格位置。</summary>
    public static double BoxGridTopRatio { get; private set; }

    /// <summary>箱子网格画布底边占整页高度的比例（0~1）；银行页把画布高度也对齐到这一区间。</summary>
    public static double BoxGridBottomRatio { get; private set; }

    private void UpdateBoxGridTopRatio()
    {
        if (Height <= 0 || BoxCanvas.Height <= 0) return;

        double offset = 0;
        VisualElement? cur = BoxCanvas;
        while (cur is not null && cur is not Page)
        {
            offset += cur.Frame.Y;
            cur     = cur.Parent as VisualElement;
        }

        if (offset <= 0) return;
        BoxGridTopRatio    = offset / Height;
        BoxGridBottomRatio = (offset + BoxCanvas.Height) / Height;
    }

    private static Border[] CreateTypeBadgePool() =>
    [
        CreateTypeBadge(),
        CreateTypeBadge(),
    ];

    private static Border CreateTypeBadge() => new()
    {
        StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 10 },
        Stroke       = Colors.Transparent,
        Padding      = new Thickness(10, 2),
        IsVisible    = false,
        Content      = new Label
        {
            FontFamily              = "NunitoExtraBold",
            FontSize                = 9,
            TextColor               = Colors.White,
            CharacterSpacing        = 0.5,
            HorizontalTextAlignment = TextAlignment.Center,
            VerticalTextAlignment   = TextAlignment.Center,
        },
    };

    // ──────────────────────────────────────────────
    //  Lifecycle
    // ──────────────────────────────────────────────

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _appearToken++;                    // 让任何在途的「延迟拆除」失效，避免拆掉正在显示的舞台
#if ANDROID
        GamepadRouter.KeyReceived        -= OnGamepadKey;
        GamepadRouter.KeyReceived        += OnGamepadKey;
        GamepadRouter.BoxScrollRequested -= OnBoxScroll;
        GamepadRouter.BoxScrollRequested += OnBoxScroll;
#endif
        ItemRow.Changed -= OnItemChanged;
        ItemRow.Changed += OnItemChanged;
        // 真双屏：页面上的搜索框也统一「键盘在下屏」（重复调用是幂等的）
        EntryImeProxy.Attach(SearchEntry,     "搜索种类");
        EntryImeProxy.Attach(ItemSearchEntry, "搜索道具");
        BackCoordinator.Bind(HandleBackAction);
        var sav = _session.ActiveSave;
        if (sav is null) return;

        bool freshSave = _sav != sav;
        _sav = sav;

        // Gen1/2：从其它页面回来时，把可能残留的空洞布局对齐到压缩后的磁盘布局（不影响未保存的箱内整理）。
        if (!_boxDirty && !_moveMode && sav.Generation is 1 or 2)
            SaveSyncService.RefreshGen12Layout(sav);

        // 切后台留下的整理快照优先处理：它本身就是一份「待写回的存档」，
        // 处理期间不再另跑进页面 stale 提示，避免同一件事弹两次窗。
        bool journalPending = PendingSaveJournal.TryReadMeta(out var journalMeta)
                              && journalMeta.Uri == _session.ActiveSaveFileUri;

        // 若磁盘存档已被游戏更新，进页面时提示一次重新加载（有带走中的宝可梦时不打扰）
        if (!journalPending && _session.PendingMove is null && !_session.PendingFromBank)
            _ = CheckStaleOnEnterAsync();

        // 真双屏：上屏走手机那套详情/浮层逻辑（详情常驻上屏），下屏在副屏窗口里画。
        _isPhone = true;

        // 从编辑器/银行返回：清掉残留选中态与浮层位移，避免"再点同格直跳编辑器"和卡片贴底
        DeselectSlot();
        PhoneSheetPanel.TranslationY = 0;
        PhoneSheetPanel.Scale        = 1;

        // Always reset so WebView reloads cleanly after any navigation away.
        // Also reset _previewSpecies so the scale/toggle changes from Settings
        // take effect even when returning to the same Pokémon.
        _spriteWebViewReady = false;
        _spriteHasCurrent   = false;
        _previewSpecies     = -1;

        // 详情卡动图同样整体复位：返回页面后让 WebView 重新加载干净
        _sheetAnimSeq++;
        _sheetWebViewReady = false;
        _sheetHasCurrent   = false;
        _sheetAnimKey      = -1;
        _sheetStaticSuppressed = false;
        PhoneSheetWebView.IsVisible = false;
        PhoneSheetCanvas.IsVisible  = true;

        if (freshSave)
        {
            _boxIndex    = 0;
            _cursorSlot  = 0;
            DeselectSlot();

            ApplyTrainerIdentity(sav);
        }

        // If returning from bank with a withdrawn Pokémon, enter move mode
        if (_session.PendingMove != null && _session.PendingFromBank)
        {
            _movePk          = _session.PendingMove;
            _moveSourceBox   = -1; // originated from bank
            _moveSourceSlot  = -1;
            _moveMode        = true;
            _session.PendingMove  = null;
            // 取出跳回箱子页：光标落到本箱第一个空格（LoadBox 里消费），省得自己找空位
            _session.PendingCursorToEmpty = true;
        }

        // Always reset species key so radar re-reads preferences (e.g. after returning from Settings)
        _previewSpecies = -1;
        _showLegalityBadges = Preferences.Default.Get(SettingsPage.KeyLegalityBadge, false);

        // Start cursor pulse timer (~60fps)
        if (_pulseTimer is null)
        {
            _pulseTimer = Dispatcher.CreateTimer();
            _pulseTimer.Interval = TimeSpan.FromMilliseconds(16);
            _pulseTimer.Tick += (_, _) =>
            {
                BoxCanvas.InvalidateSurface();
                _secondary.InvalidateBoxCanvas();
            };
        }
        _pulseTimer.Start();

        ThemeService.ThemeChanged -= OnThemeChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
        SpriteBgImage.IsVisible = true;

        _secondary.Show();

        // Apply layout for current device mode and orientation
        bool realDual = Services.BottomScreen.IsRealDual;
        if (realDual)
        {
            // 双屏 1.4：上屏显示 6×5 格子 + 左侧 3 行信息条，下屏显示控件区（换箱/搜索/存档入口/银行入口/底栏徽章）；
            // 宝可梦详情不再常驻，长按 / 下屏长按才打开（上屏左右 1/2 分栏 + 下屏动作区）。
            ApplyPhoneLayout(true);
            ApplyDualBoxLayout();
        }
        else
        {
            ApplyDualDetailLayout(false);
            ApplyPhoneLayout(Width > Height);
        }

        LoadBox(_boxIndex);
        BuildPortraitHints();

#if ANDROID
        // 诊断（临时）：返回后两个时间点打印各行的实测高度，排查银行页/箱子页 2.5dp 位移
        _paintLogN = 0;
        Services.DiagLog.Add("game appear enter");
        void LogOnce(string when)
        {
            int absY = -1;
#if ANDROID
            if (BoxCanvas.Handler?.PlatformView is Android.Views.View pv)
            {
                var loc = new int[2];
                pv.GetLocationOnScreen(loc);
                absY = loc[1];
            }
#endif
            Services.DiagLog.Add($"game {when} page={Height:0.0} root={RootGrid.Height:0.0}/{RootGrid.Frame.Y:0.0} rs={RootGrid.RowSpacing:0.##}/{RootGrid.ColumnSpacing:0.##} strip={PhoneSaveBar.Height:0.0} nav={BoxNavRow.Height:0.0} search={BoxSearchRow.Height:0.0} canvas={BoxCanvas.Height:0.0} canvasY={BoxCanvas.Frame.Y:0.0} absY={absY} gridAbsY={(absY < 0 ? -1 : absY + _gridOffsetY):0} bottomY={BottomGrid.Frame.Y:0.0} bottom={BottomGrid.Height:0.0} info={InfoBarGrid.Height:0.0} infoY={InfoBarGrid.Frame.Y:0.0} draw=cW{_canvasW} cH{_canvasH} offY{_gridOffsetY:0.0} slot{_gridSlotSize:0.0} gridH{(_gridSlotSize * Rows + 6 * (Rows - 1)):0.0}");
        }
        Dispatcher.Dispatch(async () =>
        {
            await Task.Delay(700);  LogOnce("t700");
            await Task.Delay(900);  LogOnce("t1600");
        });
#endif

        // 进后台时把未落盘的箱子整理落成快照的来源（由 MainActivity.OnStop 同步调用）
        PendingSaveJournal.CaptureProvider = BuildPendingSnapshot;
        // 回前台时由 Activity.OnResume 回调到这里处理快照；只有箱子页可见时才注册
        PendingSaveJournal.ResumeHandler   = ConsumePendingJournalAsync;
        if (journalPending)
            _ = ConsumePendingJournalAsync();
    }

    /// <summary>系统返回 / 滑动返回：道具页有未保存改动时先问是否保存，别直接退出去。</summary>
    protected override bool OnBackButtonPressed()
    {
        if (_itemsTabActive)
        {
            _ = SwitchToBoxesTabAsync();
            return true;
        }
        return base.OnBackButtonPressed();
    }

    /// <summary>
    /// 系统返回 / 手势返回：与手柄 B 一致 —— 先关菜单/详情浮层，再处理道具页的未保存改动，
    /// 都无事可做时返回 false，交给全局回调 pop 回存档列表。
    /// </summary>
    private bool HandleBackAction()
    {
        // 搜索框的下屏代理输入进行中：返回先收输入（已敲的字保留），不动页面
        if (EntryImeProxy.TryEndActive()) return true;

        // 存档浮层开着：系统返回只关浮层（它是最上层模态），不许 pop 回首页
        if (_saveSwitcher is { IsOpen: true })
        {
            _saveRepeat.Stop();
            _ = _saveSwitcher.HideAsync();
            return true;
        }

        if (_menuOpen)
        {
            CloseActionMenu();
            return true;
        }

        if (_isPhone && _phoneSheetVisible)
        {
            // 双屏 1.4 起详情是按需打开的，不再是「常驻面板」：B / 系统返回只负责退出详情、回到箱子格子
            DeselectSlot();
            return true;
        }


        if (_itemsTabActive)
        {
            _ = SwitchToBoxesTabAsync();
            return true;
        }

        if (_moveMode)
        {
            // 从银行取出的搬运：取消 + 一次退回银行页（与银行页带宝可梦按 B 统一）
            if (_moveSourceBox == -1) CancelBankCarryAndReturnToBank();
            else                      CancelMoveMode();
            return true;
        }

        return false;
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();

        // 搜索框的下屏代理输入还挂着就收掉（键盘/输入条不许跟去别的页面）
        EntryImeProxy.EndActive();

        // 页面正在消失：这条路径不允许弹窗（用户可能根本看不到）。
        // 有未落盘整理时先把快照落进 journal 保命，再尽力静默写回；
        // 磁盘已被游戏更新就停手，交给回到箱子页时的三选一。
        if (_boxDirty)
        {
            PendingSaveJournal.Capture();
            _ = CommitBoxDirtySilentAsync();
        }
        PendingSaveJournal.CaptureProvider = null;
        PendingSaveJournal.ResumeHandler   = null;
        if (!_itemsDirty) CommitItems();  // 有未保存的道具改动时不提交，与「不保存」口径保持一致
        ItemRow.Changed -= OnItemChanged;
        _netLoop.Cancel();
        BackCoordinator.Unbind(HandleBackAction);
        _saveRepeat.Stop();         // 离页时别让存档浮层的连发器继续跑
        // 隐藏浮层：只归零位移 + 透明，不再靠 TranslationY 挪出屏幕
        if (_isPhone)
        {
            PhoneSheetSeq++;            // 使任何在途的显隐动画收尾失效
            PhoneSheetPanel.TranslationY = 0;
            PhoneSheetPanel.Scale        = 1;
            PhoneSheetPanel.Opacity      = 0;
            PhoneSheetScrim.Opacity      = 0;
            PhoneDetailSheet.InputTransparent = true;
            _phoneSheetVisible = false;
            _phoneSheetPk = null;
            _sheetRepeat.Stop();       // 离页时别让连发器继续跑
        }
#if ANDROID
        GamepadRouter.KeyReceived        -= OnGamepadKey;
        GamepadRouter.BoxScrollRequested -= OnBoxScroll;
        CryService.Stop();   // 页面退出停声，避免切页后还在响 / 叠音
#endif
        ThemeService.ThemeChanged -= OnThemeChanged;
        _pulseTimer?.Stop();
        _radarAnimCts?.Cancel();
        _loadBoxCts.Cancel();
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (!_isPhone || width <= 0 || height <= 0) return;
        bool landscape = width > height;
        if (landscape != _isLandscapePhone)
        {
            bool wasDetail = _phoneSheetVisible && Services.BottomScreen.IsRealDual;
            ApplyPhoneLayout(landscape);
            if (Services.BottomScreen.IsRealDual)
            {
                ApplyDualBoxLayout();
                if (wasDetail && _phoneSheetPk is { } pk) _ = ShowPhoneDetailSheetAsync(pk);
            }
        }
    }

    private int _appearToken;   // 每次进页面 +1（转场后延迟处理用）

    /// <summary>
    /// 双屏 1.4 箱子页上屏：只留 6×5 格子（BoxCanvas）+ 左侧 3 行信息条。
    /// 换箱 / 搜索 / 存档入口 / 银行入口 / 底部徽章全部在副屏窗口的下屏控件区；
    /// 详情面板默认收起（按需打开，打开后上屏左右 1/2 分栏展示详情，见 ShowPhoneDetailSheetAsync）。
    /// </summary>
    private void ApplyDualBoxLayout()
    {
        TopScreenPanel.IsVisible    = false;
        PhoneSaveBar.IsVisible      = false;
        InfoBarGrid.IsVisible       = false;
        LsBottomBar.IsVisible       = false;
        BoxNavRow.IsVisible         = false;
        BoxSearchRow.IsVisible      = false;
        BoxSearchBtn.IsVisible      = false;
        LsSearchDismiss.IsVisible   = false;
        DualInfoCol.IsVisible       = false;

        // 详情默认收起
        Grid.SetRow(PhoneDetailSheet, 0);
        Grid.SetRowSpan(PhoneDetailSheet, 1);
        Grid.SetColumn(PhoneDetailSheet, 0);
        Grid.SetColumnSpan(PhoneDetailSheet, 1);
        PhoneDetailSheet.IsVisible        = false;
        PhoneDetailSheet.InputTransparent = true;
        DualDetailTapCatcher.IsVisible    = false;
        PhoneSheetScrim.IsVisible         = false;
        PhoneSheetScrim.InputTransparent  = true;
        PhoneSheetScrim.Opacity           = 0;
        PhoneSheetPanel.Opacity           = 0;
        _phoneSheetVisible = false;
        _phoneSheetPk      = null;

        UpdateDualInfo();
    }

    /// <summary>双屏上屏左侧 3 行信息条（编号 / 名字 / 等级，样式同下屏旧 infoCol）。</summary>
    private void UpdateDualInfo()
    {
        if (DualInfoCol is null) return;
        var pk = CursorPk;
        if (pk?.Species > 0)
        {
            var name = pk.Species < _strings.specieslist.Length
                ? _strings.specieslist[pk.Species] : pk.Species.ToString();
            DualInfoNum.Text   = $"#{pk.Species:000}";
            DualInfoName.Text  = _moveMode ? $"Moving {name}..." : name;
            DualInfoLevel.Text = $"Lv.{pk.CurrentLevel}";
        }
        else
        {
            DualInfoNum.Text   = "";
            DualInfoName.Text  = _searchMode ? $"{_searchResults.Length} results" : "空位";
            DualInfoLevel.Text = "";
        }
    }

    private void DockDetailToTop()
    {
        Grid.SetRow(PhoneDetailSheet, 0);
        Grid.SetRowSpan(PhoneDetailSheet, 1);
        PhoneDetailSheet.IsVisible        = true;
        // 还没选中任何一只时：不显示空白卡、也不吃上屏触摸
        PhoneDetailSheet.InputTransparent = true;
        PhoneSheetPanel.Opacity           = 0;
        PhoneSheetScrim.IsVisible         = false;   // 半屏常驻不需要遮罩
        PhoneSheetScrim.InputTransparent  = true;
        PhoneSheetPanel.HorizontalOptions = LayoutOptions.Fill;
        PhoneSheetPanel.VerticalOptions   = LayoutOptions.Fill;
        PhoneSheetPanel.Margin            = new Thickness(6, 4, 6, 6);
        PhoneSheetPanel.Scale             = 1;
        PhoneSheetPanel.TranslationY      = 0;
        _phoneSheetVisible                = false;
        // 先把内容区排成「单列三块」，否则 XAML 默认单行会让招式/能力/详情叠在同一格里
        ApplySheetSize();
        ApplySheetContentLayout();
    }

    /// <summary>
    /// Switches GamePage between portrait-phone and landscape-phone layouts.
    /// Portrait: trainer strip at top of box grid, bottom sheet for detail.
    /// Landscape: two-column split (TopScreenPanel left, box grid right) — mirrors Thor layout.
    /// Thor path is never touched by this method.
    /// </summary>
    // 页面底色/行定义兜底：横竖屏来回切时按原样归位（XAML 里是 DynamicResource ThPageBg）
    private Color? _rootGridBgDefault;

    private void ApplyPhoneLayout(bool landscape)
    {
        _isLandscapePhone = landscape;

        // 双屏 1.4 专用控件在单屏布局下必须隐藏/恢复，避免残留影响原手机布局
        if (DualInfoCol is not null) DualInfoCol.IsVisible = false;
        if (BoxNavRow is not null) BoxNavRow.IsVisible = true;

        _rootGridBgDefault ??= RootGrid.BackgroundColor;
        if (_rootGridBgDefault is { } bgDefault) RootGrid.BackgroundColor = bgDefault;

        // 行定义固定两行（上屏 + 下屏区），异常残留时归位
        if (RootGrid.RowDefinitions.Count != 2)
        {
            RootGrid.RowDefinitions.Clear();
            RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
            RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        }
        Grid.SetRow(PhoneDetailSheet, 0);
        Grid.SetRowSpan(PhoneDetailSheet, 2);
        Grid.SetColumnSpan(PhoneDetailSheet, 2);

        // 行/列间距只在横屏有意义：竖屏时 Row0 被压成 0 高、Column1 为 0 宽，
        // 但 2dp 间距照样从可用高度/宽度里扣，会让 BottomGrid 比银行页少 2dp，
        // 画布随之矮 2dp，网格垂直居中后就出现整体位移。竖屏归零彻底消除这个差。
        RootGrid.RowSpacing    = landscape ? 2 : 0;
        RootGrid.ColumnSpacing = landscape ? 2 : 0;

        if (landscape)
        {
            // 单栏：去掉左栏 TopScreenPanel，格子占满整宽；训练家与按键徽章移到底部
            RootGrid.RowDefinitions[0].Height    = GridLength.Star;
            RootGrid.RowDefinitions[1].Height    = new GridLength(0);
            RootGrid.ColumnDefinitions[0].Width  = GridLength.Star;
            RootGrid.ColumnDefinitions[1].Width  = new GridLength(0);
            Grid.SetRow(BottomGrid, 0);
            Grid.SetColumn(BottomGrid, 0);

            TopScreenPanel.IsVisible    = false;
            PhoneSaveBar.IsVisible      = false;
            InfoBarGrid.IsVisible       = false;
            LsBottomBar.IsVisible       = true;

            // 竖向空间优先给格子：导航行压紧，搜索改作画布左上角的固定宽浮层
            BoxNavRow.Padding    = new Thickness(12, 2, 12, 2);

            // 搜索栏改作 overlay：挂在画布同一格（Row4）左上角，固定 200dp、不参与行测量。
            // Row3 空出来后画布自动变高，RecalcGridLayout 会按新尺寸重算并重新居中。
            Grid.SetRow(BoxSearchRow, 2);
            BoxSearchRow.HorizontalOptions = LayoutOptions.Start;
            BoxSearchRow.VerticalOptions   = LayoutOptions.Start;
            BoxSearchRow.WidthRequest      = 200;
            BoxSearchRow.Margin            = new Thickness(12, 2, 0, 0);
            BoxSearchRow.ZIndex            = 12;
            BoxSearchRow.HeightRequest     = 40;
            BoxSearchRow.IsVisible         = _landscapeSearchOpen;

            // ✕ 回到行内（框右侧），与竖屏一致；不再做框外独立圆钮
            SearchClearBtn.IsVisible    = true;

            // 放大镜：浮在 ◀▶ 行正下方（overlay，不占高度）；搜索打开时让位
            BoxSearchBtn.IsVisible   = !_landscapeSearchOpen;
            LsSearchDismiss.IsVisible = _landscapeSearchOpen;

            SyncLandscapeBottomBar();
            BuildLandscapeHints();
        }
        else
        {
            // Portrait: trainer strip at top, box fills screen, detail via bottom sheet
            RootGrid.RowDefinitions[0].Height    = new GridLength(0);
            RootGrid.RowDefinitions[1].Height    = GridLength.Star;
            RootGrid.ColumnDefinitions[0].Width  = GridLength.Star;
            RootGrid.ColumnDefinitions[1].Width  = new GridLength(0);
            Grid.SetRow(BottomGrid, 1);
            Grid.SetColumn(BottomGrid, 0);
            TopScreenPanel.IsVisible    = false;
            PhoneSaveBar.IsVisible      = true;
            InfoBarGrid.IsVisible       = true;
            LsBottomBar.IsVisible       = false;

            // 搜索栏回到 Row3 整行（竖屏完全沿用原样）
            _landscapeSearchOpen           = false;
            Grid.SetRow(BoxSearchRow, 1);
            BoxSearchRow.HorizontalOptions = LayoutOptions.Fill;
            BoxSearchRow.VerticalOptions   = LayoutOptions.Fill;
            BoxSearchRow.WidthRequest      = -1;
            BoxSearchRow.ZIndex            = 0;
            BoxSearchRow.IsVisible         = true;
            SearchClearBtn.IsVisible       = true;   // 竖屏保留行内 ✕
            BoxSearchBtn.IsVisible         = false;
            LsSearchDismiss.IsVisible      = false;

            BoxNavRow.Padding          = new Thickness(16, 12, 16, 8);
            BoxSearchRow.HeightRequest = 44;
            BoxSearchRow.Margin        = new Thickness(12, 0, 12, 6);

            // Restore 3-column proportions so the panel is correct if we rotate back
            RestoreLandscapeColumns();
            _landscapeDetailView = 0;
        }

        // 详情卡片开着时转屏：内容 → 列排布 → 尺寸（先填内容再量高，否则量到旧内容）
        if (_phoneSheetVisible)
        {
            ApplySheetSize();
            if (_phoneSheetPk is { } rotPk) UpdatePhoneSheetContent(rotPk);
            ApplySheetContentLayout();
            ApplySheetHeight();
        }
    }

    // ──────────────────────────────────────────────
    //  横屏搜索浮层（固定 230dp，落在画布左侧留白条内）
    // ──────────────────────────────────────────────

    private bool _landscapeSearchOpen;

    private void OnSearchBoxTapped(object sender, TappedEventArgs e) => SetLandscapeSearch(true);

    private void OnSearchOverlayDismissTapped(object sender, TappedEventArgs e) => SetLandscapeSearch(false);

    private void OnClearSearchTapped(object sender, TappedEventArgs e)
    {
        // 清空才退出过滤；单纯收起浮层是保留过滤结果的
        SearchEntry.Text = string.Empty;
        if (_isLandscapePhone) SetLandscapeSearch(false);
    }

    private void SetLandscapeSearch(bool open)
    {
        if (!_isLandscapePhone) return;
        _landscapeSearchOpen = open;
        BoxSearchRow.IsVisible      = open;
        BoxSearchBtn.IsVisible      = !open;   // 浮层打开时让位，避免两个控件叠在左上角
        LsSearchDismiss.IsVisible   = open;
        if (open) Dispatcher.Dispatch(() => SearchEntry.Focus());
        else      SearchEntry.Unfocus();
    }

    private void OnThemeChanged()
    {
        SpriteBgImage.IsVisible = true;
        TopBgCanvas.InvalidateSurface();
        BoxCanvas.InvalidateSurface();
        RadarCanvas.InvalidateSurface();
        _ = UpdateSpriteShadowAsync();
    }

    /// <summary>动图投影强度：浅色主题用极淡投影，深色主题保留原有立体感。</summary>
    private static string SpriteShadowCss()
        => ThemeService.Current == PkTheme.Light
            ? "drop-shadow(0 1px 2px rgba(0,0,0,0.12))"
            : "drop-shadow(0 2px 6px rgba(0,0,0,0.6))";

    /// <summary>WebView 里的 filter 是加载时写死的，切主题后要用 JS 立刻改回来，不必重载 HTML。</summary>
    private async Task UpdateSpriteShadowAsync()
    {
        string js = $"if(window.applyShadow)applyShadow('{SpriteShadowCss()}');";
        if (_spriteWebViewReady)
        {
            try { await SpriteWebView.EvaluateJavaScriptAsync(js); } catch { /* WebView 尚未就绪，忽略 */ }
        }
        if (_sheetWebViewReady)
        {
            try { await PhoneSheetWebView.EvaluateJavaScriptAsync(js); } catch { /* 同上 */ }
        }
    }

    // ──────────────────────────────────────────────
    //  训练家标识 / 横屏单栏底栏 / 存档切换
    // ──────────────────────────────────────────────

    /// <summary>把存档的身份信息同步到所有展示位（顶部、竖屏条、横屏底栏）。</summary>
    private void ApplyTrainerIdentity(SaveFile sav)
    {
        var game = $"Pokémon {sav.Version}";

        TrainerNameLabel.Text     = sav.OT;
        SaveGameLabel.Text        = game;
        TrainerTIDLabel.Text      = sav.TrainerTID7.ToString();
        TrainerPokedexLabel.Text  = sav.BoxCount.ToString();
        TrainerPlaytimeLabel.Text = sav.PlayTimeString;

        _trainerName = sav.OT ?? "";
        _gameName    = game;

        var iconFile = GetTrainerIconFile(sav);
        var source   = iconFile is null ? null : GameIconCache.GetSource(iconFile);

        _iconSource = source;
        TrainerGameIcon.Source = source;

        // 竖屏底部 + 横屏底栏：同一个存档胶囊控件
        _metaText = SaveChipView.MetaFor(sav);
        PhoneSaveChip.SetSave(_trainerName, _metaText, source);
        LsSaveChip.SetSave(_trainerName, _metaText, source);
    }

    private void SyncLandscapeBottomBar()
    {
        LsSaveChip.SetSave(_trainerName, _metaText, _iconSource);
    }

    /// <summary>
    /// 箱子页底栏徽章的唯一一份定义：竖屏提示条、横屏底栏、下屏（副屏）底栏都从这里取。
    /// 键名用真实手柄键（A / Y / B / Start），点击＝按同一个键（走 GamepadRouter，与手柄同一套逻辑），
    /// 不再出现"下屏自己编一套键位"或"徽章绕过按键直调方法"的情况。
    /// A 需要长按（短按抓放、长按开详情），所以用按下/抬起两段；其余键一次点按＝按下+抬起。
    /// </summary>
    internal HintSpec[] PageHintSpecs() => new[]
    {
        new HintSpec("A", HintPalette.AccentConfirm, UiText.HintGrabPlace,
                     onPress:   () => GamepadRouter.Press(KeyMap.ConfirmKey),
                     onRelease: () => GamepadRouter.Release(KeyMap.ConfirmKey)),
        new HintSpec("Y", HintPalette.AccentCry,     UiText.HintCry,  () => GamepadRouter.Tap(KeyMap.CryKey)),
        new HintSpec("B", HintPalette.AccentCancel,  UiText.HintBack, () => GamepadRouter.Tap(KeyMap.CancelKey)),
        new HintSpec(UiText.KeyStartChar, HintPalette.AccentSave, UiText.HintMenu, () => GamepadRouter.Tap(KeyMap.MenuKey)),
    };

    /// <summary>横屏单栏中间的按键徽章（与竖屏提示条同一套样式）。每一枚都可点。</summary>
    private void BuildLandscapeHints()
    {
        if (LsHints.Count > 0) return;

        HintChips.Fill(LsHints, PageHintSpecs());
    }

    // ──────────────────────────────────────────────
    //  竖屏提示条由 BuildPortraitHints() 统一生成（见 GamePage.Hints.cs），
    //  这里原来那套「按位置补手势」的 BindPortraitHintTaps 已随统一改造删除。
    // ──────────────────────────────────────────────

    private SaveSwitcherSheet? _saveSwitcher;

    private void EnsureSaveSwitcher()
    {
        if (_saveSwitcher is not null) return;
        _saveSwitcher = new SaveSwitcherSheet(_session, OnSavePickedAsync, UiText.BoxSwitchNote);
        Grid.SetRow(_saveSwitcher, 0);
        Grid.SetColumn(_saveSwitcher, 0);
        Grid.SetRowSpan(_saveSwitcher, 2);
        Grid.SetColumnSpan(_saveSwitcher, 2);
        RootGrid.Add(_saveSwitcher);
    }

    private void OnSaveChipTapped(object sender, TappedEventArgs e) => _ = OpenSaveSwitcherAsync();

    private async Task OpenSaveSwitcherAsync()
    {
        if (_session.SaveWriteBusy)
        {
            await DisplayAlertAsync("正在写入存档", "等这次写入完成再切换，避免写进错的存档。", "好");
            return;
        }
        if (_session.PendingMove is not null || _moveMode)
            await DisplayAlertAsync("先结束手上的移动",
                "正在搬动宝可梦。切存档会取消这次移动（银行里的宝可梦不会丢），先按 B 结束再切。", "好");
        if (!_session.SaveWriteBusy && _session.PendingMove is null && !_moveMode)
        {
            // 真双屏：存档切换浮层定稿落「下屏」，按下屏数据重建一份
            if (TryPushSaveSwitcherSheet()) return;

            EnsureSaveSwitcher();
            await _saveSwitcher!.ShowAsync();
        }
    }

    /// <summary>
    /// 真双屏：把「切换存档」推成下屏浮层（标题/行文案/副标题/「当前」标记与上屏那一份同口径）。
    /// 下屏是独立窗口，搬不过去视图，所以在那边重建；选中照样回 <see cref="OnSavePickedAsync"/>。
    /// </summary>
    private bool TryPushSaveSwitcherSheet()
    {
        if (!Services.BottomScreen.IsRealDual || _session.LoadedSaves.Count == 0) return false;

        var saves = _session.LoadedSaves.ToList();
        var rows  = new List<BottomSheetRow>(saves.Count);
        foreach (var e in saves)
        {
            var parts = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(e.Version.ToString())) parts.Add(e.Version.ToString());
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
            Title  = "切换存档",
            Cursor = 0,
            Rows   = rows,
            OnPick = i =>
            {
                PushBottomBox(newSlots: false, refreshInfo: true);   // 先把下屏还原成格子页
                if ((uint)i >= (uint)saves.Count) return;
                if (saves[i].FileUri == _session.ActiveSaveFileUri) return;   // 选的就是当前：只关浮层
                _ = OnSavePickedAsync(saves[i]);
            },
            OnDismiss = () => PushBottomBox(newSlots: false, refreshInfo: true),
        });
        return true;
    }

    private async Task OnSavePickedAsync(SaveEntry entry)
    {
        if (!await CommitBoxDirtyAsync()) return;
        var err = await SaveSwitchService.SwitchAsync(_session, entry);
        if (err is not null)
        {
            await DisplayAlertAsync("切换失败", err, "确定");
            return;
        }

        _sav = _session.ActiveSave!;

        // 清编辑态
        _selectedSlot = -1;
        _moveMode     = false;
        _movePk       = null;
        _searchMode   = false;
        _searchResults = [];
        _cursorSlot   = 0;
        _boxIndex     = SaveSwitchService.RecallBoxIndex(_session.ActiveSaveFileUri, _sav.BoxCount);

        ApplyTrainerIdentity(_sav);
        if (_isLandscapePhone) SyncLandscapeBottomBar();

        if (_phoneSheetVisible) await HidePhoneDetailSheetAsync();

        _session.RescanNeeded = false;   // 只是切上下文，不需要重扫
        LoadBox(_boxIndex);
        UpdateTopPanel();
        UpdateInfoBar();
        BoxCanvas.InvalidateSurface();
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
    //  Box loading
    // ──────────────────────────────────────────────

    private async void LoadBox(int box)
    {
        if (_sav is null) return;

        // Cancel any in-flight load and abort its MAUI animation immediately.
        // This guarantees _boxIndex always reflects what is actually displayed.
        _loadBoxCts.Cancel();
        _loadBoxCts = new CancellationTokenSource();
        var ct = _loadBoxCts.Token;
        int loadSeq = ++_boxLoadSeq;

        BoxCanvas.CancelAnimations();
        BoxCanvas.TranslationX = 0;

        int slideDir = _boxSlideDir;
        _boxSlideDir = 0;

        try
        {
            // Slide out existing content (only when the canvas is visible — single-screen mode)
            bool canSlide = slideDir != 0 && BoxCanvas.Width > 10;
            if (canSlide)
            {
                await BoxCanvas.TranslateToAsync(-slideDir * BoxCanvas.Width, 0, 120, Easing.CubicIn);
                if (ct.IsCancellationRequested) { BoxCanvas.TranslationX = 0; return; }
            }

            string boxName;
            if (box == -1)
            {
                // Party view — virtual box before box 0
                var partyArr = new PKM[6];
                for (int i = 0; i < 6; i++)
                    partyArr[i] = _sav.GetPartySlotAtIndex(i);
                _currentBox = partyArr;
                boxName = "队伍";
            }
            else
            {
                _currentBox = _sav.GetBoxData(box);
                boxName = _sav is IBoxDetailName named
                    ? named.GetBoxName(box)
                    : $"Box {box + 1}";
            }
            BoxNameLabel.Text = boxName;

            // 存入/取出跳转后的一次性光标标记：落到本箱第一个空格。
            // 满箱（-1）就不动，保留原光标，让 A 时的「这个位置已有宝可梦」拦截图自己挑。
            if (_session.PendingCursorToEmpty)
            {
                _session.PendingCursorToEmpty = false;
                int empty = FirstEmptySlotInBox();
                if (empty >= 0 && empty != _cursorSlot)
                {
                    _cursorSlot   = empty;
                    _selectedSlot = -1;
                }
            }

            // Update idle panel box info
            IdleBoxNameLabel.Text = boxName;
            int filled = _currentBox.Count(pk => pk.Species != 0);
            IdleBoxFillLabel.Text = $"{filled} / {_currentBox.Length} filled";

            if (!ct.IsCancellationRequested)
                _secondary.UpdateBoxGrid(
                    _currentBox, _cursorSlot, _selectedSlot,
                    _moveMode, _movePk, _moveSourceBox, _moveSourceSlot,
                    _boxIndex, boxName, _legalityCache, _showLegalityBadges);

            PushBottomBox(newSlots: true);

            // Clear selected outline if the slot is now empty (e.g. Pokémon was moved/deleted in editor)
            if (_selectedSlot >= 0 && (_selectedSlot >= _currentBox.Length
                || _currentBox[_selectedSlot].Species == 0))
                _selectedSlot = -1;

            _legalityCache = new bool?[_currentBox.Length];

            // Update top panel immediately — don't wait for sprite preload.
            UpdateTopPanel();
            UpdateInfoBar();
            PushBottomBox(newSlots: false, refreshInfo: true);   // 信息条/底栏按新箱刷新
            BoxCanvas.InvalidateSurface();

            // 首帧先画已有缓存，再后台补图重绘。
            // 原来这里 await 预加载（含联网）后才启动滑动动画，箱内某只 HOME 图取不到时
            // 会 3 源 ×2 次重试，观感就是"切箱子卡一秒"。
            var boxForPreload = _currentBox;
            if (canSlide)
            {
                // Pre-position canvas on the incoming side, then slide to rest
                BoxCanvas.TranslationX = slideDir * BoxCanvas.Width;
                await BoxCanvas.TranslateToAsync(0, 0, 140, Easing.CubicOut);
                if (ct.IsCancellationRequested) { BoxCanvas.TranslationX = 0; return; }
            }
            if (_showLegalityBadges) _ = RunLegalityBadgesAsync(boxForPreload);

            _ = PreloadBoxAndRepaintAsync(boxForPreload, ct, loadSeq);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // A navigation fired mid-load — snap canvas back and let the new load take over.
            BoxCanvas.TranslationX = 0;
        }
    }

    // ──────────────────────────────────────────────
    //  Box navigation
    // ──────────────────────────────────────────────

    /// <summary>
    /// 后台补图：先只读磁盘补一屏（有缓存立刻出图），再走网络；缺图按 10/20/40/60 秒退避重试。
    /// 进页面也视为"用户主动重试"，清掉上次失败的 10 秒退避。
    /// </summary>
    private async Task PreloadBoxAndRepaintAsync(PKM[] box, CancellationToken ct, int loadSeq)
    {
        var keys = box.Select(p => ((ushort)p.Species, p.Form, p.IsShiny)).ToArray();
        HomeSpriteCacheService.ResetBackoff(keys);

        // 磁盘优先：离线/刚启动时也能把已缓存的 HOME 图先画出来
        await _sprites.PreloadLocalAsync(box, ct).ConfigureAwait(true);
        if (ct.IsCancellationRequested || loadSeq != _boxLoadSeq)
            return;
        BoxCanvas.InvalidateSurface();

        _netLoop.Start(
            fetch:         () => _sprites.PreloadBoxAsync(box, ThrottledRepaint),
            stillRelevant: () => !ct.IsCancellationRequested && loadSeq == _boxLoadSeq,
            stillMissing:  () => HomeSpriteCacheService.HasMissing(keys),
            onUpdated:     () => BoxCanvas.InvalidateSurface());
    }

    private void OnPrevBox(object sender, EventArgs e)
    {
        if (_sav is null || _boxIndex <= -1) return;
        if (_boxIndex == 0 && !_sav.HasParty) return;
        _boxSlideDir = -1;
        _boxIndex--;
        DeselectSlot();
        LoadBox(_boxIndex);
    }

    private void OnNextBox(object sender, EventArgs e)
    {
        if (_sav is null || _boxIndex >= _sav.BoxCount - 1) return;
        _boxSlideDir = +1;
        _boxIndex++;
        DeselectSlot();
        LoadBox(_boxIndex);
    }

    // ──────────────────────────────────────────────
    //  Rendering — box grid (bottom screen)
    // ──────────────────────────────────────────────

    private void RecalcGridLayout(int canvasW, int canvasH)
    {
        if (canvasW == _lastCanvasW && canvasH == _lastCanvasH && _slotRects.Length == Columns * Rows)
            return;
        _lastCanvasW = canvasW;
        _lastCanvasH = canvasH;

        const float gap = 6f;
        const float padX = 14f, padY = 4f;

        float availW = canvasW - padX * 2 - gap * (Columns - 1);
        float availH = canvasH - padY * 2 - gap * (Rows - 1);
        float slotSize = MathF.Min(availW / Columns, availH / Rows);

        float gridW = slotSize * Columns + gap * (Columns - 1);
        float gridH = slotSize * Rows + gap * (Rows - 1);
        float offX = (canvasW - gridW) / 2f;
        float offY = (canvasH - gridH) / 2f;
        // 对齐到整像素：两页画布高相差不到 1px 时，居中结果会出现 0.5px 的亚像素偏移，
        // 落到屏幕上就是一边清晰一边发虚。取整后两页画出的网格位置逐像素一致。
        offX = MathF.Floor(offX);
        offY = MathF.Floor(offY);

        _gridSlotSize = slotSize;
        _gridOffsetX = offX;
        _gridOffsetY = offY;

        _slotRects = new SKRect[Columns * Rows];
        for (int i = 0; i < _slotRects.Length; i++)
        {
            int col = i % Columns;
            int row = i / Columns;
            float x = offX + col * (slotSize + gap);
            float y = offY + row * (slotSize + gap);
            _slotRects[i] = new SKRect(x, y, x + slotSize, y + slotSize);
        }
    }

    private void OnBoxPaintSurface(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        // 与页面背景同色，避免箱子页/银行页的画布各自形成一条色带
        canvas.Clear(ThemeService.PageBg);
        if (_currentBox.Length == 0) return;

        RecalcGridLayout(e.Info.Width, e.Info.Height);
#if ANDROID
        // 诊断（临时）：记录出现后的前几次绘制尺寸，用于捕捉进场瞬间的尺寸跳变
        if (_paintLogN < 8)
            Services.DiagLog.Add($"game paint#{++_paintLogN} cW={e.Info.Width} cH={e.Info.Height} offY={_gridOffsetY:0.0}");
#endif

        const float radius = 10f;

        // Pulse values
        float tBlue = (float)(_cursorTimer.Elapsed.TotalMilliseconds % 1800) / 1800f;
        float pulseBlue = 0.5f + 0.5f * MathF.Sin(tBlue * MathF.PI * 2);
        float tGreen = (float)(_cursorTimer.Elapsed.TotalMilliseconds % 1400) / 1400f;
        float pulseGreen = 0.5f + 0.5f * MathF.Sin(tGreen * MathF.PI * 2);

        for (int i = 0; i < _slotRects.Length; i++)
        {
            var rect = _slotRects[i];
            PKM pk;
            if (_searchMode)
            {
                if (i < _searchResults.Length) pk = _searchResults[i].Pk;
                else
                {
                    using var ep = new SKPaint { Color = ThemeService.SlotEmpty, IsAntialias = true };
                    canvas.DrawRoundRect(rect, radius, radius, ep);
                    using var eb = new SKPaint { Color = ThemeService.SlotBorder, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
                    canvas.DrawRoundRect(rect, radius, radius, eb);
                    continue;
                }
            }
            else
            {
                if (i >= _currentBox.Length) break;
                pk = _currentBox[i];
            }
            bool isCursor = i == _cursorSlot;
            bool isSelected = i == _selectedSlot && !_moveMode && !_searchMode;
            int effectiveSourceBox = _boxIndex == -1 ? -2 : _boxIndex;
            bool isSource = !_searchMode && _moveMode && _moveSourceBox == effectiveSourceBox && i == _moveSourceSlot;
            bool filled = pk.Species != 0;

            // ── Slot background ──
            var bgColor = filled ? ThemeService.SlotFilled : ThemeService.SlotEmpty;
            using var bgPaint = new SKPaint { Color = bgColor, IsAntialias = true };
            canvas.DrawRoundRect(rect, radius, radius, bgPaint);

            // Slot border
            using var borderPaint = new SKPaint
            {
                Color = ThemeService.SlotBorder,
                Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true,
            };
            canvas.DrawRoundRect(rect, radius, radius, borderPaint);

            // ── Sprite ──
            if (filled)
            {
                var sprite = _sprites.GetSprite(pk);
                float spriteScale = isCursor ? 0.75f : 0.70f; // 108% when cursor'd (0.70*1.08≈0.75)
                // Bounce: slot that just received the cursor pops out briefly
                if (i == _bounceSlot)
                {
                    long bounceElapsed = _cursorTimer.ElapsedMilliseconds - _bounceStartMs;
                    if (bounceElapsed < 300)
                    {
                        float bt = bounceElapsed / 300f;
                        float decay = (1f - bt) * (1f - bt); // ease-out quad
                        spriteScale += 0.12f * decay;
                    }
                }
                byte alpha = isSource ? (byte)70 : (byte)255;
                DrawSprite(canvas, sprite, rect, spriteScale, alpha);
            }

            // Ghost of grabbed Pokémon at cursor as drop preview
            if (_moveMode && isCursor && _movePk != null && !isSource)
            {
                var ghost = _sprites.GetSprite(_movePk);
                DrawSprite(canvas, ghost, rect, 0.70f, 110);
            }

            // ── Cursor system ──
            if (_moveMode && isCursor)
                DrawGreenCursor(canvas, rect, radius, pulseGreen);
            else if (isSelected)
                DrawSelectedCursor(canvas, rect, radius);
            else if (isCursor)
                DrawBlueCursor(canvas, rect, radius, pulseBlue);

            // ── Legality badge ──
            if (!_searchMode && _showLegalityBadges && i < _legalityCache.Length && _legalityCache[i] is bool legal)
            {
                var dotColor = legal ? new SKColor(60, 220, 110, 230) : new SKColor(255, 82, 82, 230);
                using var glowPaint = new SKPaint
                {
                    Color = dotColor.WithAlpha(80), IsAntialias = true,
                    ImageFilter = SKImageFilter.CreateBlur(4, 4),
                };
                float bx = rect.Right - 8f;
                float by = rect.Top + 8f;
                canvas.DrawCircle(bx, by, 5f, glowPaint);
                using var dotPaint = new SKPaint { Color = dotColor, IsAntialias = true };
                canvas.DrawCircle(bx, by, 3f, dotPaint);
            }

            // ── Held item indicator ──
            if (filled && pk.HeldItem > 0)
            {
                float ix = rect.Left + 8f;
                float iy = rect.Bottom - 8f;
                using var itemGlow = new SKPaint
                {
                    Color = new SKColor(240, 192, 64, 80), IsAntialias = true,
                    ImageFilter = SKImageFilter.CreateBlur(3, 3),
                };
                canvas.DrawCircle(ix, iy, 4f, itemGlow);
                using var itemDot = new SKPaint { Color = new SKColor(240, 192, 64, 220), IsAntialias = true };
                canvas.DrawCircle(ix, iy, 2.5f, itemDot);
            }
        }
    }

    private static void DrawSprite(SKCanvas canvas, SKBitmap sprite, SKRect slotRect, float scale, byte alpha)
    {
        float inner = slotRect.Width * scale;
        float aspect = sprite.Width > 0 ? (float)sprite.Width / sprite.Height : 1f;
        float drawW, drawH;
        if (aspect >= 1f) { drawW = inner; drawH = inner / aspect; }
        else { drawH = inner; drawW = inner * aspect; }
        float sx = slotRect.MidX - drawW / 2f;
        float sy = slotRect.MidY - drawH / 2f;
        using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha) };
        canvas.DrawBitmap(sprite, SKRect.Create(sx, sy, drawW, drawH), paint);
    }

    private static void DrawBlueCursor(SKCanvas canvas, SKRect rect, float radius, float pulse)
    {
        // Layer 1: Fill + border
        using var fillPaint = new SKPaint { Color = new SKColor(59, 139, 255, 31), IsAntialias = true };
        canvas.DrawRoundRect(rect, radius, radius, fillPaint);
        using var strokePaint = new SKPaint
        {
            Color = SKColor.Parse("#5CA0FF"), Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.5f, IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, radius, radius, strokePaint);

        // Layer 2: Outer glow ring
        float expand = 4f;
        var outerRect = new SKRect(rect.Left - expand, rect.Top - expand, rect.Right + expand, rect.Bottom + expand);
        float outerScale = 1f + 0.02f * pulse;
        canvas.Save();
        canvas.Scale(outerScale, outerScale, rect.MidX, rect.MidY);
        using var outerPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(92, 160, 255, (byte)(89 + 77 * pulse)),
            StrokeWidth = 2f, IsAntialias = true,
        };
        canvas.DrawRoundRect(outerRect, 13, 13, outerPaint);
        canvas.Restore();

        // Layer 3: Inner blur glow
        var glowRect = new SKRect(rect.Left - 1, rect.Top - 1, rect.Right + 1, rect.Bottom + 1);
        using var glowPaint = new SKPaint
        {
            Color = new SKColor(59, 139, 255, (byte)(46 + 31 * pulse)),
            ImageFilter = SKImageFilter.CreateBlur(6, 6),
            IsAntialias = true,
        };
        canvas.DrawRoundRect(glowRect, 11, 11, glowPaint);
    }

    private static void DrawSelectedCursor(SKCanvas canvas, SKRect rect, float radius)
    {
        // Static (no pulse) — brighter blue-white to distinguish from navigation cursor
        using var fillPaint = new SKPaint { Color = new SKColor(107, 171, 255, 30), IsAntialias = true };
        canvas.DrawRoundRect(rect, radius, radius, fillPaint);
        using var strokePaint = new SKPaint
        {
            Color = new SKColor(160, 200, 255), Style = SKPaintStyle.Stroke,
            StrokeWidth = 2f, IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, radius, radius, strokePaint);

        var outerRect = new SKRect(rect.Left - 4, rect.Top - 4, rect.Right + 4, rect.Bottom + 4);
        using var outerPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(107, 171, 255, 77),
            StrokeWidth = 2f, IsAntialias = true,
        };
        canvas.DrawRoundRect(outerRect, 13, 13, outerPaint);

        var glowRect = new SKRect(rect.Left - 1, rect.Top - 1, rect.Right + 1, rect.Bottom + 1);
        using var glowPaint = new SKPaint
        {
            Color = new SKColor(59, 139, 255, 51),
            ImageFilter = SKImageFilter.CreateBlur(7, 7),
            IsAntialias = true,
        };
        canvas.DrawRoundRect(glowRect, 11, 11, glowPaint);
    }

    private static void DrawGreenCursor(SKCanvas canvas, SKRect rect, float radius, float pulse)
    {
        // Layer 1
        using var fillPaint = new SKPaint { Color = new SKColor(60, 220, 110, 26), IsAntialias = true };
        canvas.DrawRoundRect(rect, radius, radius, fillPaint);
        using var strokePaint = new SKPaint
        {
            Color = SKColor.Parse("#3CDC6E"), Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.5f, IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, radius, radius, strokePaint);

        // Layer 2: Outer glow ring (pulsing)
        float expand = 4f;
        var outerRect = new SKRect(rect.Left - expand, rect.Top - expand, rect.Right + expand, rect.Bottom + expand);
        float outerScale = 1f + 0.02f * pulse;
        canvas.Save();
        canvas.Scale(outerScale, outerScale, rect.MidX, rect.MidY);
        using var outerPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(60, 220, 110, (byte)(89 + 77 * pulse)),
            StrokeWidth = 2f, IsAntialias = true,
        };
        canvas.DrawRoundRect(outerRect, 13, 13, outerPaint);
        canvas.Restore();

        // Layer 3: Inner blur glow
        var glowRect = new SKRect(rect.Left - 1, rect.Top - 1, rect.Right + 1, rect.Bottom + 1);
        using var glowPaint = new SKPaint
        {
            Color = new SKColor(60, 220, 110, (byte)(38 + 26 * pulse)),
            ImageFilter = SKImageFilter.CreateBlur(7, 7),
            IsAntialias = true,
        };
        canvas.DrawRoundRect(glowRect, 11, 11, glowPaint);
    }

    // ──────────────────────────────────────────────
    //  Rendering — static sprite fallback (top-left)
    // ──────────────────────────────────────────────

    private void OnPreviewPaint(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (_previewPk is null) return;

        var sprite = _sprites.GetSprite(_previewPk);
        float aspect = sprite.Width > 0 ? (float)sprite.Width / sprite.Height : 1f;
        float w = e.Info.Width, h = e.Info.Height;
        float drawW, drawH;
        // Contain: fit within canvas bounds preserving aspect ratio
        if (w / h <= aspect) { drawW = w; drawH = w / aspect; }
        else                 { drawH = h; drawW = h * aspect; }
        float sx = (w - drawW) / 2f;
        float sy = h - drawH;   // 底部对齐，与详情卡 / 动图 WebView 一致
        canvas.DrawBitmap(sprite, SKRect.Create(sx, sy, drawW, drawH));
    }

    // ──────────────────────────────────────────────
    //  Rendering — hexagonal stat radar (top-right)
    // ──────────────────────────────────────────────

    // HP=red, Atk=orange, Def=yellow, Spe=teal, SpD=blue, SpA=purple
    private static readonly SKColor[] StatColors =
    [
        new SKColor(255,  80,  80),   // HP
        new SKColor(255, 150,  50),   // Atk
        new SKColor(240, 210,  50),   // Def
        new SKColor( 50, 210, 160),   // Spe
        new SKColor( 80, 140, 255),   // SpD
        new SKColor(185,  90, 255),   // SpA
    ];

    private void OnRadarPaint(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (_previewPk is null) return;

        const int n  = 6;
        float visMax = _radarVisMax;

        int[] ringValues =
        [
            (int)(visMax * 0.25f),
            (int)(visMax * 0.50f),
            (int)(visMax * 0.75f),
            (int)visMax,
        ];

        string[] labels = ["HP", "Atk", "Def", "Spe", "SpD", "SpA"];

        float margin = Math.Min(e.Info.Width, e.Info.Height) * 0.16f;
        float cx = e.Info.Width  / 2f;
        float cy = e.Info.Height / 2f;
        float r  = Math.Min(cx, cy) - margin;

        // ── Grid rings ──────────────────────────────────────────────────
        using var ringPaint      = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        float ringLabelSz        = Math.Max(10f, r * 0.09f);
        using var ringFont       = new SKFont(SKTypeface.Default, ringLabelSz);
        using var ringLabelPaint = new SKPaint { Color = ThemeService.RadarStat, IsAntialias = true };

        for (int ri = 0; ri < ringValues.Length; ri++)
        {
            float frac = ringValues[ri] / visMax;
            float rr   = r * frac;
            ringPaint.Color = ThemeService.RadarGrid.WithAlpha((byte)(40 + ri * 25));
            DrawHexPath(canvas, cx, cy, rr, n, ringPaint);

            float lx = cx;
            float ly = cy - rr - ringLabelSz * 0.25f;
            canvas.DrawText(ringValues[ri].ToString(), lx, ly, SKTextAlign.Center, ringFont, ringLabelPaint);
        }

        // ── Colored axes ────────────────────────────────────────────────
        using var axisPaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        for (int i = 0; i < n; i++)
        {
            float angle = MathF.PI * 2 * i / n - MathF.PI / 2;
            axisPaint.Color = StatColors[i].WithAlpha(70);
            canvas.DrawLine(cx, cy, cx + r * MathF.Cos(angle), cy + r * MathF.Sin(angle), axisPaint);
        }

        // ── Pre-compute vertex positions ────────────────────────────────
        float[] vx = new float[n];
        float[] vy = new float[n];
        for (int i = 0; i < n; i++)
        {
            float angle = MathF.PI * 2 * i / n - MathF.PI / 2;
            float v  = Math.Clamp(_radarCurrent[i] / visMax, 0f, 1f);
            vx[i] = cx + r * v * MathF.Cos(angle);
            vy[i] = cy + r * v * MathF.Sin(angle);
        }

        // ── Colored wedge fills (triangle per stat from center) ─────────
        using var wedgePaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            using var wedgePath = new SKPath();
            wedgePath.MoveTo(cx, cy);
            wedgePath.LineTo(vx[i], vy[i]);
            wedgePath.LineTo(vx[j], vy[j]);
            wedgePath.Close();
            wedgePaint.Color = StatColors[i].WithAlpha(90);
            canvas.DrawPath(wedgePath, wedgePaint);
        }

        // ── Outline stroke ───────────────────────────────────────────────
        using var statPath = new SKPath();
        for (int i = 0; i < n; i++)
        {
            if (i == 0) statPath.MoveTo(vx[i], vy[i]);
            else        statPath.LineTo(vx[i], vy[i]);
        }
        statPath.Close();
        using var strokePaint = new SKPaint
        {
            Color = ThemeService.RadarLabel.WithAlpha(200),
            Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true,
        };
        canvas.DrawPath(statPath, strokePaint);

        // ── Colored vertex dots ──────────────────────────────────────────
        using var dotPaint = new SKPaint { IsAntialias = true };
        for (int i = 0; i < n; i++)
        {
            dotPaint.Color = StatColors[i];
            canvas.DrawCircle(vx[i], vy[i], 5f, dotPaint);
        }

        // ── Axis labels (name + value) ───────────────────────────────────
        float textR   = r + margin * 0.60f;
        float labelSz = Math.Max(11f, r * 0.11f);
        float valueSz = Math.Max(14f, r * 0.14f);
        using var labelFont  = new SKFont(SKTypeface.Default, labelSz);
        using var valueFont  = new SKFont(SKTypeface.Default, valueSz) { Embolden = true };
        using var namePaint  = new SKPaint { IsAntialias = true };
        using var valuePaint = new SKPaint { IsAntialias = true };

        for (int i = 0; i < n; i++)
        {
            float angle = MathF.PI * 2 * i / n - MathF.PI / 2;
            float lx = cx + textR * MathF.Cos(angle);
            float ly = cy + textR * MathF.Sin(angle);
            namePaint.Color  = StatColors[i].WithAlpha(180);
            valuePaint.Color = StatColors[i];
            canvas.DrawText(labels[i],                        lx, ly,                  SKTextAlign.Center, labelFont, namePaint);
            canvas.DrawText(((int)_radarCurrent[i]).ToString(), lx, ly + valueSz * 1.1f, SKTextAlign.Center, valueFont, valuePaint);
        }
    }

    private static float[] GetRadarStats(PKM pk)
    {
        var s = pk.GetStats(pk.PersonalInfo);
        // Clockwise from top: HP, Atk, Def, Spe, SpD, SpA
        return [(float)s[0], (float)s[1], (float)s[2], (float)s[5], (float)s[4], (float)s[3]];
    }

    private void StartRadarAnimation(float[] target)
    {
        bool adaptive = Preferences.Default.Get(SettingsPage.KeyRadarAdaptive, false);
        _radarVisMax = adaptive
            ? Math.Max(target.Max() / 0.78f, 80f)   // targets ~78% fill for highest stat
            : 255f;

        _radarAnimCts?.Cancel();
        _radarAnimCts = new CancellationTokenSource();
        var ct    = _radarAnimCts.Token;
        var start = _radarCurrent.ToArray();

        _ = Task.Run(async () =>
        {
            const int durationMs = 380;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            while (!ct.IsCancellationRequested)
            {
                float raw  = (float)sw.ElapsedMilliseconds / durationMs;
                float t    = Math.Clamp(raw, 0f, 1f);
                // Ease in-out cubic
                float ease = t < 0.5f ? 4 * t * t * t : 1 - MathF.Pow(-2 * t + 2, 3) / 2;

                for (int i = 0; i < 6; i++)
                    _radarCurrent[i] = start[i] + (target[i] - start[i]) * ease;

                MainThread.BeginInvokeOnMainThread(() => RadarCanvas.InvalidateSurface());

                if (t >= 1f) break;
                await Task.Delay(16, ct).ConfigureAwait(false);
            }
        }, ct);
    }

    private static void DrawHexPath(SKCanvas canvas, float cx, float cy, float r, int n, SKPaint paint)
    {
        using var path = new SKPath();
        for (int i = 0; i < n; i++)
        {
            float angle = MathF.PI * 2 * i / n - MathF.PI / 2;
            float x = cx + r * MathF.Cos(angle);
            float y = cy + r * MathF.Sin(angle);
            if (i == 0) path.MoveTo(x, y); else path.LineTo(x, y);
        }
        path.Close();
        canvas.DrawPath(path, paint);
    }

    // ──────────────────────────────────────────────
    //  Animated sprite (cached from Showdown CDN)
    // ──────────────────────────────────────────────

    private async void LoadAnimatedSprite(PKM pk)
    {
        if (!Preferences.Default.Get(SettingsPage.KeyAnimated3D, true))
        {
            // 3D sprites disabled — show static HOME sprite only
            _spriteHasCurrent = false;
            SpriteWebView.IsVisible = false;
            PreviewCanvas.IsVisible = true;
            PreviewCanvas.InvalidateSurface();
            return;
        }

        // 竞态保护：快速移动光标时，先发出的请求可能晚返回，不能覆盖当前选中。
        int requestKey = (pk.Species << 10) | (pk.Form << 1) | (pk.IsShiny ? 1 : 0);
        var dataUri = await ResolveAnimatedDataUriAsync(pk);
        if (requestKey != _previewSpecies)
            return;

        if (dataUri is null)
        {
            // Nothing cached and download failed — show static sprite and hide the stale gif
            _spriteHasCurrent = false;
            SpriteWebView.IsVisible = false;
            PreviewCanvas.IsVisible = true;
            PreviewCanvas.InvalidateSurface();
            return;
        }

        // Use CSS viewport units (vw/vh) for the sprite so sizing is always relative to
        // the WebView container — pixel values derived from MAUI layout measurements are
        // unreliable here because the layout pass may not have completed yet.
        int pct = _isLandscapePhone ? 55 : 80;

        _spriteHasCurrent = true;
        if (!_spriteWebViewReady)
        {
            SpriteWebView.IsVisible = true;
            PreviewCanvas.IsVisible = false;
            await Task.Delay(50);
            SpriteWebView.Source    = new HtmlWebViewSource { Html = BuildSpriteShell(dataUri, pct) };
            _spriteWebViewReady     = true;
        }
        else
        {
            var js = $$"""
                var s=document.getElementById('s');
                s.src='{{dataUri}}';
                s.style.maxWidth='{{pct}}vw';
                s.style.maxHeight='{{pct}}vh';
                """;
            await SpriteWebView.EvaluateJavaScriptAsync(js);
        }
    }

    /// <summary>
    /// 解析动图 data URI：形态优先、基础形态兜底。返回 null 表示没有可用动图。
    /// slug 必须来自英文表：中文字符经 ToShowdownSlug 的 [^a-z0-9] 过滤后为空串，
    /// 会拼出 ani/.gif 这类永远命中不了的路径（3D 立绘因此长期不显示）。
    /// </summary>
    private async Task<string?> ResolveAnimatedDataUriAsync(PKM pk)
    {
        var locale = EnStrings;
        var name = pk.Species < locale.specieslist.Length
            ? locale.specieslist[pk.Species]
            : pk.Species.ToString();

        var speciesSlug = ToShowdownSlug(name);
        var shiny       = pk.IsShiny;

        // Build form-specific slug (e.g. "giratina-origin", "meloetta-pirouette")
        string slug = speciesSlug;
        string? baseSlug = null;
        if (pk.Form != 0)
        {
            var formName = ShowdownParsing.GetStringFromForm(pk.Form, locale, pk.Species, pk.Context);
            var formSuffix = ToShowdownFormSuffix(formName);
            if (formSuffix.Length > 0)
            {
                slug     = $"{speciesSlug}-{formSuffix}";
                baseSlug = speciesSlug; // fallback if CDN doesn't have this form
            }
        }

        // Fetch from disk cache or download; falls back to base-form animated sprite
        var dataUri = await Services.SpriteCacheService.GetDataUriAsync(slug, shiny);
        if (dataUri is null && baseSlug is not null)
            dataUri = await Services.SpriteCacheService.GetDataUriAsync(baseSlug, shiny);
        return dataUri;
    }

    /// <summary>
    /// 手机详情卡（竖屏与横屏共用）的动图加载。手机端 TopScreenPanel 整体隐藏，
    /// 原来只写 SpriteWebView 的动图在手机上永远不可见，这里改用卡片内的 PhoneSheetWebView。
    /// </summary>
    private async Task LoadSheetAnimatedSpriteAsync(PKM pk)
    {
        int key = (pk.Species << 10) | (pk.Form << 1) | (pk.IsShiny ? 1 : 0);

        // 同一只（同种/同形态/同闪光）且已有动图在显示：不重载，避免每次点同一格闪一下
        if (key == _sheetAnimKey && _sheetHasCurrent && _sheetWebViewReady)
            return;

        int seq = ++_sheetAnimSeq;
        _sheetAnimKey = key;

        if (!Preferences.Default.Get(SettingsPage.KeyAnimated3D, true))
        {
            _sheetHasCurrent = false;
            _sheetStaticSuppressed = false;
            PhoneSheetWebView.IsVisible = false;
            PhoneSheetCanvas.IsVisible = true;
            PhoneSheetCanvas.InvalidateSurface();
            return;
        }

        // 立刻用当前宝可梦的静态图垫底：未缓存的动图要走网络，否则这段等待里
        // WebView 一直挂着上一只的动图，观感就是"先闪一下上一只"。
        _sheetStaticSuppressed = false;
        PhoneSheetWebView.IsVisible = false;
        PhoneSheetCanvas.IsVisible = true;
        PhoneSheetCanvas.InvalidateSurface();

        var dataUri = await ResolveAnimatedDataUriAsync(pk);
        if (seq != _sheetAnimSeq)
            return;
        if (dataUri is null)
        {
            _sheetHasCurrent = false;
            _sheetStaticSuppressed = false;
            PhoneSheetWebView.IsVisible = false;
            PhoneSheetCanvas.IsVisible = true;
            PhoneSheetCanvas.InvalidateSurface();
            return;
        }

        _sheetHasCurrent = true;
        PhoneSheetWebView.IsVisible = true;

        if (!_sheetWebViewReady)
        {
            // 首次加载：静态图先垫一帧，导航完成（或 400ms 兜底）后收起，
            // 之后一律靠 JS 换图，不再等导航事件（换 src 不会触发 Navigated）。
            _sheetStaticSuppressed = false;
            PhoneSheetCanvas.IsVisible = true;
            PhoneSheetWebView.Source = new HtmlWebViewSource { Html = BuildSpriteShell(dataUri, 100) };
            _sheetWebViewReady = true;
            await Task.Delay(400);
            if (seq == _sheetAnimSeq && _sheetHasCurrent)
            {
                _sheetStaticSuppressed = true;
                PhoneSheetCanvas.IsVisible = false;
            }
        }
        else
        {
            _sheetStaticSuppressed = true;
            PhoneSheetCanvas.IsVisible = false;   // 已有内容，立刻收起，避免双图叠加
            await PhoneSheetWebView.EvaluateJavaScriptAsync(
                $"var s=document.getElementById('s');s.src='{dataUri}';if(window.fitSprite)fitSprite(s);");
        }

        if (seq != _sheetAnimSeq)
        {
            // 期间又切了对象，让新的那次请求决定最终显示
            return;
        }
    }

    private static string ToShowdownSlug(string speciesName)
        => Services.SpriteCacheService.ToShowdownSlug(speciesName);

    private static string ToShowdownFormSuffix(string formName)
        => Services.SpriteCacheService.ToShowdownFormSuffix(formName);

    private static string BuildSpriteShell(string src, int pct) => $$"""
        <!DOCTYPE html>
        <html><head>
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <style>*{margin:0;padding:0}body{background:transparent;display:flex;align-items:flex-end;justify-content:center;width:100vw;height:100vh;overflow:hidden}</style>
        </head><body>
        <img id="s" src="{{src}}" onload="fitSprite(this)"
             style="max-width:{{pct}}vw;max-height:{{pct}}vh;width:auto;height:auto;object-fit:contain;filter:{{SpriteShadowCss()}}">
        <script>
        function applyShadow(shadow){
            var s = document.getElementById('s');
            if(s) s.style.filter = shadow;
        }
        function fitSprite(img){
            if(!img.naturalWidth||!img.naturalHeight) return;
            var pct = {{pct}} / 100;
            var boxW = innerWidth * pct, boxH = innerHeight * pct;
            var scale = Math.min(boxW / img.naturalWidth, boxH / img.naturalHeight);
            // 只有放大时才用最近邻，缩小时用平滑插值，避免小图变大发锯齿、大图缩小变糊
            img.style.imageRendering = scale > 1.05 ? 'pixelated' : 'auto';
        }
        </script>
        </body></html>
        """;

    // ──────────────────────────────────────────────
    //  Pokémon cry (Android)
    // ──────────────────────────────────────────────

#if ANDROID
    private void PlayCryForCurrentSlot()
    {
        if (_previewPk?.Species > 0)
        {
            var en = EnStrings.specieslist;
            var name = _previewPk.Species < en.Length
                ? en[_previewPk.Species]
                : _previewPk.Species.ToString();
            _lastCrySlug = ""; // clear debounce so R3 always re-plays
            PlayCry(name);
        }
    }

    private async void PlayCry(string speciesName)
    {
        var slug = ToShowdownSlug(speciesName);
        if (string.IsNullOrWhiteSpace(slug) || slug == _lastCrySlug) return;
        _lastCrySlug = slug;

        bool ok = await CryService.PlayAsync(slug);
        if (!ok && _lastCrySlug == slug) _lastCrySlug = "";   // 拿不到文件就放开防抖，允许重按重试
    }

    /// <summary>预取当前宝可梦的叫声（打开详情/选中格子时调用），点 R 时大概率已落地。</summary>
    private void PrefetchCry(PKM? pk)
    {
        if (pk is null || pk.Species <= 0) return;
        var en = EnStrings.specieslist;
        var name = pk.Species < en.Length ? en[pk.Species] : "";
        CryService.Prefetch(CryService.Slug(name));
    }
#endif

    // ──────────────────────────────────────────────
    //  Top screen background (gradient glow)
    // ──────────────────────────────────────────────

    private void OnTopBgPaint(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        float w = e.Info.Width;
        float h = e.Info.Height;

        // Semi-transparent overlay so text stays readable over the background image.
        // Light mode uses a heavier white wash to keep contrast; dark uses a light dark tint.
        var overlayColor = ThemeService.Current == PkTheme.Light
            ? new SKColor(242, 244, 248, 80)    // ~31% white wash — image shows through
            : new SKColor(7, 12, 26, 60);        // ~24% dark tint
        using var dimPaint = new SKPaint { Color = overlayColor };
        canvas.DrawRect(0, 0, w, h, dimPaint);

        // Radial glow — game accent color at low opacity
        var gameColor = _sav != null
            ? Theme.GameColors.Get(_sav.Version).Light
            : new SKColor(59, 139, 255);
        using var glowPaint1 = new SKPaint();
        glowPaint1.Shader = SKShader.CreateRadialGradient(
            new SKPoint(w * 0.2f, h * 0.5f), Math.Min(w, h) * 0.5f,
            [gameColor.WithAlpha(20), SKColors.Transparent],
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, w, h, glowPaint1);

        // Radial glow — AccentPurple
        using var glowPaint2 = new SKPaint();
        glowPaint2.Shader = SKShader.CreateRadialGradient(
            new SKPoint(w * 0.8f, h * 0.3f), Math.Min(w, h) * 0.45f,
            [new SKColor(167, 139, 250, 15), SKColors.Transparent],
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, w, h, glowPaint2);
    }

    // ──────────────────────────────────────────────
    //  Type badges
    // ──────────────────────────────────────────────

    private void UpdateTypeBadges(PKM pk)
    {
        int type1 = GameLang.GetTypeIndex(pk, pk.PersonalInfo.Type1);
        int type2 = GameLang.GetTypeIndex(pk, pk.PersonalInfo.Type2);
        bool dual = type2 != type1;

        ApplyTypeBadge(_typeBadges[0], type1, visible: true);
        ApplyTypeBadge(_typeBadges[1], type2, visible: dual);
    }

    private void ApplyTypeBadge(Border badge, int typeId, bool visible)
    {
        badge.IsVisible = visible;
        if (!visible) return;

        var typeName = (uint)typeId < (uint)_strings.types.Length ? _strings.types[typeId] : "???";
        badge.BackgroundColor = Theme.TypeColors.Map.TryGetValue(typeName, out var c)
            ? Color.FromUint((uint)((c.Alpha << 24) | (c.Red << 16) | (c.Green << 8) | c.Blue))
            : Color.FromArgb("#A8A878");
        ((Label)badge.Content!).Text = typeName.ToUpperInvariant();
    }

    // ──────────────────────────────────────────────
    //  Move rows
    // ──────────────────────────────────────────────

    private void UpdateMoveRows(PKM pk)
    {
        var moveNames = new[] { MoveName0, MoveName1, MoveName2, MoveName3 };
        var moveCats = new[] { MoveCat0, MoveCat1, MoveCat2, MoveCat3 };
        var movePPs = new[] { MovePP0, MovePP1, MovePP2, MovePP3 };
        var moveDots = new[] { MoveDot0, MoveDot1, MoveDot2, MoveDot3 };
        var moveRows = new[] { MoveRow0, MoveRow1, MoveRow2, MoveRow3 };

        int[] moves = [pk.Move1, pk.Move2, pk.Move3, pk.Move4];
        int[] pps = [pk.Move1_PP, pk.Move2_PP, pk.Move3_PP, pk.Move4_PP];

        for (int i = 0; i < 4; i++)
        {
            if (moves[i] == 0)
            {
                moveRows[i].IsVisible = false;
                continue;
            }
            moveRows[i].IsVisible = true;

            var moveName = moves[i] < _strings.movelist.Length
                ? _strings.movelist[moves[i]] : $"Move {moves[i]}";
            moveNames[i].Text = moveName;
            movePPs[i].Text = $"PP {pps[i]}";

            // Move type dot color — 按宝可梦自身世代取表（初代 Gust/Bite 等属性与后续世代不同）
            var ctx = pk.Context;
            var moveType = MoveInfo.GetType((ushort)moves[i], ctx);
            var moveTypeName = moveType < _strings.types.Length
                ? _strings.types[moveType] : "Normal";
            if (Theme.TypeColors.Map.TryGetValue(moveTypeName, out var typeColor))
                moveDots[i].Fill = new SolidColorBrush(
                    Color.FromUint((uint)((typeColor.Alpha << 24) | (typeColor.Red << 16) | (typeColor.Green << 8) | typeColor.Blue)));

            // Category placeholder
            moveCats[i].Text = "";
        }
    }

    // ──────────────────────────────────────────────
    //  Trainer icon helper
    // ──────────────────────────────────────────────

    internal static string? GetTrainerIconFile(SaveFile sav)
    {
        // SAV4HGSS always reports GameVersion.HGSS — never HG or SS individually.
        // Use majority vote across all party + all boxes (same logic as SaveDirectoryService).
        if (sav.Version == GameVersion.HGSS)
        {
            var resolved = SaveDirectoryService.ResolveHGSS(sav);
            if (resolved == GameVersion.SS) return "soulsilver.png";
            return "heartgold.png"; // default HG if empty save
        }
        return GetTrainerIconFile(sav.Version);
    }

    internal static string? GetTrainerIconFile(GameVersion v) => v switch
    {
        GameVersion.RD  => "red_vc.png",
        GameVersion.BU  => "blue_vc.png",
        GameVersion.GN  => "green_vc.png",
        GameVersion.YW  => "yellow_vc.png",
        GameVersion.GD  => "gold_vc.png",
        GameVersion.SI  => "silver_vc.png",
        GameVersion.C   => "crystal.png",
        GameVersion.D   => "diamond.png",
        GameVersion.P   => "pearl.png",
        GameVersion.R   => "ruby.png",
        GameVersion.S   => "sapphire.png",
        GameVersion.E   => "emerald.png",
        GameVersion.FR  => "fire_red.png",
        GameVersion.LG  => "leaf_green.png",
        GameVersion.Pt  => "platinum.png",
        GameVersion.HG   => "heartgold.png",
        GameVersion.SS   => "soulsilver.png",
        GameVersion.HGSS => "heartgold.png", // fallback: save has no Pokémon to probe
        GameVersion.B   => "black.png",
        GameVersion.W   => "white.png",
        GameVersion.B2  => "black2.png",
        GameVersion.W2  => "white2.png",
        GameVersion.X   => "x.png",
        GameVersion.Y   => "y.png",
        GameVersion.OR  => "omega_ruby.png",
        GameVersion.AS  => "alpha_sapphire.png",
        GameVersion.SN  => "sun.png",
        GameVersion.MN  => "moon.png",
        GameVersion.US  => "ultra_sun.png",
        GameVersion.UM  => "ultra_moon.png",
        GameVersion.GP  => "lets_go_pikachu.jpg",
        GameVersion.GE  => "lets_go_eevee.jpg",
        GameVersion.SW  => "sword.png",
        GameVersion.SH  => "shield.png",
        GameVersion.BD  => "brilliant_diamond.jpg",
        GameVersion.SP  => "shining_pearl.jpg",
        GameVersion.PLA => "legends_arceus.jpg",
        GameVersion.SL  => "scarlet.jpg",
        GameVersion.VL  => "violet.jpg",
        GameVersion.ZA  => "legends_za.png",
        _               => null,
    };

    // ──────────────────────────────────────────────
    //  Touch input
    // ──────────────────────────────────────────────

    // 触屏与手柄 A 走同一套语义：轻点＝抓取/放入，长按＝详情（1.3.0 定稿 §2.1）
    private const int HoldMs = 350;
    // 手指抖动容差按 dp 算（8dp）。原来写死 16px，在 3.5 倍屏上只有 4.6dp，
    // 轻点时手指稍微一动就被判成"滑动"，这一下抓/放就丢了。
    private const float TapSlopDp = 8f;
    private float _tapSlopPx = 28f;
    private SkiaSharp.SKPoint _tapDownPt;
    private bool _tapPressed, _tapMoved, _tapHoldFired;
    // 每次按下发一个序号：上一次按压残留的定时器到点时会发现自己是旧的，
    // 直接放弃，避免连点时被误判成长按、把这一下的「放入」吞掉。
    private int _tapSeq;
    // 按下时命中的格子：松手点若落在格子缝隙里，用它兜底，避免"点了没反应"
    private int _tapDownIdx = -1;

    private void OnBoxTouch(object? sender, SkiaSharp.Views.Maui.SKTouchEventArgs e)
    {
        if (_sav is null) return;
        // 双屏详情态：上屏详情覆盖整屏，触摸不穿透到格子（否则会把下屏详情顶回控件区）
        if (Services.BottomScreen.IsRealDual && _phoneSheetVisible)
        {
            e.Handled = true;
            return;
        }

        switch (e.ActionType)
        {
            case SkiaSharp.Views.Maui.SKTouchAction.Pressed:
                _tapPressed   = true;
                _tapMoved     = false;
                _tapHoldFired = false;
                _tapDownPt    = e.Location;
                float density = (float)DeviceDisplay.MainDisplayInfo.Density;
                _tapSlopPx    = (density > 0f ? density : 1f) * TapSlopDp;
                int seq = ++_tapSeq;
                {
                    int idx = HitSlotAt(e.Location);
                    _tapDownIdx = idx;
                    if (idx >= 0) _cursorSlot = idx;
                }
                Dispatcher.StartTimer(TimeSpan.FromMilliseconds(HoldMs), () =>
                {
                    if (seq != _tapSeq) return false;                       // 已经有下一次按压了
                    if (!_tapPressed || _tapMoved || _tapHoldFired) return false;
                    _tapHoldFired = true;
                    OpenCursorDetail();
                    return false;
                });
                e.Handled = true;
                break;

            case SkiaSharp.Views.Maui.SKTouchAction.Moved:
                if (_tapPressed)
                {
                    float dx = e.Location.X - _tapDownPt.X, dy = e.Location.Y - _tapDownPt.Y;
                    if (dx * dx + dy * dy > _tapSlopPx * _tapSlopPx) _tapMoved = true;
                }
                break;

            case SkiaSharp.Views.Maui.SKTouchAction.Released:
            {
                bool tap = _tapPressed && !_tapMoved && !_tapHoldFired;
                _tapPressed = false;
                _tapSeq++;                       // 作废本次按压残留的定时器
                if (tap)
                {
                    int idx = HitSlotAt(e.Location);
                    if (idx < 0) idx = _tapDownIdx;   // 落在格子缝隙里就用按下时的格子
                    PrimaryActionAt(idx);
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

    // ──────────────────────────────────────────────
    //  副屏（方案 A / 下屏窗口）门面
    //  下屏是另一个 Activity 里的独立页面，不能搬控件，只能推快照 + 回调。
    // ──────────────────────────────────────────────

    internal static GamePage? BottomHost { get; private set; }

    private string BottomBoxName()
    {
        if (_boxIndex == -1) return "队伍";
        if (_sav is null) return "";
        return _sav is IBoxDetailName named && _boxIndex < _sav.BoxCount
            ? named.GetBoxName(_boxIndex)
            : $"Box {_boxIndex + 1}";
    }

    /// <summary>下屏推给箱子的格子数组缓存（只换光标时复用同一引用，下屏才不会整页重建）。</summary>
    private PKM?[]? _bottomSlots;

    /// <summary>
    /// 把当前箱子推给下屏。
    /// <paramref name="newSlots"/> = true 表示整箱换了数据；false 只挪光标；
    /// <paramref name="refreshInfo"/> = true 表示复用同一批格子但刷新信息条/底栏文字（点格、换选中态走这条）。
    /// </summary>
    /// <summary>下屏要画「抓起中」的格子：与主屏同一个搬运状态（_moveMode / _moveSourceBox / _moveSourceSlot）。</summary>
    private int BottomGrabSlot()
    {
        int box = _boxIndex == -1 ? -2 : _boxIndex;
        return _moveMode && _moveSourceBox == box ? _moveSourceSlot : -1;
    }

    private void PushBottomBox(bool newSlots, bool refreshInfo = false)    {
        if (!Services.BottomScreen.IsRealDual || _sav is null) return;
        // 双屏 1.4：详情打开期间下屏必须停在详情动作区，普通格子快照不得把它顶回控件区
        //（否则上屏详情还在、下屏已退出，按键会被详情分支吞掉，表现就是 Start 失效）
        if (_phoneSheetVisible && BottomScreenState.Kind == BottomKind.Detail) return;

        if (!newSlots && !refreshInfo && BottomScreenState.Kind == BottomKind.Box && !_searchMode)
        {
            BottomScreenState.MoveGridCursor(_cursorSlot, _selectedSlot, BottomGrabSlot());
            return;
        }

        if (newSlots || _bottomSlots is null)
        {
            // 搜索态：下屏格子跟着显示搜索结果（点哪格＝上屏点哪格）
            if (_searchMode)
            {
                _bottomSlots = new PKM?[_searchResults.Length];
                for (int i = 0; i < _searchResults.Length; i++) _bottomSlots[i] = _searchResults[i].Pk;
            }
            else
            {
                _bottomSlots = new PKM?[_currentBox.Length];
                for (int i = 0; i < _currentBox.Length; i++) _bottomSlots[i] = _currentBox[i];
            }
        }

        var boxTypes = BottomInfoTypes();
        BottomScreenState.ToBox(new BottomGridModel
        {
            Title         = _boxIndex == -1 ? "队伍" : $"箱子 {_boxIndex + 1} / {_sav.BoxCount}",
            BoxName       = BottomBoxName(),
            Slots         = _bottomSlots,
            Cursor        = _cursorSlot,
            Selected      = _selectedSlot,
            Grab          = BottomGrabSlot(),
            OnSlot        = BottomTapSlot,
            OnHold        = BottomHoldSlot,
            OnStep        = BottomStepBox,
            HasSearch     = true,
            SearchText    = SearchEntry.Text ?? "",
            OnSearch      = BottomSearchChanged,
            OnClearSearch = BottomClearSearch,
            InfoNum       = InfoSpeciesNum.Text ?? "",
            InfoName      = BottomInfoName(),
            InfoLevel     = BottomInfoLevel(),
            InfoTypeId1   = boxTypes.T1,
            InfoTypeId2   = boxTypes.T2,
            SaveChip      = BottomSaveChipText(),
            SaveName      = Controls.SaveChipView.NameFor(_sav),
            SaveMeta      = Controls.SaveChipView.MetaFor(_sav),
            SaveIcon      = Controls.SaveChipView.IconFor(_sav),
            Banner        = _searchMode ? $"搜索结果 {_searchResults.Length}" : "",
            NavRight      = UiText.BankArrow,
            OnSaveChip    = BottomSaveChipTap,
            OnNavRight    = BottomOpenBank,
            Hints         = PageHintSpecs().Select(s => new BottomHint { Spec = s }).ToArray(),
            ControlsOnly  = Services.BottomScreen.IsRealDual,
        });
    }

    /// <summary>下屏底栏的存档胶囊文字（训练家 · 版本）。</summary>
    private string BottomSaveChipText()
    {
        if (_sav is null) return "";
        return $"{_sav.OT} · {_sav.Version}";
    }

    /// <summary>下屏信息条第一行（名字）：主屏那条是「名字 · Lv.xx」合在一起，下屏拆成三行，这里只给名字。</summary>
    private string BottomInfoName()
    {
        var pk = CursorPk;
        if (pk?.Species > 0)
            return pk.Species < _strings.specieslist.Length
                ? _strings.specieslist[pk.Species] : pk.Species.ToString();
        if (_searchMode) return $"{_searchResults.Length} results";
        return _currentBox.Length == 0 ? "空箱子" : "空位";
    }

    /// <summary>下屏信息条第三行（等级）；空格子给空串。</summary>
    private string BottomInfoLevel()
    {
        var pk = CursorPk;
        return pk?.Species > 0 ? $"Lv.{pk.CurrentLevel}" : "";
    }

    /// <summary>下屏信息条属性 ids（图鉴式属性胶囊）：无宝可梦或单属性时第二项为 -1。</summary>
    private (int T1, int T2) BottomInfoTypes()
    {
        var pk = CursorPk;
        if (pk?.Species is not > 0) return (-1, -1);
        int t1 = pk.PersonalInfo.Type1;
        int t2 = pk.PersonalInfo.Type2;
        if (t2 == t1) t2 = -1;
        return (t1, t2);
    }

    /// <summary>下屏搜索框输入 → 同步到上屏那条搜索框（过滤逻辑仍只有一份）。</summary>
    internal void BottomSearchChanged(string text)
    {
        if (SearchEntry.Text == text) return;
        SearchEntry.Text = text;   // 触发 OnSearchTextChanged，过滤 + 重画 + push 都走上屏原有链路
    }

    internal void BottomClearSearch()
    {
        if (string.IsNullOrEmpty(SearchEntry.Text)) return;
        SearchEntry.Text = "";
    }

    /// <summary>下屏点存档胶囊 → 主屏的存档切换浮层。</summary>
    internal void BottomSaveChipTap() => _ = OpenSaveSwitcherAsync();

    /// <summary>下屏点「银行 ▸」→ 走上屏原有的进银行链路（带光标那只）。</summary>
    internal void BottomOpenBank() => _ = SwapToBank(+1);

    /// <summary>下屏换箱（◀ ▶）。</summary>
    internal void BottomStepBox(int delta)
    {
        if (_sav is null || delta == 0) return;
        if (delta > 0) OnNextBox(this, EventArgs.Empty);
        else           OnPrevBox(this, EventArgs.Empty);
    }

    /// <summary>下屏点格子：光标落到该格，上屏出这只宝可梦的详情（等同手指点一格）。</summary>
    internal void BottomTapSlot(int index)
    {
        if (_sav is null) return;

        // 轻点＝主屏触屏轻点＝手柄 A 短按：抓取 / 放入（搜索态下＝跳到搜到的那格），
        // 不再直接「选中出详情」（那是长按的语义）。
        PrimaryActionAt(index);
        PushBottomBox(newSlots: false, refreshInfo: true);
    }

    /// <summary>下屏长按 350ms＝打开详情（＝主屏长按格子 / 长按 A）；搬移、搜索态下不响应。</summary>
    internal void BottomHoldSlot(int index)
    {
        if (_sav is null || _searchMode || _moveMode) return;
        if ((uint)index >= (uint)_currentBox.Length) return;

        _cursorSlot = index;
        UpdateTopPanel();
        UpdateInfoBar();
        OpenCursorDetail();
        // 双屏 1.4：详情已打开时下屏必须停在详情动作区，不能再被格子控件区快照覆盖
        if (!(Services.BottomScreen.IsRealDual && _phoneSheetVisible))
            PushBottomBox(newSlots: false, refreshInfo: true);
    }

    // 下屏触摸（1.4.0 方案 A）：下屏视图做命中判定后回调到这里，
    // 语义与手柄 A / 主屏触屏完全一致，不动存档数据本身。
    bool ISecondaryInputSink.OnSecondarySlotTap(int index)
    {
        if (_sav is null) return false;
        int max = _searchMode ? _searchResults.Length : _currentBox.Length;
        if ((uint)index >= (uint)max) return false;

        PrimaryActionAt(index);
        return true;
    }

    bool ISecondaryInputSink.OnSecondarySlotHold(int index)
    {
        if (_sav is null) return false;
        if (_searchMode || _moveMode) return false;
        if ((uint)index >= (uint)_currentBox.Length) return false;

        _cursorSlot = index;
        OpenCursorDetail();
        return true;
    }

    private int HitSlotAt(SkiaSharp.SKPoint p)
    {
        int hitMax = _searchMode ? _searchResults.Length : _currentBox.Length;
        for (int i = 0; i < _slotRects.Length && i < hitMax; i++)
            if (_slotRects[i].Contains(p.X, p.Y)) return i;
        return -1;
    }

    private void PrimaryActionAt(int index)
    {
        if (index < 0) return;

        _cursorSlot = index;

        if (_searchMode)
        {
            NavigateToSearchResult(index);
            return;
        }

        UpdateTopPanel();
        UpdateInfoBar();
        PrimaryAction();
    }

    private void NavigateToSearchResult(int index)
    {
        if ((uint)index >= (uint)_searchResults.Length) return;
        var result = _searchResults[index];
        _searchMode = false;
        _searchResults = [];
        MainThread.BeginInvokeOnMainThread(() => SearchEntry.Text = "");
        _boxIndex    = result.Box;
        _cursorSlot  = result.Slot;
        _boxSlideDir = 0;
        LoadBox(result.Box);
    }

    // ──────────────────────────────────────────────
    //  Gamepad input
    // ──────────────────────────────────────────────

#if ANDROID
    // A 的「短按＝抓取/落子、长按＝详情」需要 Down/Up 配对，其余键仍是 Down 即响应
    private bool _aHolding, _aHoldFired;
    // 同 _tapSeq：连按 A 时上一次按压的定时器不能被当成这一次的长按
    private int _aSeq;

    private void OnGamepadKey(Android.Views.Keycode keyCode, Android.Views.KeyEventActions action)
    {
        // 搜索框的下屏代理输入进行中：B＝收掉本次输入（已敲的字保留），不落到「返回上一页」
        if (EntryImeProxy.HasActive && keyCode == Android.Views.Keycode.ButtonB)
        {
            if (action == Android.Views.KeyEventActions.Down)
                MainThread.BeginInvokeOnMainThread(() => EntryImeProxy.TryEndActive());
            return;
        }

        // 真双屏：下屏浮层（切换存档 / Start 编辑菜单）开着时它是模态 —— 十字选、A 执行、B 关闭，其余键全吃。
        // 不拦的话按键会穿透到底下的箱子页（B 直接回上一页、A/十字操作底下的格子）。
        // 单屏的存档浮层分支在双屏下不会命中（双屏走 TryPushSaveSwitcherSheet 推下屏），所以互不干扰。
        if (Services.BottomScreen.IsRealDual && BottomScreenState.Kind == BottomKind.Sheet)
        {
            if (action == Android.Views.KeyEventActions.Down)
                MainThread.BeginInvokeOnMainThread(() => BottomScreenState.HandleSheetKey(keyCode));
            return;
        }

        // 存档浮层（Select 打开）是最上层模态：十字选、A 切换、B 关闭，其余键全吃掉。
        // 放在最前面，否则 A 会被长按详情截走、B 会落到「空闲 → 返回上一页」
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

        if (keyCode == KeyMap.ConfirmKey)
        {
            // 双屏 1.4：详情态按 A = 立即激活下屏当前高亮的动作（不参与长按 A 开详情）
            if (_isPhone && _phoneSheetVisible && Services.BottomScreen.IsRealDual)
            {
                if (action == Android.Views.KeyEventActions.Down)
                    MainThread.BeginInvokeOnMainThread(() => BottomScreenState.ActivateDetailAction());
                return;
            }
            if (action == Android.Views.KeyEventActions.Down) { ArmHoldA(); return; }
            if (action == Android.Views.KeyEventActions.Up)   { ReleaseA(); return; }
            return;
        }

        // 上下键松手就停连发（详情浮层的长按滚动）
        if (action == Android.Views.KeyEventActions.Up)
        {
            if (keyCode is Android.Views.Keycode.DpadUp or Android.Views.Keycode.DpadDown)
                MainThread.BeginInvokeOnMainThread(() => _sheetRepeat.Stop());
            return;
        }

        if (action != Android.Views.KeyEventActions.Down) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    /// <summary>存档浮层的上下移动：先走一格，停住就长按连滚（到边界连发器自停）。</summary>
    private void SaveSwitchMove(int delta)
    {
        if (_saveSwitcher is not { IsOpen: true } sheet) return;
        if (!sheet.MoveCursor(delta)) return;

        _saveRepeat.Start(SheetRepeatDelayMs, SheetRepeatIntervalMs, () => sheet.MoveCursor(delta));
    }

    private void ArmHoldA()
    {
        if (_aHolding) return;
        _aHolding    = true;
        _aHoldFired  = false;
        int seq = ++_aSeq;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Dispatcher.StartTimer(TimeSpan.FromMilliseconds(HoldMs), () =>
            {
                if (seq != _aSeq) return false;                 // 已经有下一次按压了
                if (!_aHolding || _aHoldFired) return false;
                _aHoldFired = true;
                HandleLongA();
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

    /// <summary>长按 A：只在箱子/队伍网格里开详情；菜单、物品页、浮层里长按无意义。</summary>
    private void HandleLongA()
    {
        if (_itemsTabActive || _menuOpen || _phoneSheetVisible) return;
        OpenCursorDetail();
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        // 存档浮层打开时页面不吃任何键（方向/A/B 已由 OnGamepadKey 交给浮层）
        if (_saveSwitcher is { IsOpen: true }) return;

        // Items tab intercepts all input while active
        if (_itemsTabActive) { HandleItemsKey(keyCode); return; }

        // Action menu intercepts all input while open
        if (_menuOpen)
        {
            switch (keyCode)
            {
                case Android.Views.Keycode.DpadUp:
                case Android.Views.Keycode.DpadLeft:
                    // Cursor = -1 表示打开时不落任何行：第一次按方向键才落到末行/首行
                    _menuCursor = _menuCursor < 0 ? 2 : Math.Max(0, _menuCursor - 1);
                    UpdateMenuHighlight(); break;
                case Android.Views.Keycode.DpadDown:
                case Android.Views.Keycode.DpadRight:
                    _menuCursor = _menuCursor < 0 ? 0 : Math.Min(2, _menuCursor + 1);
                    UpdateMenuHighlight(); break;
                case Android.Views.Keycode.ButtonA:
                    // 还没落行：A 不执行任何一项（与下屏浮层的 Cursor = -1 一致）
                    if (_menuCursor < 0) break;
                    if (_menuCursor == 0)      { OnExportClicked(this, EventArgs.Empty); CloseActionMenu(); }
                    else if (_menuCursor == 1) { OnItemsMenuClicked(this, EventArgs.Empty); CloseActionMenu(); }
                    else                       { OnDepositBoxClicked(null, EventArgs.Empty); }
                    break;
                case Android.Views.Keycode.ButtonB:
                case Android.Views.Keycode.ButtonStart:
                    CloseActionMenu(); break;
                default:
                    GamepadRouter.NoteUnbound(keyCode, "GamePage(menu)");
                    break;
            }
            return;
        }

        // 双屏 1.4：详情态按键全归详情 —— 十字上下在动作按钮间移动、A 激活、B 退出回主界面、
        // L1/R1 切换上一只/下一只宝可梦
        if (_isPhone && _phoneSheetVisible && Services.BottomScreen.IsRealDual)
        {
            switch (keyCode)
            {
                case Android.Views.Keycode.DpadUp:
                    BottomScreenState.MoveDetailCursor(-1); SyncDualDetailCursor(); break;
                case Android.Views.Keycode.DpadDown:
                    BottomScreenState.MoveDetailCursor(+1); SyncDualDetailCursor(); break;
                case Android.Views.Keycode.ButtonA:
                    BottomScreenState.ActivateDetailAction(); break;
                case Android.Views.Keycode.ButtonB:
                    _ = HidePhoneDetailSheetAsync(); DeselectSlot(); break;
                case Android.Views.Keycode.ButtonL1:
                    DualDetailStep(-1); break;
                case Android.Views.Keycode.ButtonR1:
                    DualDetailStep(+1); break;
                default:
                    GamepadRouter.NoteUnbound(keyCode, "GamePage(detail)");
                    break;
            }
            return;
        }

        // 详情浮层（§2.4 修订）：上下键滚动详情，滚到底把焦点落到「编辑宝可梦」，A 才进编辑器
        // （A 不再直接进编辑，避免滚动时误按）；B 关闭、Y 叫声、X 存入；放生只走触屏
        if (_isPhone && _phoneSheetVisible)
        {
            switch (keyCode)
            {
                case Android.Views.Keycode.DpadUp:
                    if (ScrollPhoneSheet(down: false))
                        _sheetRepeat.Start(SheetRepeatDelayMs, SheetRepeatIntervalMs,
                                           () => ScrollPhoneSheet(down: false));
                    break;
                case Android.Views.Keycode.DpadDown:
                    if (ScrollPhoneSheet(down: true))
                        _sheetRepeat.Start(SheetRepeatDelayMs, SheetRepeatIntervalMs,
                                           () => ScrollPhoneSheet(down: true));
                    break;
                case Android.Views.Keycode.ButtonB:
                    _ = HidePhoneDetailSheetAsync(); DeselectSlot(); break;
                case KeyMap.CryKey:
                    OnPhoneSheetCry(); break;
                case KeyMap.AltKey:
                    OnPhoneSheetDepositTapped(null, null!); break;
                case Android.Views.Keycode.ButtonA:
                    if (_sheetEditFocused) _ = EditFromPhoneSheetAsync();
                    break;
                default:
                    GamepadRouter.NoteUnbound(keyCode, "GamePage(sheet)");
                    break;
            }
            return;
        }

        switch (keyCode)
        {
            case Android.Views.Keycode.DpadUp:    MoveCursor(-Columns); break;
            case Android.Views.Keycode.DpadDown:  MoveCursor(+Columns); break;
            case Android.Views.Keycode.DpadLeft:  MoveCursor(-1);       break;
            case Android.Views.Keycode.DpadRight: MoveCursor(+1);       break;

            case Android.Views.Keycode.ButtonA:
                PrimaryAction(); break;

            case Android.Views.Keycode.ButtonB:
                BackAction(); break;

            // 定稿 §2.1：R2 进银行，L2 留空
            case KeyMap.BankInKey: _ = SwapToBank(+1); break;

            // 定稿 §2.1：X ＝ 光标格存入银行（等同详情卡「存入银行」）
            case KeyMap.AltKey: DepositCursorToBank(); break;

            // 定稿 §2.1：Y ＝ 叫声
            case KeyMap.CryKey: PlayCryForCurrentSlot(); break;

            // 定稿 §2.1：L1/R1 ＝ 上一箱 / 下一箱（1 号箱 L1 进队伍）
            case Android.Views.Keycode.ButtonL1: OnPrevBox(this, EventArgs.Empty); break;
            case Android.Views.Keycode.ButtonR1: OnNextBox(this, EventArgs.Empty); break;

            // 定稿 §2.1（2026-12-06 修订）：Select ＝ 存档切换（箱子页不再提供进入设置的功能）
            case Android.Views.Keycode.ButtonSelect: _ = OpenSaveSwitcherAsync(); break;
            case Android.Views.Keycode.ButtonStart:  OpenActionMenu(); break;

            default:
                GamepadRouter.NoteUnbound(keyCode, nameof(GamePage));
                break;
        }
    }
#endif

    // 下面这些是「语义动作」，手柄与触屏共用，所以放在 #if ANDROID 之外

    /// <summary>主动作（手柄 A / 触屏轻点共用）：抓取 → 落子/互换；空格无动作。</summary>
    private void PrimaryAction()
    {
        if (_searchMode) { NavigateToSearchResult(_cursorSlot); return; }
        if (_moveMode)   { ExecuteMove(); return; }

        if ((uint)_cursorSlot < (uint)_currentBox.Length && _currentBox[_cursorSlot].Species != 0)
            EnterMoveMode();
        else
            DeselectSlot();
    }

    /// <summary>长按 A / 长按格子：打开光标格的详情。</summary>
    private void OpenCursorDetail()
    {
        if (_searchMode || _moveMode) return;
        if ((uint)_cursorSlot < (uint)_currentBox.Length && _currentBox[_cursorSlot].Species != 0)
            SelectSlot(_cursorSlot);
    }

    /// <summary>B：取消移动 / 取消选中 → 回上一页（从银行取出的搬运会一次退回银行页）。</summary>
    private async void BackAction()
    {
        // 存档浮层开着：B 只关浮层（先于搬运/选中判定，浮层是最上层模态）
        if (_saveSwitcher is { IsOpen: true })
        {
            _saveRepeat.Stop();
            await _saveSwitcher.HideAsync();
            return;
        }

        if (_moveMode)
        {
            if (_moveSourceBox == -1) CancelBankCarryAndReturnToBank();
            else                      CancelMoveMode();
            return;
        }
        if (_selectedSlot >= 0)       { DeselectSlot();   return; }
        if (HandleBackAction())       return;
        if (!await CommitBoxDirtyAsync()) return;
        try { await Shell.Current.GoToAsync("..", false); } catch { /* 已在首页 */ }
    }

    private async Task EditFromPhoneSheetAsync()
    {
        await HidePhoneDetailSheetAsync();
        await OpenEditor();
    }

    /// <summary>X：把光标格的宝可梦带去银行页（不再只能从详情卡里点）。</summary>
    private async void DepositCursorToBank()
    {
        if (_sav is null || _searchMode || _moveMode) return;
        if ((uint)_cursorSlot >= (uint)_currentBox.Length) return;

        var pk = _currentBox[_cursorSlot];
        if (pk is null || pk.Species == 0) return;

        Haptic();
        DeselectSlot();

        _session.PendingMove       = pk.Clone();
        _session.PendingFromBank   = false;
        _session.PendingSourceBox  = _boxIndex == -1 ? -2 : _boxIndex;
        _session.PendingSourceSlot = _cursorSlot;
        _session.BankSlideDir      = -1;

        if (!await CommitBoxDirtyAsync()) return;
        await Shell.Current.GoToAsync(nameof(BankPage), false);
    }

    private static void Haptic() { try { HapticFeedback.Default.Perform(HapticFeedbackType.Click); } catch { } }

    private void MoveCursor(int delta)
    {
        if (delta == -1 && _cursorSlot % Columns == 0)           return;
        if (delta == +1 && _cursorSlot % Columns == Columns - 1) return;

        int next = _cursorSlot + delta;
        int maxSlots = _searchMode ? _searchResults.Length : _currentBox.Length;
        if ((uint)next >= (uint)maxSlots) return;

        Haptic();
        _cursorSlot    = next;
        _bounceSlot    = next;
        _bounceStartMs = _cursorTimer.ElapsedMilliseconds;
        UpdateTopPanel();
        UpdateInfoBar();
        BoxCanvas.InvalidateSurface();
        _secondary.UpdateCursor(_cursorSlot, _selectedSlot, _moveMode, _movePk, _boxIndex);
    }

    private void OpenActionMenu()
    {
        _menuOpen   = true;
        _menuCursor = -1;   // 打开时不落任何行（与双屏下屏浮层默认「不落行」一致），方向键按了才落

        // 真双屏：Start 操作菜单定稿落「下屏」。下屏是独立窗口，视图搬不过去，
        // 所以在下屏窗口按下屏数据重建一份浮层（与主屏同一套三项、同一批点击处理）。
        if (Services.BottomScreen.IsRealDual)
        {
            BottomScreenState.ToSheet(new BottomSheetModel
            {
                Title = "导出 / 道具 / 整箱存入",
                Rows  =
                [
                    new BottomSheetRow { Text = ExportMenuLabel.Text },
                    new BottomSheetRow { Text = ItemsMenuLabel.Text },
                    new BottomSheetRow { Text = DepositBoxMenuLabel.Text },
                ],
                OnPick = i =>
                {
                    CloseActionMenu();
                    switch (i)
                    {
                        case 0: OnExportClicked(this, EventArgs.Empty);     break;
                        case 1: OnItemsMenuClicked(this, EventArgs.Empty);  break;
                        case 2: OnDepositBoxClicked(this, EventArgs.Empty); break;
                    }
                },
                OnDismiss = CloseActionMenu,
            });
            return;
        }

        // Apply theme colors in code — DynamicResource doesn't update on hidden elements
        ActionMenuPanel.BackgroundColor = ThemeColor("ThActionMenuPanel", "#0D1528");
        ActionMenuPanel.Stroke          = ThemeColor("ThActionMenuStroke", "#2A3F70");
        var textPrimary = ThemeColor("ThTextPrimary", "#EDF0FF");
        foreach (var label in new[] { ExportMenuLabel, ItemsMenuLabel, DepositBoxMenuLabel })
            label.TextColor = textPrimary;

        ActionMenuOverlay.Opacity = 0;
        ActionMenuPanel.TranslationY = 48;
        ActionMenuOverlay.IsVisible = true;
        UpdateMenuHighlight();
        _ = ActionMenuOverlay.FadeToAsync(1, 180, Easing.CubicOut);
        _ = ActionMenuPanel.TranslateToAsync(0, 0, 180, Easing.CubicOut);
    }

    private async void CloseActionMenu()
    {
        _menuOpen = false;

        // 真双屏：下屏浮层收起 → 下屏还原成当前箱子格子
        if (Services.BottomScreen.IsRealDual && BottomScreenState.Kind == BottomKind.Sheet)
        {
            PushBottomBox(newSlots: false, refreshInfo: true);
            return;
        }

        await Task.WhenAll(
            ActionMenuOverlay.FadeToAsync(0, 130, Easing.CubicIn),
            ActionMenuPanel.TranslateToAsync(0, 36, 130, Easing.CubicIn));
        ActionMenuOverlay.IsVisible = false;
        ActionMenuOverlay.Opacity   = 1;
        ActionMenuPanel.TranslationY = 0;
    }

    private static Color ThemeColor(string key, string fallback)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var v) == true && v is Color c)
            return c;
        return Color.FromArgb(fallback);
    }

    private void UpdateMenuHighlight()
    {
        var normalBg  = ThemeColor("ThSettingsRow",      "#111827");
        var focusBg   = ThemeColor("ThSettingsRowFocus", "#182845");
        var accent    = ThemeColor("ThAccent",           "#3B8BFF");

        MenuItem_Export.BackgroundColor    = _menuCursor == 0 ? focusBg : normalBg;
        MenuItem_Items.BackgroundColor     = _menuCursor == 1 ? focusBg : normalBg;
        MenuItem_DepositBox.BackgroundColor = _menuCursor == 2 ? focusBg : normalBg;
        MenuItem_Export.Stroke             = _menuCursor == 0 ? accent  : Colors.Transparent;
        MenuItem_Items.Stroke              = _menuCursor == 1 ? accent  : Colors.Transparent;
        MenuItem_DepositBox.Stroke         = _menuCursor == 2 ? accent  : Colors.Transparent;
    }

    // ──────────────────────────────────────────────
    //  整箱存入银行（Start 菜单第 3 项）
    // ──────────────────────────────────────────────

    private void OnDepositBoxClicked(object? sender, EventArgs e)
    {
        CloseActionMenu();
        _ = DepositWholeBoxAsync();
    }

    /// <summary>
    /// 把当前显示的箱子整箱搬进银行：槽位按同一序号对齐，只搬非空格。
    /// 用户 2026-12-07 定稿：箱子允许有空格；目标银行箱必须整箱为空，没有空箱就直接新建一个。
    /// 两阶段：先写银行并落盘 → 再清游戏箱并写回存档；写存档失败时撤销银行这批格子。
    /// </summary>
    private async Task DepositWholeBoxAsync()
    {
        if (!await CommitBoxDirtyAsync()) return;
        if (_sav is null || _currentBox.Length == 0) return;
        if (_boxIndex < 0)
        {
            await DisplayAlertAsync("整箱存入", "队伍不是箱子，请切到某个箱子再试。", "好");
            return;
        }
        if (_moveMode || _phoneSheetVisible)
        {
            await DisplayAlertAsync("整箱存入", "先结束手上那只的搬运、关掉详情卡再试。", "好");
            return;
        }

        var moves = new List<(int Slot, PKM Pk)>();
        for (int i = 0; i < Math.Min(_currentBox.Length, BankService.SlotsPerBox); i++)
        {
            var pk = _currentBox[i];
            if (pk is null || pk.Species == 0) continue;
            moves.Add((i, pk));
        }
        if (moves.Count == 0)
        {
            await DisplayAlertAsync("整箱存入", $"箱子 {_boxIndex + 1} 是空的，没有可存入的宝可梦。", "好");
            return;
        }

        var bank = BankService.Instance;
        int targetBox  = bank.FindFirstEmptyBox();
        bool needCreate = targetBox < 0;
        int planned    = needCreate ? bank.Boxes.Count : targetBox;
        string targetName = needCreate
            ? $"新建的银行箱 {planned + 1}"
            : $"银行箱 {targetBox + 1}（{bank.Boxes[targetBox].Name}）";

        bool ok = await Controls.ThDialog.ConfirmAsync(this, "整箱存入银行？",
            $"箱子 {_boxIndex + 1} 的 {moves.Count} 只将存入{targetName}。\n\n"
          + "确认后：写入银行并落盘 → 清空箱子这些格并写回存档。\n"
          + "取消后：银行与存档都不做改动。",
            "确认存入", "取消", defaultAccept: true);
        if (!ok) return;

        if (needCreate)
            targetBox = bank.CreateBox($"银行 {bank.Boxes.Count + 1}", persist: false);

        _session.SaveWriteBusy = true;
        bool bankWritten = false;
        try
        {
            // 阶段 1：写银行（目标箱已确认整箱为空），落盘后才动存档
            foreach (var (slot, pk) in moves)
                bank.Deposit(targetBox, slot, pk, persist: false);

            if (!await bank.TrySaveAsync())
                throw new BankSaveFailedException(bank.LastError);
            bankWritten = true;

            // 阶段 2：清空箱子这些格并写回存档（与单只存入同一条 ApplyAndWriteAsync 路径）
            // 1.3.3：写盘前回读校验——落盘字节重新解析后该箱必须为空（不按槽位判定，Gen1/2 重打包会前移）。
            var sourceBox = _boxIndex;
            var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
            {
                foreach (var (slot, _) in moves)
                    s.SetBoxSlotAtIndex(s.BlankPKM, sourceBox, slot);
            }, s => SaveSyncService.CountBoxOccupied(s, sourceBox) == 0);

            if (result is SaveWriteResult.NoUri or SaveWriteResult.StaleUnreadable)
                throw new InvalidOperationException(result == SaveWriteResult.NoUri
                    ? "找不到原存档文件位置，请改用「导出」。"
                    : "存档已被游戏更新且无法解析，请回首页重新加载存档后再试。");

            _sav = _session.ActiveSave ?? _sav;
            LoadBox(_boxIndex);
            RefreshCanvasAfterDialog();

            await DisplayAlertAsync("整箱存入完成",
                $"{moves.Count} 只已存入{targetName}；箱子 {_boxIndex + 1} 已清空并写回存档。", "确定");
        }
        catch (BankSaveFailedException ex)
        {
            // 银行没落盘：存档一字未动，宝可梦仍在箱子里；把新建的箱子和已写入的格子撤回
            RollbackBankBatch(bank, targetBox, moves, needCreate);
            var reason = string.IsNullOrWhiteSpace(ex.Message) ? "" : $"\n\n原因：{ex.Message}";
            await DisplayAlertAsync("整箱存入失败",
                $"bank.json 没能写入磁盘，宝可梦仍留在箱子里，存档没有任何改动。{reason}\n\n请确认手机存储空间充足后重试。",
                "确定");
            RefreshCanvasAfterDialog();
        }
        catch (Exception ex)
        {
            if (bankWritten)
                RollbackBankBatch(bank, targetBox, moves, needCreate);

            LoadBox(_boxIndex);
            await DisplayAlertAsync("整箱存入失败，已回退",
                $"写回存档失败，宝可梦仍留在箱子里，银行未做改动。\n\n{ex.Message}", "确定");
            RefreshCanvasAfterDialog();
        }
        finally
        {
            _session.SaveWriteBusy = false;
        }
    }

    /// <summary>撤销整箱存入时写进银行的那批格子（必要时连新建的空箱一起撤掉）。</summary>
    private static void RollbackBankBatch(BankService bank, int targetBox,
                                          List<(int Slot, PKM Pk)> moves, bool createdBox)
    {
        if (createdBox)
        {
            for (int i = 0; i < BankService.SlotsPerBox; i++)
                bank.ClearSlot(targetBox, i, persist: false);
            bank.RemoveLastBox(persist: false);
        }
        else
        {
            foreach (var (slot, _) in moves)
                bank.ClearSlot(targetBox, slot, persist: false);
        }

        _ = bank.TrySaveAsync();   // 尽力回滚；失败只记诊断，不再静默
    }

    // ──────────────────────────────────────────────
    //  Top panel — follows cursor
    // ──────────────────────────────────────────────

    private void UpdateInfoBar()
    {
        UpdateDualInfo();
        if (_currentBox.Length == 0)
        {
            InfoSpeciesNum.Text = "";
            InfoSpeciesName.Text = "空箱子";
            return;
        }

        var pk = CursorPk;
        if (pk?.Species > 0)
        {
            var name = pk.Species < _strings.specieslist.Length
                ? _strings.specieslist[pk.Species] : pk.Species.ToString();
            InfoSpeciesNum.Text = $"#{pk.Species:000}";
            InfoSpeciesName.Text = _searchMode
                ? name
                : _moveMode
                    ? $"Moving {name}..."
                    : $"{name} · Lv.{pk.CurrentLevel}";
        }
        else
        {
            InfoSpeciesNum.Text = "";
            InfoSpeciesName.Text = _searchMode ? $"{_searchResults.Length} results" : "空位";
        }
    }

    private void UpdateTopPanel()
    {
        if (!_searchMode && _currentBox.Length == 0) return;
        var pk = CursorPk;
        if (pk?.Species > 0)
            ShowPokemonPreview(pk);
        else
            ShowIdlePanel();
    }

    private void ShowPokemonPreview(PKM pk)
    {
        _previewPk = pk;

        var speciesName = pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species] : pk.Species.ToString();
        var natureName = GameLang.GetNatureName(pk, _strings.natures);

        // Name plate
        DetailSpeciesName.Text = speciesName + (pk.IsShiny ? "  ✦" : "");
        DetailLevelNature.Text = $"Lv.{pk.CurrentLevel}  ·  {natureName}";

        // Type badges
        UpdateTypeBadges(pk);

        // Moves
        UpdateMoveRows(pk);

        // Info panel fields
        DetailAbility.Text = pk.Ability >= 0 && pk.Ability < _strings.abilitylist.Length
            ? _strings.abilitylist[pk.Ability] : "—";
        DetailItem.Text = pk.HeldItem > 0 ? GameLang.GetItemName(pk) : "无";
        DetailGender.Text = pk.Gender switch { 0 => "♂ Male", 1 => "♀ Female", _ => "—" };
        DetailBall.Text = pk.Ball > 0 && pk.Ball < _strings.balllist.Length
            ? _strings.balllist[pk.Ball] : "—";

        // Apply current toggle / landscape-cycle state
        if (_isLandscapePhone && TopScreenPanel.IsVisible)
            ApplyLandscapeDetailView();
        else
            ApplyDetailToggle();

        TopIdlePanel.IsVisible     = false;
        TopSelectedPanel.IsVisible = true;

        // Only reload WebView if the species/form/shiny changed (avoid flicker on cursor move)
        int key = (pk.Species << 10) | (pk.Form << 1) | (pk.IsShiny ? 1 : 0);
        if (key != _previewSpecies)
        {
            _previewSpecies = key;
            LoadAnimatedSprite(pk);
        }
        else if (_spriteHasCurrent && Preferences.Default.Get(SettingsPage.KeyAnimated3D, true))
        {
            SpriteWebView.IsVisible = true;
            PreviewCanvas.IsVisible = false;
        }

        PreviewCanvas.InvalidateSurface();
        StartRadarAnimation(GetRadarStats(pk));
    }

    private void ShowIdlePanel()
    {
        _previewPk = null;
        _detailToggled = false; // reset toggle when cursor leaves a Pokémon
        SpriteWebView.IsVisible    = false;
        _spriteHasCurrent          = false;
        PreviewCanvas.IsVisible    = true;
        TopIdlePanel.IsVisible     = true;
        TopSelectedPanel.IsVisible = false;
        if (_isLandscapePhone) LandscapeViewDots.IsVisible = false;
    }

    // ──────────────────────────────────────────────
    //  Phone detail bottom sheet
    // ──────────────────────────────────────────────

    private async Task ShowPhoneDetailSheetAsync(PKM pk)
    {
        _phoneSheetPk = pk;
        _session.LastDetailPk = pk;        // 双屏：箱子/银行互跳后上屏拿它兜底，不留在黑屏
        int seq = ++PhoneSheetSeq;      // 使任何在途的隐藏动画收尾失效

        // 顺序很关键：先定宽（占位高度依赖列宽）→ 填内容 → 排内容（列/行）
        // → 再量竖屏高度（必须在内容填完之后量，否则量到上一只的尺寸）
        ApplySheetSize();
        UpdatePhoneSheetContent(pk);
        ApplySheetContentLayout();
        ApplySheetHeight();
        ResetSheetEditFocus();              // 每次开卡都复位「编辑」焦点
        _sheetRepeat.Stop();
        _sheetScrollTarget = 0;             // 新卡从顶部开始滚
        _ = PhoneSheetScroll.ScrollToAsync(0, 0, false);
        PrefetchCry(pk);   // 后台预取叫声，避免第一次按 R 等网络

        if (Services.BottomScreen.IsRealDual)
        {
            // 双屏 1.4：详情按需打开，铺满上屏（左右 1/2 分栏：左=立绘/名字/详情 2×2，右=招式 2×2 + 能力 6 项），
            // 下屏同步切到动作区（Y 叫声 / X 存入银行 / 放生 / 编辑宝可梦）；不做遮罩/淡入。
            ApplyDualDetailLayout(true);
            Grid.SetRow(PhoneDetailSheet, 0);
            Grid.SetRowSpan(PhoneDetailSheet, 1);
            Grid.SetColumn(PhoneDetailSheet, 0);
            Grid.SetColumnSpan(PhoneDetailSheet, 1);
            PhoneDetailSheet.IsVisible        = true;
            PhoneDetailSheet.InputTransparent = false;
            PhoneSheetScrim.IsVisible         = false;
            PhoneSheetScrim.Opacity           = 0;
            PhoneSheetScrim.InputTransparent  = true;
            PhoneSheetPanel.HorizontalOptions = LayoutOptions.Fill;
            PhoneSheetPanel.VerticalOptions   = LayoutOptions.Fill;
            PhoneSheetPanel.Margin            = new Thickness(4, 4, 4, 4);
            PhoneSheetPanel.Opacity           = 1;
            PhoneSheetPanel.Scale             = 1;
            PhoneSheetPanel.TranslationY      = 0;
            DualDetailTapCatcher.IsVisible    = true;
            _phoneSheetVisible = true;
            PushBottomDetail(pk);
            return;
        }

        PhoneSheetPanel.TranslationY = 0;   // 兜底：清掉历史位移残留
        PhoneDetailSheet.InputTransparent = false;
        PhoneSheetScrim.InputTransparent  = false;

        // 淡入 + 轻微放大（不再从底部上滑）
        PhoneSheetScrim.Opacity = 0;
        PhoneSheetPanel.Opacity = 0;
        PhoneSheetPanel.Scale   = 0.96;
        _phoneSheetVisible = true;          // 动画前就置位，淡入中按返回也能先关卡片

        var fadeIn  = PhoneSheetScrim.FadeToAsync(0.55, 200, Easing.CubicOut);
        var fadePnl = PhoneSheetPanel.FadeToAsync(1, 220, Easing.CubicOut);
        var scaleUp = PhoneSheetPanel.ScaleToAsync(1, 220, Easing.CubicOut);
        await Task.WhenAll(fadeIn, fadePnl, scaleUp);

        if (seq != PhoneSheetSeq) return;   // 期间被隐藏/切换过，收尾交给新的那次
    }

    private async Task HidePhoneDetailSheetAsync()
    {
        if (!_phoneSheetVisible) return;
        if (Services.BottomScreen.IsRealDual)
        {
            // 双屏 1.4：详情必须真正收起（上屏回到 6×5 格子 + 信息条），下屏回控件区
            PhoneSheetSeq++;
            _phoneSheetVisible = false;
            _sheetRepeat.Stop();
            _sheetEditFocused  = false;
            PhoneDetailSheet.InputTransparent = true;
            PhoneDetailSheet.IsVisible        = false;
            DualDetailTapCatcher.IsVisible    = false;
            PhoneSheetPanel.Opacity           = 0;
            PhoneSheetPanel.Scale             = 1;
            PhoneSheetPanel.TranslationY      = 0;
            PhoneSheetScrim.Opacity           = 0;
            PhoneSheetScrim.InputTransparent  = true;
            _phoneSheetPk = null;
            if (BottomScreenState.Kind == BottomKind.Detail)
                PushBottomBox(newSlots: false, refreshInfo: true);
            return;
        }
        int seq = ++PhoneSheetSeq;
        _phoneSheetVisible = false;
        _sheetRepeat.Stop();
        PhoneSheetScrim.InputTransparent = true;
        _sheetEditFocused = false;

        var fadeOut   = PhoneSheetScrim.FadeToAsync(0, 160, Easing.CubicIn);
        var fadePnl   = PhoneSheetPanel.FadeToAsync(0, 160, Easing.CubicIn);
        var scaleDown = PhoneSheetPanel.ScaleToAsync(0.96, 180, Easing.CubicIn);
        await Task.WhenAll(fadeOut, fadePnl, scaleDown);

        if (seq != PhoneSheetSeq) return;   // 期间又打开了新卡片，不要清掉它

        PhoneDetailSheet.InputTransparent = true;
        PhoneSheetPanel.TranslationY = 0;
        PhoneSheetPanel.Scale        = 1;
        _phoneSheetPk = null;
    }

    /// <summary>瞬时隐藏详情卡片（无动画），用于「编辑宝可梦」这类紧接着导航的场景。</summary>
    private void HidePhoneDetailSheetImmediate()
    {
        PhoneSheetSeq++;              // 让在途的淡入/淡出收尾全部失效
        _phoneSheetVisible = false;
        _sheetRepeat.Stop();
        _sheetEditFocused  = false;
        PhoneSheetPanel.Opacity = 0;
        PhoneSheetPanel.Scale   = 1;
        PhoneSheetPanel.TranslationY = 0;
        PhoneSheetScrim.Opacity = 0;
        PhoneDetailSheet.InputTransparent = true;
        PhoneSheetScrim.InputTransparent  = true;
        _phoneSheetPk = null;

        if (Services.BottomScreen.IsRealDual)
        {
            // 双屏 1.4：瞬时收起同样要真正隐藏上屏详情，并把下屏还原成控件区
            PhoneDetailSheet.IsVisible = false;
            DualDetailTapCatcher.IsVisible = false;
            PhoneSheetScrim.IsVisible  = false;
            if (BottomScreenState.Kind == BottomKind.Detail)
                PushBottomBox(newSlots: false, refreshInfo: true);
        }
    }

    /// <summary>
    /// 双屏 1.4 上屏详情左右 1/2 分栏：
    /// 左 1/2 = Header（立绘/属性/名称/等级·性格），在左栏内垂直居中；
    /// 右 1/2 = 招式 2×2 + 能力 6 项 + 详情 2×2（特性/道具/性别/球种），自上而下排布（ScrollView 兜底）。
    /// 上屏只做展示（InputTransparent），动作全部在下屏动作区。单屏时恢复原三块单列布局。
    /// </summary>
    private bool _dualDetailLayout;

    private void ApplyDualDetailLayout(bool on)
    {
        if (on == _dualDetailLayout)
        {
            if (on) ArrangeDualDetailContent();
            return;
        }
        _dualDetailLayout = on;

        if (on)
        {
            // 左右 1/2 对分，中间留分隔余量（ColumnSpacing）；左栏仅 Header 垂直居中，右栏招式+能力+详情自上而下
            PhoneSheetRoot.ColumnDefinitions.Clear();
            PhoneSheetRoot.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            PhoneSheetRoot.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            PhoneSheetRoot.ColumnSpacing = 28;
            PhoneSheetRoot.RowDefinitions.Clear();
            PhoneSheetRoot.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            PhoneSheetRoot.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            Grid.SetColumn(PhoneSheetHeader, 0);
            Grid.SetRow(PhoneSheetHeader, 0);
            Grid.SetRowSpan(PhoneSheetHeader, 2);
            Grid.SetColumnSpan(PhoneSheetHeader, 1);
            PhoneSheetHeader.VerticalOptions = LayoutOptions.Center;
            PhoneSheetHeader.Margin          = new Thickness(0);

            if (PhoneSheetInfoView.Parent is Layout oldParent && !ReferenceEquals(oldParent, PhoneSheetContent))
                oldParent.Remove(PhoneSheetInfoView);
            if (!PhoneSheetContent.Children.Contains(PhoneSheetInfoView))
                PhoneSheetContent.Children.Add(PhoneSheetInfoView);
            PhoneSheetInfoView.VerticalOptions   = LayoutOptions.Start;
            PhoneSheetInfoView.HorizontalOptions = LayoutOptions.Fill;
            PhoneSheetInfoView.Margin            = new Thickness(0);

            Grid.SetColumn(PhoneSheetScroll, 1);
            Grid.SetRow(PhoneSheetScroll, 0);
            Grid.SetRowSpan(PhoneSheetScroll, 2);
            PhoneSheetScroll.VerticalOptions   = LayoutOptions.Fill;
            PhoneSheetScroll.HorizontalOptions = LayoutOptions.Fill;
            PhoneSheetScroll.Margin            = new Thickness(0);

            PhoneSheetEditBtn.IsVisible    = false;
            PhoneSheetActionCol.IsVisible  = false;
            ArrangeDualDetailContent();
        }
        else
        {
            PhoneSheetRoot.ColumnDefinitions.Clear();
            PhoneSheetRoot.ColumnSpacing = 0;
            PhoneSheetRoot.RowDefinitions.Clear();
            PhoneSheetRoot.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            PhoneSheetRoot.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            PhoneSheetRoot.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            Grid.SetColumn(PhoneSheetHeader, 0);
            Grid.SetRow(PhoneSheetHeader, 0);
            Grid.SetRowSpan(PhoneSheetHeader, 1);
            Grid.SetColumnSpan(PhoneSheetHeader, 3);
            PhoneSheetHeader.VerticalOptions = LayoutOptions.Fill;

            if (PhoneSheetInfoView.Parent is Layout p && !ReferenceEquals(p, PhoneSheetContent))
                p.Remove(PhoneSheetInfoView);
            if (!PhoneSheetContent.Children.Contains(PhoneSheetInfoView))
                PhoneSheetContent.Children.Add(PhoneSheetInfoView);
            Grid.SetColumn(PhoneSheetInfoView, 0);
            Grid.SetRow(PhoneSheetInfoView, 2);

            Grid.SetColumn(PhoneSheetScroll, 0);
            Grid.SetRow(PhoneSheetScroll, 1);
            Grid.SetRowSpan(PhoneSheetScroll, 1);
            PhoneSheetScroll.VerticalOptions   = LayoutOptions.Fill;
            PhoneSheetScroll.Margin            = new Thickness(0);
            PhoneSheetInfoView.VerticalOptions = LayoutOptions.Fill;
            PhoneSheetInfoView.Margin          = new Thickness(0);

            PhoneSheetEditBtn.IsVisible    = true;
            PhoneSheetActionCol.IsVisible  = true;
        }
    }

    private void ArrangeDualDetailContent()
    {
        // 右栏自上而下：招式 2×2 → 能力 6 项 → 详情 2×2
        if (PhoneSheetInfoView.Parent is Layout p && !ReferenceEquals(p, PhoneSheetContent))
            p.Remove(PhoneSheetInfoView);
        if (!PhoneSheetContent.Children.Contains(PhoneSheetInfoView))
            PhoneSheetContent.Children.Add(PhoneSheetInfoView);

        PhoneSheetContent.ColumnDefinitions.Clear();
        PhoneSheetContent.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        PhoneSheetContent.RowDefinitions.Clear();
        PhoneSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        PhoneSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        PhoneSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        View[] views = [PhoneSheetMovesView, PhoneSheetStatsView, PhoneSheetInfoView];
        for (int i = 0; i < views.Length; i++)
        {
            Grid.SetColumn(views[i], 0);
            Grid.SetRow(views[i], i);
            views[i].IsVisible = true;
            views[i].VerticalOptions = LayoutOptions.Start;
        }
        PhoneSheetMovesGrid.MinimumHeightRequest = 0;
        _ = PhoneSheetScroll.ScrollToAsync(0, 0, false);
    }

    /// <summary>双屏 1.4：把详情态的动作列表推给下屏（可触屏 + 十字上下 + A 激活）。</summary>
    private void PushBottomDetail(PKM pk)
    {
        if (!Services.BottomScreen.IsRealDual || pk is null) return;

        var speciesName = pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species] : pk.Species.ToString();
        var natureName = GameLang.GetNatureName(pk, _strings.natures);
        string boxName = _boxIndex == -1 ? "队伍"
            : (_sav is IBoxDetailName n && _boxIndex < _sav.BoxCount ? n.GetBoxName(_boxIndex) : $"箱子 {_boxIndex + 1}");

        var actions = new[]
        {
            new BottomDetailAction { Key = "Y", Text = "叫声",       ColorHex = "#60C0FF", OnTap = OnPhoneSheetCry },
            new BottomDetailAction { Key = "X", Text = "存入银行",   ColorHex = "#8FB7FF", OnTap = () => OnPhoneSheetDepositTapped(null, null!) },
            new BottomDetailAction { Key = "-", Text = "放生",       ColorHex = "#FF9AA8", OnTap = () => OnPhoneSheetReleaseTapped(null, null!) },
            new BottomDetailAction { Key = "A", Text = "编辑宝可梦", ColorHex = "#EDF0FF", OnTap = () => _ = EditFromPhoneSheetAsync() },
        };

        var model = new BottomDetailModel
        {
            Title    = $"{speciesName}{(pk.IsShiny ? "  ✦" : "")}  Lv.{pk.CurrentLevel}",
            Subtitle = $"{boxName} · 第 {_cursorSlot + 1} 格 · {natureName}",
            Actions  = actions,
            Cursor   = ResolveDualDetailCursor(actions),
            // 详情态底部徽章：左 L1（上一只） / 中 B（返回） / 右 R1（下一只）
            Hints    = new[]
            {
                new BottomHint { Spec = new HintSpec("L1", HintPalette.AccentSave,   "上一只", () => GamepadRouter.Tap(Android.Views.Keycode.ButtonL1)) },
                new BottomHint { Spec = new HintSpec("B",  HintPalette.AccentCancel, UiText.HintBack, () => GamepadRouter.Tap(KeyMap.CancelKey)) },
                new BottomHint { Spec = new HintSpec("R1", HintPalette.AccentSave,   "下一只", () => GamepadRouter.Tap(Android.Views.Keycode.ButtonR1)) },
            },
        };
        BottomScreenState.ToDetail(model);
    }

    /// <summary>详情动作区当前高亮行；-1 = 还没手动挪过，打开时落到「A」主操作那一项。</summary>
    private int _dualDetailCursor = -1;

    /// <summary>打开详情时的高亮行：没挪过就落「A」键那一项（编辑宝可梦），挪过就保持上次位置。</summary>
    private int ResolveDualDetailCursor(BottomDetailAction[] actions)
    {
        if (_dualDetailCursor >= 0) return Math.Clamp(_dualDetailCursor, 0, actions.Length - 1);
        for (int i = 0; i < actions.Length; i++)
            if (actions[i].Key == "A") return i;
        return 0;
    }

    private void SyncDualDetailCursor()
        => _dualDetailCursor = (BottomScreenState.Payload as BottomDetailModel)?.Cursor ?? _dualDetailCursor;

    /// <summary>双屏详情态 L1/R1：在当前箱子里循环切到上一只 / 下一只非空宝可梦。</summary>
    private void DualDetailStep(int delta)
    {
        if (_currentBox.Length == 0) return;
        int n = _currentBox.Length;
        for (int step = 1; step < n; step++)
        {
            int idx = ((_cursorSlot + delta * step) % n + n) % n;
            var pk = _currentBox[idx];
            if (pk is null || pk.Species == 0) continue;

            _cursorSlot   = idx;
            _selectedSlot = idx;
            _dualDetailCursor = -1;
            UpdateTopPanel();
            UpdateInfoBar();
            BoxCanvas.InvalidateSurface();
            _ = ShowPhoneDetailSheetAsync(pk);
            return;
        }
    }

    private void UpdatePhoneSheetContent(PKM pk)
    {
        var speciesName = pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species] : pk.Species.ToString();
        var natureName = GameLang.GetNatureName(pk, _strings.natures);

        PhoneSheetSpecies.Text    = speciesName + (pk.IsShiny ? "  ✦" : "");
        PhoneSheetLevelNature.Text = $"Lv.{pk.CurrentLevel}  ·  {natureName}";

        // Type badges — update pooled views in-place
        {
            int t1 = GameLang.GetTypeIndex(pk, pk.PersonalInfo.Type1);
            int t2 = GameLang.GetTypeIndex(pk, pk.PersonalInfo.Type2);
            bool dual = t2 != t1;
            ApplyTypeBadge(_phoneTypeBadges[0], t1, visible: true);
            ApplyTypeBadge(_phoneTypeBadges[1], t2, visible: dual);
        }

        // Moves
        var phoneNames = new[] { PhoneMoveName0, PhoneMoveName1, PhoneMoveName2, PhoneMoveName3 };
        var phonePPs   = new[] { PhoneMovePP0, PhoneMovePP1, PhoneMovePP2, PhoneMovePP3 };
        var phoneDots  = new[] { PhoneMoveDot0, PhoneMoveDot1, PhoneMoveDot2, PhoneMoveDot3 };
        var phoneRows  = new[] { PhoneMoveRow0, PhoneMoveRow1, PhoneMoveRow2, PhoneMoveRow3 };
        int[] moves = [pk.Move1, pk.Move2, pk.Move3, pk.Move4];
        int[] pps   = [pk.Move1_PP, pk.Move2_PP, pk.Move3_PP, pk.Move4_PP];
        var ctx = pk.Context;   // 招式属性按宝可梦自身世代取表
        for (int i = 0; i < 4; i++)
        {
            if (moves[i] == 0) { phoneRows[i].IsVisible = false; continue; }
            phoneRows[i].IsVisible = true;
            phoneNames[i].Text = moves[i] < _strings.movelist.Length
                ? _strings.movelist[moves[i]] : $"Move {moves[i]}";
            phonePPs[i].Text = $"PP {pps[i]}";
            var moveTypeName = MoveInfo.GetType((ushort)moves[i], ctx) is var mt && mt < _strings.types.Length
                ? _strings.types[mt] : "Normal";
            if (Theme.TypeColors.Map.TryGetValue(moveTypeName, out var tc))
                phoneDots[i].Fill = new SolidColorBrush(
                    Color.FromUint((uint)((tc.Alpha << 24) | (tc.Red << 16) | (tc.Green << 8) | tc.Blue)));
        }

        // 能力视图 —— 注意 Stat_* 是「队伍区战斗数值」，盒子里的宝可梦恒为 0；
        // 因此这里按 种族值 + IV + EV + 等级 + 性格 现场计算（GetStats 返回 [HP,ATK,DEF,SPE,SPA,SPD]）
        {
            ushort[] st = pk.PartyStatsPresent
                ? [ (ushort)pk.Stat_HPMax, (ushort)pk.Stat_ATK, (ushort)pk.Stat_DEF,
                    (ushort)pk.Stat_SPE, (ushort)pk.Stat_SPA, (ushort)pk.Stat_SPD ]
                : pk.GetStats(pk.PersonalInfo);
            PhoneStatHP.Text  = st[0].ToString();
            PhoneStatATK.Text = st[1].ToString();
            PhoneStatDEF.Text = st[2].ToString();
            PhoneStatSPE.Text = st[3].ToString();
            PhoneStatSPA.Text = st[4].ToString();
            PhoneStatSPD.Text = st[5].ToString();
        }

        // 详情视图
        PhoneInfoAbility.Text = pk.Ability >= 0 && pk.Ability < _strings.abilitylist.Length
            ? _strings.abilitylist[pk.Ability] : "—";
        PhoneInfoItem.Text = GameLang.GetItemName(pk);
        PhoneInfoGender.Text = pk.Gender switch { 0 => "♂ 雄性", 1 => "♀ 雌性", _ => "无性别" };
        PhoneInfoBall.Text = pk.Ball < _strings.balllist.Length
            ? _strings.balllist[pk.Ball] : "—";

        PhoneSheetCanvas.InvalidateSurface();

        // 手机详情卡动图：拿不到就保持静态图，不阻塞内容刷新
        _ = LoadSheetAnimatedSpriteAsync(pk);
    }

    // ──────────────────────────────────────────────
    //  详情卡片尺寸与内容排布
    // ──────────────────────────────────────────────

    /// <summary>卡片宽度：宽 min(屏宽×0.92, 560)（横竖屏相同）。竖屏高度先复位，由 ApplySheetHeight 量出后写回。</summary>
    private void ApplySheetSize()
    {
        if (Services.BottomScreen.IsRealDual)
        {
            // 真双屏：卡片铺满下半屏，由外层 Grid 决定尺寸
            PhoneSheetPanel.WidthRequest         = -1;
            PhoneSheetPanel.HeightRequest        = -1;
            PhoneSheetPanel.MaximumHeightRequest = double.PositiveInfinity;
            PhoneSheetPanel.MinimumHeightRequest = -1;
            _sheetMaxH = 0;
            _sheetCardH = 0;
            return;
        }
        double w = Width  > 0 ? Width  : (Window?.Width  ?? 400);
        double h = Height > 0 ? Height : (Window?.Height ?? 700);
        PhoneSheetPanel.WidthRequest = Math.Min(w * 0.92, 560);
        _sheetMaxH = Math.Min(h * 0.94, 760);

        if (_isLandscapePhone)
        {
            // 横屏：保持 test6 的固定卡片高（用户已验收，勿改）
            PhoneSheetPanel.HeightRequest      = _sheetMaxH;
            PhoneSheetPanel.MaximumHeightRequest = double.PositiveInfinity;   // 必须复位：优先级高于 HeightRequest
            PhoneSheetPanel.MinimumHeightRequest = -1;
            _sheetCardH = _sheetMaxH;
        }
        else
        {
            // 竖屏：先解除一切高度约束，等内容填完再测；测量期间 Maximum 必须为 ∞，否则量出来就是上限
            PhoneSheetPanel.HeightRequest        = -1;
            PhoneSheetPanel.MaximumHeightRequest = double.PositiveInfinity;
            PhoneSheetPanel.MinimumHeightRequest = -1;
            _sheetCardH = 0;
        }
    }

    /// <summary>
    /// 竖屏按内容量高。卡片内部是 Auto,*,Auto 的 Grid，MAUI 在受约束测量时会把 * 行吃满剩余高度
    /// （所以直接让 HeightRequest=-1 会让卡片顶到 0.94 屏上限）。这里显式做一次无约束测量拿内容高度，
    /// clamp 到 [240, min(0.94屏,760)] 后写回 HeightRequest；横屏保持固定高，直接返回。
    /// </summary>
    private void ApplySheetHeight()
    {
        if (_isLandscapePhone) { _sheetCardH = PhoneSheetPanel.HeightRequest; return; }

        double maxH = _sheetMaxH > 0 ? _sheetMaxH : 700;
        double cardW = PhoneSheetPanel.WidthRequest > 0 ? PhoneSheetPanel.WidthRequest : 360;
        double desired = 0;
        try { desired = PhoneSheetPanel.Measure(cardW, double.PositiveInfinity).Height; }
        catch { /* 测量失败走兜底 */ }

        double target = desired > 0 ? Math.Clamp(desired, 240, maxH) : maxH;
        PhoneSheetPanel.HeightRequest = target;
        _sheetCardH = target;
    }

    /// <summary>
    /// 招式块按 4 招式占位：竖屏给招式网格设最小高度，使 1~4 招的卡片高度一致。
    /// 用一行实测行高（空文本时临时填占位字）推 2×2 高度，与招式数和名字长短无关；失败兜底 72dp。
    /// </summary>
    private void ApplyMovesReserveHeight()
    {
        if (_isLandscapePhone)
        {
            PhoneSheetMovesGrid.MinimumHeightRequest = 0;
            return;
        }

        var row   = PhoneMoveRow0;
        var name  = PhoneMoveName0;
        var pp    = PhoneMovePP0;
        bool  savedVis  = row.IsVisible;
        string savedName = name.Text;
        string savedPp   = pp.Text;

        double rowH = -1;
        try
        {
            row.IsVisible = true;
            if (string.IsNullOrEmpty(name.Text)) name.Text = "招式";
            if (string.IsNullOrEmpty(pp.Text))   pp.Text   = "PP 99";

            double colW = ((PhoneSheetPanel.WidthRequest > 0 ? PhoneSheetPanel.WidthRequest : 360) - 32 - 8) / 2;
            if (colW < 60) colW = 60;
            rowH = row.Measure(colW, double.PositiveInfinity).Height;
        }
        catch { /* Measure 偶发失败时走兜底 */ }
        finally
        {
            row.IsVisible = savedVis;
            name.Text     = savedName;
            pp.Text       = savedPp;
        }

        PhoneSheetMovesGrid.MinimumHeightRequest = rowH > 20 ? (rowH * 2 + 6) : 72;
    }

    /// <summary>
    /// 横屏且内容区够高时排三列（招式 | 能力 | 详情），否则单列串联（ScrollView 兜底）。
    /// 内容区高 ≈ 卡片高 - Header(104) - 底栏(44) - 内边距与行距(约 48)。
    /// </summary>
    private void ApplySheetContentLayout()
    {
        if (Services.BottomScreen.IsRealDual)
        {
            // 双屏 1.4：右栏 ScrollView 里依次为招式 + 能力 + 详情，左栏仅 Header 居中
            ArrangeDualDetailContent();
            return;
        }
        double cardH = _sheetCardH > 0 ? _sheetCardH
                     : (PhoneSheetPanel.HeightRequest > 0 ? PhoneSheetPanel.HeightRequest : 400);
        double cardW = PhoneSheetPanel.WidthRequest  > 0 ? PhoneSheetPanel.WidthRequest  : 360;
        double contentH = cardH - 196;
        bool threeCol = _isLandscapePhone && contentH >= 160 && cardW >= 500;

        PhoneSheetContent.ColumnDefinitions.Clear();
        PhoneSheetContent.RowDefinitions.Clear();

        View[] views = [PhoneSheetMovesView, PhoneSheetStatsView, PhoneSheetInfoView];
        for (int i = 0; i < views.Length; i++)
            views[i].IsVisible = true;

        if (threeCol)
        {
            for (int i = 0; i < views.Length; i++)
                PhoneSheetContent.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            PhoneSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            for (int i = 0; i < views.Length; i++)
            {
                Grid.SetColumn(views[i], i);
                Grid.SetRow(views[i], 0);
                views[i].VerticalOptions = LayoutOptions.Fill;
            }
        }
        else
        {
            PhoneSheetContent.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            for (int i = 0; i < views.Length; i++)
                PhoneSheetContent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            for (int i = 0; i < views.Length; i++)
            {
                Grid.SetColumn(views[i], 0);
                Grid.SetRow(views[i], i);
                views[i].VerticalOptions = LayoutOptions.Start;
            }
        }

        ApplyMovesReserveHeight();
        _ = PhoneSheetScroll.ScrollToAsync(0, 0, false);
    }

    private void OnPhoneSheetSpritePaint(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        // 当前有动图在显示时，静态图一律不画：即使 Canvas 因为任何原因还可见，
        // 也不会和 WebView 里的 gif 叠成"重影"。
        if (_sheetStaticSuppressed) return;
        if (_phoneSheetPk is null) return;
        var sprite = _sprites.GetSprite(_phoneSheetPk);
        float aspect = sprite.Width > 0 ? (float)sprite.Width / sprite.Height : 1f;
        float w = e.Info.Width, h = e.Info.Height;
        float drawW, drawH;
        if (w / h <= aspect) { drawW = w; drawH = w / aspect; }
        else                 { drawH = h; drawW = h * aspect; }
        // 底部对齐：小体型站立宝可梦居中会像"悬空"，与动图 WebView 的 align-items:flex-end 保持一致。
        canvas.DrawBitmap(sprite, SKRect.Create((w - drawW) / 2f, h - drawH, drawW, drawH));
    }

    private void OnPhoneSheetScrimTapped(object? sender, TappedEventArgs e) => DeselectSlot();

    /// <summary>双屏 1.4：点击上屏详情卡片不退出（与单屏一致），只吞掉触摸防止穿透到格子；退出走 B / 返回。</summary>
    private void OnDualDetailTapCatcherTapped(object? sender, TappedEventArgs e)
    {
        // 只消费点击，不做任何操作
    }

    // ──────────────────────────────────────────────
    //  详情浮层：方向键滚动 + 「编辑宝可梦」焦点
    //  横屏详情是滚动的，但没有翻页键 → 上/下滚动；滚到底再按下键把焦点落到编辑项，
    //  此时按 A 才进编辑器（A 平时在浮层内不动作，避免边滚边误按直接跳编辑器）。
    // ──────────────────────────────────────────────

    private bool _sheetEditFocused;
    private Brush? _editBtnStrokeDefault;

    /// <summary>详情浮层长按连发：首延迟 320ms，之后每 90ms 滚一屏的 45%。</summary>
    private const int SheetRepeatDelayMs    = 320;
    private const int SheetRepeatIntervalMs = 90;

    /// <summary>
    /// 详情浮层上下滚动。<paramref name="down"/> = true 表示向下。
    /// 返回 false 表示「已经到头」（向下时焦点已落到「编辑宝可梦」，或向上已到顶），连发器据此停止。
    ///
    /// 不用带动画的 ScrollToAsync：连发时间隔 90ms，动画还没走完就被下一条指令打断，
    /// 视口会越拖越落后。步进也用自维护的 _sheetScrollTarget 而不是 ScrollY——动画期间 ScrollY 是旧值。
    /// </summary>
    private bool ScrollPhoneSheet(bool down)
    {
        if (!_phoneSheetVisible) return false;

        double viewport = PhoneSheetScroll.Height;
        double content  = PhoneSheetContent.Height;   // 用内容本身的高度，比 ContentSize 稳
        double max      = Math.Max(0, content - viewport);
        double step     = Math.Max(80, viewport * 0.45);
        double y        = Math.Clamp(_sheetScrollTarget, 0, max);

        if (down)
        {
            if (_sheetEditFocused) return false;                 // 焦点已在编辑项，到底了

            if (y >= max - 0.5)                                  // 已在底部 → 把焦点落到编辑项
            {
                SetSheetEditFocus(true);
                return false;
            }

            double target = Math.Min(max, y + step);
            _sheetScrollTarget = target;
            _ = PhoneSheetScroll.ScrollToAsync(0, target, false);
            if (target >= max - 0.5) SetSheetEditFocus(true);    // 这一下就到底 → 顺手把焦点落到编辑项
            return true;
        }

        if (_sheetEditFocused) SetSheetEditFocus(false);          // 取消焦点后继续上翻，不用按两次
        if (y <= 0.5) return false;

        double up = Math.Max(0, y - step);
        _sheetScrollTarget = up;
        _ = PhoneSheetScroll.ScrollToAsync(0, up, false);
        return true;
    }

    /// <summary>手指滑动详情内容时同步目标值，否则下一次按方向键会从旧位置跳。</summary>
    private void OnPhoneSheetScrolled(object? sender, ScrolledEventArgs e)
    {
        if (!_sheetRepeat.IsRunning) _sheetScrollTarget = e.ScrollY;
    }

    private void SetSheetEditFocus(bool on)
    {
        _sheetEditFocused = on;
        if (on) Haptic();
        if (PhoneSheetEditLabel is not null)
            PhoneSheetEditLabel.Text = on ? "▶ 编辑宝可梦" : "编辑宝可梦";
        if (PhoneSheetEditBtn is not null)
        {
            _editBtnStrokeDefault ??= PhoneSheetEditBtn.Stroke;
            PhoneSheetEditBtn.Stroke = on
                ? new SolidColorBrush(Color.FromArgb("#FFC44D"))
                : _editBtnStrokeDefault;
            PhoneSheetEditBtn.StrokeThickness = on ? 2 : 1;
        }
    }

    private void ResetSheetEditFocus()
    {
        _sheetEditFocused = false;
        if (PhoneSheetEditLabel is not null) PhoneSheetEditLabel.Text = "编辑宝可梦";
        if (PhoneSheetEditBtn is not null)
        {
            _editBtnStrokeDefault ??= PhoneSheetEditBtn.Stroke;
            PhoneSheetEditBtn.Stroke = _editBtnStrokeDefault;
            PhoneSheetEditBtn.StrokeThickness = 1;
        }
    }

    private void OnPhoneSheetEditTapped(object? sender, TappedEventArgs e)
    {
        // 双屏 1.4：进编辑器前先收起详情、下屏回控件区（EditFromPhoneSheetAsync 里 Hide 会推回控件区）
        if (Services.BottomScreen.IsRealDual)
        {
            _ = EditFromPhoneSheetAsync();
            return;
        }

        // 不走淡出：160ms 动画会和紧接着的页面推入抢同一个 UI 线程，观感就是"点了半秒没反应"。
        // 瞬时隐藏卡片 + 清选中态，但**不能**动 _cursorSlot —— OpenEditor 靠它定位格子。
        _selectedSlot = -1;
        BoxCanvas.InvalidateSurface();
        HidePhoneDetailSheetImmediate();
        _ = OpenEditor();
    }

    // ──────────────────────────────────────────────
    //  X toggle: info+radar  ↔  moves+compat
    // ──────────────────────────────────────────────

    private void ToggleDetailView()
    {
        if (_previewPk is null) return;
        _detailToggled = !_detailToggled;
        ApplyDetailToggle();
        if (_detailToggled)
            UpdateCompatPanel(_previewPk);
    }

    private void ApplyDetailToggle()
    {
        // Left column only — moves are always shown in right column
        RadarBorder.IsVisible = !_detailToggled;
        CompatPanel.IsVisible =  _detailToggled;
    }

    /// <summary>
    /// Expand one of the three TopSelectedPanel columns to fill the full left panel
    /// and collapse the other two. Only active in landscape-phone mode.
    /// </summary>
    private void ApplyLandscapeDetailView()
    {
        var cols = TopSelectedPanel.ColumnDefinitions;
        bool isSprite = _landscapeDetailView == 0;
        TypeBadgeRow.IsVisible    = isSprite;
        DetailNameBlock.IsVisible = isSprite;

        switch (_landscapeDetailView)
        {
            case 0: // Sprite — restore whichever canvas was active
                cols[0].Width = new GridLength(0);
                cols[1].Width = GridLength.Star;
                cols[2].Width = new GridLength(0);
                bool use3D = _spriteHasCurrent && Preferences.Default.Get(SettingsPage.KeyAnimated3D, true);
                SpriteWebView.IsVisible = use3D;
                PreviewCanvas.IsVisible = !use3D;
                if (!use3D) PreviewCanvas.InvalidateSurface();
                break;
            case 1: // Moves — hide sprite so it doesn't bleed through
                cols[0].Width = new GridLength(0);
                cols[1].Width = new GridLength(0);
                cols[2].Width = GridLength.Star;
                SpriteWebView.IsVisible = false;
                PreviewCanvas.IsVisible = false;
                break;
            case 2: // Stats — hide sprite, always show radar not compat panel
                cols[0].Width = GridLength.Star;
                cols[1].Width = new GridLength(0);
                cols[2].Width = new GridLength(0);
                SpriteWebView.IsVisible = false;
                PreviewCanvas.IsVisible = false;
                _detailToggled = false;
                ApplyDetailToggle();
                RadarCanvas.InvalidateSurface();
                break;
        }

        // Column width changes don't always force an immediate layout pass on Android.
        // Calling requestLayout() on the native view guarantees the next frame redraws correctly.
#if ANDROID
        (TopSelectedPanel.Handler?.PlatformView as Android.Views.View)?.RequestLayout();
#endif

        LandscapeViewDots.IsVisible = true;
        ViewDot0.Opacity = _landscapeDetailView == 0 ? 1.0 : 0.35;
        ViewDot1.Opacity = _landscapeDetailView == 1 ? 1.0 : 0.35;
        ViewDot2.Opacity = _landscapeDetailView == 2 ? 1.0 : 0.35;
    }

    /// <summary>Restore the original 3-column proportions (used when leaving landscape-phone mode).</summary>
    private void RestoreLandscapeColumns()
    {
        var cols = TopSelectedPanel.ColumnDefinitions;
        cols[0].Width = new GridLength(3.5, GridUnitType.Star);
        cols[1].Width = new GridLength(4.5, GridUnitType.Star);
        cols[2].Width = new GridLength(3.0, GridUnitType.Star);
        LandscapeViewDots.IsVisible = false;
    }

    private void UpdateCompatPanel(PKM pk)
    {
        // Clear existing rows (keep the header label at index 0)
        while (CompatList.Children.Count > 1)
            CompatList.Children.RemoveAt(1);

        var saves = _session.LoadedSaves;
        if (saves.Count == 0)
        {
            CompatList.Children.Add(new Label
            {
                Text = "没有其他已加载的存档",
                FontFamily = "Nunito",
                FontSize = 10,
                TextColor = Color.FromArgb("#88AABBCC"),
            });
            return;
        }

        foreach (var save in saves)
        {
            var status = GetCompatStatus(pk, save);
            var dotColor = status switch
            {
                CompatStatus.Green  => Color.FromArgb("#4ADE80"),
                CompatStatus.Yellow => Color.FromArgb("#FACC15"),
                _                   => Color.FromArgb("#F87171"),
            };
            var statusText = status switch
            {
                CompatStatus.Green  => "直接",
                CompatStatus.Yellow => "转移",
                _                   => "不兼容",
            };

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection(
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto)),
                ColumnSpacing = 6,
            };

            row.Add(new Ellipse
            {
                Fill = new SolidColorBrush(dotColor),
                WidthRequest = 8, HeightRequest = 8,
                VerticalOptions = LayoutOptions.Center,
            }, 0, 0);

            var nameStack = new VerticalStackLayout { Spacing = 0 };
            nameStack.Add(new Label
            {
                Text = save.FileName,
                FontFamily = "NunitoBold",
                FontSize = 11,
                TextColor = Color.FromArgb("#EDF0FF"),
                LineBreakMode = LineBreakMode.TailTruncation,
            });
            nameStack.Add(new Label
            {
                Text = $"{save.Version}  ·  {save.TrainerName}",
                FontFamily = "Nunito",
                FontSize = 9,
                TextColor = Color.FromArgb("#7080A0"),
            });
            row.Add(nameStack, 1, 0);

            row.Add(new Label
            {
                Text = statusText,
                FontFamily = "Nunito",
                FontSize = 9,
                TextColor = dotColor,
                VerticalOptions = LayoutOptions.Center,
            }, 2, 0);

            var rowBorder = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                BackgroundColor = Color.FromArgb("#0D1A33"),
                Stroke = Color.FromArgb("#1A2A44"),
                StrokeThickness = 1,
                Padding = new Thickness(8, 6),
                Content = row,
            };
            CompatList.Children.Add(rowBorder);
        }
    }

    private enum CompatStatus { Green, Yellow, Red }

    private static CompatStatus GetCompatStatus(PKM pk, SaveEntry save)
    {
        // Same format/generation: directly placeable
        if (save.Generation == pk.Format)
            return CompatStatus.Green;

        // Different generation: check forward-transfer path
        if (EntityConverter.IsConvertibleToFormat(pk, (byte)save.Generation))
            return CompatStatus.Yellow;

        return CompatStatus.Red;
    }

    private async Task RunLegalityBadgesAsync(PKM[] snapshot)
    {
        var results = await Task.Run(() =>
            snapshot.Select(pk => pk.Species == 0 ? (bool?)null
                                                   : (bool?)new PKHeX.Core.LegalityAnalysis(pk).Valid)
                    .ToArray());
        _legalityCache = results;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            BoxCanvas.InvalidateSurface();
            // Push the filled cache to the secondary screen — it only received the
            // empty array at LoadBox time and has no other way to learn it was filled.
            _secondary.UpdateBoxGrid(
                _currentBox, _cursorSlot, _selectedSlot,
                _moveMode, _movePk, _moveSourceBox, _moveSourceSlot,
                _boxIndex,
                _boxIndex == -1 ? "队伍"
                    : (_boxIndex < (_sav?.BoxCount ?? 0) && _sav is IBoxDetailName n
                        ? n.GetBoxName(_boxIndex) : $"Box {_boxIndex + 1}"),
                _legalityCache, _showLegalityBadges);
        });
    }

    /// <summary>Mark slot with selected outline (does not change the top panel display).</summary>
    private void SelectSlot(int slot)
    {
        if (_currentBox[slot].Species == 0) return;
        _selectedSlot = slot;
        BoxCanvas.InvalidateSurface();
        if (_isPhone) _ = ShowPhoneDetailSheetAsync(_currentBox[slot]);
        if (!(Services.BottomScreen.IsRealDual && _phoneSheetVisible))
            PushBottomBox(newSlots: false, refreshInfo: true);
    }

    /// <summary>Clear selected outline.</summary>
    private void DeselectSlot()
    {
        _selectedSlot = -1;
        BoxCanvas.InvalidateSurface();
        if (_isPhone && _phoneSheetVisible) _ = HidePhoneDetailSheetAsync();
        PushBottomBox(newSlots: false, refreshInfo: true);
    }

    // ──────────────────────────────────────────────
    //  Navigation
    // ──────────────────────────────────────────────

    private void OnEditClicked(object sender, EventArgs e)     => _ = OpenEditor();
    private void OnDeselectClicked(object sender, EventArgs e) => DeselectSlot();

    private async Task OpenEditor()
    {
        // Always edit the slot the cursor is currently on
        if (_cursorSlot < 0 || _cursorSlot >= _currentBox.Length) return;
        if (_currentBox[_cursorSlot].Species == 0) return;
        if (!await CommitBoxDirtyAsync()) return;

        // 双屏与单屏一致：编辑器整页打开（走 PkmEditorPage）。
        // 1.4.0-testA 曾试过「编辑器只占下屏」，但下屏是独立窗口的 BottomDisplayActivity，
        // 控件不能跨窗口搬；内嵌到 RootGrid 第 2 行时因该行在横屏布局下高度为 0，
        // 表现为点「编辑宝可梦」毫无反应，故回退为整页打开。
        if (_boxIndex == -1)
            await Shell.Current.GoToAsync($"{nameof(PkmEditorPage)}?party=1&slot={_cursorSlot}");
        else
            await Shell.Current.GoToAsync($"{nameof(PkmEditorPage)}?box={_boxIndex}&slot={_cursorSlot}");
    }


    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        => _ = UpdateSearchAsync(e.NewTextValue ?? "");

    private async Task UpdateSearchAsync(string query)
    {
        if (_sav is null) return;
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
        {
            _searchMode = false;
            _searchResults = [];
            _cursorSlot = 0;
            BoxCanvas.InvalidateSurface();
            UpdateInfoBar();                 // 信息条别停在「0 results」
            PushBottomBox(newSlots: true);   // 清空输入=退出过滤，下屏格子要跟着还原
            return;
        }
        _searchMode = true;
        var results = new List<SearchSlot>();
        var sav = _sav;
        await Task.Run(() =>
        {
            for (int b = 0; b < sav.BoxCount; b++)
            {
                var box = sav.GetBoxData(b);
                for (int s = 0; s < box.Length; s++)
                {
                    var pk = box[s];
                    if (pk.Species == 0 || pk.Species >= _strings.specieslist.Length) continue;
                    if (_strings.specieslist[pk.Species].Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                        results.Add(new SearchSlot(b, s, pk));
                }
            }
        });
        _searchResults = [.. results];
        if (_cursorSlot >= _searchResults.Length) _cursorSlot = 0;
        UpdateTopPanel();
        UpdateInfoBar();
        BoxCanvas.InvalidateSurface();
        // 下屏那套格子共用一个过滤结果：过滤变了就得重新推一次快照（否则下屏还画整箱）
        PushBottomBox(newSlots: true);
        await _sprites.PreloadBoxAsync(_searchResults.Select(r => r.Pk).ToArray());
        BoxCanvas.InvalidateSurface();
    }

    private void OnActionOverlayTapped(object sender, TappedEventArgs e) => CloseActionMenu();
    private void OnSaveHintTapped(object sender, TappedEventArgs e)     => OpenActionMenu();

    private async void OnMenuClicked(object sender, EventArgs e)
    {
        if (!await CommitBoxDirtyAsync()) return;
        await Shell.Current.GoToAsync("..");
    }

    private async void OnGiftsClicked(object sender, EventArgs e)
    {
        if (!await CommitBoxDirtyAsync()) return;
        await Shell.Current.GoToAsync(nameof(MysteryGiftDBPage));
    }

    // 2026-12-06：箱子页不再提供进入设置的功能（Select 改为存档切换），入口方法随之删除。

    /// <summary>
    /// 进后台快照的来源：只有箱子确实有未落盘整理、且知道原文件位置时才给快照。
    /// 在 MainActivity.OnStop 里同步调用，因此这里只做内存序列化，不碰 UI。
    /// </summary>
    private PendingSaveJournal.PendingSnapshot? BuildPendingSnapshot()
    {
        if (!_boxDirty || _sav is null) return null;
        if (string.IsNullOrEmpty(_session.ActiveSaveFileUri)) return null;

        try
        {
            return new PendingSaveJournal.PendingSnapshot(
                _session.ActiveSaveFileUri,
                _session.ActiveSaveFileName,
                _session.ActiveSaveFingerprint,
                _sav.Write().ToArray(),
                DateTime.Now);
        }
        catch (Exception ex)
        {
            CrashLog.Write("GamePage.BuildPendingSnapshot", ex);
            return null;
        }
    }

    private static bool _journalConsuming;   // OnResume 与 OnAppearing 可能前后脚触发，只处理一次
    private static long _journalMutedTicks;  // 用户已选「稍后处理」的那份快照，本进程内不再反复弹

    /// <summary>
    /// 消费进后台时留下的整理快照：磁盘没变就静默写回；被游戏更新过就三选一，绝不擅自覆盖。
    /// 取消时保留快照，下次进页面再问。
    /// </summary>
    private async Task ConsumePendingJournalAsync()
    {
        if (_journalConsuming) return;
        if (!PendingSaveJournal.TryReadMeta(out var meta)) return;
        if (_sav is null || meta.Uri != _session.ActiveSaveFileUri) return;   // 不是当前存档：先留着
        // 用户刚说过「稍后处理」，而这批整理还挂在内存里：别再每次都弹
        if (_boxDirty && meta.TimeUtcTicks == _journalMutedTicks) return;

        _journalConsuming = true;
        try
        {
            await ConsumePendingJournalCoreAsync(meta);
        }
        finally
        {
            _journalConsuming = false;
        }
    }

    private async Task ConsumePendingJournalCoreAsync(PendingSaveJournal.Meta meta)
    {
        var snap = PendingSaveJournal.ReadSnapshot(meta);
        if (snap is null)
        {
            PendingSaveJournal.Clear();   // 快照损坏：丢掉，避免每次都问
            return;
        }

        await Task.Delay(250);   // 让回前台后的布局先稳定，再决定要不要弹窗

        if (!await SaveSyncService.IsStaleAsync(_session))
        {
            // 页面实例还活着（dirty 仍为 true）= 只是切后台再切回，静默写回；
            // dirty 为 false = 进程被杀后重开，需要告诉用户整理已恢复。
            await WriteSnapshotBackAsync(snap, meta, announce: !_boxDirty);
            return;
        }

        // 三选一改自绘浮层（原来弹系统 ActionSheet，手柄键落不到上面）：
        // 打开时不落任何行，方向键先落行、A 才执行，B 只关浮层什么都不做。
        int pick = await Controls.ThDialog.ChooseAsync(this,
            "存档已在游戏内更新",
            $"箱内还有未保存的整理（{PendingSaveJournal.TimeOf(meta):HH:mm}）。磁盘上的存档比软件内的新，选一项：",
            new[]
            {
                "取消（稍后再处理）",
                "放弃本次整理，保留游戏进度",
                "用箱内整理覆盖（会丢失游戏进度）",
            });

        if (pick == 2)
        {
            // 用户已经在浮层里做过决定，不再追加提示
            await WriteSnapshotBackAsync(snap, meta, announce: false);
            return;
        }

        if (pick == 1)
        {
            if (await SaveSyncService.ReloadFromDiskAsync(_session))
            {
                _sav = _session.ActiveSave!;
                _boxDirty = false;
                LoadBox(_boxIndex);
                UpdateTopPanel();
                Toast("已放弃本次整理，保留游戏进度");
            }
            PendingSaveJournal.Clear();
            return;
        }

        if (pick == 0)
        {
            // 取消：快照与 dirty 都保留，等用户主动写盘；同一份快照本进程内不再追问
            _journalMutedTicks = meta.TimeUtcTicks;
        }
        // pick == -1（B / 点遮罩关浮层）：什么都不做，快照继续留着，下次进页面再问
    }

    /// <summary>
    /// 静默写回失败：记进会话状态，回首页时补一次提示。
    /// 离页/切后台这条路径本身不允许弹窗（用户可能看不到），所以只记录，不在这里提示。
    /// </summary>
    private void NoteSilentWriteFailure(Exception ex)
    {
        var why = (ex.Message ?? string.Empty).Split('\n')[0].Trim();
        if (why.Length > 80) why = why[..80];
        SessionState.LastWriteFailure = string.IsNullOrEmpty(why)
            ? _session.ActiveSaveFileName
            : $"{_session.ActiveSaveFileName} · {why}";
    }

    /// <summary>
    /// 把快照整份写回磁盘（先备份磁盘现状）。写失败保留快照与 dirty，等下次机会，不当成功。
    /// <paramref name="announce"/> 只在「进程被杀后重开」时为 true：
    /// 那时用户看不到整理是怎么回来的，需要告知；切后台再切回是自己的整理原样保住，不打扰。
    /// </summary>
    private async Task WriteSnapshotBackAsync(byte[] snap, PendingSaveJournal.Meta meta, bool announce)
    {
        try
        {
            var disk = await SaveSyncService.ReadDiskBytesAsync(_session);
            if (disk is not null)
                await Task.Run(() => SaveBackupService.Backup(
                    _session.ActiveSaveFileUri, _session.ActiveSaveFileName, disk));

            await new FileService().WriteBackAsync(snap, _session.ActiveSaveFileUri);
            PendingSaveJournal.Clear();

            if (_boxDirty && _sav is not null)
            {
                // 同一页面实例：内存就是快照这一刻的内容，只需把基线指纹同步过来，不重载打乱光标
                _session.ActiveSaveFingerprint = SaveSyncService.ContentFingerprint(_sav);
                _boxDirty = false;
            }
            else if (await SaveSyncService.ReloadFromDiskAsync(_session))
            {
                // 进程被杀后重启：内存里没有整理，必须按磁盘（含快照）重载
                _sav = _session.ActiveSave!;
                LoadBox(_boxIndex);
                UpdateTopPanel();
            }

            if (announce)
                Toast("已恢复上次退出前的箱内整理");
            else
                DiagLog.Add("[JOURNAL] silent restore ok");
        }
        catch (Exception ex)
        {
            CrashLog.Write("GamePage.WriteSnapshotBackAsync", ex);
            NoteSilentWriteFailure(ex);
            // 保留快照：下次进页面还能再试，绝不当作已保存
        }
    }

    /// <summary>
    /// 离页兜底（不可交互）：磁盘没被改动时静默写回；被改动过就停手，交给 journal 与下次进页面。
    /// 页面消失这条路径绝不允许弹窗。
    /// </summary>
    private async Task CommitBoxDirtySilentAsync()
    {
        if (!_boxDirty) return;
        try
        {
            if (await SaveSyncService.IsStaleAsync(_session))
            {
                DiagLog.Add("[BOX] disappearing: disk changed, keep journal");
                return;
            }

            if (await WriteSaveSilentAsync())
            {
                _boxDirty = false;
                // 已经落盘，快照使命结束：清掉，免得下次进箱子页又当作「待恢复」弹提示
                PendingSaveJournal.Clear();
                DiagLog.Add("[BOX] disappearing: silent write ok");
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("GamePage.CommitBoxDirtySilentAsync", ex);
            NoteSilentWriteFailure(ex);
        }
    }

    /// <summary>
    /// 不弹窗的整份写回（先备份磁盘现状）。写之前再核对一次基线，变了就放弃写入。
    /// 返回是否真的写入了文件。
    /// </summary>
    private async Task<bool> WriteSaveSilentAsync()
    {
        if (_sav is null) return false;
        if (string.IsNullOrEmpty(_session.ActiveSaveFileUri)) return false;

        var disk = await SaveSyncService.ReadDiskBytesAsync(_session);
        if (disk is not null && _session.ActiveSaveFingerprint.Length > 0
            && !SaveSyncService.MatchesBaseline(disk, _session.ActiveSaveFingerprint))
            return false;   // 两次判定之间磁盘又变了：宁可不写，也不在不可见路径覆盖游戏进度

        if (disk is not null)
            await Task.Run(() => SaveBackupService.Backup(
                _session.ActiveSaveFileUri, _session.ActiveSaveFileName, disk));

        var bytes = _sav.Write().ToArray();
        await new FileService().WriteBackAsync(bytes, _session.ActiveSaveFileUri);
        SaveSyncService.RefreshGen12Layout(_sav);
        _session.ActiveSaveFingerprint = SaveSyncService.ContentFingerprint(_sav);
        return true;
    }

    /// <summary>
    /// 箱内整理的改动只活在内存里，离开页面 / 页面内写盘前先把它整份写回并做冲突确认。
    /// 返回 false 表示未落盘（写盘失败 / 用户取消 / 选择重新加载），调用方应中止当前操作。
    /// </summary>
    private async Task<bool> CommitBoxDirtyAsync()
    {
        if (!_boxDirty) return true;
        try
        {
            bool ok = await WriteSaveGuardedAsync(announce: false);
            if (ok) _boxDirty = false;
            return ok;
        }
        catch
        {
            return false;   // 系统返回兜底时页面可能已卸载，失败静默、不阻断
        }
    }

    /// <summary>
    /// 带冲突保护的整份写回：磁盘存档若已被游戏更新，先让用户选择，绝不在用户不知情时覆盖游戏进度。
    /// 返回 true 表示确实写入了文件。
    /// </summary>
    private async Task<bool> WriteSaveGuardedAsync(bool announce)
    {
        if (_sav is null) return false;
        if (string.IsNullOrEmpty(_session.ActiveSaveFileUri))
        {
            await DisplayAlertAsync("保存失败", "找不到原文件位置，请改用「导出存档」。", "确定");
            return false;
        }
        try
        {
            // 写回前先判断磁盘存档是否比内存新（玩家可能刚在游戏里存过档）
            if (await SaveSyncService.IsStaleAsync(_session))
            {
                // 三选一改自绘浮层（原来弹系统 ActionSheet）：打开时不落任何行，B 只关浮层不写盘
                int pick = await Controls.ThDialog.ChooseAsync(this,
                    "存档已在游戏内更新",
                    "磁盘上的存档比软件内的新，选一项：",
                    new[]
                    {
                        "取消",
                        "强制覆盖（会丢失游戏进度）",
                        "重新加载最新存档",
                    });

                if (pick == 2)
                {
                    if (await SaveSyncService.ReloadFromDiskAsync(_session))
                    {
                        _sav = _session.ActiveSave!;
                        LoadBox(_boxIndex);
                        UpdateTopPanel();
                        await DisplayAlertAsync("已重新加载", "已读取磁盘上的最新存档，软件内未保存的改动已放弃。", "确定");
                    }
                    else
                    {
                        await DisplayAlertAsync("重新加载失败", "磁盘上的存档无法解析，未做任何写入。", "确定");
                    }
                    return false;
                }

                if (pick != 1)
                    return false;   // 取消 / B 关浮层：都没写盘
            }

            await SaveSyncService.ForceWriteAsync(_session);
            if (announce)
                await DisplayAlertAsync("已保存", $"已写回 {_session.ActiveSaveFileName}。", "确定");
            else
                Toast("已写回存档文件");
            return true;
        }
        catch (Exception ex)
        {
            // 权限问题正常情况下由 FileService 给出可直接照做的中文原因；
            // 只有探测通过、真正写入时才被系统拒绝的兜底情况，才需要替换掉系统英文原文。
            string msg = ex.Message;
#if ANDROID
            if (ex is Java.Lang.SecurityException)
                msg = "系统拒绝了这次写入。请到「文件夹管理」重新添加这张存档（或改用「添加文件夹」），"
                    + "并确认首页顶部「所有文件访问」已授权。\n\n" + ex.Message;
#endif
            await DisplayAlertAsync("保存失败", msg, "确定");
            return false;
        }
    }

    /// <summary>短暂的轻提示，不打断操作。</summary>
    private void Toast(string text)
    {
#if ANDROID
        Android.Widget.Toast.MakeText(Android.App.Application.Context, text,
            Android.Widget.ToastLength.Short)?.Show();
#endif
    }

    /// <summary>进入箱子页时检查磁盘存档是否已被游戏更新，提示一次重新加载。</summary>
    private async Task CheckStaleOnEnterAsync()
    {
        if (_sav is null) return;
        if (string.IsNullOrEmpty(_session.ActiveSaveFingerprint)) return;

        var disk = await SaveSyncService.ReadDiskBytesAsync(_session);
        if (disk is null) return;

        var fp = SaveSyncService.Fingerprint(disk);
        if (fp == _session.ActiveSaveFingerprint) return;
        // 1.3.3：只有 Gen1/2 存档需要内容比对。它们把箱数据整块重打包（非空项前移、空槽清零），
        // 游戏写出的原始文件字节与软件规范化后的字节不同，却是同一份存档；直接比原始字节必然误报。
        // Gen3~9 槽位固定、原位写回，原始字节与内容指纹一致，保持原判定不变。
        if (_sav.Generation is 1 or 2 && SaveSyncService.MatchesBaseline(disk, _session.ActiveSaveFingerprint)) return;
        if (_session.PromptedStaleFingerprint == fp) return;
        _session.PromptedStaleFingerprint = fp;

        bool reload = await Controls.ThDialog.ConfirmAsync(this, "存档已被更新",
            "磁盘上的存档比软件里加载的更新（可能是你在游戏里保存过）。\n\n是否重新加载最新进度？\n\n"
            + "先不重新加载也可以继续操作：之后的存入 / 取出只会把「这一格」的改动合并到最新存档上，不会覆盖你在游戏里的进度。",
            "重新加载", "稍后");

        if (!reload) return;

        if (await SaveSyncService.ReloadFromDiskAsync(_session))
        {
            _sav = _session.ActiveSave!;
            LoadBox(_boxIndex);
            UpdateTopPanel();
        }
        else
        {
            await DisplayAlertAsync("重新加载失败", "磁盘上的存档无法解析，仍使用软件内已加载的版本。", "确定");
        }
    }

    private async void OnExportClicked(object sender, EventArgs e)
    {
        if (_sav is null) return;
        try
        {
            var data = _sav.Write().ToArray();
            await new FileService().ExportFileAsync(data, _session.ActiveSaveFileName);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("导出失败", ex.Message, "确定");
        }
    }
}
