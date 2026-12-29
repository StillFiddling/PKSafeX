using System.Diagnostics;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Networking;
using PKHeX.Core;
using PKHeX.Mobile.Controls;
using PKHeX.Mobile.Services;
using SkiaSharp;
using SkiaSharp.Views.Maui;

namespace PKHeX.Mobile.Pages;

public partial class DexPage : ContentPage
{
    /// <summary>图鉴列数：竖屏 4 列、横屏 6 列，在 OnDexPaint 里按视口方向切换。</summary>
    private int _columns = 4;
    private const int TotalSpecies = DexService.MaxSpecies;
    private int TotalRows => (TotalSpecies + _columns - 1) / _columns; // 竖屏 257 / 横屏 171

    private readonly ISecondaryDisplay        _secondary;
    private readonly SessionState             _session;
    private readonly DexService               _dex;
    private readonly FileSystemSpriteRenderer _renderer = new();
    private readonly GameStrings              _strings  = GameLang.Strings;

    // 图鉴页自己持有的存档视图：不从首页 ActiveSave 实时跟随，只在首次进入时取一次。
    private SaveFile?    _viewSav;
    private string?      _viewUri;   // 图鉴正在查看的存档 Uri（浮层据此标「当前」）
    private DexProgress? _progress;
    private bool         _initialized;

    // 存档选择浮层：2026-12-06 起与箱子页/银行页共用同一个居中浮层（SaveSwitcherSheet），
    // 相同外观、相同键位（十字选、A 切换、B 关闭、长按连滚）。图鉴只切换「查看的存档」。
    private SaveSwitcherSheet? _saveSwitcher;
    private readonly Services.KeyRepeater _saveRepeat = new();
    private readonly Func<bool>       _backHandler;

    // Pre-created PKM instances per species for sprite lookups (avoids per-frame alloc).
    // PID=16 ensures non-shiny (XOR of TID/SID/PID words = 16, which is >= shiny threshold).
    private static readonly PK9[] _speciesPks =
        Enumerable.Range(1, TotalSpecies)
            .Select(i => new PK9 { Species = (ushort)i, PID = 16 })
            .ToArray();

    // Type data indexed [1..1025] — 按查看存档的世代取个人表：
    // 初代/二代用各自的表（原始编号经 Bird/空槽转换），其余用 SV 表。
    private (int t1, int t2)[]? _typeDataCache;
    private byte _typeDataGen;
    private (int t1, int t2)[] TypeData
    {
        get
        {
            byte gen = _viewSav?.Generation ?? 9;
            if (_typeDataCache is null || _typeDataGen != gen)
            {
                _typeDataGen = gen;
                _typeDataCache = BuildTypeData(gen);
            }
            return _typeDataCache;
        }
    }

    private static readonly string[] _typeNames =
    [
        "一般","格斗","飞行","毒","地面","岩石",
        "虫","幽灵","钢","火","水","草",
        "电","超能力","冰","龙","恶","妖精","星晶","???",
    ];

    private static readonly Color[] _typePillColors =
    [
        Color.FromArgb("#A8A878"), // Normal
        Color.FromArgb("#C03028"), // Fighting
        Color.FromArgb("#A890F0"), // Flying
        Color.FromArgb("#A040A0"), // Poison
        Color.FromArgb("#E0C068"), // Ground
        Color.FromArgb("#B8A038"), // Rock
        Color.FromArgb("#A8B820"), // Bug
        Color.FromArgb("#705898"), // Ghost
        Color.FromArgb("#B8B8D0"), // Steel
        Color.FromArgb("#F08030"), // Fire
        Color.FromArgb("#6890F0"), // Water
        Color.FromArgb("#78C850"), // Grass
        Color.FromArgb("#F8D030"), // Electric
        Color.FromArgb("#F85888"), // Psychic
        Color.FromArgb("#98D8D8"), // Ice
        Color.FromArgb("#7038F8"), // Dragon
        Color.FromArgb("#705848"), // Dark
        Color.FromArgb("#EE99AC"), // Fairy
        Color.FromArgb("#40B5A5"), // Stellar
        Color.FromArgb("#68A090"), // ???
    ];

    // Virtual scroll state
    private float _scrollOffsetPx;
    private int   _cursorSlot; // 0-based; species = _cursorSlot + 1

    // 转屏锚定：列数一变，同一个像素偏移对应的行号就完全不同（4 列 257 行 / 7 列 147 行），
    // 而 4 和 7 不是倍数，"左上角同一只"根本做不到（每次必差 0~6 只，来回转还会越转越前）。
    // 所以锚的是"视口顶边对应的物种坐标"（带小数），它是绘制变换 y=pad+row×行高−offset 的精确逆：
    // 同列数下往返恒等，换列数也不会整行整行地丢。
    private float _anchorSpeciesF = -1f;  // 顶边物种坐标（1-based，可带小数）；-1 = 没挂锚
    private bool  _anchorAtTop;           // 转屏前正贴顶：转完钉回 0，别让 pad 换算把首行切掉一角
    private bool  _pendingAnchor;         // 还有一次锚定没落下去
    private bool  _awaitLayout;           // 右栏布局已排队、还没应用：这期间量到的尺寸都不可信
    private int   _stableFrames;          // 画布尺寸连续几帧没变（右栏出现会量到两次不同宽高）
    private int   _lastPaintW, _lastPaintH;

    // Cached layout (set on first paint)
    private float _slotSize;
    private float _rowHeight;
    private float _viewWidthPx;
    private float _viewHeightPx;
    private float _canvasTotalHeight;

    // SkiaSharp type colors — parallel to _typePillColors, used for card tinting
    private static readonly SKColor[] _typeSkColors =
        _typePillColors.Select(c => new SKColor(
            (byte)(c.Red   * 255),
            (byte)(c.Green * 255),
            (byte)(c.Blue  * 255))).ToArray();

    // Silhouette color filter matrix (keeps alpha, zeroes RGB)
    private static readonly float[] _silhouetteMatrix =
        [0,0,0,0,0, 0,0,0,0,0, 0,0,0,0,0, 0,0,0,1,0];

    // "见到未捕获"用的去饱和矩阵（保留 25% 色彩，轮廓可辨）
    private static readonly float[] _seenMatrix = BuildSaturationMatrix(0.25f);

    private static float[] BuildSaturationMatrix(float s)
    {
        const float lumR = 0.2126f, lumG = 0.7152f, lumB = 0.0722f;
        float r = lumR * (1 - s), g = lumG * (1 - s), b = lumB * (1 - s);
        return
        [
            r + s, g,     b,     0, 0,
            r,     g + s, b,     0, 0,
            r,     g,     b + s, 0, 0,
            0,     0,     0,     1, 0,
        ];
    }

    // Pan state
    private float _panStartOffset;

    // Fling（抬手后的惯性滚动）：PanGestureRecognizer 只给位移、不给速度，自己在 Running 里采样估速度。
    // 曲线照 Android OverScroller 的 SplineOverScroller 走：位移是"抬手后经过时间"的纯函数，
    // 掉帧只会少画帧，不会像指数衰减那样把位移吃掉。
    private const float FlingMinStart    = 800f;   // 抬手速度低于此值不启动（px/s）
    private const int   FlingCapRows     = 20;     // 最高限定：一次最多滑 20 行（超了抬摩擦压缩）
    private const float FlingFriction    = 0.015f; // ViewConfiguration.getScrollFriction() 的默认值
    private const float FlingInflection  = 0.35f;  // OverScroller 的 INFLEXION
    private const float FlingMaxDpSpeed  = 8000f;  // ViewConfiguration.getScaledMaximumFlingVelocity()（dp/s）
    private const int   FlingWarmMaxRows = 20;     // 预判预热上限（HOME 内存 LRU 已放宽到 200 条）
    private static readonly float FlingDecelRate = (float)(Math.Log(0.78) / Math.Log(0.9)); // ≈2.3582
    private static float[]? _flingSplinePos;       // 101 点位置表（与 AOSP 同款，首次用时构建）

    private readonly List<(long Ticks, float Offset)> _panSamples = [];
    private IDispatcherTimer?        _flingTimer;
    private float                    _flingVelocity;    // 非 0 = 正在甩；同时是本次抬手初速
    private float                    _flingTotalPx;     // 本次总位移（带符号，正 = 往下滚）
    private float                    _flingDurationMs;  // 本次时长（ms）
    private long                     _flingStartTicks;  // 本次抬手时刻
    private float                    _flingStartOffset; // 本次起点偏移
    private CancellationTokenSource? _flingWarmCts;

    // 停手后补一次回收：LRU 淘汰只摘引用不 Dispose（见 HomeSpriteCacheService.MemPut 注释），
    // 被淘汰的 256KB 位图要等 finalize 才还给 native 堆。实机连甩 40 秒后 native 堆 +250MB
    // 且停手后不再分配、GC 不跑，会一直挂着；所以在"滚动彻底停下"之后补一次全量回收。
    private CancellationTokenSource? _gcCts;
    private const int GcIdleDelayMs = 1200;

    // 图鉴专用精灵缓存（B′）：有容量上限的 LRU，淘汰即 Dispose，全部在主线程释放。
    // 为什么不用全局 LRU：HomeSpriteCacheService.MemPut 淘汰只摘引用不 Dispose（怕别的页面
    // 跨线程读到已释放位图），滑行时每秒淘汰几十张，被淘汰的 256KB 位图要等 finalize 才还
    // native 内存（实测连甩 40 秒堆出 300MB+，停手后不分配、GC 不跑就一直挂着）。
    // 这个缓存只属于图鉴：只有图鉴绘制线程读，淘汰/清空都在主线程 Dispose，所以安全；
    // 而且解码成果跨甩复用——不会像"每次滑行开一个池"那样刚囤满就整批扔掉、下一甩还得重解。
    private readonly Dictionary<(ushort Species, byte Form, bool Shiny),
                                LinkedListNode<((ushort Species, byte Form, bool Shiny) Key, SKBitmap Bmp)>>
        _dexCacheIndex = [];
    private readonly LinkedList<((ushort Species, byte Form, bool Shiny) Key, SKBitmap Bmp)> _dexCacheOrder = [];
    private readonly List<SKBitmap> _dexCacheTrash = [];   // 已淘汰待释放：锁内只入队，主线程统一 Dispose
    private readonly object _dexCacheLock = new();
    private const int DexCacheCap = 200;                   // 200×256KB≈50MB，约覆盖 40 行（竖屏 4 列）

    public DexPage(ISecondaryDisplay secondary, DexService dex, SessionState session)
    {
        _secondary = secondary;
        _dex       = dex;
        _session   = session;
        InitializeComponent();

        // 右栏存档 chip 与礼物页共用同一个控件，点击弹同一个存档浮层
        RailSaveChip.Tapped += (_, _) => OpenSaveSwitcher();
        // 顶部存档 chip 同控件同行为
        TopSaveChip.Tapped  += (_, _) => OpenSaveSwitcher();

        // 右栏出现/收起会让画布尺寸在转屏后再次变化，此时上一帧算的锚点已对应错误几何
        DexCanvas.SizeChanged += OnCanvasSizeChanged;

        _backHandler = () =>
        {
            if (_saveSwitcher is not { IsOpen: true }) return false;
            _saveRepeat.Stop();
            _ = _saveSwitcher.HideAsync();
            return true;
        };
    }

    // ── Lifecycle ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 真双屏（副屏窗口开着）：主窗口只放图鉴网格铺满，右栏整块归副屏窗口的下屏页。
    /// </summary>
    private void ApplyDexRealDualLayout()
    {
        ApplyRailTwoColumn(false);
        // 方向记为「横屏」：画布绘制里发现方向和记录不一致会再排一次，
        // 那样会把右栏重新放回主窗口（真双屏时它属于副屏）。
        _landscape = true;
        ApplyOrientationLayout(true);                        // 上屏按横屏整页铺满（右栏由它按真双屏藏掉）
    }

    /// <summary>
    /// 右栏两列排布（双屏下屏用）。1.4.0 定稿：
    /// 左列 = 图鉴标题（顶）+ 存档 chip（底，紧贴按键提示上方）；
    /// 右列 = 物种名字/编号/捕捉状态（顶，与「图鉴」同一水平线）+ 属性（贴底）+ 上下撑满。
    /// 关掉双屏时恢复原单列，不影响原来的横屏窄栏。
    /// </summary>
    private void ApplyRailTwoColumn(bool dual)
    {
        if (RailGrid.ColumnDefinitions.Count < 2) return;

        // 双屏：左列吃剩余（标题 + 底部存档 chip），右列固定 112 = 物种信息块（原来吃满半屏，太宽）
        RailGrid.ColumnDefinitions[0].Width = GridLength.Star;
        RailGrid.ColumnDefinitions[1].Width = dual ? new GridLength(112) : new GridLength(0);

        // 双屏：chip 宽度严格按文字走（Auto 列 + Start），不再被拉满列宽
        RailSaveChip.HorizontalOptions = dual ? LayoutOptions.Start : LayoutOptions.Fill;

        // 字号统一：下屏右栏原生 dp 显示，与上屏整页等比缩放后的视觉字号对齐，避免上下屏字差 1.5~2 倍。
        // 1.4.0 基准统一（814 → 640）后，上屏内容的缩放比放大了 814/640 ≈ 1.272 倍，
        // 下屏这几个定稿值同比跟进，保持原来上下屏的字号比例不变。横屏单屏一行不动。
        const double RailFontK = 814.0 / 640.0;
        RailTitleLabel.FontSize  = dual ? 7.5 * RailFontK : 16;
        RailCaughtLabel.FontSize = dual ? 4.6 * RailFontK : 10;
        RailDexNote.FontSize     = dual ? 4.1 * RailFontK : 9;
        RailSpeciesName.FontSize = dual ? 6.0 * RailFontK : 13;
        RailSpeciesNum.FontSize  = dual ? 4.6 * RailFontK : 10;
        RailHintLabel.FontSize   = dual ? 7.0 * RailFontK : 8.5;   // 2026-12-15 定稿 7.0，按新基准换算

        // 捕捉状态（见 X · 捕 Y / Z）：双屏时挪进物种块顶部，与名字/编号同一行区；关掉搬回标题块
        MoveCaughtLabel(dual);

        if (dual)
        {
            // 双屏：4 行 = 提示 / 标题 / ★空白 / 存档 chip。必须先清空再重建 —— XAML 是 5 行（Auto,Auto,*,Auto,Auto），
            // 只 Add 不清会把 * 留在第 2 行，chip 永远顶不到底；而且每跑一次布局还会再堆 4 行。
            RailGrid.RowDefinitions.Clear();
            if (RailGrid.RowDefinitions.Count != 4)
            {
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 0 提示
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 1 图鉴标题
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });   // 2 留白，把 chip 顶到底部
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 3 存档 chip
            }

            Grid.SetColumn(RailHintLabel, 0);    Grid.SetColumnSpan(RailHintLabel, 2);
            Grid.SetRow(RailHintLabel, 0);
            RailHintLabel.Margin = new Thickness(0);
            Grid.SetRow(RailTitleBlock, 1);      Grid.SetRowSpan(RailTitleBlock, 1);
            Grid.SetColumn(RailTitleBlock, 0);   Grid.SetColumnSpan(RailTitleBlock, 1);
            RailTitleBlock.VerticalOptions = LayoutOptions.Start;

            // 存档 chip：左列最底（紧贴框底，提示仍在最上方）
            Grid.SetRow(RailSaveChip, 3);        Grid.SetRowSpan(RailSaveChip, 1);
            Grid.SetColumn(RailSaveChip, 0);     Grid.SetColumnSpan(RailSaveChip, 1);
            RailSaveChip.Margin = new Thickness(0);
            RailSaveChip.Compact = true;

            // 物种块：右列，锚在右下角（不再从标题行撑到框顶），高度只随文字内容走
            Grid.SetRow(RailSpeciesBlock, 1);    Grid.SetRowSpan(RailSpeciesBlock, 3);
            Grid.SetColumn(RailSpeciesBlock, 1); Grid.SetColumnSpan(RailSpeciesBlock, 1);
            RailSpeciesBlock.VerticalOptions = LayoutOptions.End;
            ApplySpeciesBlockSplit(dual: true);
        }
        else
        {
            // 横屏单屏：还原 XAML 里的 5 行排布，一行不动
            if (RailGrid.RowDefinitions.Count != 5)
            {
                RailGrid.RowDefinitions.Clear();
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                RailGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            Grid.SetRow(RailTitleBlock, 0);      Grid.SetRowSpan(RailTitleBlock, 1);
            Grid.SetColumn(RailTitleBlock, 0);   Grid.SetColumnSpan(RailTitleBlock, 1);
            RailTitleBlock.VerticalOptions = LayoutOptions.Fill;

            Grid.SetRow(RailSaveChip, 1);        Grid.SetRowSpan(RailSaveChip, 1);
            Grid.SetColumn(RailSaveChip, 0);     Grid.SetColumnSpan(RailSaveChip, 1);
            RailSaveChip.Margin = new Thickness(0, 10, 0, 0);
            RailSaveChip.Compact = false;

            Grid.SetRow(RailSpeciesBlock, 3);    Grid.SetRowSpan(RailSpeciesBlock, 1);
            Grid.SetColumn(RailSpeciesBlock, 0); Grid.SetColumnSpan(RailSpeciesBlock, 1);
            RailSpeciesBlock.VerticalOptions = LayoutOptions.Fill;
            ApplySpeciesBlockSplit(dual: false);

            Grid.SetColumn(RailHintLabel, 0);    Grid.SetColumnSpan(RailHintLabel, 1);
            Grid.SetRow(RailHintLabel, 4);
            RailHintLabel.Margin = new Thickness(0, 8, 0, 0);
        }
    }

    /// <summary>
    /// 物种信息块内部排布（1.4.0 定稿，2026-12-15）：
    /// 双屏 = 左右分栏（左：名字 / 编号 / 见·捕统计，右：属性胶囊），行全 Auto，
    ///        整块靠右下角、高度只随文字走，不再「上名字下属性」地撑满框高；
    /// 横屏单屏 = XAML 原样（名字编号在上、属性贴底），一行不动。
    /// </summary>
    private void ApplySpeciesBlockSplit(bool dual)
    {
        if (dual)
        {
            if (RailSpeciesBlock.ColumnDefinitions.Count != 2)
            {
                RailSpeciesBlock.ColumnDefinitions.Clear();
                RailSpeciesBlock.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                RailSpeciesBlock.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            }

            RailSpeciesBlock.RowDefinitions.Clear();
            RailSpeciesBlock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RailSpeciesBlock.ColumnSpacing = 6;
            RailSpeciesBlock.RowSpacing    = 0;

            Grid.SetRow(RailSpeciesTop, 0);   Grid.SetColumn(RailSpeciesTop, 0);
            Grid.SetRow(RailTypePills, 0);    Grid.SetColumn(RailTypePills, 1);
            RailSpeciesTop.VerticalOptions = LayoutOptions.End;
            RailTypePills.VerticalOptions  = LayoutOptions.End;
        }
        else
        {
            RailSpeciesBlock.ColumnDefinitions.Clear();
            RailSpeciesBlock.RowDefinitions.Clear();
            RailSpeciesBlock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 名字/编号
            RailSpeciesBlock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });   // 留白，属性贴底
            RailSpeciesBlock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 属性
            RailSpeciesBlock.ColumnSpacing = 0;
            RailSpeciesBlock.RowSpacing    = 4;

            Grid.SetRow(RailSpeciesTop, 0);   Grid.SetColumn(RailSpeciesTop, 0);
            Grid.SetRow(RailTypePills, 2);    Grid.SetColumn(RailTypePills, 0);
            RailSpeciesTop.VerticalOptions = LayoutOptions.Fill;
            RailTypePills.VerticalOptions  = LayoutOptions.Fill;
        }
    }

    /// <summary>双屏时把「见/捕」统计挪进物种块顶部，退出双屏搬回标题块（原位索引 1）。</summary>
    private void MoveCaughtLabel(bool dual)
    {
        if (dual)
        {
            if (RailCaughtLabel.Parent == RailSpeciesTop) return;
            (RailCaughtLabel.Parent as Layout)?.Remove(RailCaughtLabel);
            RailCaughtLabel.Margin = new Thickness(0, 2, 0, 0);
            RailSpeciesTop.Children.Insert(0, RailCaughtLabel);
        }
        else
        {
            if (RailCaughtLabel.Parent == RailTitleBlock) return;
            (RailCaughtLabel.Parent as Layout)?.Remove(RailCaughtLabel);
            RailCaughtLabel.Margin = new Thickness(0);
            RailTitleBlock.Children.Insert(1, RailCaughtLabel);
        }
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width <= 0 || height <= 0) return;

        // 真双屏：主窗口只放图鉴网格铺满，右栏归副屏窗口的下屏页
        if (Services.BottomScreen.IsRealDual)
        {
            ApplyDexRealDualLayout();
            return;
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        // 真双屏：主窗口只放图鉴网格，右栏归副屏窗口
        if (Services.BottomScreen.IsRealDual)
            ApplyDexRealDualLayout();
#if ANDROID
        GamepadRouter.KeyReceived -= OnGamepadKey;
        GamepadRouter.KeyReceived += OnGamepadKey;
#endif
        BackCoordinator.Unbind(_backHandler);
        BackCoordinator.Bind(_backHandler);

        ThemeService.ThemeChanged -= OnThemeChanged;
        ThemeService.ThemeChanged += OnThemeChanged;

        var t0 = Stopwatch.GetTimestamp();
        DiagLog.Add("[DEX] appear enter");

        if (!_initialized)
        {
            // 首次进入：取一次首页当前存档，之后不再跟随首页切换。
            _initialized = true;
            await UseActiveSaveAsync();
        }
        else
        {
            SyncChip();
            UpdateCaughtLabel();
            UpdateFooter();
            PushDexStats();
            DexCanvas.InvalidateSurface();
        }

        DiagLog.Add($"[DEX] appear done {Ms(t0):F0}ms");

        // 只预热当前可见窗口（视图还没测量时会由首帧绘制再触发一次）。
        // 进页面强制重算一次：从箱子/银行回来时共享内存缓存可能已被换走。
        _preloadLastRow = int.MinValue;
        RequestWindowPreload(allowNetwork: true);

        // 后台把 1025 只慢慢补全（并发 2、不占内存缓存），滚到没看过的号也能有图
        StartBackfill();
    }

    private static double Ms(long startTicks)
        => Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        DiagLog.Add("[DEX] disappear");
        StopFling(requestPreload: false);
        _saveRepeat.Stop();   // 离页别让浮层的连发器继续跑
        ClearDexCache();      // 离开页面：图鉴专用缓存整批释放（主线程）
        try { _dexCts?.Cancel(); } catch { }
        try { _backfillCts?.Cancel(); } catch { }
        BackCoordinator.Unbind(_backHandler);
#if ANDROID
        GamepadRouter.KeyReceived -= OnGamepadKey;
#endif
        ThemeService.ThemeChanged -= OnThemeChanged;
        _secondary.HideDexStats();
    }

    private void OnThemeChanged()
        => MainThread.BeginInvokeOnMainThread(() => DexCanvas.InvalidateSurface());

    // ── Sprite preload (window-driven) ──────────────────────────────────────────

    private CancellationTokenSource? _dexCts;
    private int _preloadFirstRow = int.MinValue;
    private int _preloadLastRow  = int.MinValue;

    /// <summary>当前是否横屏布局（顶/底栏折叠进右栏）。null = 还没测过。</summary>
    private bool? _landscape;

    private CancellationTokenSource? _backfillCts;

    /// <summary>横屏：隐藏顶栏/底栏、显示右栏，画布吃满整屏高度；竖屏反之。</summary>
    private void ApplyOrientationLayout(bool landscape)
    {
        // 真双屏：右栏整块归副屏窗口里的下屏页，主窗口只留图鉴网格（画布吃满整宽）。
        bool railHidden = Services.BottomScreen.IsRealDual;

        // 右侧栏那一列：真双屏压成 0，其它情况按内容自适应
        if (RootGrid.ColumnDefinitions.Count > 1)
            RootGrid.ColumnDefinitions[1].Width = railHidden ? new GridLength(0) : GridLength.Auto;
        StopFling(requestPreload: false); // 转屏时速度/行号语义都变了，惯性作废
        HeaderBar.IsVisible = !landscape;
        FooterBar.IsVisible = !landscape;
        SideRail.IsVisible  = landscape && !railHidden;

        // 横屏画布跨全部三行、只占第一列（真双屏跨两列吃满）；竖屏回到中间一行、跨两列
        Grid.SetRow(DexCanvas, landscape ? 0 : 1);
        Grid.SetRowSpan(DexCanvas, landscape ? 3 : 1);
        Grid.SetColumn(DexCanvas, 0);
        Grid.SetColumnSpan(DexCanvas, landscape && !railHidden ? 1 : 2);

        // 视口尺寸跟着变，预热窗口与滚动位置必须重算
        _preloadFirstRow = _preloadLastRow = int.MinValue;

        // 布局刚改过：此前量到的尺寸全部作废，等新尺寸稳下来再落锚（否则会按错误的行高锚一次）
        _awaitLayout = false;
        if (_anchorSpeciesF >= 0f)
        {
            _pendingAnchor = true;
            _stableFrames  = 0;
            _lastPaintW    = 0;
            _lastPaintH    = 0;
        }
    }

    /// <summary>当前可见行区间（与绘制用的同一套公式）。</summary>
    private (int First, int Last) VisibleRows()
    {
        if (_viewHeightPx <= 0 || _rowHeight <= 0 || _viewWidthPx <= 0)
            return (0, -1);

        float pad = _viewWidthPx * 0.025f;
        int first = Math.Max(0, (int)((_scrollOffsetPx - pad) / _rowHeight));
        int last  = Math.Min(TotalRows - 1, (int)((_scrollOffsetPx + _viewHeightPx) / _rowHeight) + 1);
        return (first, last);
    }

    /// <summary>
    /// 只预热"可见行 ± 1 行"，滚动/光标变化后重新算窗口。
    /// 不再全量预加载 1025 只——那会把共享内存缓存（120 条）冲干净，画出来全是问号。
    /// </summary>
    private void RequestWindowPreload(bool allowNetwork)
    {
        var (first, last) = VisibleRows();
        if (last < first)
            return; // 视图还没测量出来，等首帧绘制后再触发

        int f = Math.Max(0, first - 1);
        int l = Math.Min(TotalRows - 1, last + 1);
        if (f == _preloadFirstRow && l == _preloadLastRow)
            return;

        _preloadFirstRow = f;
        _preloadLastRow  = l;

        _dexCts?.Cancel();
        var cts = new CancellationTokenSource();
        _dexCts = cts;
        _ = PreloadWindowAsync(f, l, allowNetwork, cts.Token);
    }

    private async Task PreloadWindowAsync(int firstRow, int lastRow, bool allowNetwork, CancellationToken ct)
    {
        int firstSpecies = firstRow * _columns + 1;
        int lastSpecies  = Math.Min(TotalSpecies, (lastRow + 1) * _columns);
        if (firstSpecies > lastSpecies)
            return;

        var batch = _speciesPks[(firstSpecies - 1)..lastSpecies].Cast<PKM>().ToArray();

        try
        {
            // 本地优先：磁盘 HOME + 内置图，解码是 CPU 活，丢后台
            await Task.Run(async () => await _renderer.PreloadLocalAsync(batch, ct), ct);
            if (ct.IsCancellationRequested) return;
            MainThread.BeginInvokeOnMainThread(() => DexCanvas.InvalidateSurface());

            // 联网补图只补这个窗口，不再一次拉 1025 张
            if (!allowNetwork) return;
            try { await Task.Run(async () => await _renderer.PreloadBoxAsync(batch), ct); } catch { }
            if (ct.IsCancellationRequested) return;
            MainThread.BeginInvokeOnMainThread(() => DexCanvas.InvalidateSurface());
        }
        catch (OperationCanceledException) { /* 切窗口 / 离开页面，正常结束 */ }
        catch { /* 预热失败不影响浏览，绘制时还有磁盘/内置兜底 */ }
    }

    // ── 后台全量补图（低并发，不抢可见窗口的图） ────────────────────────────────

    /// <summary>
    /// 取网络状态；权限异常时按"有网"处理，让补图自己去失败重试，别整段停掉。
    /// </summary>
    private static bool HasInternet()
    {
        try { return Connectivity.Current.NetworkAccess == NetworkAccess.Internet; }
        catch { return true; }
    }

    private void StartBackfill()    {
        try { _backfillCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _backfillCts = cts;
        _ = BackfillLoopAsync(cts.Token);
    }

    /// <summary>
    /// 从 1 号开始，每 40 只一批、并发 2 地补网络图；只写磁盘不写内存缓存，
    /// 所以不会把当前可见窗口的图从 LRU 里挤掉。离开页面即取消。
    /// </summary>
    private async Task BackfillLoopAsync(CancellationToken ct)
    {
        const int Batch = 40;
        int sinceRepaint = 0;
        int offlineWaits = 0;
        try
        {
            for (int start = 0; start < TotalSpecies; start += Batch)
            {
                if (ct.IsCancellationRequested) return;

                // 断网就别空转：最多等 6 轮（约 30 秒）就收工，重进页面会重新开始
                if (!HasInternet())
                {
                    if (++offlineWaits > 6) return;
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    start -= Batch; // 这一批没做，回到同一批重试
                    continue;
                }
                offlineWaits = 0;

                int count = Math.Min(Batch, TotalSpecies - start);
                var slots = _speciesPks[start..(start + count)]
                    .Where(p => p.Species != 0)
                    .Select(p => ((ushort)p.Species, p.Form, p.IsShiny))
                    .ToArray();
                if (slots.Length > 0)
                {
                    try { await _renderer.PreloadNetworkOnlyAsync(slots, 2, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    catch { /* 单批失败不影响后面 */ }
                }

                if (++sinceRepaint >= 4)
                {
                    sinceRepaint = 0;
                    MainThread.BeginInvokeOnMainThread(() => DexCanvas.InvalidateSurface());
                }

                await Task.Delay(120, ct).ConfigureAwait(false);
            }

            MainThread.BeginInvokeOnMainThread(() => DexCanvas.InvalidateSurface());
        }
        catch (OperationCanceledException) { /* 离开页面 */ }
        catch { /* 补图失败不影响浏览 */ }
    }

    // ── Canvas painting ────────────────────────────────────────────────────────
    private void OnDexPaint(object sender, SKPaintSurfaceEventArgs e)
    {
        FlushDexTrash(); // 上一帧淘汰下来的图在主线程释放，和绘制不并发

        // 列数响应式：横屏 7 列、竖屏 4 列。列数一变，行号语义就变了，
        // 必须让预热窗口失效，并按物种号把左上角那一格重新贴顶，否则会跑偏。
        bool landscape = e.Info.Width > e.Info.Height;
        int wantColumns = landscape ? 7 : 4;
        bool columnsChanged = wantColumns != _columns;
        if (columnsChanged)
        {
            // 顺序要紧：此刻 _viewWidthPx/_viewHeightPx 还是旧值，
            // CaptureRotateAnchor 才能从旧几何里取到"左上角那一格"的物种号
            CaptureRotateAnchor();
            StopFling(requestPreload: false); // 列数变了，预热的行区间和光标行号全部失效
            _columns = wantColumns;
            _preloadFirstRow = _preloadLastRow = int.MinValue;
            _pendingAnchor = true;
            _stableFrames  = 0;
        }

        _viewWidthPx  = e.Info.Width;
        _viewHeightPx = e.Info.Height;

        // 布局切换（顶/底栏 ↔ 右栏）要等这一帧画完再改，避免在绘制里触发重排
        if (_landscape != landscape)
        {
            _landscape = landscape;
            _awaitLayout = true;
            Dispatcher.Dispatch(() => ApplyOrientationLayout(landscape));
        }

        // 尺寸是否又变了：右栏出现前后会量到两次不同的宽高，尺寸没稳之前的锚都会算错
        if (_awaitLayout)
        {
            _lastPaintW   = e.Info.Width;   // 这帧的几何还会被布局推翻，不算数
            _lastPaintH   = e.Info.Height;
            _stableFrames = 0;
        }
        else if (e.Info.Width != _lastPaintW || e.Info.Height != _lastPaintH)
        {
            _lastPaintW = e.Info.Width;
            _lastPaintH = e.Info.Height;
            _stableFrames = 0;
        }
        else if (_stableFrames < 2)
        {
            _stableFrames++;
        }

        // Proportional layout — scales cleanly to any density/screen size
        float pad  = _viewWidthPx * 0.025f;
        float gap  = _viewWidthPx * 0.012f;
        _slotSize  = (_viewWidthPx - 2 * pad - (_columns - 1) * gap) / _columns;
        _rowHeight = _slotSize + gap;
        _canvasTotalHeight = TotalRows * _rowHeight + 2 * pad;

        // 总高度变了（转屏），先把滚动位置夹回合法区间
        SetScrollOffset(_scrollOffsetPx);

        // 尺寸稳定后再锚，只锚一次：连锚多帧会让画面连跳几下
        if (_pendingAnchor)
        {
            if (_stableFrames >= 1)
            {
                AnchorSpeciesToTop(_anchorSpeciesF);
                _anchorSpeciesF = -1f;
                _pendingAnchor = false;
                SchedulePostRotateNetPreload();
            }
            else
            {
                // 这一帧的几何还会被下一次布局推翻，锚了也白锚；补一帧，保证还有机会落锚
                Dispatcher.Dispatch(() => DexCanvas.InvalidateSurface());
            }
        }

        var canvas = e.Surface.Canvas;
        canvas.Clear(ThemeService.PageBg);

        // 构建还没回来时只铺底色，避免空引用
        if (_progress is null) return;

        // Only render visible rows (virtual scroll)
        int firstRow = Math.Max(0, (int)((_scrollOffsetPx - pad) / _rowHeight));
        int lastRow  = Math.Min(TotalRows - 1, (int)((_scrollOffsetPx + _viewHeightPx) / _rowHeight) + 1);

        // 视图尺寸刚测量出来（或上次预热窗口还没建立）：按当前窗口触发一次预热
        if (_preloadLastRow == int.MinValue)
            RequestWindowPreload(allowNetwork: true);

        for (int row = firstRow; row <= lastRow; row++)
        {
            for (int col = 0; col < _columns; col++)
            {
                int slot = row * _columns + col;
                if (slot >= TotalSpecies) break;

                float x = pad + col * (_slotSize + gap);
                float y = pad + row * _rowHeight - _scrollOffsetPx;
                DrawSlot(canvas, SKRect.Create(x, y, _slotSize, _slotSize), (ushort)(slot + 1), slot == _cursorSlot);
            }
        }
    }

    private void DrawSlot(SKCanvas canvas, SKRect rect, ushort species, bool isCursor)
    {
        var state = DexService.StateOf(_progress, species);

        // 超出本作图鉴范围：只留一颗灰点，避免玩家以为是"没看到"
        if (state == DexState.OutOfScope)
        {
            using var outBorder = new SKPaint
            {
                Color       = new SKColor(120, 120, 120, 18),
                Style       = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                IsAntialias = true,
            };
            canvas.DrawRoundRect(rect, 8, 8, outBorder);
            using var dot = new SKPaint { Color = new SKColor(140, 140, 140, 38), IsAntialias = true };
            canvas.DrawCircle(rect.MidX, rect.MidY, Math.Max(2f, _slotSize * 0.02f), dot);
            return;
        }

        var (t1, _)   = TypeData[species];

        SKColor typeColor = (state == DexState.Caught && t1 < _typeSkColors.Length)
            ? _typeSkColors[t1]
            : new SKColor(120, 120, 120);

        // Background — type-tinted for caught, faint for seen/unseen
        byte bgAlpha = state switch
        {
            DexState.Caught => (byte)38,
            DexState.Seen   => (byte)22,
            _               => (byte)10,
        };
        using var bgPaint = new SKPaint
        {
            Color       = typeColor.WithAlpha(bgAlpha),
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, 8, 8, bgPaint);

        // Border — caught = type color, seen = neutral gray, unseen = dim gray; cursor overrides
        byte borderAlpha = state switch
        {
            DexState.Caught => (byte)140,
            DexState.Seen   => (byte)95,
            _               => (byte)42,
        };
        SKColor borderColor = isCursor
            ? new SKColor(80, 160, 255, 230)
            : typeColor.WithAlpha(borderAlpha);
        using var borderPaint = new SKPaint
        {
            Color       = borderColor,
            Style       = SKPaintStyle.Stroke,
            StrokeWidth = isCursor ? 2.5f : 1.2f,
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, 8, 8, borderPaint);

        // Layout: sprite in upper ~80%, number strip at bottom ~20%
        float numStripH  = _slotSize * 0.20f;
        float spriteAreaH = rect.Height - numStripH;

        // Sprite / silhouette（先查图鉴专用缓存：滑行时命中率最高，且不往全局 LRU 里塞）
        var slotPk = _speciesPks[species - 1];
        var sprite = GetOrAddDexCache((ushort)slotPk.Species, slotPk.Form, slotPk.IsShiny)
                     ?? _renderer.GetSprite(slotPk);
        if (sprite.Width > 0 && sprite.Height > 0 && !_renderer.IsBlank(sprite))
        {
            float inner  = spriteAreaH * 0.82f;
            float aspect = (float)sprite.Width / sprite.Height;
            float drawW  = aspect >= 1f ? inner : inner * aspect;
            float drawH  = aspect >= 1f ? inner / aspect : inner;
            float sx     = rect.MidX - drawW / 2f;
            float sy     = rect.Top + spriteAreaH / 2f - drawH / 2f;
            var   destRect = SKRect.Create(sx, sy, drawW, drawH);

            if (state == DexState.Caught)
            {
                canvas.DrawBitmap(sprite, destRect);
            }
            else if (state == DexState.Seen)
            {
                // 见到未捕获：去饱和到 25%，能看清轮廓但与彩色明显区分
                using var seenPaint = new SKPaint
                {
                    ColorFilter = SKColorFilter.CreateColorMatrix(_seenMatrix),
                };
                canvas.DrawBitmap(sprite, destRect, seenPaint);
            }
            else
            {
                using var silPaint = new SKPaint
                {
                    ColorFilter = SKColorFilter.CreateColorMatrix(_silhouetteMatrix),
                };
                canvas.DrawBitmap(sprite, destRect, silPaint);
            }
        }
        else
        {
            // 缺图：画一个淡色问号，避免"整格空白"看起来像 app 坏了
            float qSize = spriteAreaH * 0.42f;
            using var qFont  = new SKFont(SKTypeface.Default, qSize);
            using var qPaint = new SKPaint
            {
                Color = state == DexState.Caught
                    ? new SKColor(200, 200, 200, 150)
                    : new SKColor(140, 140, 140, 90),
                IsAntialias = true,
            };
            canvas.DrawText("?", rect.MidX, rect.Top + spriteAreaH * 0.62f,
                            SKTextAlign.Center, qFont, qPaint);
        }

        // Dex number — 亮度也按状态分三档
        float fontSize = _slotSize * 0.14f;
        using var numFont  = new SKFont(SKTypeface.Default, fontSize);
        byte numAlpha = state == DexState.Caught ? (byte)210 : state == DexState.Seen ? (byte)165 : (byte)120;
        using var numPaint = new SKPaint { Color = new SKColor(200, 200, 200, numAlpha), IsAntialias = true };
        float numY = rect.Bottom - numStripH / 2f + fontSize * 0.38f;
        canvas.DrawText($"#{species:000}", rect.MidX, numY, SKTextAlign.Center, numFont, numPaint);

        // 已捕获：右上角一枚精灵球角标
        if (state == DexState.Caught)
            DrawBallBadge(canvas, rect);
    }

    /// <summary>右上角精灵球：上红下白、黑带、中心圈。</summary>
    private void DrawBallBadge(SKCanvas canvas, SKRect rect)
    {
        float r  = _slotSize * 0.082f;
        float cx = rect.Right - r - _slotSize * 0.05f;
        float cy = rect.Top   + r + _slotSize * 0.05f;

        // 白色球底
        using var bg = new SKPaint { Color = new SKColor(255, 255, 255, 232), IsAntialias = true };
        canvas.DrawCircle(cx, cy, r, bg);

        // 上半红色（裁剪后画圆）
        using var red = new SKPaint { Color = new SKColor(214, 48, 48, 238), IsAntialias = true };
        canvas.Save();
        canvas.ClipRect(SKRect.Create(cx - r, cy - r, r * 2f, r));
        canvas.DrawCircle(cx, cy, r, red);
        canvas.Restore();

        // 中间黑带
        using var band = new SKPaint
        {
            Color = new SKColor(28, 28, 28, 240),
            StrokeWidth = r * 0.20f,
            IsAntialias = true,
        };
        canvas.DrawLine(cx - r, cy, cx + r, cy, band);

        // 外圈描边
        using var ring = new SKPaint
        {
            Color = new SKColor(28, 28, 28, 240),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = r * 0.11f,
            IsAntialias = true,
        };
        canvas.DrawCircle(cx, cy, r, ring);

        // 中心白圈 + 描边
        using var hub = new SKPaint { Color = new SKColor(255, 255, 255, 245), IsAntialias = true };
        canvas.DrawCircle(cx, cy, r * 0.31f, hub);
        using var hubRing = new SKPaint
        {
            Color = new SKColor(28, 28, 28, 235),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = r * 0.09f,
            IsAntialias = true,
        };
        canvas.DrawCircle(cx, cy, r * 0.31f, hubRing);
    }

    // ── Pan gesture (touch scroll) ─────────────────────────────────────────────

    private void OnPan(object sender, PanUpdatedEventArgs e)
    {
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                StopFling(requestPreload: false);
                // 用户上手了就别再按锚点重排，否则会和拖动打架
                _pendingAnchor = false;
                _anchorSpeciesF = -1f;
                _panStartOffset = _scrollOffsetPx;
                _panSamples.Clear();
                _panSamples.Add((Environment.TickCount64, _scrollOffsetPx));
                break;
            case GestureStatus.Running:
                float density = (float)DeviceDisplay.MainDisplayInfo.Density;
                SetScrollOffset(_panStartOffset - (float)e.TotalY * density);
                RecordPanSample();
                DexCanvas.InvalidateSurface();
                break;
            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                // 抬手：按最近 120ms 的位移估速度，够快就接着滑一小段，否则直接补图
                StartFling(EstimateReleaseVelocity());
                break;
        }
    }

    /// <summary>记录一次滚动位置样本；只留最近 120ms，至少留 2 个，最多 24 个。</summary>
    private void RecordPanSample()
    {
        long now = Environment.TickCount64;
        _panSamples.Add((now, _scrollOffsetPx));
        while (_panSamples.Count > 2 && now - _panSamples[1].Ticks > 120)
            _panSamples.RemoveAt(0);
        if (_panSamples.Count > 24)
            _panSamples.RemoveRange(0, _panSamples.Count - 24);
    }

    /// <summary>抬手速度（px/s，正 = 向下滚）。样本太旧（手指停住后才抬手）直接返回 0。</summary>
    private float EstimateReleaseVelocity()
    {
        if (_panSamples.Count < 2) return 0f;
        if (Environment.TickCount64 - _panSamples[^1].Ticks > 150) return 0f;

        var  first = _panSamples[0];
        var  last  = _panSamples[^1];
        long dtMs  = last.Ticks - first.Ticks;
        if (dtMs < 8) return 0f; // 样本跨度太短，除出来的速度不可信

        float v = (last.Offset - first.Offset) * 1000f / dtMs;
        // 上限按系统口径 8000dp/s（此机 density 3.5 → 28000px/s），只用来挡采样抖动
        float maxV = (float)(DeviceDisplay.MainDisplayInfo.Density * FlingMaxDpSpeed);
        return Math.Clamp(v, -maxV, maxV);
    }

    /// <summary>
    /// AOSP SplineOverScroller 的 101 点位置表：贝塞尔控制点 P1=0.5·INFLEXION、P2=1−(1−INFLEXION)。
    /// 首次使用时构建一次，之后复用。
    /// </summary>
    private static float[] FlingSpline()
    {
        if (_flingSplinePos is not null) return _flingSplinePos;

        const int nb = 100;
        float p1 = 0.5f * FlingInflection;
        float p2 = 1f - (1f - FlingInflection);
        var pos = new float[nb + 1];
        float xMin = 0f;
        for (int i = 0; i < nb; i++)
        {
            float alpha = (float)i / nb;
            float xMax = 1f, x = 0f, coef = 0f, tx = 0f;
            for (int guard = 0; guard < 60; guard++)
            {
                x    = xMin + (xMax - xMin) / 2f;
                coef = 3f * x * (1f - x);
                tx   = coef * ((1f - x) * p1 + x * p2) + x * x * x;
                if (MathF.Abs(tx - alpha) < 1e-5f) break;
                if (tx > alpha) xMax = x; else xMin = x;
            }
            pos[i] = coef * ((1f - x) * 0.5f + x) + x * x * x;
        }
        pos[nb] = 1f;
        return _flingSplinePos = pos;
    }

    /// <summary>时间比例 0..1 → 位移比例 0..1（100 段线性插值，与 AOSP 同一做法）。</summary>
    private static float FlingSplineFrac(float tf)
    {
        if (tf <= 0f) return 0f;
        if (tf >= 1f) return 1f;

        var pos = FlingSpline();
        float s = tf * 100f;
        int   idx = (int)s;
        return pos[idx] + (s - idx) * (pos[idx + 1] - pos[idx]);
    }

    /// <summary>
    /// 按系统公式算本次 (总位移px, 时长ms)。超过 capPx 时不砍初速，而是抬高摩擦把两者一起压缩：
    /// 系统里 D/T 恒等于 0.00035·|v|，与摩擦无关，所以抬手瞬间的速度不会有落差。
    /// </summary>
    private (float distPx, float durMs) FlingPlan(float velocity, float capPx)
    {
        float ppi    = (float)(DeviceDisplay.MainDisplayInfo.Density * 160.0);
        float phys   = 9.80665f * 39.37f * ppi * 0.84f;   // 与 Android 的 mPhysicalCoeff 同式
        float v      = MathF.Abs(velocity);
        float k      = FlingDecelRate / (FlingDecelRate - 1f);
        float friction = FlingFriction;

        double DistWith(float f)
        {
            float  fc = f * phys;
            double l  = Math.Log(FlingInflection * v / fc);
            return fc * Math.Exp(k * l);
        }

        if (DistWith(friction) > capPx)
        {
            float lo = friction, hi = friction;
            for (int i = 0; i < 24 && DistWith(hi) > capPx && hi < 2f; i++) hi *= 1.5f;
            for (int i = 0; i < 40 && hi - lo > 1e-6f; i++)
            {
                float mid = (lo + hi) / 2f;
                if (DistWith(mid) > capPx) lo = mid; else hi = mid;
            }
            friction = hi;
        }

        float  fc2 = friction * phys;
        double l2  = Math.Log(FlingInflection * v / fc2);
        double d   = fc2 * Math.Exp(k * l2);
        double t   = 1000.0 * Math.Exp(l2 / (FlingDecelRate - 1f));
        return ((float)d * MathF.Sign(velocity), (float)t);
    }

    private void StartFling(float velocity)
    {
        // 新一轮滚动开始：之前排队的回收作废，别在滑动过程中插 GC
        try { _gcCts?.Cancel(); } catch { }
        _gcCts = null;

        if (MathF.Abs(velocity) < FlingMinStart || _rowHeight <= 0)
        {
            // 慢拖/轻抬不起甩，同样算"停手"：补一次回收
            ScheduleGcAfterIdle();
            RequestWindowPreload(allowNetwork: true);
            return;
        }

        // 先按预判落点做本地预热：绘制线程只读内存/已有缩略，不预热就会边滑边解码掉帧
        var (distPx, durMs) = FlingPlan(velocity, _rowHeight * FlingCapRows);
        if (durMs <= 0f || MathF.Abs(distPx) < 1f)
        {
            ScheduleGcAfterIdle();
            RequestWindowPreload(allowNetwork: true);
            return;
        }

        WarmFlingRange(distPx);

        _flingVelocity    = velocity;   // 只作"正在甩"的标记
        _flingTotalPx     = distPx;
        _flingDurationMs  = durMs;
        _flingStartTicks  = Environment.TickCount64;
        _flingStartOffset = _scrollOffsetPx;
        DiagLog.Add($"[DEX] fling v={velocity:F0} d={distPx:F0}px dur={durMs:F0}ms "
                    + $"cap={_rowHeight * FlingCapRows:F0}px");

        if (_flingTimer is null)
        {
            _flingTimer = Dispatcher.CreateTimer();
            _flingTimer.Interval    = TimeSpan.FromMilliseconds(16);
            _flingTimer.IsRepeating = true;
            _flingTimer.Tick       += OnFlingTick;
        }
        _flingTimer.Start();
    }

    private void OnFlingTick(object? sender, EventArgs e)
    {
        if (_flingVelocity == 0f) { StopFling(requestPreload: true); return; }
        if (_flingDurationMs <= 0f) { StopFling(requestPreload: true); return; }

        // 位移只跟"抬手后经过的时间"有关：掉帧只少画一帧，落点不会缩水
        float tf = (Environment.TickCount64 - _flingStartTicks) / _flingDurationMs;
        if (tf >= 1f)
        {
            SetScrollOffset(_flingStartOffset + _flingTotalPx);
            DexCanvas.InvalidateSurface();
            StopFling(requestPreload: true);
            return;
        }

        float target = _flingStartOffset + _flingTotalPx * FlingSplineFrac(tf);
        SetScrollOffset(target);
        DexCanvas.InvalidateSurface();

        // 被 clamp 贴边（列表到头）：直接停，不回弹
        if (MathF.Abs(_scrollOffsetPx - target) > 0.5f)
            StopFling(requestPreload: true);
    }

    private void StopFling(bool requestPreload)
    {
        bool wasFlinging = _flingVelocity != 0f;
        _flingVelocity = 0f;
        _flingTimer?.Stop();

        // 预热任务用独立 CTS：只取消、不 Dispose，避免后台循环里访问到已释放对象
        try { _flingWarmCts?.Cancel(); } catch { }
        _flingWarmCts = null;

        if (wasFlinging && requestPreload)
            RequestWindowPreload(allowNetwork: true);

        if (wasFlinging)
        {
            // 缓存不再按每次滑行清空（清了就得重解一遍），只补一次回收；
            // 缓存的释放交给容量淘汰和离开页面。
            ScheduleGcAfterIdle();
        }
    }

    /// <summary>
    /// 停止滚动 GcIdleDelayMs 之后，在后台补一次全量回收 + 等待 finalizer。
    /// 理由：HomeSpriteCacheService.MemPut 淘汰时只摘引用不 Dispose（怕绘制线程读到已释放位图），
    /// 被淘汰的位图占的 native 内存要等 finalize 才还；甩动期间分配压力大、GC 会自己跑，
    /// 但一停手就不再分配，那几百 MB 垃圾会一直挂着。延迟是为了避开"停下来立刻又甩"。
    /// 期间如果重新开始滚动/又停一次，旧的会 Cancel，最多只有一个在排队。
    /// </summary>
    private void ScheduleGcAfterIdle()
    {
        try { _gcCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _gcCts = cts;

        _ = Task.Run(async () =>
        {
            try { await Task.Delay(GcIdleDelayMs, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            if (cts.IsCancellationRequested || _flingVelocity != 0f) return;

            long t0 = Environment.TickCount64;
            try
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
                GC.WaitForPendingFinalizers(); // SKBitmap 的 finalizer 才真正把 native 内存还回去
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            }
            catch { }
            DiagLog.Add($"[DEX] idle gc {Environment.TickCount64 - t0}ms");
        });
    }

    /// <summary>
    /// 惯性总位移（由系统公式算出，见 FlingPlan）按落点把要滑到的行提前解码进图鉴专用缓存，
    /// 走的是 TryDecodeForPool（读盘 + 直接按 256 缩放解码，不联网、不写全局 LRU），范围封顶 20 行。
    /// </summary>
    private void WarmFlingRange(float distPx)
    {
        var (first, last) = VisibleRows();
        if (last < first || _rowHeight <= 0) return;

        int rows = (int)MathF.Ceiling(MathF.Abs(distPx) / _rowHeight) + 1;
        rows = Math.Clamp(rows, 1, FlingWarmMaxRows);

        int f = distPx > 0 ? first : first - rows;
        int l = distPx > 0 ? last + rows : last;
        f = Math.Max(0, f);
        l = Math.Min(TotalRows - 1, l);
        if (l < f) return;

        int firstSpecies = f * _columns + 1;
        int lastSpecies  = Math.Min(TotalSpecies, (l + 1) * _columns);
        if (firstSpecies > lastSpecies) return;

        var slots = _speciesPks[(firstSpecies - 1)..lastSpecies]
            .Select(p => ((ushort)p.Species, p.Form, p.IsShiny))
            .ToArray();

        try { _flingWarmCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _flingWarmCts = cts;

        _ = Task.Run(() =>
        {
            foreach (var s in slots)
            {
                if (cts.IsCancellationRequested) return;
                FillDexCache(s.Item1, s.Item2, s.Item3);
            }
            MainThread.BeginInvokeOnMainThread(() => DexCanvas.InvalidateSurface());
        });
    }

    // ── 图鉴专用精灵缓存（B′） ─────────────────────────────────────────────────

    /// <summary>
    /// 取一张：命中则提到最近使用并返回；未命中就解码一张放进缓存，超容量淘汰最旧的。
    /// 解不出（LRU 已有 / 盘上没图）返回 null，调用方回落 GetSprite。
    /// </summary>
    private SKBitmap? GetOrAddDexCache(ushort species, byte form, bool shiny)
    {
        var key = (species, form, shiny);

        lock (_dexCacheLock)
        {
            if (_dexCacheIndex.TryGetValue(key, out var hit))
            {
                _dexCacheOrder.Remove(hit);
                _dexCacheOrder.AddLast(hit);
                return hit.Value.Bmp;
            }
        }

        var bmp = HomeSpriteCacheService.TryDecodeForPool(species, form, shiny);
        if (bmp is null) return null;

        lock (_dexCacheLock)
        {
            if (_dexCacheIndex.TryGetValue(key, out var raced))
            {
                // 后台预热抢先塞了同一张：用它的，本份还没发布出去，直接释放安全
                _dexCacheOrder.Remove(raced);
                _dexCacheOrder.AddLast(raced);
                bmp.Dispose();
                return raced.Value.Bmp;
            }

            var node = _dexCacheOrder.AddLast((key, bmp));
            _dexCacheIndex[key] = node;

            while (_dexCacheOrder.Count > DexCacheCap)
            {
                var victim = _dexCacheOrder.First!;
                _dexCacheOrder.RemoveFirst();
                _dexCacheIndex.Remove(victim.Value.Key);
                _dexCacheTrash.Add(victim.Value.Bmp);   // 不在锁里 Dispose，交给主线程
            }
        }
        return bmp;
    }

    /// <summary>预热用：缓存里没有就补一张（图留在缓存里，不返回给调用方）。</summary>
    private void FillDexCache(ushort species, byte form, bool shiny)
        => GetOrAddDexCache(species, form, shiny);

    /// <summary>把已淘汰的图清掉。只在主线程调用（绘制/生命周期），和绘制天然不并发。</summary>
    private void FlushDexTrash()
    {
        List<SKBitmap>? pending = null;
        lock (_dexCacheLock)
        {
            if (_dexCacheTrash.Count == 0) return;
            pending = new List<SKBitmap>(_dexCacheTrash);
            _dexCacheTrash.Clear();
        }
        foreach (var b in pending)
        {
            try { b.Dispose(); } catch { }
        }
    }

    /// <summary>离开页面：整批释放（主线程）。</summary>
    private void ClearDexCache()
    {
        List<SKBitmap> pending;
        lock (_dexCacheLock)
        {
            pending = new List<SKBitmap>(_dexCacheOrder.Count + _dexCacheTrash.Count);
            foreach (var n in _dexCacheOrder) pending.Add(n.Bmp);
            pending.AddRange(_dexCacheTrash);
            _dexCacheOrder.Clear();
            _dexCacheIndex.Clear();
            _dexCacheTrash.Clear();
        }
        foreach (var b in pending)
        {
            try { b.Dispose(); } catch { }
        }
    }

    private void SetScrollOffset(float value)
    {
        float maxOffset = Math.Max(0, _canvasTotalHeight - _viewHeightPx);
        _scrollOffsetPx = Math.Clamp(value, 0, maxOffset);
    }

    // ── 点击选中 ───────────────────────────────────────────────────────────────

    private void OnDexTapped(object? sender, TappedEventArgs e)
    {
        if (_slotSize <= 0) return;

        // fling 中点击 = 刹车，不选中：否则"想停下"会顺手跳选一格
        if (_flingVelocity != 0f)
        {
            StopFling(requestPreload: true);
            return;
        }

        var pos = e.GetPosition(DexCanvas);
        if (pos is null) return;

        // GetPosition 给的是 dp，绘制用的是 px
        float density = (float)DeviceDisplay.MainDisplayInfo.Density;
        int slot = HitTestSlot((float)pos.Value.X * density, (float)pos.Value.Y * density);
        if (slot < 0 || slot == _cursorSlot) return;

        _cursorSlot = slot;
        UpdateFooter();
        DexCanvas.InvalidateSurface();
    }

    /// <summary>屏幕像素坐标 → 图鉴格号；横向落在内边距外返回 -1，纵向越界夹到首尾行。</summary>
    private int HitTestSlot(float xPx, float yPx)
    {
        if (_slotSize <= 0 || _viewWidthPx <= 0 || _rowHeight <= 0) return -1;

        float pad  = _viewWidthPx * 0.025f;
        float gap  = _viewWidthPx * 0.012f;
        float step = _slotSize + gap;

        if (xPx < pad || xPx > _viewWidthPx - pad) return -1;

        int col = (int)((xPx - pad) / step);
        int row = (int)((yPx + _scrollOffsetPx - pad) / _rowHeight);

        col = Math.Clamp(col, 0, _columns - 1);
        row = Math.Max(0, row);

        int slot = row * _columns + col;
        return slot >= 0 && slot < TotalSpecies ? slot : -1;
    }

    // ── Gamepad ────────────────────────────────────────────────────────────────

#if ANDROID
    /// <summary>Select 长按判定阈值：与长按 A（350ms）同量级，短按仍开浮层。</summary>
    private const int HoldSelectMs = 450;
    private bool _selHolding, _selFired;
    private int  _selSeq;

    /// <summary>浮层里十字上下移动：先走一格，停住就长按连滚（到边界连发器自停）。</summary>
    private void SaveSwitchMove(int delta)
    {
        if (_saveSwitcher is not { IsOpen: true } sheet) return;
        if (sheet.MoveCursor(delta))
            _saveRepeat.Start(320, 90, () => sheet.MoveCursor(delta));
    }

    private void OnGamepadKey(Android.Views.Keycode keyCode, Android.Views.KeyEventActions action)
    {
        // 真双屏：下屏浮层（切换存档）开着时由浮层独占手柄键 —— 十字选、A 执行、B 关闭，其余键全吃。
        // 不拦的话按键会穿透到底下的图鉴页（B 直接回首页）。放在最前面：单屏浮层分支在双屏下不会命中。
        if (Services.BottomScreen.IsRealDual && BottomScreenState.Kind == BottomKind.Sheet)
        {
            if (action == Android.Views.KeyEventActions.Down)
                MainThread.BeginInvokeOnMainThread(() => BottomScreenState.HandleSheetKey(keyCode));
            return;
        }

        // 存档浮层（Select / Y 打开）是最上层模态：十字选、A 切换、B 关闭，其余键全吃掉。
        // 与箱子页、银行页同一套逻辑：B 只关浮层，绝不回上一页。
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

        // Select：短按 = 存档浮层（与箱子页、银行页一致）；长按 = 重新扫描当前存档
        // （原来 Select 的动作，改绑浮层后挪到长按，功能不丢）
        // 必须放在下面那句「只吃 Down」之前：Up 要送到 ReleaseSelect 才能判短按。
        if (keyCode == KeyMap.SelectKey)
        {
            if (action == Android.Views.KeyEventActions.Down) { ArmHoldSelect(); return; }
            if (action == Android.Views.KeyEventActions.Up)   { ReleaseSelect();   return; }
            return;
        }

        if (action != Android.Views.KeyEventActions.Down) return;

        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    private void ArmHoldSelect()
    {
        if (_selHolding) return;
        _selHolding = true;
        _selFired   = false;
        int seq = ++_selSeq;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Dispatcher.StartTimer(TimeSpan.FromMilliseconds(HoldSelectMs), () =>
            {
                if (seq != _selSeq) return false;      // 已经有下一次按压了
                if (!_selHolding || _selFired) return false;
                _selFired = true;
                MainThread.BeginInvokeOnMainThread(ScanActiveSave);
                return false;
            });
        });
    }

    private void ReleaseSelect()
    {
        if (!_selHolding) return;
        bool fired = _selFired;
        _selHolding = false;
        _selFired   = false;
        _selSeq++;                                  // 作废本次按压残留的定时器
        if (fired) return;
        OpenSaveSwitcher();
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        // 浮层打开时页面不吃任何键（方向/A/B 已由 OnGamepadKey 交给浮层）
        if (_saveSwitcher is { IsOpen: true }) return;

        switch (keyCode)
        {
            case Android.Views.Keycode.DpadUp:    MoveCursor(-_columns);   break;
            case Android.Views.Keycode.DpadDown:  MoveCursor(+_columns);   break;
            case Android.Views.Keycode.DpadLeft:  MoveCursor(-1);           break;
            case Android.Views.Keycode.DpadRight: MoveCursor(+1);           break;
            case Android.Views.Keycode.ButtonL1:  JumpToGen(-1); break;
            case Android.Views.Keycode.ButtonR1:  JumpToGen(+1); break;
            case Android.Views.Keycode.ButtonY:
                OpenSaveSwitcher(); break;      // 原「选择存档」入口，保留
            case Android.Views.Keycode.ButtonA:
                // 浮层外 A 不承担动作（见 ②-12）
                break;
            case Android.Views.Keycode.ButtonB:
                _ = Shell.Current.GoToAsync(".."); break;
            // Select 不在这里：短按开浮层、长按扫描，都在 OnGamepadKey 里按 Down/Up 配对处理

            default:
                GamepadRouter.NoteUnbound(keyCode, nameof(DexPage));
                break;
        }
    }
#endif

    private void JumpToGen(int delta)
    {
        StopFling(requestPreload: true); // 同上：跳转前把滑动落点的窗口补上
        ushort curSpecies = (ushort)(_cursorSlot + 1);
        int curGen = 0;
        for (int g = 0; g < DexService.Generations.Length; g++)
        {
            if (curSpecies >= DexService.Generations[g].Start &&
                curSpecies <= DexService.Generations[g].End)
            { curGen = g; break; }
        }
        int nextGen = Math.Clamp(curGen + delta, 0, DexService.Generations.Length - 1);
        if (nextGen == curGen) return;
        _cursorSlot = DexService.Generations[nextGen].Start - 1;
        ScrollToCursor();
        UpdateFooter();
        DexCanvas.InvalidateSurface();
    }

    private void MoveCursor(int delta)
    {
        // 停 fling 后要把"滑动到的新窗口"补一次预热，否则脱手滑过去的那几屏可能长期是问号
        StopFling(requestPreload: true);
        SnapCursorIntoView();

        if (delta == -1 && _cursorSlot % _columns == 0)               return;
        if (delta == +1 && _cursorSlot % _columns == _columns - 1)    return;
        int next = Math.Clamp(_cursorSlot + delta, 0, TotalSpecies - 1);
        if (next == _cursorSlot) return;
        _cursorSlot = next;
        ScrollToCursor();
        UpdateFooter();
        DexCanvas.InvalidateSurface();
    }

    /// <summary>
    /// 拖动/fling 不改光标位置（保持原语义），但光标可能已被滚出视野。
    /// 按方向键前先把它吸附到视野中心那一行（同列），避免"按一下跳回几百行前"。
    /// </summary>
    private void SnapCursorIntoView()
    {
        if (_slotSize <= 0 || _rowHeight <= 0 || _viewWidthPx <= 0 || _viewHeightPx <= 0) return;

        var (first, last) = VisibleRows();
        if (last < first) return;

        int row = _cursorSlot / _columns;
        if (row >= first && row <= last) return; // 还在视野里，不动

        float pad = _viewWidthPx * 0.025f;
        int centerRow = Math.Clamp(
            (int)MathF.Floor((_scrollOffsetPx + _viewHeightPx * 0.5f - pad) / _rowHeight),
            first, last);

        int slot = centerRow * _columns + (_cursorSlot % _columns);
        if (slot >= TotalSpecies) slot = TotalSpecies - 1; // 末行不满 _columns 格时往左收
        if (slot == _cursorSlot) return;

        _cursorSlot = slot;
        UpdateFooter();
        // 吸附本身改了光标，必须重绘：否则按到边界键提前 return 时，
        // 画布上还留旧的蓝色光标框，底栏却已经显示新的编号
        DexCanvas.InvalidateSurface();
    }

    /// <summary>
    /// 转屏前（旧几何还有效时）记下视口顶边对应的物种坐标。
    /// 取的是绘制公式 y = pad + row×行高 − offset 的反函数，保留小数、不做取整：
    /// 一取整就会偏早一整行，那正是"来回转一次跑偏 3 行"的根源。
    /// 不取光标：手指拖动本来就不动光标，那可能是几百行前的位置。
    /// </summary>
    private void CaptureRotateAnchor()
    {
        var (first, last) = VisibleRows();
        if (last < first || _rowHeight <= 0f || _viewWidthPx <= 0f)
        {
            // 几何还没量出来（正常流程里不会发生）：退回光标所在物种
            _anchorSpeciesF = _cursorSlot + 1f;
            _anchorAtTop    = false;
            return;
        }

        float pad = _viewWidthPx * 0.025f;
        float s   = (_scrollOffsetPx - pad) / _rowHeight * _columns + 1f;
        _anchorSpeciesF = Math.Clamp(s, 0f, TotalSpecies + 1f);
        _anchorAtTop    = _scrollOffsetPx <= 0.5f;
    }

    /// <summary>
    /// 画布尺寸又变了（横屏右栏出现/收起会让它变两次）。上一帧算出的锚点已对应错误几何，
    /// 作废重来，等这次尺寸对应的帧稳定后再锚。
    /// </summary>
    private void OnCanvasSizeChanged(object? sender, EventArgs e)
    {
        if (_anchorSpeciesF < 0f) return;
        _pendingAnchor = true;
        _stableFrames  = 0;
        _lastPaintW    = 0;
        _lastPaintH    = 0;
    }

    /// <summary>
    /// 把"顶边物种坐标"还原成新几何下的滚动位置——正是绘制变换的逆运算，
    /// 所以同列数下与转屏前完全一致，换列数也只差列重排，不会整行地丢。
    /// </summary>
    private void AnchorSpeciesToTop(float speciesF)
    {
        if (_columns <= 0 || _rowHeight <= 0f) return;

        if (_anchorAtTop)
        {
            SetScrollOffset(0f);   // 原本就贴顶：钉回 0，别让 pad 换算把首行切掉一角
        }
        else
        {
            float pad  = _viewWidthPx * 0.025f;
            float rowF = (speciesF - 1f) / _columns;
            SetScrollOffset(pad + rowF * _rowHeight);   // 末尾内容不够时会被夹到底部，属正常
        }

        _preloadFirstRow = _preloadLastRow = int.MinValue;
        RequestWindowPreload(allowNetwork: false); // 转屏瞬间不联网，先把本地/内置图铺上
    }

    /// <summary>
    /// 转屏锚定刻意不联网，但停稳后得把这一屏缺的 HOME 图补上，否则转过来一直是问号。
    /// 400ms 后再补，避开转屏的布局/绘制高峰；用户已经开始滚就交给正常窗口预热。
    /// </summary>
    private void SchedulePostRotateNetPreload()
    {
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(400), () =>
        {
            if (!IsVisible || _pendingAnchor) return;
            if (_flingVelocity != 0f || _panSamples.Count > 0) return;
            _preloadFirstRow = _preloadLastRow = int.MinValue;
            RequestWindowPreload(allowNetwork: true);
        });
    }

    private void ScrollToCursor()
    {
        if (_slotSize == 0 || _viewHeightPx == 0) return;
        // 光标动过就是用户明确要的位置，转屏锚点让位（否则会被拽回左上角那一格）
        _pendingAnchor = false;
        _anchorSpeciesF = -1f;
        float pad     = _viewWidthPx * 0.025f;
        int   row     = _cursorSlot / _columns;
        float slotTop = pad + row * _rowHeight;
        float slotBot = slotTop + _slotSize;

        if (slotTop < _scrollOffsetPx)
            SetScrollOffset(slotTop - pad);
        else if (slotBot > _scrollOffsetPx + _viewHeightPx)
            SetScrollOffset(slotBot - _viewHeightPx + pad);

        // 光标移出旧窗口时补预热（窗口未变则内部直接返回）
        RequestWindowPreload(allowNetwork: true);
    }

    // ── Scan ──────────────────────────────────────────────────────────────────

    private void ScanActiveSave()
    {
        StopFling(requestPreload: true); // 弹窗前先停滑，别让列表在对话框底下继续跑
        if (_viewSav is null || _progress is null)
        {
            _ = DisplayAlertAsync("无存档", "请先在图鉴页选择一个存档。", "确定");
            return;
        }
        int newly = _dex.Rescan(_progress, _viewSav);
        UpdateCaughtLabel();
        UpdateFooter();
        PushDexStats();
        DexCanvas.InvalidateSurface();

        string msg = newly > 0
            ? $"新解锁 {newly} 只宝可梦。"
            : "这个存档里没有新的宝可梦。";
        _ = DisplayAlertAsync("扫描完成", msg, "确定");
    }

    // ── UI helpers ─────────────────────────────────────────────────────────────

    private void UpdateCaughtLabel()
    {
        if (_progress is null)
        {
            CaughtLabel.Text = "未加载存档";
            RailCaughtLabel.Text = "未加载存档";
            DexNote.IsVisible = false;
            RailDexNote.IsVisible = false;
            return;
        }

        var tail = _progress.HasLegacyOverlay ? " · 含历史" : "";
        string caught = $"见 {_progress.SeenCount} · 捕 {_progress.CaughtCount} / {_progress.MaxSpecies}{tail}";
        CaughtLabel.Text = caught;
        RailCaughtLabel.Text = caught;

        string note = _progress.Note ?? "";
        bool hasNote = _progress.Note is not null;
        DexNote.Text = note;
        DexNote.IsVisible = hasNote;
        RailDexNote.Text = note;
        RailDexNote.IsVisible = hasNote;
    }

    private void UpdateFooter()
    {
        ushort species = (ushort)(_cursorSlot + 1);
        var    state   = DexService.StateOf(_progress, species);

        SpeciesNameLabel.Text = state >= DexState.Seen && species < _strings.specieslist.Length
            ? _strings.specieslist[species]
            : "???";
        RailSpeciesName.Text = SpeciesNameLabel.Text;

        string stateText = state switch
        {
            DexState.Caught     => "已捕获",
            DexState.Seen       => "见到未捕获",
            DexState.OutOfScope => "本作未收录",
            _                   => "未见到",
        };
        SpeciesNumLabel.Text = $"#{species:000} · {stateText}";
        RailSpeciesNum.Text  = SpeciesNumLabel.Text;

        TypePills.Children.Clear();
        RailTypePills.Children.Clear();
        if (state >= DexState.Seen)
        {
            var (t1, t2) = TypeData[species];
            TypePills.Children.Add(MakeTypePill(t1));
            RailTypePills.Children.Add(MakeTypePill(t1));
            if (t2 != t1)
            {
                TypePills.Children.Add(MakeTypePill(t2));
                RailTypePills.Children.Add(MakeTypePill(t2));
            }
        }

        PushBottomDex();
    }

    /// <summary>
    /// 推一份图鉴快照给下屏（方案 A：副屏窗口里的独立页面照着画）。
    /// 只传文案和属性胶囊，不碰控件。
    /// </summary>
    private void PushBottomDex()
    {
        if (!Services.BottomScreen.IsRealDual) return;

        var pills = new List<BottomPill>();
        if (_progress is not null)
        {
            ushort species = (ushort)(_cursorSlot + 1);
            var    state   = DexService.StateOf(_progress, species);
            if (state >= DexState.Seen && species < TypeData.Length)
            {
                var (t1, t2) = TypeData[species];
                pills.Add(new BottomPill
                {
                    Text  = t1 < _typeNames.Length ? _typeNames[t1] : "???",
                    Color = t1 < _typePillColors.Length ? _typePillColors[t1] : Colors.Gray,
                });
                if (t2 != t1)
                    pills.Add(new BottomPill
                    {
                        Text  = t2 < _typeNames.Length ? _typeNames[t2] : "???",
                        Color = t2 < _typePillColors.Length ? _typePillColors[t2] : Colors.Gray,
                    });
            }
        }

        BottomScreenState.ToDex(new BottomDexModel
        {
            Title       = "图鉴",
            Caught      = RailCaughtLabel.Text,
            Note        = RailDexNote.IsVisible ? RailDexNote.Text : "",
            SpeciesName = RailSpeciesName.Text,
            SpeciesNum  = RailSpeciesNum.Text,
            Pills       = pills,
            SaveChip    = BottomSaveChipText(),
            SaveName    = Controls.SaveChipView.NameFor(_session.ActiveSave),
            SaveMeta    = Controls.SaveChipView.MetaFor(_session.ActiveSave),
            SaveIcon    = Controls.SaveChipView.IconFor(_session.ActiveSave),
            OnSaveChip  = BottomSaveChipTap,
            OnBack      = BottomBack,
        });
    }

    /// <summary>下屏 B：先收起图鉴自己的存档切换浮层，没有浮层才按页面返回（与手柄 B 同出口）。</summary>
    internal void BottomBack()
    {
        if (_saveSwitcher is { IsOpen: true })
        {
            _saveRepeat.Stop();
            _ = _saveSwitcher.HideAsync();
            return;
        }
        _ = Shell.Current.GoToAsync("..");
    }

    /// <summary>下屏左列底部存档 chip 的文字（训练家 · 版本）。</summary>
    private string BottomSaveChipText()
    {
        var sav = _session.ActiveSave;
        return sav is null ? "" : $"{sav.OT} · {Services.SaveVersionResolver.DisplayCode(sav.Version, Services.SaveVersionResolver.IsJapanese(sav))}";
    }

    /// <summary>下屏点存档 chip → 图鉴页的存档切换浮层。</summary>
    internal void BottomSaveChipTap() => OpenSaveSwitcher();

    private View MakeTypePill(int typeIndex)
    {
        string name  = typeIndex < _typeNames.Length      ? _typeNames[typeIndex]      : "???";
        var    color = typeIndex < _typePillColors.Length ? _typePillColors[typeIndex] : Colors.Gray;
        // 真双屏：主窗口只剩上屏网格，属性胶囊按上屏（等比缩放后）的小档位画
        bool   dual  = Services.BottomScreen.IsRealDual;
        return new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = dual ? 3 : 6 },
            BackgroundColor = color.WithAlpha(0.85f),
            Stroke          = Colors.Transparent,
            Padding         = dual ? new Thickness(4, 1.5) : new Thickness(8, 3),
            Content = new Label
            {
                Text            = name,
                FontFamily      = "NunitoBold",
                FontSize        = dual ? 4.6f : 10f,
                TextColor       = Colors.White,
                VerticalOptions = LayoutOptions.Center,
            },
        };
    }

    private void PushDexStats()
    {
        var byGen = _dex.GetStatsByGen(_progress);
        _secondary.ShowDexStats(
            _progress?.CaughtCount ?? 0,
            _progress?.MaxSpecies ?? TotalSpecies,
            byGen.Select(g => g.caught).ToArray(),
            byGen.Select(g => g.total).ToArray());
    }

    // ── 存档胶囊按钮 + 选择浮层 ────────────────────────────────────────────────

    private async Task UseActiveSaveAsync()
    {
        var sav = _session.ActiveSave;
        if (sav is null)
        {
            _viewSav  = null;
            _viewUri  = null;
            _progress = null;
            SyncChip();
            UpdateCaughtLabel();
            UpdateFooter();
            DexCanvas.InvalidateSurface();
            return;
        }

        await SetViewSaveAsync(sav, _session.ActiveSaveFileUri);
    }

    private async Task SetViewSaveAsync(SaveFile sav, string uri)
    {
        _viewSav  = sav;
        _viewUri  = uri;          // 存档浮层据此把这一行标成「当前」
        CaughtLabel.Text = "统计中…";
        RailCaughtLabel.Text = "统计中…";

        // 整个图鉴构建（读 1025 只的捕获/见到状态 + 必要时扫箱子）放到后台线程，
        // 否则首次进入会卡住主线程 3-4 秒，期间所有点击（含返回）都会被吞掉。
        var t0 = Stopwatch.GetTimestamp();
        DexProgress progress;
        try
        {
            progress = await Task.Run(() => _dex.Build(sav, uri));
        }
        catch (Exception ex)
        {
            DiagLog.Add($"[DEX] build failed {Ms(t0):F0}ms {ex.Message}");
            CaughtLabel.Text = "统计失败";
            return;
        }

        DiagLog.Add($"[DEX] build {Ms(t0):F0}ms");

        _progress = progress;
        SyncChip();
        UpdateCaughtLabel();
        UpdateFooter();
        PushDexStats();
        DexCanvas.InvalidateSurface();

        DiagLog.Add($"[DEX] first render {Ms(t0):F0}ms");
    }

    private void SyncChip()
    {
        var sav = _viewSav;
        if (sav is null)
        {
            TopSaveChip.SetSave(null, null, null);   // 共用 chip 自己处理占位文案
            RailSaveChip.SetSave(null, null, null);
            return;
        }

        string name = string.IsNullOrWhiteSpace(sav.OT) ? "未命名训练家" : sav.OT;
string meta = $"{Services.SaveVersionResolver.DisplayCode(sav.Version, Services.SaveVersionResolver.IsJapanese(sav))} · {Services.SaveDirectoryService.FormatTrainerId(sav)} · {sav.BoxCount}箱";

        var iconFile = GamePage.GetTrainerIconFile(sav);
        var source = iconFile is null ? null : GameIconCache.GetSource(iconFile);

        TopSaveChip.SetSave(name, meta, source);
        RailSaveChip.SetSave(name, meta, source);
    }

    private void OnSaveChipTapped(object? sender, TappedEventArgs e) => OpenSaveSwitcher();

    /// <summary>
    /// 打开存档浮层（顶部存档胶囊 / Y / Select 三个入口同一个方法）。
    /// 2026-12-06 起浮层就是箱子页、银行页共用的那个控件：居中、同款资源、十字选、A 切换、B 关闭。
    /// 图鉴只切换「查看的存档」，不改动首页当前存档。
    /// </summary>
    private void OpenSaveSwitcher()
    {
        if (_saveSwitcher is { IsOpen: true }) return;

        StopFling(requestPreload: true);   // 浮层盖上来就别在下面继续滑，顺带补一次落点预热

        if (_viewSav is null && _session.LoadedSaves.Count == 0)
        {
            _ = DisplayAlertAsync("没有存档", "请先回首页扫描存档，或加载一个存档。", "确定");
            return;
        }

        // 真双屏：存档切换浮层定稿落「下屏」，按下屏数据重建一份（与箱子页 / 银行页 / 礼物页统一）
        if (TryPushSaveSwitcherSheet()) return;

        EnsureSaveSwitcher();
        _ = _saveSwitcher!.ShowAsync();
    }

    /// <summary>
    /// 真双屏：把「切换存档」推成下屏浮层（与箱子页 / 银行页 / 礼物页同一套口径：标题 / 行文案 / 副信息 / 「当前」标记）。
    /// 下屏是独立窗口，视图搬不过去，只能在那边重建；选中原样回 <see cref="OnSavePickedAsync"/>。
    /// 图鉴只切换「正在查看」的存档，所以「当前」按图鉴自己的 <see cref="_viewUri"/> 判（不是首页当前存档）。
    /// </summary>
    private bool TryPushSaveSwitcherSheet()
    {
        if (!Services.BottomScreen.IsRealDual || _session.LoadedSaves.Count == 0) return false;

        var saves = _session.LoadedSaves.ToList();
        string currentUri = _viewUri ?? _session.ActiveSaveFileUri ?? "";
        var rows = new List<BottomSheetRow>(saves.Count);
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
                Tag  = e.FileUri == currentUri ? "当前" : null,
            });
        }

        BottomScreenState.ToSheet(new BottomSheetModel
        {
            Title = "切换存档",
            Note   = UiText.DexSwitchNote,
            Cursor = 0,
            Rows   = rows,
            OnPick = i =>
            {
                PushBottomDex();   // 先把下屏还原成图鉴页（浮层底下那一页）
                if ((uint)i >= (uint)saves.Count) return;
                if (saves[i].FileUri == currentUri) return;   // 选的就是当前查看的：只关浮层，不重复切
                _ = OnSavePickedAsync(saves[i]);
            },
            OnDismiss = () => PushBottomDex(),
        });
        return true;
    }

    private void EnsureSaveSwitcher()
    {
        if (_saveSwitcher is not null) return;

        _saveSwitcher = new SaveSwitcherSheet(
            _session,
            OnSavePickedAsync,
            UiText.DexSwitchNote,
            () => _viewUri);      // 图鉴的「当前」是它自己查看的那份存档

        Grid.SetRow(_saveSwitcher, 0);
        Grid.SetColumn(_saveSwitcher, 0);
        Grid.SetRowSpan(_saveSwitcher, 3);
        Grid.SetColumnSpan(_saveSwitcher, 2);
        RootGrid.Add(_saveSwitcher);
    }

    /// <summary>浮层里选了一行：换图鉴查看的存档（与原来的选择器行为一致，不动 SessionState）。</summary>
    private async Task OnSavePickedAsync(SaveEntry entry)
    {
        SaveFile? sav = null;
        if (entry.RawData.Length > 0 && SaveUtil.TryGetSaveFile(entry.RawData, out var parsed))
            sav = parsed;

        if (sav is null)
        {
            await DisplayAlertAsync("读取失败", "这个存档解析不出来，请回首页重新扫描。", "确定");
            return;
        }

        await SetViewSaveAsync(sav, entry.FileUri);
    }
    // ── Type data ──────────────────────────────────────────────────────────────

    private static (int t1, int t2)[] BuildTypeData(byte gen)
    {
        IPersonalTable table = gen switch
        {
            1 => PersonalTable.Y,   // 红/绿/蓝/皮卡丘
            2 => PersonalTable.C,   // 金/银/水晶
            _ => PersonalTable.SV,
        };
        var result = new (int, int)[TotalSpecies + 1]; // [0] unused
        for (ushort i = 1; i <= TotalSpecies; i++)
        {
            try
            {
                if (i > table.MaxSpeciesID)
                {
                    // 初代/二代表没有后续世代物种，回退 SV 表（不做 G12 编号转换）
                    var sv = PersonalTable.SV.GetFormEntry(i, 0);
                    result[i] = (sv.Type1, sv.Type2);
                    continue;
                }
                var info = table.GetFormEntry(i, 0);
                int t1 = gen <= 2 ? GameLang.GetTypeIndex(gen, info.Type1) : info.Type1;
                int t2 = gen <= 2 ? GameLang.GetTypeIndex(gen, info.Type2) : info.Type2;
                result[i] = (t1, t2);
            }
            catch
            {
                result[i] = (0, 0);
            }
        }
        return result;
    }
}
