using Microsoft.Maui.Controls.Shapes;
using PKHeX.Core;
using PKHeX.Mobile.Controls;
using PKHeX.Mobile.Services;
using SkiaSharp;
using SkiaSharp.Views.Maui;
using SkiaSharp.Views.Maui.Controls;

namespace PKHeX.Mobile.Pages;

/// <summary>
/// 副屏窗口的根页面（真双屏方案 A）。
///
/// 版式口径：**照搬各页面原来给「下屏」的那块布局**，控件在这里按同一结构重建，
/// 数据与动作全部走 <see cref="BottomScreenState"/> 的快照 + 回调（同进程同一份 ViewModel），
/// 所以下屏点一下就等于主屏点一下，功能不缩水、全部可触屏。
///   · 首页  → 存档列表 + 5 个功能键 + A/B/Select 徽章
///   · 箱子  → 换箱导航 + 搜索栏 + 6×5 格子 + 信息条 + 底栏（存档胶囊 / 徽章 / 银行）
///   · 银行  → 换箱导航 + 模式横幅 + 6×5 格子 + 底栏（存档胶囊 / 徽章 / 箱子）
///   · 图鉴  → 右栏两列：左列「图鉴」标题 + 存档 chip（贴底）；右列物种块（贴右下）
///   · 礼物  → 右栏：标题 + 张数 + 搜索栏 + 导入 / 已领取
///
/// 尺寸基准：ANBERNIC RG DDS 下屏 960×720@300dpi = 512×384dp；
/// 页面那套版式是按 640 设计宽写的，所以这里统一乘 <see cref="K"/> = 512/640 = 0.8，
/// 上下屏文字大小关系与原来一致，再由 <see cref="ApplyDesignScale"/> 整体缩放到真实副屏。
/// </summary>
public sealed class BottomScreenPage : ContentPage
{
    private const int GridColumns = 6;
    private const int GridRows    = 5;

    /// <summary>640 设计宽 → 512 下屏的等比系数（字号/间距统一乘它）。</summary>
    private const double K = 0.8;

    private readonly Grid _root;
    /// <summary>下屏输入代理：上屏任何输入框要打字时由它抢焦点，软键盘就在下屏弹出来。</summary>
    private readonly Entry _imeProxy;
    /// <summary>代理输入条（字段名 + 当前值 + 回车完成）。空闲时几乎透明、不挡触摸。</summary>
    private readonly Border _imeBar;
    private readonly Label _imeFieldLabel;
    private readonly VersionPickerSheet _versionPicker;
    private bool _imeSettingText;   // 正在给代理框塞文字：别把这次变化当成用户输入上抛
    private MainPage? _bound;

    /// <summary>格子视图独立持有渲染器：箱子/银行切换时只换数据，不重建控件。</summary>
    private readonly FileSystemSpriteRenderer _sprites = new();

    // ── 格子页常驻控件（只换数据不重建，避免输入时丢焦点/闪屏） ──
    private SKCanvasView? _gridCanvas;
    private PKM?[]? _gridSlots;
    private BottomGridModel? _gridPayload;
    private int _gridCursor;
    private int _gridSelected = -1;
    private int _gridGrab = -1;   // 「抓起中」的格子（搬运模式），-1 = 没抓起
    private int _gridLoadSeq;
    private float _canvasPxW;   // 最近一次绘制画布的真实像素尺寸（触摸命中判定必须用它，不能用控件的 dp 宽高）
    private float _canvasPxH;
    private float _slotSize;    // 最近一次绘制的格子边长（正方形，算法同主屏 RecalcGridLayout）
    private SKRect[]? _slotRects;   // 30 个格子的真实像素矩形，绘制与触摸命中共用
    private BottomKind _gridKind;   // 当前这套格子控件是给哪种页建的（箱子/银行），结构相同时只换数据
    private bool _gridControlsOnly; // 双屏 1.4：下屏只画控件区（上屏画格子），没有格子画布/信息条/搜索浮层
    private BottomDetailModel? _detailModel;         // 详情态下屏动作区快照
    private readonly List<Border> _detailRowViews = new();   // 动作按钮（手柄/触屏高亮用）
    // 详情页动作行的实测高度，编辑器底部「返回 / 保存」沿用同一个值（见 MeasureActionRowHeight）
    private double _actionRowHeight = 44;
    private bool _sheetShown;       // 当前屏上是否叠着 Sheet 浮层（浮层是画在同一页上的，走「只换数据」快路径时清不掉）
    private BottomSheetModel? _sheetModel;              // 当前叠着的浮层快照（手柄挪高亮行时只重画高亮，靠它认快照）
    private readonly List<Border> _sheetRowViews = new();   // 浮层各行（按 Rows 顺序），手柄高亮换底色/描边用
    private Label? _boxNameLabel;
    private Label? _infoNum;
    private Label? _infoName;
    private Label? _infoLevel;
    private HorizontalStackLayout? _infoTypes;
    private Border? _infoType1;
    private Border? _infoType2;
    private Label?  _infoType1Text;
    private Label?  _infoType2Text;
    private Controls.SaveChipView? _saveChipView;

    /// <summary>本次要画的那一页（浮层打开时是浮层下面的底页）。</summary>
    private BottomKind _buildKind = BottomKind.Home;
    private object?    _buildObj;
    private Entry? _gridSearch;
    private View? _searchBtn;      // 箱子页：放大镜按钮（浮在画布左上，不占行高）
    private View? _searchPanel;    // 箱子页：展开后的搜索浮层
    private int _touchSlot = -1;         // 按下中的格子（轻点/长按共用）
    private SKPoint _touchStart;
    private IDispatcherTimer? _holdTimer;
    private bool _holdFired;
    private Label? _bannerLabel;

    public BottomScreenPage()
    {
        BackgroundColor = Res("ThPageBg", Color.FromArgb("#0B0F14"));

        _root = new Grid
        {
            RowDefinitions = new RowDefinitionCollection
            {
                new(GridLength.Auto),
                new(GridLength.Star),
                new(GridLength.Auto),
                new(GridLength.Auto),
            },
            RowSpacing = 8,
            Padding = new Thickness(12, 8, 12, 8),
        };

        // 输入代理条：常驻在 host 层（_root 每页都会重建，代理必须独立于它）。
        // 空闲时整条几乎透明、且不接收触摸，等于不存在；一旦上屏要输入，它显形：
        // 左「字段名」、中「当前值」、右「回车完成」。软键盘的落点就是这条里的 Entry，
        // 所以键盘连中文候选栏都出现在下屏，上屏页面/浮层完全不动。
        _imeFieldLabel = new Label
        {
            FontFamily            = "NunitoBold",
            FontSize              = 11,
            VerticalTextAlignment = TextAlignment.Center,
            Margin                = new Thickness(0, 0, 8, 0),
        };
        _imeFieldLabel.SetDynamicResource(Label.TextColorProperty, "ThTextDim");

        _imeProxy = new Entry
        {
            HeightRequest           = 36,
            FontFamily              = "Nunito",
            FontSize                = 13,
            BackgroundColor         = Colors.Transparent,
            ReturnType              = ReturnType.Done,
            IsSpellCheckEnabled     = false,
            IsTextPredictionEnabled = false,
            VerticalOptions         = LayoutOptions.Center,
            HorizontalOptions       = LayoutOptions.Fill,
        };
        _imeProxy.SetDynamicResource(Entry.TextColorProperty, "ThTextPrimary");
        _imeProxy.SetDynamicResource(Entry.PlaceholderColorProperty, "ThTextHint");
        _imeProxy.TextChanged += (_, e) =>
        {
            if (_imeSettingText) return;   // 我们自己塞进去的不算用户输入
            BottomScreenInput.RaiseText(e.NewTextValue ?? string.Empty);
        };
        _imeProxy.Completed += (_, _) => BottomScreenInput.RaiseDone();

        var imeHint = new Label
        {
            Text                  = "回车完成",
            FontFamily            = "Nunito",
            FontSize              = 10,
            VerticalTextAlignment = TextAlignment.Center,
            Margin                = new Thickness(8, 0, 0, 0),
        };
        imeHint.SetDynamicResource(Label.TextColorProperty, "ThTextDim");

        var imeRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection
            {
                new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto),
            },
        };
        imeRow.Add(_imeFieldLabel, 0, 0);
        imeRow.Add(_imeProxy,      1, 0);
        imeRow.Add(imeHint,        2, 0);

        _imeBar = new Border
        {
            StrokeShape      = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness  = 1,
            Padding          = new Thickness(10, 0),
            HeightRequest    = 44,
            Margin           = new Thickness(12, 8, 12, 0),
            VerticalOptions  = LayoutOptions.Start,
            HorizontalOptions = LayoutOptions.Fill,
            Content          = imeRow,
            Opacity          = 0.01,   // 空闲：看不见但仍在布局里（不可见控件拿不到焦点，所以用透明度）
            InputTransparent = true,   // 空闲：别挡住下屏页首部的触摸
        };
        _imeBar.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThActionMenuPanel");
        _imeBar.SetDynamicResource(Border.StrokeProperty, "ThActionMenuStroke");

        // 代理挂在 _root 之外单独一层：_root 会被页面重建 Clear，代理必须常驻
        var host = new Grid();
        host.Add(_root);
        host.Add(_imeBar);
        _versionPicker = new VersionPickerSheet((entry, version) =>
        {
            var main = _bound;
            if (main is not null)
                _ = main.ApplyVersionSelectionAsync(entry, version);
        })
        {
            ZIndex = 200,
        };
        host.Add(_versionPicker);
        Content = host;

        BottomScreenInput.Requested += OnProxyInputRequested;
        BottomScreenInput.StopRequested += OnProxyStopRequested;
        BottomScreenInput.PrimeRequested += OnProxyPrimeRequested;

        Loaded += (_, _) => BindMain();
        Unloaded += (_, _) =>
        {
            _ = _versionPicker.HideAsync();
            UnbindMain();
            BottomScreenState.Changed -= OnStateChanged;
            BottomScreenInput.Requested -= OnProxyInputRequested;
            BottomScreenInput.StopRequested -= OnProxyStopRequested;
            BottomScreenInput.PrimeRequested -= OnProxyPrimeRequested;
        };
        SizeChanged += (_, _) => ApplyDesignScale(Width, Height);

        BottomScreenState.Changed += OnStateChanged;
    }

    /// <summary>
    /// 上屏要打字了：输入条显形、填上预填值并聚焦，软键盘在下屏弹出。
    /// 延迟一点再聚焦，等上屏那一侧画完（太早焦点会被重建吃掉）。
    /// </summary>
    private void OnProxyInputRequested(BottomScreenInput.Request req)
    {
        _imeProxy.MaxLength = req.MaxLength > 0 ? req.MaxLength : int.MaxValue;
        _imeProxy.Keyboard  = req.Numeric ? Keyboard.Numeric : Keyboard.Default;
        SetProxyText(req.Initial);

        _imeFieldLabel.Text      = string.IsNullOrEmpty(req.Label) ? "输入" : req.Label;
        _imeFieldLabel.IsVisible = !string.IsNullOrEmpty(req.Label);

        _imeBar.Opacity          = 1;
        _imeBar.InputTransparent = false;

#if ANDROID
        // 输入连接只有在「窗口有焦点」时才会建立（IMM 的硬门槛，view 焦点不够）。
        // 上屏被触摸过之后窗口焦点在主屏：把下屏 Activity 提到前台，系统就会把
        // 窗口焦点给下屏（与冷启动时下屏拿焦点是同一条路）。手柄不受影响：
        // 下屏 Activity 把按键转发到同一个 GamepadRouter。
        // 注意不能给上屏加 NotFocusable：那样 WMS 会把焦点停在主屏空转（两屏都 null），
        // 反而谁都拿不到。上屏防抢输入法靠 AltFocusableIm（见 MainActivity）。
        Services.BottomScreen.FocusWindow();
#endif

        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(120), () =>
        {
            try { _imeProxy.Focus(); } catch { /* 页面已切走 */ }
            ShowProxyKeyboard();
        });

        // 程序化聚焦偶尔不会自动带出键盘（触摸聚焦才会），再补两次更稳：
        // 窗口焦点刚从上屏让出来时，第一次请求可能被输入法丢掉
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(520), () =>
        {
            if (BottomScreenInput.Active) ShowProxyKeyboard();
        });
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(950), () =>
        {
            if (BottomScreenInput.Active) ShowProxyKeyboard();
        });
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(1500), () =>
        {
            if (BottomScreenInput.Active) ShowProxyKeyboard();
        });
    }

    /// <summary>
    /// 显式请求下屏软键盘。代理框是代码聚焦的，Android 往往不会自动弹键盘
    /// （触摸聚焦才弹），所以这里直接调 InputMethodManager 请求一次。
    /// </summary>
    private void ShowProxyKeyboard()
    {
#if ANDROID
        try
        {
            if (_imeProxy.Handler?.PlatformView is not Android.Widget.EditText et) return;

            // 激活输入的那次按键，它的 UP 事件会把窗口焦点又拉回上屏
            // （WMS：按键 targeting 哪块屏就把哪块屏提到顶）。所以每次重试都要检查：
            // 下屏还没拿到窗口焦点就再提一次前台，直到焦点真的落在下屏。
            if (!et.HasWindowFocus) Services.BottomScreen.FocusWindow();

            // 下屏这块显示的窗口必须先拿到焦点，输入法才会把键盘画在这块屏上
            // （只看控件焦点不够：副屏窗口没焦点时 dumpsys 里 mCurrentFocus=null，
            //  这时任何 ShowSoftInput 都会被丢掉）
            try
            {
                var ctx = (Android.Content.Context?)et.Context;
                while (ctx is Android.Content.ContextWrapper wrapper && ctx is not Android.App.Activity)
                    ctx = wrapper.BaseContext;
                if (ctx is Android.App.Activity act)
                {
                    act.Window?.DecorView?.RequestFocus();
                }
            }
            catch { }

            // 代码聚焦不算「触摸聚焦」，Android 不会自动带出键盘；先走一遍触摸聚焦语义
            try { et.RequestFocusFromTouch(); } catch { }

            var imm = et.Context?.GetSystemService(Android.Content.Context.InputMethodService)
                      as Android.Views.InputMethods.InputMethodManager;
            if (imm is null) return;

            // 下屏窗口没有窗口焦点时，Focus() 不会触发 startInput，输入连接还挂在
            // 根视图上（dumpsys 里 mServedView=DecorView），ShowSoftInput 会被丢掉。
            // RestartInput 显式把输入连接重建到代理框上，不依赖窗口焦点。
            try { imm.RestartInput(et); } catch { }

            imm.ShowSoftInput(et, (Android.Views.InputMethods.ShowFlags)0);
            Android.Util.Log.Info("PKSAFE_IME",
                $"show req focused={et.IsFocused} winFocus={et.HasWindowFocus} active={imm.IsActive} accepting={imm.IsAcceptingText}");
        }
        catch { }
#endif
    }

    /// <summary>输入结束：放掉焦点，软键盘跟着收起，输入条重新隐身。</summary>
    private void OnProxyStopRequested()
    {
#if ANDROID
        try
        {
            if (_imeProxy.Handler?.PlatformView is Android.Widget.EditText et)
            {
                var imm = et.Context?.GetSystemService(Android.Content.Context.InputMethodService)
                          as Android.Views.InputMethods.InputMethodManager;
                imm?.HideSoftInputFromWindow(et.WindowToken, Android.Views.InputMethods.HideSoftInputFlags.None);
            }
        }
        catch { }
        // 按双屏状态重新套「上屏永不做输入法目标」策略（幂等）
        try { MainActivity.Current?.ApplyImeTargetPolicy(); } catch { }
#endif
        try { _imeProxy.Unfocus(); } catch { /* 页面已切走 */ }

        _imeBar.Opacity          = 0.01;
        _imeBar.InputTransparent = true;
    }

    /// <summary>上屏控件被别处改了值（手柄左右步进等）：同步到代理框，别让下一次敲字覆盖掉。</summary>
    private void OnProxyPrimeRequested(string text) => SetProxyText(text);

    /// <summary>给代理框塞文字（不算用户输入，不上抛）。</summary>
    private void SetProxyText(string text)
    {
        text ??= string.Empty;
        if (string.Equals(_imeProxy.Text, text, StringComparison.Ordinal)) return;

        _imeSettingText = true;
        try
        {
            _imeProxy.Text = text;
            try
            {
                _imeProxy.CursorPosition  = text.Length;
                _imeProxy.SelectionLength = 0;
            }
            catch { }
        }
        finally
        {
            _imeSettingText = false;
        }
    }

    /// <summary>
    /// 按「设计宽 512dp」排版后整体等比缩放到当前副屏，保证换机型时字号物理大小不变。
    /// </summary>
    private void ApplyDesignScale(double w, double h)
    {
        if (w <= 0 || h <= 0) return;

        double designW = DualScreenLayout.DesignBottomW;
        double designH = designW * h / w;

        _root.WidthRequest      = designW;
        _root.HeightRequest     = designH;
        _root.HorizontalOptions = LayoutOptions.Center;
        _root.VerticalOptions   = LayoutOptions.Center;
        _root.AnchorX           = 0.5;
        _root.AnchorY           = 0.5;
        _root.Scale             = w / designW;

        DiagLog.Add($"[BOTTOM] design scale={_root.Scale:F3} screen={w:F0}x{h:F0} design={designW:F0}x{designH:F0}");
    }

    // ── 与主屏的数据/动作绑定 ────────────────────────────────────────────

    private void BindMain()
    {
        var main = MainPage.Current;
        if (ReferenceEquals(main, _bound)) { Rebuild(); return; }

        UnbindMain();
        _bound = main;
        if (_bound is not null)
            _bound.BottomRefreshNeeded += OnMainChanged;

        Rebuild();
        DiagLog.Add($"[BOTTOM] page bound main={(_bound is null ? "null" : "确定")}");
    }

    private void UnbindMain()
    {
        if (_bound is not null)
            _bound.BottomRefreshNeeded -= OnMainChanged;
        _bound = null;
    }

    private void OnMainChanged()
    {
        // 首页数据（存档列表/光标）变了才需要重建首页；其它页的内容由各自页面推快照。
        if (BottomScreenState.Kind == BottomKind.Home) Rebuild();
    }

    private void OnStateChanged()
    {
        DiagLog.Add($"[BOTTOM] state -> {BottomScreenState.Kind}");

        // 首页绑的 MainPage 可能还没出现（副屏窗口先起来）：每次刷新都核对一次绑定。
        if (BottomScreenState.Kind is BottomKind.Home
            && !ReferenceEquals(_bound, MainPage.Current))
        {
            BindMain();
            return;
        }

        // 下屏浮层：同一份快照只是手柄挪了高亮行（十字上下）→ 只换高亮，不重建整页（重建会闪、会断掉正在进行的触摸）
        if (BottomScreenState.Kind == BottomKind.Sheet
            && _sheetShown
            && _sheetModel is not null
            && ReferenceEquals(BottomScreenState.Payload, _sheetModel))
        {
            ApplySheetHighlight();
            return;
        }

        // 双屏 1.4 详情态：同一份动作区快照只是十字挪了高亮行 → 只换高亮
        if (BottomScreenState.Kind == BottomKind.Detail
            && _sheetModel is null
            && _detailModel is not null
            && ReferenceEquals(BottomScreenState.Payload, _detailModel))
        {
            ApplyDetailHighlight();
            return;
        }

        // 双屏 1.4 格子页控件区：结构没变就只换文字，绝不重建（重建会把搜索框焦点/键盘销毁）
        if (BottomScreenState.Kind is BottomKind.Box or BottomKind.Bank
            && !_sheetShown
            && _gridControlsOnly
            && _gridPayload is not null
            && _gridKind == BottomScreenState.Kind
            && BottomScreenState.Payload is BottomGridModel cg
            && cg.ControlsOnly
            && cg.HasSearch == _gridPayload.HasSearch
            && cg.NavRight  == _gridPayload.NavRight)
        {
            _gridPayload = cg;
            UpdateGridChrome(cg);
            return;
        }

        // 格子页：结构没变（同一种格子页、同一套搜索行/右侧导航）就只换数据，
        // 绝不整页重建 —— 搜索时每敲一个字都会推一次快照，重建会把搜索框连同焦点一起销毁，
        // 表现为「打一个字键盘就掉、搜索页不对」。
        if (BottomScreenState.Kind is BottomKind.Box or BottomKind.Bank
            && !_sheetShown
            && _gridCanvas is not null
            && _gridPayload is not null
            && _gridKind == BottomScreenState.Kind
            && BottomScreenState.Payload is BottomGridModel g
            && g.HasSearch == _gridPayload.HasSearch
            && g.NavRight  == _gridPayload.NavRight)
        {
            bool sameSlots = ReferenceEquals(g.Slots, _gridPayload.Slots);
            _gridPayload  = g;
            _gridCursor   = g.Cursor;
            _gridSelected = g.Selected;
            _gridGrab     = g.Grab;
            UpdateGridChrome(g);
            if (sameSlots) _gridCanvas.InvalidateSurface();
            else           ApplyGridSlots(g);
            return;
        }

        Rebuild();
    }

    // ── 界面重建 ────────────────────────────────────────────────────────

    private void Rebuild()
    {
        CancelHold();
        _root.Clear();
        // 每页重画前把画布框线复位成默认值：个别页面（编辑器）会为了底部按钮留白临时改它，
        // 不复位会把改动带到下一页。
        _root.Padding    = new Thickness(12, 8, 12, 8);
        _root.RowSpacing = 8;
        _gridCanvas = null;
        _gridControlsOnly = false;
        _detailModel = null;
        _detailRowViews.Clear();
        // 浮层（Sheet）不替换底页：先把浮层下面那一页照原样画出来，再把弹窗叠上去。
        var stateKind = BottomScreenState.Kind;
        _sheetShown = stateKind == BottomKind.Sheet;
        _buildKind = stateKind == BottomKind.Sheet ? BottomScreenState.BaseKind    : stateKind;
        _buildObj  = stateKind == BottomKind.Sheet ? BottomScreenState.BasePayload : BottomScreenState.Payload;
        _gridKind = _buildKind;
        _infoNum = _infoName = _infoLevel = null;
        _infoTypes = null;
        _infoType1 = _infoType2 = null;
        _infoType1Text = _infoType2Text = null;
        _gridSearch = null;
        _searchBtn = null;
        _searchPanel = null;
        _saveChipView = null;
        _bannerLabel = null;
        _boxNameLabel = null;
        _slotRects = null;
        _sheetModel = null;
        _sheetRowViews.Clear();

        switch (_buildKind)
        {
            case BottomKind.Dex:
                BuildDex();
                break;
            case BottomKind.Gift:
                BuildGift();
                break;
            case BottomKind.Box:
            case BottomKind.Bank:
                BuildGrid();
                break;
            case BottomKind.Detail:
                BuildDetail();
                break;
            case BottomKind.Settings:
                BuildMenu();
                break;
            case BottomKind.Editor:
                BuildEditor();
                break;
            default:
                BuildHome();
                break;
        }

        if (stateKind == BottomKind.Sheet && BottomScreenState.Payload is BottomSheetModel sheet)
            AddSheetOverlay(sheet);
    }

    // ── 首页 ────────────────────────────────────────────────────────────

    private void BuildHome()
    {
        var main  = _bound;
        int count = main?.BottomCardCount ?? 0;

        _root.RowDefinitions = new RowDefinitionCollection
        {
            new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto),
        };

        _root.Add(BuildHeader(UiText.SaveCount, $"{count} 个存档"), 0, 0);
        _root.Add(BuildCardList(main), 0, 1);
        _root.Add(BuildTiles(main), 0, 2);
        _root.Add(BuildHints(new[]
        {
            new BottomHint { Spec = new HintSpec("A", HintPalette.AccentConfirm, UiText.HintSelect,   () => GamepadRouter.Tap(KeyMap.ConfirmKey)) },
            new BottomHint { Spec = new HintSpec("B", HintPalette.AccentCancel,  UiText.HintBack,     () => GamepadRouter.Tap(KeyMap.CancelKey)) },
            new BottomHint { Spec = new HintSpec(UiText.KeySelectChar, HintPalette.AccentSave, UiText.HintSettings, () => GamepadRouter.Tap(KeyMap.SelectKey)) },
        }), 0, 3);
    }

    /// <param name="flushRight">
    /// 统计徽章靠到页面右边界：与正文同一个右留边（不是贴屏幕边），
    /// 用在图鉴页第一行这种「徽章要占满整行宽度」的场景。
    /// </param>
    private View BuildHeader(string title, string badgeText, bool flushRight = false)
    {
        var titleLabel = new Label
        {
            Text = title,
            FontFamily = "Quicksand",
            FontSize = 13,
            CharacterSpacing = 1.5,
            TextColor = Res("ThTextDim", Color.FromArgb("#8892B5")),
            VerticalOptions = LayoutOptions.Center,
        };

        var badge = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 6 },
            BackgroundColor = Res("ThBadgeBg", Color.FromArgb("#182242")),
            Stroke = Brush.Transparent,
            Padding = new Thickness(10, 3),
            HorizontalOptions = LayoutOptions.End,
            VerticalOptions = LayoutOptions.Start,
            IsVisible = !string.IsNullOrEmpty(badgeText),
            Content = new Label
            {
                Text = badgeText,
                FontFamily = "NunitoBold",
                FontSize = 11,
                TextColor = Res("ThTextHint", Color.FromArgb("#3D4A6E")),
            },
        };

        var row = new Grid
        {
            ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) },
            VerticalOptions = LayoutOptions.Start,
        };
        row.Add(titleLabel, 0, 0);
        row.Add(badge, 1, 0);
        return row;
    }

    private View BuildCardList(MainPage? main)
    {
        var cards = main?.BottomCards;
        if (cards is null || cards.Count == 0)
        {
            return new Label
            {
                Text = "没有找到存档，请在「设置」中添加文件夹。",
                FontFamily = "Nunito",
                FontSize = 12,
                TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalOptions = LayoutOptions.Center,
            };
        }

        var stack = new VerticalStackLayout { Spacing = 8 };
        foreach (var vm in cards)
        {
            var card = BuildCard(vm, main!);
            stack.Children.Add(card);
        }
        return new ScrollView { Content = stack };
    }

    private View BuildCard(MainPage.SaveCardViewModel vm, MainPage main)
    {
        var accent = new BoxView
        {
            WidthRequest = 4,
            CornerRadius = 2,
            VerticalOptions = LayoutOptions.Fill,
            Color = vm.GameColorDark,
        };

        var badge = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 6 },
            // 跟随游戏配色取深色（与左边 4px 竖条同色），不再写死 #0E1730：
            // 浅色主题下卡片是白底，写死深藏青会变成一块突兀的黑块；深底 + 浅字在任何主题下都成立。
            BackgroundColor = vm.GameColorDark,
            Stroke = Brush.Transparent,
            Padding = new Thickness(7, 2),
            VerticalOptions = LayoutOptions.Center,
            Content = new Label
            {
                Text = vm.GameShortName,
                FontFamily = "NunitoExtraBold",
                FontSize = 11,
                TextColor = vm.GameColorLight,
            },
        };

        var info = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
        var name = new Label
        {
            FontFamily = "QuicksandExtraBold",
            FontSize = 14,
            TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
        };
        name.SetBinding(Label.TextProperty, nameof(MainPage.SaveCardViewModel.TrainerName));
        var sub = new Label
        {
            FontFamily = "Nunito",
            FontSize = 9,
            TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
        };
        sub.SetBinding(Label.TextProperty, nameof(MainPage.SaveCardViewModel.VersionLabel));

        // 首页存档卡保留完整描述（ID · 箱数 · 游戏时间）——「取消 ID」只针对底栏小存档入口，
        // 首页这张卡是认存档的主视觉，信息照旧全给。
        var detail = new Label
        {
            FontFamily = "Nunito",
            FontSize = 8.5,
            TextColor = Res("ThTextHint", Color.FromArgb("#3D4A6E")),
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
        };
        detail.SetBinding(Label.TextProperty, nameof(MainPage.SaveCardViewModel.DetailLine));

        info.Children.Add(name);
        info.Children.Add(sub);
        info.Children.Add(detail);

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection
            {
                new(new GridLength(4)), new(GridLength.Auto), new(GridLength.Star),
            },
            ColumnSpacing = 8,
            Padding = new Thickness(10, 8),
            BackgroundColor = Colors.Transparent,
        };
        row.Add(accent, 0, 0);
        row.Add(badge, 1, 0);
        row.Add(info, 2, 0);

        var card = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 12 },
            Padding = 0,
            BindingContext = vm,
            Content = row,
        };
        card.SetBinding(Border.BackgroundColorProperty, nameof(MainPage.SaveCardViewModel.CardBackground));
        card.SetBinding(Border.StrokeProperty, nameof(MainPage.SaveCardViewModel.CardStroke));
        card.SetBinding(Border.StrokeThicknessProperty, nameof(MainPage.SaveCardViewModel.CardStrokeThickness));
        // 轻点/长按统一走 LongPress 一套原生触摸，不再叠 TapGestureRecognizer（两套监听会互相覆盖）
        LongPress.SetTapCommand(card, new Command(() => main.BottomPickCard(vm)));
        LongPress.SetCommand(card, new Command(() => _ = ShowVersionPickerAsync(main, vm)));

        var host = new Grid();
        host.Children.Add(card);
        return host;
    }

    private async Task ShowVersionPickerAsync(MainPage main, MainPage.SaveCardViewModel vm)
    {
        try
        {
            try { HapticFeedback.Default.Perform(HapticFeedbackType.LongPress); } catch { }

            var entry = vm.Entry;
            var options = SaveVersionResolver.GetManualOptions(entry);
            if (options.Count == 0)
            {
                main.ShowHomeTip("该存档的版本已由数据确定");
                return;
            }

            GameVersion? manual = SaveVersionResolver.TryGetValidOverrideForEntry(entry, out var mv) && options.Contains(mv)
                ? mv
                : null;
            await _versionPicker.ShowAsync(entry, options, manual, entry.Japanese, vm.TrainerName);
        }
        catch (Exception ex)
        {
            CrashLog.Write("BottomScreenPage.VersionPicker", ex);
        }
    }

    private View BuildTiles(MainPage? main)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection
            {
                new(GridLength.Star), new(GridLength.Star), new(GridLength.Star),
                new(GridLength.Star), new(GridLength.Star),
            },
            ColumnSpacing = 8,
        };

        (string Text, string Icon, string Color)[] tiles =
        {
            ("神秘礼物", Theme.Ph.Gift, "#FF6B9D"),
            ("导出",     Theme.Ph.Export, "#FF9F43"),
            ("箱子",     Theme.Ph.Package, "#3B8BFF"),
            ("银行",     Theme.Ph.Bank, "#34D990"),
            ("图鉴",     Theme.Ph.Stack, "#A855E2"),
        };

        for (int i = 0; i < tiles.Length; i++)
        {
            int tile = i;
            var (text, icon, color) = tiles[i];

            var iconBg = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 9 },
                Stroke = Brush.Transparent,
                BackgroundColor = Color.FromArgb(color).WithAlpha(0.14f),
                WidthRequest = 34,
                HeightRequest = 34,
                HorizontalOptions = LayoutOptions.Center,
                Content = new Label
                {
                    Text = icon,
                    FontFamily = "Phosphor",
                    FontSize = 20,
                    TextColor = Color.FromArgb(color),
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                },
            };

            var tileView = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                BackgroundColor = Res("ThCardBg", Color.FromArgb("#131B35")),
                Stroke = Res("ThTileStroke", Color.FromArgb("#1E2A4A")),
                StrokeThickness = 1,
                HeightRequest = 70,
                Content = new VerticalStackLayout
                {
                    Spacing = 5,
                    VerticalOptions = LayoutOptions.Center,
                    HorizontalOptions = LayoutOptions.Center,
                    Children =
                    {
                        iconBg,
                        new Label
                        {
                            Text = text,
                            FontFamily = "NunitoBold",
                            FontSize = 11,
                            HorizontalTextAlignment = TextAlignment.Center,
                            TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                        },
                    },
                },
            };

            tileView.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(() =>
                {
                    DiagLog.Add($"[BOTTOM] tile {tile} tapped");
                    main?.BottomTile(tile);
                }),
            });

            grid.Add(tileView, i, 0);
        }

        return grid;
    }

    // ── 图鉴（照搬右栏两列：左列标题 + 底部存档 chip，右列物种块贴右下） ──

    private void BuildDex()
    {
        if (_buildObj is not BottomDexModel m) { BuildHome(); return; }

        _root.RowDefinitions = new RowDefinitionCollection
        {
            new(GridLength.Star), new(GridLength.Auto),
        };

        var cols = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection
            {
                new(GridLength.Star), new(new GridLength(118)),
            },
        };

        // 第一行：左「图鉴」标题 + 右侧「见？捕？」统计，统计跨两列直贴屏幕右边
        var head = BuildHeader(m.Title, m.Caught, flushRight: true);
        cols.Add(head, 0, 0);
        Grid.SetColumnSpan(head, 2);

        // 右列：物种块（名字 / 编号 / 捕获状态 / 属性胶囊），定稿放在下屏正中
        var species = new VerticalStackLayout
        {
            Spacing = 2,
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Center,
        };

        species.Children.Add(new Label
        {
            Text = m.SpeciesName,
            FontFamily = "QuicksandExtraBold",
            FontSize = 18,
            TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
            HorizontalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.TailTruncation,
            MaxLines = 1,
        });
        species.Children.Add(new Label
        {
            Text = m.SpeciesNum,
            FontFamily = "Nunito",
            FontSize = 10,
            TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
            HorizontalTextAlignment = TextAlignment.Center,
        });

        if (m.Pills.Count > 0)
        {
            var pills = new HorizontalStackLayout
            {
                Spacing = 4,
                HorizontalOptions = LayoutOptions.Center,
                Margin = new Thickness(0, 3, 0, 0),
            };
            foreach (var p in m.Pills)
            {
                pills.Children.Add(new Border
                {
                    StrokeShape = new RoundRectangle { CornerRadius = 5 },
                    BackgroundColor = p.Color.WithAlpha(0.85f),
                    Stroke = Brush.Transparent,
                    Padding = new Thickness(7, 2),
                    Content = new Label
                    {
                        Text = p.Text,
                        FontFamily = "NunitoBold",
                        FontSize = 9,
                        TextColor = Colors.White,
                    },
                });
            }
            species.Children.Add(pills);
        }

        if (!string.IsNullOrWhiteSpace(m.Note))
        {
            species.Children.Add(new Label
            {
                Text = m.Note,
                FontFamily = "Nunito",
                FontSize = 9,
                TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                HorizontalTextAlignment = TextAlignment.Center,
                LineBreakMode = LineBreakMode.WordWrap,
                MaxLines = 3,
            });
        }

        // 定稿：物种块短按=切换存档、长按=重新扫描 —— 和实体 Select 键完全同一套判定：
        // 按下＝按下 Select、松开＝抬起 Select，交给图鉴页的 ArmHoldSelect / ReleaseSelect 判长短按
        // （短按开存档切换浮层、按住 450ms 重新扫描）。不要在这里再写一份长短按，也不要直接调扫描。
        AttachKeyHold(species, KeyMap.SelectKey);
        // 定稿：物种块跨两列、整块居中（下屏正中间），标题栏和底部存档胶囊各占上下两端
        cols.Add(species, 0, 0);
        Grid.SetColumnSpan(species, 2);

        _root.Add(cols, 0, 0);
        // 底栏徽章：Select「切换存档」（按/放 Select 键：短按=切换存档、长按=重新扫描）+ B「返回」。
        // 徽章只是触屏快捷入口，语义跟实体键完全一致；不再做成「点一下直接扫描」。
        var hintRow = new HorizontalStackLayout { Spacing = 6, HorizontalOptions = LayoutOptions.Center };
        var selectChip = HintChips.Create(UiText.KeySelectChar, HintPalette.AccentSave, UiText.HintSwitchSave, onTap: null);
        AttachKeyHold(selectChip, KeyMap.SelectKey);
        hintRow.Children.Add(selectChip);
        if (m.OnBack is not null)
        {
            var backChip = HintChips.Create(KeyMap.Cancel.Glyph, HintPalette.AccentCancel, UiText.HintBack, () => m.OnBack());
            hintRow.Children.Add(backChip);
        }

        // 底栏：左存档入口、中徽章（徽章永远屏幕居中，与箱子/银行/礼物同一套底栏规范）
        _saveChipView = SaveChip(m.SaveName, m.SaveMeta, m.SaveIcon, m.OnSaveChip);
        _root.Add(StackBar(_saveChipView, hintRow, null), 0, 1);
    }

    // ── 礼物（照搬右栏：标题 + 张数 + 搜索栏 + 导入 / 已领取） ────────────

    private void BuildGift()
    {
        if (_buildObj is not BottomGiftModel m) { BuildHome(); return; }

        _root.RowDefinitions = new RowDefinitionCollection
        {
            new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto),
        };

        _root.Add(BuildHeader(m.Title, m.Count), 0, 0);

        if (m.HasSearch)
        {
            _root.Add(BuildSearchBar(m.SearchText, m.SearchHint, m.OnSearch, m.OnClearSearch), 0, 1);
        }

        var body = new VerticalStackLayout { Spacing = 8, VerticalOptions = LayoutOptions.Start };
        if (!string.IsNullOrWhiteSpace(m.StatusText))
        {
            body.Children.Add(new Label
            {
                Text = m.StatusText,
                FontFamily = "Nunito",
                FontSize = 10,
                TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                LineBreakMode = LineBreakMode.WordWrap,
                MaxLines = 3,
            });
        }
        body.Children.Add(ActionButton(m.PrimaryText,   "#34D990", m.OnPrimary));
        body.Children.Add(ActionButton(m.SecondaryText, "#FF9F43", m.OnSecondary));
        _root.Add(body, 0, 2);

        _saveChipView = SaveChip(m.SaveName, m.SaveMeta, m.SaveIcon, m.OnSaveChip);
        _root.Add(StackBar(
            _saveChipView,
            BuildHints(m.Hints.Count > 0 ? m.Hints : new[]
            {
                new BottomHint { Spec = new HintSpec("B", HintPalette.AccentCancel, UiText.HintBack, () => m.OnBack?.Invoke()) },
            }),
            null), 0, 3);
    }

    /// <summary>
    /// 底栏统一排版：左存档入口、中间徽章、右侧导航，三者同处一格互相叠放，
    /// 各自靠对齐定位 —— 徽章因此永远是「屏幕正中间 + 底部居中」，不会被左右两件推偏。
    /// </summary>
    private static View StackBar(View? left, View center, View? right)
    {
        var bar = new Grid
        {
            Margin = new Thickness(0, 2, 0, 0),
            HorizontalOptions = LayoutOptions.Fill,
        };

        if (left is not null)
        {
            left.HorizontalOptions = LayoutOptions.Start;
            left.VerticalOptions   = LayoutOptions.Center;
            bar.Add(left, 0, 0);
        }

        center.HorizontalOptions = LayoutOptions.Center;
        center.VerticalOptions   = LayoutOptions.Center;
        bar.Add(center, 0, 0);

        if (right is not null)
        {
            right.HorizontalOptions = LayoutOptions.End;
            right.VerticalOptions   = LayoutOptions.Center;
            bar.Add(right, 0, 0);
        }

        return bar;
    }

    private static View ActionButton(string text, string colorHex, Action? onTap)
    {
        var color = Color.FromArgb(colorHex);
        var border = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 9 },
            BackgroundColor = color.WithAlpha(0.14f),
            Stroke = color.WithAlpha(0.55f),
            StrokeThickness = 1,
            HeightRequest = 40,
            Content = new Label
            {
                Text = text,
                FontFamily = "NunitoBold",
                FontSize = 11,
                TextColor = color,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
            },
        };
        border.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => onTap?.Invoke()) });
        return border;
    }

    // ── 箱子 / 银行（换箱导航 + 搜索栏 + 6×5 格子 + 信息条 + 底栏） ──────

    private void BuildGrid()
    {
        var m = _buildObj as BottomGridModel;

        // 双屏 1.4：格子画在上屏，下屏只保留控件区（换箱行 + 整行搜索 + 底栏）
        if (m?.ControlsOnly == true)
        {
            _gridControlsOnly = true;
            BuildControlsOnly(m);
            _gridPayload = m;
            return;
        }

        _root.RowDefinitions = new RowDefinitionCollection
        {
            new(GridLength.Auto),   // 换箱行
            new(GridLength.Star),   // 6×5 格子（搜索浮层、信息三行都挂这一格，不占行高）
            new(GridLength.Auto),   // 底栏：存档胶囊 / 徽章 / 右侧导航
        };

        _root.Add(BuildBoxNav(m), 0, 0);

        var canvas = new SKCanvasView
        {
            EnableTouchEvents = true,
            BackgroundColor = Colors.Transparent,
        };
        canvas.PaintSurface += OnGridPaint;
        canvas.Touch += (s, e) => OnGridTouch(m, s, e);
        _gridCanvas = canvas;
        _root.Add(canvas, 0, 1);

        // 搜索＝单屏横屏那套浮层：放大镜按钮浮在画布左上角、点开才出输入框，
        // 两者都挂画布这一格（ZIndex），不参与行测量，格子高度不受影响。
        if (m?.HasSearch == true)
        {
            _searchBtn = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                BackgroundColor = Res("ThCardBg", Color.FromArgb("#131B35")),
                Stroke = Res("ThNavBtnStroke", Color.FromArgb("#1E2A4A")),
                StrokeThickness = 1,
                WidthRequest = 34,
                HeightRequest = 28,
                Margin = new Thickness(10, 2, 0, 0),
                HorizontalOptions = LayoutOptions.Start,
                VerticalOptions = LayoutOptions.Start,
                ZIndex = 10,
                Content = new Label
                {
                    Text = Theme.Ph.MagnifyingGlass,
                    FontFamily = "Phosphor",
                    FontSize = 14,
                    TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                },
            };
            _searchBtn.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(() => SetBottomSearchOpen(true)),
            });
            _root.Add(_searchBtn, 0, 1);

            _searchPanel = BuildSearchBar(
                m.SearchText, m.SearchHint, m.OnSearch,
                () => { m.OnClearSearch?.Invoke(); SetBottomSearchOpen(false); },
                overlay: true);
            _searchPanel.IsVisible = false;
            _root.Add(_searchPanel, 0, 1);
        }

        // 信息：编号 / 名字 / 等级 三行，贴在格子区左下角（正好在存档胶囊上方），
        // 挂画布这一格当浮层、不参与行测量 —— 原来那条信息行的高度整块还给格子。
        _infoNum = new Label
        {
            FontFamily = "Nunito",
            FontSize = 10,
            TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
            Text = m?.InfoNum ?? "",
        };
        _infoName = new Label
        {
            FontFamily = "NunitoBold",
            FontSize = 10,
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
            TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
            Text = m?.InfoName ?? "",
        };
        _infoLevel = new Label
        {
            FontFamily = "Nunito",
            FontSize = 9,
            TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
            Text = m?.InfoLevel ?? "",
        };
        var infoTypes = CreateInfoTypeRow(8.5, 6, 1);
        _infoTypes = infoTypes.Row;
        _infoType1 = infoTypes.B1; _infoType1Text = infoTypes.L1;
        _infoType2 = infoTypes.B2; _infoType2Text = infoTypes.L2;
        var infoCol = new VerticalStackLayout
        {
            Spacing = 0,
            Margin = new Thickness(10, 0, 0, 2),
            HorizontalOptions = LayoutOptions.Start,
            VerticalOptions = LayoutOptions.End,
            ZIndex = 9,
        };
        infoCol.Children.Add(_infoNum);
        infoCol.Children.Add(_infoName);
        infoCol.Children.Add(_infoTypes);
        infoCol.Children.Add(_infoLevel);
        _root.Add(infoCol, 0, 1);
        ApplyInfoTypes(m?.InfoTypeId1 ?? -1, m?.InfoTypeId2 ?? -1);

        // 底栏：左存档入口、中间徽章（屏幕居中）、右侧「银行 ▸ / 箱子 ▸」
        _saveChipView = SaveChip(m?.SaveName, m?.SaveMeta, m?.SaveIcon, m?.OnSaveChip);

        Border? navBtn = null;
        if (m is not null && !string.IsNullOrEmpty(m.NavRight))
        {
            var nav = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                BackgroundColor = Res("ThNavBtnBg", Color.FromArgb("#16233F")),
                Stroke = Res("ThNavBtnStroke", Color.FromArgb("#1E2A4A")),
                StrokeThickness = 1,
                Padding = new Thickness(12, 0),
                HeightRequest = 34,          // 与存档入口紧凑档同高，底栏三件一条线
                VerticalOptions = LayoutOptions.Center,
                Content = new Label
                {
                    Text = m.NavRight,
                    FontFamily = "NunitoBold",
                    FontSize = 11,
                    TextColor = Res("ThTextPrimary", Colors.White),
                    VerticalOptions = LayoutOptions.Center,
                },
            };
            nav.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => m.OnNavRight?.Invoke()) });
            navBtn = nav;
        }

        _root.Add(StackBar(_saveChipView, BuildHints(m?.Hints ?? Array.Empty<BottomHint>()), navBtn), 0, 2);

        _gridPayload = m;
        ApplyGridSlots(m);
    }

    /// <summary>
    /// 双屏 1.4 控件区：上屏画 6×5 格子 + 信息条，下屏只保留
    /// 换箱行（◀ 箱名/标题 ▶）+ 整行搜索（高 34 + 上下边距 4）+ 底栏（存档胶囊 / 徽章 / 右侧导航）。
    /// </summary>
    private void BuildControlsOnly(BottomGridModel m)
    {
        _root.RowDefinitions = new RowDefinitionCollection
        {
            new(GridLength.Auto),   // 换箱行
            new(GridLength.Auto),   // 整行搜索（HasSearch 时）
            new(GridLength.Star),   // 余量
            new(GridLength.Auto),   // 底栏：存档胶囊 / 徽章 / 右侧导航
        };

        _root.Add(BuildBoxNav(m), 0, 0);

        if (m.HasSearch)
        {
            // 与礼物页同一份整行搜索（高 34 + 上下边距 4，约 42dp）
            _root.Add(BuildSearchBar(m.SearchText, m.SearchHint, m.OnSearch, m.OnClearSearch), 0, 1);
        }

        // 双屏 1.4：宝可梦信息（编号 / 名字 / 等级）居中显示在下屏中间余量区
        _infoNum = new Label
        {
            FontFamily = "Nunito",
            FontSize = 10,
            TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
            HorizontalTextAlignment = TextAlignment.Center,
            Text = m.InfoNum,
        };
        _infoName = new Label
        {
            FontFamily = "NunitoBold",
            FontSize = 12,
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
            TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
            HorizontalTextAlignment = TextAlignment.Center,
            Text = m.InfoName,
        };
        _infoLevel = new Label
        {
            FontFamily = "Nunito",
            FontSize = 10,
            TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
            HorizontalTextAlignment = TextAlignment.Center,
            Text = m.InfoLevel,
        };
        var infoTypes = CreateInfoTypeRow(8.5, 7, 1.5);
        _infoTypes = infoTypes.Row;
        _infoType1 = infoTypes.B1; _infoType1Text = infoTypes.L1;
        _infoType2 = infoTypes.B2; _infoType2Text = infoTypes.L2;
        var infoCol = new VerticalStackLayout
        {
            Spacing = 2,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
        };
        infoCol.Children.Add(_infoNum);
        infoCol.Children.Add(_infoName);
        infoCol.Children.Add(_infoTypes);
        infoCol.Children.Add(_infoLevel);
        _root.Add(infoCol, 0, 2);
        ApplyInfoTypes(m.InfoTypeId1, m.InfoTypeId2);

        _saveChipView = SaveChip(m.SaveName, m.SaveMeta, m.SaveIcon, m.OnSaveChip);

        Border? navBtn = null;
        if (!string.IsNullOrEmpty(m.NavRight))
        {
            var nav = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                BackgroundColor = Res("ThNavBtnBg", Color.FromArgb("#16233F")),
                Stroke = Res("ThNavBtnStroke", Color.FromArgb("#1E2A4A")),
                StrokeThickness = 1,
                Padding = new Thickness(12, 0),
                HeightRequest = 34,
                VerticalOptions = LayoutOptions.Center,
                Content = new Label
                {
                    Text = m.NavRight,
                    FontFamily = "NunitoBold",
                    FontSize = 11,
                    TextColor = Res("ThTextPrimary", Colors.White),
                    VerticalOptions = LayoutOptions.Center,
                },
            };
            nav.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => m.OnNavRight?.Invoke()) });
            navBtn = nav;
        }

        _root.Add(StackBar(_saveChipView, BuildHints(m.Hints), navBtn), 0, 3);
    }

    // ── 双屏 1.4 详情态：下屏动作区（Y 叫声 / X 存入 / 放生 / 编辑 等） ────────

    private void BuildDetail()
    {
        var m = _buildObj as BottomDetailModel;
        if (m is null) { BuildHome(); return; }

        _detailModel = m;
        _detailRowViews.Clear();

        _root.RowDefinitions = new RowDefinitionCollection
        {
            new(GridLength.Auto),   // 标题（名字 · Lv）
            new(GridLength.Star),   // 动作按钮
            new(GridLength.Auto),   // 底部徽章（B 返回 / L1 R1 切换）
        };

        var header = new VerticalStackLayout { Spacing = 2, HorizontalOptions = LayoutOptions.Center };
        header.Add(new Label
        {
            Text = m.Title,
            FontFamily = "QuicksandExtraBold",
            FontSize = 16,
            TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
            HorizontalTextAlignment = TextAlignment.Center,
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
        });
        if (!string.IsNullOrEmpty(m.Subtitle))
        {
            header.Add(new Label
            {
                Text = m.Subtitle,
                FontFamily = "Nunito",
                FontSize = 10,
                TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                HorizontalTextAlignment = TextAlignment.Center,
                MaxLines = 1,
                LineBreakMode = LineBreakMode.TailTruncation,
            });
        }
        _root.Add(header, 0, 0);

        var actions = new VerticalStackLayout
        {
            Spacing = 8,
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Fill,
        };
        for (int i = 0; i < m.Actions.Count; i++)
        {
            var a = m.Actions[i];
            int index = i;
            var color = Color.FromArgb(a.ColorHex);

            var line = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new(GridLength.Auto), new(GridLength.Star),
                },
                ColumnSpacing = 10,
                VerticalOptions = LayoutOptions.Center,
            };

            line.Add(new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 6 },
                BackgroundColor = color.WithAlpha(0.14f),
                Stroke = color.WithAlpha(0.55f),
                StrokeThickness = 1,
                WidthRequest = 30,
                HeightRequest = 24,
                VerticalOptions = LayoutOptions.Center,
                Content = new Label
                {
                    Text = a.Key,
                    FontFamily = "NunitoBold",
                    FontSize = 11,
                    TextColor = color,
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                },
            }, 0, 0);

            line.Add(new Label
            {
                Text = a.Text,
                FontFamily = "NunitoBold",
                FontSize = 13,
                TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
                VerticalOptions = LayoutOptions.Center,
                MaxLines = 1,
                LineBreakMode = LineBreakMode.TailTruncation,
            }, 1, 0);

            var row = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 10 },
                BackgroundColor = Res("ThSettingsRow", Color.FromArgb("#111827")),
                Stroke = Res("ThDivider", Color.FromArgb("#1E2A4A")),
                StrokeThickness = 1,
                Padding = new Thickness(12, 9),
                HeightRequest = 44,
                Content = line,
            };
            row.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(() =>
                {
                    m.Cursor = index;
                    ApplyDetailHighlight();
                    a.OnTap();
                }),
            });
            _detailRowViews.Add(row);
            actions.Add(row);
        }

        _root.Add(actions, 0, 1);

        // 详情动作区底部徽章：L1 / B 返回 / R1 保持顺序，整组居中
        var hints = BuildHints(m.Hints);
        hints.HorizontalOptions = LayoutOptions.Center;
        _root.Add(hints, 0, 2);

        ApplyDetailHighlight();
        MeasureActionRowHeight();
    }

    /// <summary>
    /// 量一次详情页动作行（叫声 / 存入银行 / 放生 / 编辑宝可梦）的真实高度，存起来给编辑器底部
    /// 「返回 / 保存」用，让两块屏的按钮厚度完全一致，而不是各自猜一个数字。
    /// </summary>
    private void MeasureActionRowHeight()
    {
        if (_detailRowViews.Count == 0) return;
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(220), () =>
        {
            var h = _detailRowViews[0].Height;
            if (h <= 1) return;
            _actionRowHeight = h;
            DiagLog.Add($"[HGT] detailRow={h:F1}");
        });
    }

    private void ApplyDetailHighlight()
    {
        if (_detailModel is not { } m) return;
        var normalBg = Res("ThSettingsRow", Color.FromArgb("#111827"));
        var normalSt = Res("ThDivider", Color.FromArgb("#1E2A4A"));
        var focusBg  = Res("ThSettingsRowFocus", Color.FromArgb("#182845"));
        var accent   = Res("ThAccent", Color.FromArgb("#3B8BFF"));
        for (int i = 0; i < _detailRowViews.Count; i++)
        {
            bool on = i == m.Cursor;
            _detailRowViews[i].BackgroundColor = on ? focusBg : normalBg;
            _detailRowViews[i].Stroke          = on ? accent : normalSt;
        }
    }

    private View BuildBoxNav(BottomGridModel? m)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection
            {
                new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto),
            },
            ColumnSpacing = 8,
            HeightRequest = 40,
        };

        grid.Add(NavArrow(Theme.Ph.CaretLeft,  () => m?.OnStep(-1)), 0, 0);

        var center = new VerticalStackLayout
        {
            Spacing = 0,
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Center,
        };
        var nameLabel = new Label
        {
            Text = m?.BoxName ?? "",
            FontFamily = "QuicksandExtraBold",
            FontSize = 15,
            TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
            HorizontalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.TailTruncation,
            MaxLines = 1,
        };
        _boxNameLabel = nameLabel;
        center.Children.Add(nameLabel);

        _bannerLabel = new Label
        {
            Text = string.IsNullOrEmpty(m?.Banner) ? (m?.Title ?? "") : $"{m?.Title} · {m?.Banner}",
            FontFamily = "Nunito",
            FontSize = 8,
            TextColor = Res("ThTextHint", Color.FromArgb("#3D4A6E")),
            HorizontalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.TailTruncation,
            MaxLines = 1,
        };
        center.Children.Add(_bannerLabel);
        grid.Add(center, 1, 0);

        grid.Add(NavArrow(Theme.Ph.CaretRight, () => m?.OnStep(1)), 2, 0);
        return grid;
    }

    /// <summary>
    /// 搜索栏（照搬主屏那条：放大镜 + Entry + ✕）。
    /// <paramref name="overlay"/> = true 时按横屏口径做成浮层：160×32、贴画布左上角、不吃行高。
    /// </summary>
    private View BuildSearchBar(string? text, string? hint, Action<string>? onSearch, Action? onClear, bool overlay = false)
    {
        var bar = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 9 },
            BackgroundColor = Res("ThCardBg", Color.FromArgb("#131B35")),
            Stroke = Res("ThNavBtnStroke", Color.FromArgb("#1E2A4A")),
            StrokeThickness = 1,
            HeightRequest = overlay ? 32 : 34,
            Margin = overlay ? new Thickness(10, 2, 0, 0) : new Thickness(0, 4, 0, 4),
        };

        if (overlay)
        {
            bar.WidthRequest = 160;
            bar.HorizontalOptions = LayoutOptions.Start;
            bar.VerticalOptions = LayoutOptions.Start;
            bar.ZIndex = 11;
        }

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection
            {
                new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto),
            },
        };

        row.Add(new Label
        {
            Text = Theme.Ph.MagnifyingGlass,
            FontFamily = "Phosphor",
            FontSize = 13,
            TextColor = Res("ThTextDim", Color.FromArgb("#8892B5")),
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(9, 0, 0, 0),
        }, 0, 0);

        var entry = new Entry
        {
            Text = text ?? "",
            Placeholder = string.IsNullOrEmpty(hint) ? UiText.SearchSpecies : hint,
            FontFamily = "Nunito",
            FontSize = 11,
            TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
            PlaceholderColor = Res("ThTextHint", Color.FromArgb("#3D4A6E")),
            BackgroundColor = Colors.Transparent,
            Margin = new Thickness(4, 0, 4, 0),
            ReturnType = ReturnType.Search,
        };
        entry.TextChanged += (_, e) => onSearch?.Invoke(e.NewTextValue ?? "");
        _gridSearch = entry;
        row.Add(entry, 1, 0);

        var clear = new Label
        {
            Text = "✕",
            FontFamily = "NunitoBold",
            FontSize = 12,
            TextColor = Res("ThTextDim", Color.FromArgb("#8892B5")),
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(2, 0, 9, 0),
        };
        clear.GestureRecognizers.Add(new TapGestureRecognizer
        {
            Command = new Command(() =>
            {
                if (_gridSearch is not null) _gridSearch.Text = "";
                onClear?.Invoke();
            }),
        });
        row.Add(clear, 2, 0);

        bar.Content = row;
        return bar;
    }

    /// <summary>
    /// 存档胶囊：与单屏同一颗 <see cref="Controls.SaveChipView"/>（图标 + 名字 + 副信息），
    /// 下屏只把它切到紧凑档（高 34、图标 14、名字 9.5、副信息 7.5），和底栏徽章排在一条线上。
    /// </summary>
    private static Controls.SaveChipView SaveChip(string? name, string? meta, ImageSource? icon, Action? onTap)
    {
        var chip = new Controls.SaveChipView
        {
            Compact         = true,
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Start,
        };
        chip.SetSave(name, meta, icon);
        if (onTap is not null) chip.Tapped += (_, _) => onTap();
        return chip;
    }

    private static View NavArrow(string glyph, Action onTap)
    {
        var border = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 9 },
            BackgroundColor = Res("ThCardBg", Color.FromArgb("#131B35")),
            Stroke = Res("ThNavBtnStroke", Color.FromArgb("#1E2A4A")),
            StrokeThickness = 1,
            WidthRequest = 38,
            HeightRequest = 34,
            Content = new Label
            {
                Text = glyph,
                FontFamily = "Phosphor",
                FontSize = 16,
                TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
            },
        };
        border.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(onTap) });
        return border;
    }

    /// <summary>搜索浮层的开/收（放大镜按钮 ↔ 输入框），两态都不占行高。</summary>
    private void SetBottomSearchOpen(bool open)
    {
        if (_searchBtn is not null)   _searchBtn.IsVisible   = !open;
        if (_searchPanel is not null) _searchPanel.IsVisible = open;
        if (open) Dispatcher.Dispatch(() => _gridSearch?.Focus());
    }

    /// <summary>图鉴式属性胶囊：1~2 枚彩色圆角小标签，横排居中，随信息条一起显示。</summary>
    private static (HorizontalStackLayout Row, Border B1, Label L1, Border B2, Label L2) CreateInfoTypeRow(
        double fontSize, double padX, double padY)
    {
        Border MakeBadge(out Label text)
        {
            text = new Label
            {
                FontFamily = "NunitoBold",
                FontSize = fontSize,
                TextColor = Colors.White,
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalTextAlignment = TextAlignment.Center,
            };
            return new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 10 },
                StrokeThickness = 0,
                Padding = new Thickness(padX, padY),
                HorizontalOptions = LayoutOptions.Center,
                IsVisible = false,
                Content = text,
            };
        }

        var b1 = MakeBadge(out var l1);
        var b2 = MakeBadge(out var l2);
        var row = new HorizontalStackLayout
        {
            Spacing = 3,
            HorizontalOptions = LayoutOptions.Center,
            IsVisible = false,
        };
        row.Children.Add(b1);
        row.Children.Add(b2);
        return (row, b1, l1, b2, l2);
    }

    private static void SetInfoTypeBadge(Border badge, Label label, int typeId)
    {
        var names = GameLang.Strings.types;
        var on = typeId >= 0 && typeId < names.Length && !string.IsNullOrWhiteSpace(names[typeId]);
        badge.IsVisible = on;
        if (!on)
        {
            label.Text = "";
            return;
        }
        // 配色表以英文属性名为键，展示名用当前语言（中文），避免中英文键对不上退化成默认灰。
        var enNames = GameLang.English.types;
        var en = typeId < enNames.Length ? enNames[typeId] : "";
        badge.BackgroundColor = Theme.TypeColors.Map.TryGetValue(en, out var c)
            ? Color.FromUint((uint)((c.Alpha << 24) | (c.Red << 16) | (c.Green << 8) | c.Blue))
            : Color.FromArgb("#A8A878");
        label.Text = names[typeId];
    }

    private void ApplyInfoTypes(int t1, int t2)
    {
        if (_infoType1 is null || _infoType2 is null
            || _infoType1Text is null || _infoType2Text is null) return;
        if (t2 == t1) t2 = -1;
        SetInfoTypeBadge(_infoType1, _infoType1Text, t1);
        SetInfoTypeBadge(_infoType2, _infoType2Text, t2);
        if (_infoTypes is not null) _infoTypes.IsVisible = _infoType1.IsVisible || _infoType2.IsVisible;
    }

    /// <summary>原地刷新格子页的文字部分（换光标、打字都走这里，不重建控件）。</summary>
    private void UpdateGridChrome(BottomGridModel m)
    {
        if (_boxNameLabel is not null && !string.IsNullOrEmpty(m.BoxName)) _boxNameLabel.Text = m.BoxName;
        if (_infoNum  is not null) _infoNum.Text  = m.InfoNum;
        if (_infoName is not null) _infoName.Text = m.InfoName;
        if (_infoLevel is not null) _infoLevel.Text = m.InfoLevel;
        ApplyInfoTypes(m.InfoTypeId1, m.InfoTypeId2);
        if (_saveChipView is not null && !string.IsNullOrEmpty(m.SaveChip))
            _saveChipView.SetSave(m.SaveName, m.SaveMeta, m.SaveIcon);
        if (_bannerLabel is not null)
            _bannerLabel.Text = string.IsNullOrEmpty(m.Banner) ? m.Title : $"{m.Title} · {m.Banner}";

        if (_gridSearch is not null && _gridSearch.Text != m.SearchText
            && (!_gridSearch.IsFocused || string.IsNullOrEmpty(m.SearchText)))
            _gridSearch.Text = m.SearchText;
    }

    /// <summary>换了一份格子数据：先按旧图立刻画一帧，再后台补本地精灵图后重画。</summary>
    private void ApplyGridSlots(BottomGridModel? m)
    {
        _gridSlots    = m?.Slots;
        _gridCursor   = m?.Cursor ?? -1;
        _gridSelected = m?.Selected ?? -1;
        _gridGrab     = m?.Grab ?? -1;
        _gridCanvas?.InvalidateSurface();

        if (m?.Slots is not { Length: > 0 } slots) return;

        int seq = ++_gridLoadSeq;
        var box = slots.Where(pk => pk is not null).Cast<PKM>().ToArray();
        _ = Task.Run(async () =>
        {
            try { await _sprites.PreloadLocalAsync(box); }
            catch (Exception ex) { DiagLog.Add($"[BOTTOM] sprite preload failed: {ex.GetType().Name}"); }
            if (seq != _gridLoadSeq) return;
            MainThread.BeginInvokeOnMainThread(() => _gridCanvas?.InvalidateSurface());
        });
    }

    private void OnGridPaint(object? sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var slots = _gridSlots;
        if (slots is not { Length: > 0 } || sender is not View host) return;

        float w = e.Info.Width;
        float h = e.Info.Height;
        if (w <= 0 || h <= 0) return;

        _canvasPxW = w;
        _canvasPxH = h;

        // 与主屏 GamePage.RecalcGridLayout / BankPage 同一份算法（间距、内边距按 K 缩放）：
        // 正方形格子、整块网格居中、偏移取整到整像素；不再按 宽/6 × 高/5 直接切分（那样格子被拉扁）。
        const float gap  = 6f * (float)K;
        const float padX = 14f * (float)K;
        const float padY = 4f * (float)K;

        float availW = w - padX * 2 - gap * (GridColumns - 1);
        float availH = h - padY * 2 - gap * (GridRows - 1);
        float slotSize = MathF.Min(availW / GridColumns, availH / GridRows);
        if (slotSize <= 1f) return;

        float gridW = slotSize * GridColumns + gap * (GridColumns - 1);
        float gridH = slotSize * GridRows + gap * (GridRows - 1);
        float offX = MathF.Floor((w - gridW) / 2f);
        float offY = MathF.Floor((h - gridH) / 2f);

        _slotSize = slotSize;
        _slotRects = new SKRect[GridColumns * GridRows];
        for (int i = 0; i < _slotRects.Length; i++)
        {
            float gx = offX + (i % GridColumns) * (slotSize + gap);
            float gy = offY + (i / GridColumns) * (slotSize + gap);
            _slotRects[i] = SKRect.Create(gx, gy, slotSize, slotSize);
        }

        // 槽位底色/描边跟随主题（浅色＝卡片白底 + 分隔线灰，深色＝原来的深蓝），不写死
        var slotFill   = SkColorOf("ThCardBg",      new SKColor(0x13, 0x1B, 0x35));
        var slotStroke = SkColorOf("ThDivider",     new SKColor(0x1E, 0x2A, 0x4A));
        var cursorCol  = new SKColor(0x3B, 0x8B, 0xFF);
        var selectCol  = new SKColor(0xFF, 0x9F, 0x43);

        using var fill   = new SKPaint { Color = slotFill,   IsAntialias = true, Style = SKPaintStyle.Fill };
        using var stroke = new SKPaint { Color = slotStroke, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f };
        using var cursor = new SKPaint { Color = cursorCol,  IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
        using var select = new SKPaint { Color = selectCol,  IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2 };

        for (int i = 0; i < _slotRects.Length; i++)
        {
            var cell = _slotRects[i];
            float cw = cell.Width;
            float ch = cell.Height;

            canvas.DrawRoundRect(cell, 7, 7, fill);
            canvas.DrawRoundRect(cell, 7, 7, stroke);

            if (i >= slots.Length) continue;
            var pk = slots[i];
            if (pk is null || pk.Species == 0) continue;

            var bmp = _sprites.GetSprite(pk);
            if (bmp is null || bmp.Width == 0) continue;

            float scale = Math.Min((cw - 6) / bmp.Width, (ch - 6) / bmp.Height);
            float dw = bmp.Width * scale;
            float dh = bmp.Height * scale;
            var dest = SKRect.Create(cell.Left + (cw - dw) / 2, cell.Top + (ch - dh) / 2, dw, dh);
            // 抓起中：源格精灵画成半透明，和主屏一致（主屏是 alpha 70）
            if (i == _gridGrab)
            {
                using var dim = new SKPaint { Color = SKColors.White.WithAlpha(90), IsAntialias = true };
                canvas.DrawBitmap(bmp, dest, dim);
            }
            else
            {
                canvas.DrawBitmap(bmp, dest);
            }
        }

        if (_gridSelected >= 0 && _gridSelected < _slotRects.Length)
            canvas.DrawRoundRect(_slotRects[_gridSelected], 7, 7, select);

        if (_gridCursor >= 0 && _gridCursor < _slotRects.Length)
            canvas.DrawRoundRect(_slotRects[_gridCursor], 7, 7, cursor);

        // 抓起中：绿框（主屏搬运模式就是绿框），最后画，不被光标蓝框盖住
        if (_gridGrab >= 0 && _gridGrab < _slotRects.Length)
        {
            using var grab = new SKPaint { Color = new SKColor(0x34, 0xD9, 0x90), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3 };
            canvas.DrawRoundRect(_slotRects[_gridGrab], 7, 7, grab);
        }
    }

    private void OnGridTouch(BottomGridModel? m, object? sender, SKTouchEventArgs e)
    {
        if (m is null || sender is not View host) return;

        switch (e.ActionType)
        {
            case SKTouchAction.Pressed:
            {
                // 命中判定与绘制共用同一份格子矩形（_slotRects），格子之间才有 4.8dp 的间隙，
                // 不再用「画布宽 / 6」整格均分（那样点到缝隙也会算进相邻格）。
                if (_slotRects is not { Length: > 0 }) return;

                int index = HitSlot(e.Location);
                if (index < 0) return;

                e.Handled = true;
                _touchSlot  = index;
                _touchStart = e.Location;
                _holdFired  = false;

                // 轻点＝抓取/放入，长按 350ms＝详情（与主屏触屏、1.3.0 定稿同一套手势）
                _holdTimer?.Stop();
                _holdTimer = Dispatcher.CreateTimer();
                _holdTimer.Interval = TimeSpan.FromMilliseconds(350);
                _holdTimer.IsRepeating = false;
                _holdTimer.Tick += (_, _) =>
                {
                    _holdTimer?.Stop();
                    if (_touchSlot < 0 || _holdFired) return;
                    _holdFired = true;
                    DiagLog.Add($"[BOTTOM] slot hold {_touchSlot}");
                    m.OnHold?.Invoke(_touchSlot);
                };
                _holdTimer.Start();
                return;
            }

            case SKTouchAction.Moved:
            {
                if (_touchSlot < 0) return;
                // 8dp 容差（下屏约 1.875 倍密度）：手指轻微抖动不算滑动，超出就放弃长按
                var dx = e.Location.X - _touchStart.X;
                var dy = e.Location.Y - _touchStart.Y;
                if (dx * dx + dy * dy > 15f * 15f) CancelHold();
                return;
            }

            case SKTouchAction.Released:
            case SKTouchAction.Cancelled:
            {
                if (_touchSlot < 0) return;
                int index = _touchSlot;
                bool fired = _holdFired;
                CancelHold();
                e.Handled = true;
                if (fired) return;      // 长按已经开过详情，抬手不再补一次轻点

                DiagLog.Add($"[BOTTOM] slot tap {index}");
                m.OnSlot(index);
                return;
            }
        }
    }

    private int HitSlot(SKPoint p)
    {
        if (_slotRects is not { Length: > 0 }) return -1;
        for (int i = 0; i < _slotRects.Length; i++)
        {
            if (!_slotRects[i].Contains(p)) continue;
            return i;
        }
        return -1;
    }

    private void CancelHold()
    {
        _holdTimer?.Stop();
        _holdTimer = null;
        _touchSlot = -1;
        _holdFired = false;
    }

    // ── 下屏浮层（Start 菜单 / 管理菜单 / 存档切换 / 已领取礼物） ──────────────

    /// <summary>
    /// 居中悬浮卡片：标题 + 行列表（行可点）+ 说明。
    /// 定稿里这些弹窗是落在下屏的「悬浮层」——浮在当前页面上，底页内容原样留着，
    /// 四周不压灰底；点空白处关闭。
    /// </summary>
    private void AddSheetOverlay(BottomSheetModel m)
    {
        _sheetModel = m;
        _sheetRowViews.Clear();

        var overlay = new Grid { ZIndex = 50, BackgroundColor = Colors.Transparent };

        // 透明遮罩：只负责「点空白关闭」，不改变底页观感
        var scrim = new BoxView { Color = Colors.Transparent };
        scrim.GestureRecognizers.Add(new TapGestureRecognizer
        {
            Command = new Command(() => m.OnDismiss?.Invoke()),
        });
        overlay.Add(scrim);

        var body = new VerticalStackLayout { Spacing = 6 };

        body.Add(new Label
        {
            Text = m.Title,
            FontFamily = "NunitoExtraBold",
            FontSize = 14,
            TextColor = Res("ThActionMenuTitle", Color.FromArgb("#EDF0FF")),
            HorizontalTextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2),
        });

        for (int i = 0; i < m.Rows.Count; i++)
        {
            var row = m.Rows[i];
            int index = i;

            var stack = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
            stack.Add(new Label
            {
                Text = row.Text,
                FontFamily = "NunitoBold",
                FontSize = 12,
                TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
                LineBreakMode = LineBreakMode.TailTruncation,
                MaxLines = 1,
            });
            if (!string.IsNullOrEmpty(row.Sub))
            {
                stack.Add(new Label
                {
                    Text = row.Sub,
                    FontFamily = "Nunito",
                    FontSize = 9,
                    TextColor = Res("ThTextDim", Color.FromArgb("#8892B5")),
                    LineBreakMode = LineBreakMode.TailTruncation,
                    MaxLines = 1,
                });
            }

            var line = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new(GridLength.Star), new(GridLength.Auto),
                },
            };
            line.Add(stack, 0, 0);
            if (!string.IsNullOrEmpty(row.Tag))
            {
                line.Add(new Label
                {
                    Text = row.Tag,
                    FontFamily = "NunitoBold",
                    FontSize = 10,
                    TextColor = Res("ThAccent", Color.FromArgb("#3B8BFF")),
                    VerticalOptions = LayoutOptions.Center,
                    Margin = new Thickness(6, 0, 0, 0),
                }, 1, 0);
            }

            var item = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                BackgroundColor = Res("ThSettingsRow", Color.FromArgb("#111827")),
                Stroke = Res("ThDivider", Color.FromArgb("#1E2A4A")),
                StrokeThickness = 1,
                Padding = new Thickness(10, 7),
                Content = line,
            };
            item.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(() => m.OnPick(index)),
            });
            _sheetRowViews.Add(item);
            body.Add(item);
        }

        ApplySheetHighlight();   // 第 0 行 / 上一次的高亮行先亮出来（手柄进入浮层时光标就在这）

        if (!string.IsNullOrEmpty(m.Note))
        {
            body.Add(new Label
            {
                Text = m.Note,
                FontFamily = "Nunito",
                FontSize = 9,
                TextColor = Res("ThTextDim", Color.FromArgb("#3D4A6E")),
                LineBreakMode = LineBreakMode.WordWrap,
            });
        }

        // 面板贴合内容高度（不撑满下屏），这样底页内容在弹窗四周仍然看得见；
        // 行数很多（礼物格位）时才换成可滚动，避免撑出下屏。
        View panelContent = body;
        if (m.Rows.Count > 8)
            panelContent = new ScrollView { Orientation = ScrollOrientation.Vertical, Content = body };

        var card = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 14 },
            BackgroundColor = Res("ThActionMenuPanel", Color.FromArgb("#0D1528")),
            Stroke = Res("ThActionMenuStroke", Color.FromArgb("#2A3F70")),
            StrokeThickness = 1,
            Padding = new Thickness(14, 12),
            Margin = new Thickness(40, 0),
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            MaximumWidthRequest = 420,
            MaximumHeightRequest = 320,
            Content = panelContent,
        };
        overlay.Add(card);

        // 叠满底页的所有行，弹窗始终居中在整块下屏上
        _root.Add(overlay, 0, 0);
        int rows = _root.RowDefinitions.Count;
        if (rows > 1) Grid.SetRowSpan(overlay, rows);
    }

    /// <summary>
    /// 浮层各行的高亮（手柄十字挪到哪一行就亮哪一行；配色与上屏存档浮层 / 操作菜单同一套主题资源）。
    /// 只改底色/描边，不重建行，避免整页闪一下。
    /// </summary>
    private void ApplySheetHighlight()
    {
        if (_sheetModel is not { } m) return;
        var normalBg = Res("ThSettingsRow", Color.FromArgb("#111827"));
        var normalSt = Res("ThDivider", Color.FromArgb("#1E2A4A"));
        var focusBg  = Res("ThSettingsRowFocus", Color.FromArgb("#182845"));
        var accent   = Res("ThAccent", Color.FromArgb("#3B8BFF"));
        for (int i = 0; i < _sheetRowViews.Count; i++)
        {
            bool on = i == m.Cursor;
            _sheetRowViews[i].BackgroundColor = on ? focusBg : normalBg;
            _sheetRowViews[i].Stroke          = on ? accent : normalSt;
        }
    }

    // ── 设置（二级菜单） ──────────────────────────────────────────────────

    private void BuildMenu()
    {
        if (_buildObj is not BottomMenuModel m) { BuildHome(); return; }

        _root.RowDefinitions = new RowDefinitionCollection
        {
            new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto),
        };

        _root.Add(BuildHeader(m.Title, ""), 0, 0);

        var stack = new VerticalStackLayout { Spacing = 8 };
        for (int i = 0; i < m.Items.Length; i++)
        {
            int index = i;
            bool active = i == m.Cursor;
            var row = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 9 },
                BackgroundColor = Res("ThCardBg", Color.FromArgb("#131B35")),
                Stroke = active ? Color.FromArgb("#3B8BFF") : Res("ThNavBtnStroke", Color.FromArgb("#1E2A4A")),
                StrokeThickness = 1,
                Padding = new Thickness(12, 10),
                Content = new Label
                {
                    Text = m.Items[i],
                    FontFamily = "NunitoBold",
                    FontSize = 13,
                    TextColor = active
                        ? Res("ThTextPrimary", Color.FromArgb("#EDF0FF"))
                        : Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                },
            };
            row.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => m.OnPick(index)) });
            stack.Children.Add(row);
        }
        _root.Add(new ScrollView { Content = stack }, 0, 1);

        _root.Add(BuildHints(new[]
        {
            new BottomHint { Spec = new HintSpec("B", HintPalette.AccentCancel, UiText.HintBack, () => m.OnBack?.Invoke()) },
        }), 0, 2);
    }

    // ── 编辑器（真双屏 1.4）：合法性报告 +「返回 · 保存」 ────────────────────

    private void BuildEditor()
    {
        if (_buildObj is not BottomEditorModel m) { BuildHome(); return; }

        _root.RowDefinitions = new RowDefinitionCollection
        {
            new(GridLength.Auto),               // 标题：名字 · Lv. + 当前标签
            new(GridLength.Star),               // 合法性报告（可滚动）
            new(GridLength.Auto),               // 底部一行：左返回 / 右保存
        };
        // 底部内边距要留 12：下屏可视区比设计高少一截（底部有系统导航条），
        // 底部行会被压扁；实测 8→按钮 40、0→32，12 正好 44，与详情页那 4 行等高。
        _root.Padding = new Thickness(12, 8, 12, 12);

        var header = new VerticalStackLayout { Spacing = 2, HorizontalOptions = LayoutOptions.Center };
        header.Add(new Label
        {
            Text = m.Title,
            FontFamily = "QuicksandExtraBold",
            FontSize = 15,
            TextColor = Res("ThTextPrimary", Color.FromArgb("#EDF0FF")),
            HorizontalTextAlignment = TextAlignment.Center,
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
        });
        if (!string.IsNullOrEmpty(m.Subtitle))
        {
            header.Add(new Label
            {
                Text = m.Subtitle,
                FontFamily = "Nunito",
                FontSize = 10,
                TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                HorizontalTextAlignment = TextAlignment.Center,
            });
        }
        _root.Add(header, 0, 0);

        var body = new VerticalStackLayout { Spacing = 6, Padding = new Thickness(2, 6) };

        body.Add(new Label
        {
            Text = m.VerdictText,
            FontFamily = "QuicksandExtraBold",
            FontSize = 22,
            TextColor = Color.FromArgb(m.VerdictColorHex),
            HorizontalOptions = LayoutOptions.Center,
            Margin = new Thickness(0, 4, 0, 8),
        });

        foreach (var line in m.IssueLines)
            body.Add(EditorLineLabel(line));

        if (!string.IsNullOrEmpty(m.EncounterText))
        {
            body.Add(new Label
            {
                Text = m.EncounterText,
                FontFamily = "Nunito",
                FontSize = 11,
                TextColor = Res("ThTextSecondary", Color.FromArgb("#8892B5")),
                Margin = new Thickness(0, 8, 0, 0),
            });
        }

        if (m.AllLines.Count > 0 && m.OnToggleAll is not null)
        {
            var toggle = new Border
            {
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                BackgroundColor = Res("ThCardBg", Color.FromArgb("#131B35")),
                Stroke = Res("ThNavBtnStroke", Color.FromArgb("#1E2A4A")),
                StrokeThickness = 1,
                Padding = new Thickness(12, 8),
                Margin = new Thickness(0, 8, 0, 0),
                Content = new Label
                {
                    Text = m.AllExpanded
                        ? $"X 收起检测项（{m.AllLines.Count}）"
                        : $"X 查看全部检测项（{m.AllLines.Count}）",
                    FontFamily = "NunitoBold",
                    FontSize = 12,
                    TextColor = Res("ThAccentLight", Color.FromArgb("#8FB7FF")),
                    HorizontalOptions = LayoutOptions.Center,
                },
            };
            toggle.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(() => m.OnToggleAll?.Invoke()),
            });
            body.Add(toggle);

            if (m.AllExpanded)
                foreach (var line in m.AllLines)
                    body.Add(EditorLineLabel(line));
        }

        _root.Add(new ScrollView
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Always,
        }, 0, 1);

        var bar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection { new(GridLength.Star), new(GridLength.Star) },
            ColumnSpacing = 10,
            Margin = new Thickness(0, 8, 0, 0),
        };
        bar.Add(EditorBarButton("B", "返回", "#FF9AA8", false, m.OnBack), 0, 0);
        bar.Add(EditorBarButton("Start", m.Dirty ? "保存改动" : "已保存", "#8FB7FF", m.Dirty, m.OnSave), 1, 0);
        _root.Add(bar, 0, 2);
    }

    private static Label EditorLineLabel(BottomEditorLine line) => new()
    {
        Text = line.Text,
        FontFamily = "Nunito",
        FontSize = 12,
        TextColor = Color.FromArgb(line.ColorHex),
        LineBreakMode = LineBreakMode.WordWrap,
    };

    /// <summary>下屏底部一颗按钮：左边键位标记、右边中文；触屏点它等于按那颗键。</summary>
    private View EditorBarButton(string key, string text, string colorHex, bool highlight, Action? onTap)
    {
        var color = Color.FromArgb(colorHex);
        // 底色 / 描边 / 文字一律走主题资源：浅色主题下要跟同页其他卡片一样是白底浅描边，
        // 不能像原来那样写死 #111827 / #1B3560（浅色下就是两块黑条）。
        var accent     = Res("ThAccent", Color.FromArgb("#3B8BFF"));
        var cardBg     = Res("ThSettingsRow", Color.FromArgb("#111827"));
        var cardStroke = Res("ThNavBtnStroke", Color.FromArgb("#1E2A4A"));
        var textOn     = Res("ThTextPrimary", Color.FromArgb("#EDF0FF"));
        var textHot    = Res("ThAccentLight", Color.FromArgb("#8FB7FF"));

        var line = new HorizontalStackLayout
        {
            Spacing = 8,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
        };
        line.Add(new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 6 },
            BackgroundColor = color.WithAlpha(0.14f),
            Stroke = color.WithAlpha(0.55f),
            StrokeThickness = 1,
            Padding = new Thickness(8, 3),
            VerticalOptions = LayoutOptions.Center,
            Content = new Label
            {
                Text = key,
                FontFamily = "NunitoBold",
                FontSize = 11,
                TextColor = color,
            },
        });
        line.Add(new Label
        {
            Text = text,
            FontFamily = "NunitoBold",
            FontSize = 13,
            TextColor = highlight ? textHot : textOn,
            VerticalOptions = LayoutOptions.Center,
        });

        var btn = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            BackgroundColor = highlight ? accent.WithAlpha(0.14f) : cardBg,
            Stroke = highlight ? accent : cardStroke,
            StrokeThickness = 1,
            // 内边距与详情页下屏那 4 行动作按钮一致（12,9）——
            // 原来 (12,10) + 高 46，视觉上比详情行厚一截。
            Padding = new Thickness(12, 9),
            VerticalOptions = LayoutOptions.Fill,
            Content = line,
        };
        btn.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => onTap?.Invoke()) });

        // 高度直接用详情页动作行的实测高度（_actionRowHeight，见 MeasureActionRowHeight）：
        // 两块屏的按钮厚度来自同一个数值，不再各写一个常量。
        var wrap = new Grid { HeightRequest = _actionRowHeight };
        wrap.Add(btn);
        return wrap;
    }

    // ── 通用小件 ────────────────────────────────────────────────────────

    private static View BuildHints(IReadOnlyList<BottomHint> hints)
    {
        // 徽章一律走主屏同一个工厂 HintChips（键名/配色/文案/动作都由主屏那份 HintSpec 决定），
        // 下屏只负责把它们排进 512 宽的底栏；不再手写一份"看着像按钮"的拷贝。
        var row = new HorizontalStackLayout { Spacing = 6, HorizontalOptions = LayoutOptions.Center };
        foreach (var h in hints)
        {
            var s = h.Spec;
            row.Children.Add(HintChips.Create(s.Key, s.Accent, s.Caption, s.OnTap, s.OnPress, s.OnRelease));
        }
        return row;
    }

#if ANDROID
    /// <summary>
    /// 把下屏视图做成「按住＝按下这颗手柄键、松开＝抬起这颗手柄键」的触屏入口：
    /// 与实体键完全同一套语义（例如 Select：短按=切换存档、长按=重新扫描），不在下屏另写一份长短按判定。
    /// 不用 MAUI 的 PointerGestureRecognizer —— Android 触屏上它不派发 PointerPressed（模拟器实测按住收不到事件），
    /// 所以直接挂 Android 原生 View.Touch：Down 发 Press、Up/Cancel 发 Release，按住期间的 Move 自己吃掉。
    /// 视图 Handler 已建好就立即挂，否则等 HandlerChanged；换 PlatformView 时先摘旧监听再挂新的。
    /// </summary>
    private static void AttachKeyHold(View view, Android.Views.Keycode key)
    {
        Android.Views.View? hooked = null;

        void OnTouch(object? s, Android.Views.View.TouchEventArgs e)
        {
            var ev = e.Event;
            if (ev is null) return;
            switch (ev.ActionMasked)
            {
                case Android.Views.MotionEventActions.Down:
                    GamepadRouter.Press(key);
                    e.Handled = true;
                    break;
                case Android.Views.MotionEventActions.Up:
                case Android.Views.MotionEventActions.Cancel:
                    GamepadRouter.Release(key);
                    e.Handled = true;
                    break;
                default:
                    e.Handled = true;   // 按住期间的 Move 等事件自己吃掉，别漏到别处
                    break;
            }
        }

        void Hook()
        {
            if (view.Handler?.PlatformView is not Android.Views.View pv) return;
            if (ReferenceEquals(pv, hooked)) return;
            if (hooked is not null) hooked.Touch -= OnTouch;
            hooked = pv;
            pv.Touch += OnTouch;
        }

        view.HandlerChanged += (_, _) => Hook();
        if (view.Handler is not null) Hook();
    }
#endif

    private static Color Res(string key, Color fallback)
        => Application.Current?.Resources.TryGetValue(key, out var v) == true && v is Color c ? c : fallback;

    /// <summary>主题色 → 画布用 SKColor（槽位底色/描边跟主题走，不写死深色）。</summary>
    private static SKColor SkColorOf(string key, SKColor fallback)
    {
        var c = Res(key, Colors.Transparent);
        if (c == Colors.Transparent) return fallback;
        return new SKColor((byte)(c.Red * 255), (byte)(c.Green * 255), (byte)(c.Blue * 255), (byte)(c.Alpha * 255));
    }
}
