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

    // 最近一次绘制使用的几何（像素），仅用于诊断日志
    private float _paintCanvasH, _paintOffY, _paintSlot, _paintGridH;
    private int _paintLogN;     // 诊断（临时）：记录本次出现后的前几次绘制
    // 进场首帧画布尺寸尚未定型（实测 546.6dp，稳定后 518.9dp），此时绘制会让网格
    // 比稳定位置低 49px 再向上跳。布局定型前只铺底色，不画网格。
    private bool _paintReady;
    private bool _isLandscape;
    private bool _layoutApplied;

    public BankPage(ISecondaryDisplay secondary, SessionState session)
    {
        _secondary = secondary;
        _session   = session;
        InitializeComponent();
    }

    /// <summary>
    /// 横屏单栏 / 竖屏切换：横屏时隐藏顶部存档大条与信息条，改由底部一行承载
    /// （左下当前存档、右下按键徽章），把竖向空间全部让给格子。
    /// </summary>
    private void ApplyResponsiveLayout(bool landscape)
    {
        _isLandscape = landscape;
        _layoutApplied = true;

        if (landscape)
        {
            HeaderRow.IsVisible    = false;
            BoxTopSpacer.IsVisible = false;
            BankInfoBar.IsVisible  = false;
            LsBottomBar.IsVisible  = true;
            NavRow.Padding         = new Thickness(12, 2, 12, 2);

            // 模式横幅：横屏不占行，搬进画布行做左上角浮层（照箱子页搜索栏的做法：
            // 挂在 Row4 + ZIndex，不参与行测量；Row3 此时只剩隐藏的占位 → Auto 高度归 0，画布变高）。
            // test11 问题6/S1：靠左，与 ◀ 箭头左沿对齐（12dp，同箱子页搜索栏口径）；
            // HeightRequest 放开为自动高度，避免固定 24dp 把两行文字裁掉（S2）。
            Grid.SetRow(ModeBanner, 4);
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
            Grid.SetRow(ModeBanner, 3);
            ModeBanner.ZIndex            = 0;
            ModeBanner.InputTransparent  = false;
            ModeBanner.HorizontalOptions = LayoutOptions.Fill;
            ModeBanner.VerticalOptions   = LayoutOptions.Center;
            ModeBanner.HeightRequest     = -1;
            ModeBanner.Margin            = new Thickness(12, 0, 12, 6);
        }

        // 横幅的可视状态依赖 _isLandscape（旧代码在 OnAppearing 里早于布局调用，横屏进场会闪一帧）
        UpdateModeBanner();
        BankCanvas.InvalidateSurface();

        // 详情浮层开着时转屏：先填内容再量高（否则量到旧内容）
        if (_detailVisible && _detailPk is { } detailPk)
        {
            ApplyDetailSheetSize();
            UpdateDetailContent(detailPk);
            ApplyDetailMovesReserve();
            ApplyDetailSheetHeight();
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
        LsTrainerName.Text = BankTrainerNameLabel.Text;
        LsGameLabel.Text   = BankSaveGameLabel.Text;
        LsGameIcon.Source  = BankGameIcon.Source;
    }

    private void BuildLandscapeHints()
    {
        if (LsHints.Count > 0) return;

        LsHints.Add(HintChips.Create("A", "#34D990", UiText.HintGrabPlace, HandleActivate));
        LsHints.Add(HintChips.Create("Y", "#6BABFF", UiText.HintCry, PlayCurrentSlotCry));
        LsHints.Add(HintChips.Create("L2", "#FF6B9D", UiText.HintBack, () =>
        {
            _session.PendingMove = null;
            _ = SwapToGame(-1);
        }));
        LsHints.Add(HintChips.Create("R1", "#60C0FF", UiText.HintNextBox, () => OnNextBox(this, EventArgs.Empty)));

        // 用户定稿：银行页不需要「管理/设置」徽章，横屏这一枚已删除（竖屏 HintBar 仍保留 4 枚）
    }

    // ──────────────────────────────────────────────
    //  存档切换（竖屏点顶部条 / 横屏点左下存档名）
    // ──────────────────────────────────────────────

    private SaveSwitcherSheet? _saveSwitcher;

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

        if (_saveSwitcher is null)
        {
            _saveSwitcher = new SaveSwitcherSheet(_session, OnSavePickedAsync, UiText.BankSwitchNote);
            if (Content is Grid host)
            {
                Grid.SetRow(_saveSwitcher, 0);
                Grid.SetColumn(_saveSwitcher, 0);
                Grid.SetRowSpan(_saveSwitcher, 2);
                Grid.SetColumnSpan(_saveSwitcher, 2);
                host.Add(_saveSwitcher);
            }
        }
        await _saveSwitcher.ShowAsync();
    }

    private async Task OnSavePickedAsync(SaveEntry entry)
    {
        var err = await SaveSwitchService.SwitchAsync(_session, entry);
        if (err is not null)
        {
            await DisplayAlertAsync("切换失败", err, "OK");
            return;
        }

        _selectedSlot = -1;
        _moveMode     = false;
        _movePk       = null;
        _detailVisible = false;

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
                "OK");

        UpdateModeBanner();
        FillSaveHeader();
        if (Width > 0 && Height > 0)
            ApplyResponsiveLayout(Width > Height);
        LoadBox(_boxIndex);
        BuildHintBar();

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

    // 顶部「当前存档」信息（与箱子页同款）
    private void FillSaveHeader()
    {
        var sav = _session.ActiveSave;
        if (sav is null)
        {
            BankTrainerNameLabel.Text = UiText.NoSaveLoaded;
            BankSaveGameLabel.Text    = "";
            BankSaveMetaLabel.Text     = "";
            BankGameIcon.Source        = null;
            SyncLandscapeBottomBar();
            return;
        }

        BankTrainerNameLabel.Text = sav.OT;
        BankSaveGameLabel.Text    = UiText.GameName(sav.Version.ToString());
        BankSaveMetaLabel.Text    = UiText.SaveMeta((int)sav.TrainerTID7, (int)sav.TrainerSID7, sav.BoxCount);

        var iconFile = GamePage.GetTrainerIconFile(sav);
        if (iconFile != null)
            BankGameIcon.Source = GameIconCache.GetSource(iconFile);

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
        _netLoop.Cancel();
        BackCoordinator.Unbind(HandleBackAction);
#if ANDROID
        CryService.Stop();     // 离开银行页停声：修掉播放器从不释放与切页残留
#endif
        _paintReady = false;   // 下次进场重新等布局定型
    }

    /// <summary>
    /// 系统返回 / 手势返回：与 B 一致 —— 详情浮层开着先关掉、移动模式先取消，
    /// 都没有才回箱子页。
    /// </summary>
    private bool HandleBackAction()
    {
        if (_detailVisible)
        {
            _ = HideDetailAsync();
            DeselectSlot();     // 清选中态，避免关卡片后格子里还留描边
            return true;
        }

        if (_moveMode)
        {
            CancelMoveMode();
            return true;
        }

        _session.PendingMove = null;
        _ = SwapToGame();
        return true;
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
        => _throttledRepaint ??= SpritePreloadLoop.Coalesce(() => BankCanvas.InvalidateSurface());

    private async void LoadBox(int box)
    {
        _boxIndex      = box;
        _currentSlots  = _bank.GetBoxData(box);
        BankNameLabel.Text  = LocalizeBankName(box < _bank.Boxes.Count ? _bank.Boxes[box].Name : $"银行 {box + 1}");

        // 先出本地图（磁盘已有 + 内置），网络补图放后台，切箱不再等下载链
        BankCanvas.InvalidateSurface();
        UpdateHoverLabel();
        var slots = _currentSlots.Select(p => p ?? CreateBlankPKM()).ToArray();
        await _sprites.PreloadLocalAsync(slots);
        if (box != _boxIndex) return;
        BankCanvas.InvalidateSurface();

        StartNetworkPrefetch(box, slots);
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
        DeselectSlot();
        LoadBox(_boxIndex);
    }

    private void OnNextBox(object? sender, EventArgs e)
    {
        if (_boxIndex >= _bank.Boxes.Count - 1) return;
        _boxIndex++;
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
        if (_currentSlots.Length == 0) return;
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

        for (int i = 0; i < BankService.SlotsPerBox; i++)
        {
            int   col = i % Columns, row = i / Columns;
            float x   = offX + col * (slotSize + gap);
            float y   = offY + row * (slotSize + gap);
            var   rect = new SKRect(x, y, x + slotSize, y + slotSize);
            var   pk   = i < _currentSlots.Length ? _currentSlots[i] : null;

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
    private const int HoldMs = 450;
    private const double TapSlopDp = 8d;
    private Point _tapDownPt;
    private bool _tapPressed, _tapMoved, _tapHoldFired;

    private void OnBankTouch(object? sender, SkiaSharp.Views.Maui.SKTouchEventArgs e)
    {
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
                {
                    int idx = HitSlotAt(dp);
                    if (idx >= 0) { _cursorSlot = idx; BankCanvas.InvalidateSurface(); UpdateHoverLabel(); }
                }
                Dispatcher.StartTimer(TimeSpan.FromMilliseconds(HoldMs), () =>
                {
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
                if (tap)
                {
                    int idx = HitSlotAt(dp);
                    if (idx >= 0) _cursorSlot = idx;
                    HandleActivate();
                }
                e.Handled = true;
                break;
            }

            case SkiaSharp.Views.Maui.SKTouchAction.Cancelled:
                _tapPressed = false;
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

    private void OnGamepadKey(Android.Views.Keycode keyCode, Android.Views.KeyEventActions action)
    {
        if (keyCode == KeyMap.ConfirmKey)
        {
            if (action == Android.Views.KeyEventActions.Down) { ArmHoldA(); return; }
            if (action == Android.Views.KeyEventActions.Up)   { ReleaseA(); return; }
            return;
        }

        if (action != Android.Views.KeyEventActions.Down) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    private void ArmHoldA()
    {
        if (_aHolding) return;
        _aHolding   = true;
        _aHoldFired = false;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Dispatcher.StartTimer(TimeSpan.FromMilliseconds(HoldMs), () =>
            {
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
        if (fired) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(KeyMap.ConfirmKey));
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        // 详情浮层（§2.4）：A 取出到箱子页、B 关闭、Y 叫声；X 显式留空（取出已由 A 承担，避免一键两用）
        if (_detailVisible)
        {
            switch (keyCode)
            {
                case Android.Views.Keycode.ButtonA:
                    _ = WithdrawFromDetailAsync(); return;
                case Android.Views.Keycode.ButtonB:
                    _ = HideDetailAsync(); return;
                case KeyMap.CryKey:
                    PlayDetailCry(); return;
                case KeyMap.AltKey:
                    return;   // X：定稿在银行详情卡里没有可独占的动作，显式留空
            }
            return;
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

            // 定稿 §2.2：B 空闲不承担返回（返回只走 L2）
            case Android.Views.Keycode.ButtonB:
                if (_moveMode) { CancelMoveMode(); break; }
                if (_selectedSlot >= 0) { DeselectSlot(); break; }
                break;

            // 定稿 §2.2：X ＝ 取出银行（带回箱子页）
            case KeyMap.AltKey:
                WithdrawCursorToGame(); break;

            // 定稿 §2.2：Y ＝ 叫声
            case KeyMap.CryKey:
                PlayCurrentSlotCry(); break;

            // 定稿 §2.2：L1/R1 ＝ 上一 / 下一银行箱
            case Android.Views.Keycode.ButtonL1: OnPrevBox(this, EventArgs.Empty); break;
            case Android.Views.Keycode.ButtonR1: OnNextBox(this, EventArgs.Empty); break;

            // 定稿 §2.2：L2 ＝ 回箱子页；R2 留空
            case KeyMap.BankOutKey: _ = SwapToGame(-1); break;

            case Android.Views.Keycode.ButtonSelect:
                OpenBankManageMenu(); break;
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
        UpdateHoverLabel();
    }

    // ──────────────────────────────────────────────
    //  Actions
    // ──────────────────────────────────────────────

    /// <summary>定稿 §2.2：A / 触屏轻点 ＝ 抓取 / 放入（详情改由长按触发）。</summary>
    private async void HandleActivate()
    {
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

        _session.PendingMove       = pk.Clone();
        _session.PendingFromBank   = true;
        _session.PendingSourceBox  = _boxIndex;
        _session.PendingSourceSlot = _cursorSlot;

        await SwapToGame(-1);
    }

    // ──────────────────────────────────────────────
    //  确认弹窗 + 两阶段提交（先写目标，再清来源）
    // ──────────────────────────────────────────────

    private bool _confirmingDeposit;

    private string SpeciesNameOf(PKM pk)
        => pk.Species > 0 && pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species]
            : "?";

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
            ok = await DisplayAlertAsync("确认存入？", msg, "确认存入", "取消存入");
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
                var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
                {
                    if (sourceBox == -2)
                        s.SetPartySlotAtIndex(s.BlankPKM, sourceSlot);
                    else if (sourceBox >= 0)
                        s.SetBoxSlotAtIndex(s.BlankPKM, sourceBox, sourceSlot);
                });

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
                "OK");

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
                $"写回存档失败，宝可梦仍留在箱子里，银行未做改动。\n\n{ex.Message}", "OK");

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
    }

    private void SelectSlot(int slot)
    {
        _selectedSlot = slot;
        BankCanvas.InvalidateSurface();
    }

    private void DeselectSlot()
    {
        _selectedSlot = -1;
        BankCanvas.InvalidateSurface();
    }

    // ──────────────────────────────────────────────
        // Bank -> Game swap
    // ──────────────────────────────────────────────

    private async Task SwapToGame(int exitDir = 0)
    {
        // If in withdraw move mode, carry Pokémon to game
        if (_moveMode && _movePk != null)
        {
            _session.PendingMove       = _movePk;
            _session.PendingSourceBox  = _boxIndex;
            _session.PendingSourceSlot = _moveSourceSlot;
            _session.PendingFromBank   = true;
            _moveMode = false;
            _movePk   = null;
        }

        if (exitDir != 0) _session.BankSlideDir = exitDir;

        double exitX = _session.BankSlideDir < 0 ? -500 : 500;
        Services.DiagLog.Add($"bank exit begin dir={exitDir}");
        await RootGrid.TranslateToAsync(exitX, 0, 260, Easing.CubicInOut);
        RootGrid.TranslationX = 0;
        await Shell.Current.GoToAsync("..", false);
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

    private void UpdateHoverLabel()
    {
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
    }

    // ──────────────────────────────────────────────────────────────────────────
    //  Bank box management menu
    // ──────────────────────────────────────────────────────────────────────────

    private void OpenBankManageMenu()
    {
        var name = LocalizeBankName(_boxIndex < _bank.Boxes.Count ? _bank.Boxes[_boxIndex].Name : $"银行 {_boxIndex + 1}");
        _secondary.ShowBankManageMenu(_boxIndex, name, _bank.Boxes.Count, OnBankManageAction);
    }

    // Phone-accessible manage menu: tapping the box name in the header
    private async void OnBoxHeaderTapped(object? sender, TappedEventArgs e)
    {
        if (_secondary.IsAvailable) return; // Thor uses second-screen menu
        var action = await DisplayActionSheetAsync("管理箱子", "取消", null,
            "重命名箱子", "新建箱子", "删除箱子");
        switch (action)
        {
            case "重命名箱子": OnBankManageAction("rename"); break;
            case "新建箱子": OnBankManageAction("add"); break;
            case "删除箱子": OnBankManageAction("remove"); break;
        }
    }

    private void OnBankManageAction(string action)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            switch (action)
            {
                case "rename":
                    await PromptRenameBox();
                    break;

                case "add":
                    _bank.CreateBox($"银行 {_bank.Boxes.Count + 1}");
                    _boxIndex = _bank.Boxes.Count - 1;
                    LoadBox(_boxIndex);
                    break;

                case "remove":
                    await PromptRemoveBox();
                    break;

        // "close" -> do nothing, menu already dismissed
            }
        });
    }

    private async Task PromptRemoveBox()
    {
        if (_bank.Boxes.Count <= 1)
        {
            await DisplayAlertAsync("无法删除", "至少要保留一个箱子。", "OK");
            return;
        }

        bool isEmpty = _bank.IsBoxEmpty(_boxIndex);
        string boxName = _bank.Boxes[_boxIndex].Name;

        if (!isEmpty)
        {
            bool confirmed = await DisplayAlertAsync(
                "删除箱子",
                $"\"{boxName}\" contains Pokémon. They will be permanently deleted. Continue?",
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
        var name = await DisplayPromptAsync("重命名箱子", "输入新箱子名称：", initialValue: current, maxLength: 24);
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