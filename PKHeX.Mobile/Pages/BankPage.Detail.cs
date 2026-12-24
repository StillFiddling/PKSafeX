using Microsoft.Maui.Controls.Shapes;
using PKHeX.Core;
using PKHeX.Mobile.Controls;
using PKHeX.Mobile.Services;
using SkiaSharp;
using SkiaSharp.Views.Maui;
using static PKHeX.Mobile.Services.ThemeService;

namespace PKHeX.Mobile.Pages;

// 银行页：与箱子页 PhoneDetailSheet 同款的详情浮层 + 底部提示徽章可点 + 箱子页互跳
public partial class BankPage
{
    // 首版（对齐“最后一个没闪退的包”）先不开放浮层内直接取出，验证稳定后再打开
    private const bool EnableWithdrawFromDetail = true;

    private Border[]? _detailBadges;
    private GameStrings? _enStrings;
    private string _lastCrySlug = "";
    /// <summary>详情浮层显隐序号：收尾动画校验，避免清掉新打开的卡片。</summary>
    private int _detailSeq;
    /// <summary>竖屏卡片高度上限（min(0.94 屏, 760)）。</summary>
    private double _detailMaxH;
    /// <summary>当前卡片实际高度（横屏固定值，竖屏为实测后 clamp 的结果）。</summary>
    private double _detailCardH;

    private GameStrings EnStrings => _enStrings ??= GameLang.English;

    // ──────────────────────────────────────────────
    //  详情浮层
    // ──────────────────────────────────────────────

    private async Task ShowDetailAsync(PKM pk)
    {
        if (pk is null || pk.Species == 0) return;
        _detailPk     = pk;
        _session.LastDetailPk = pk;   // 双屏：跳到箱子页后上屏拿它兜底，不留在黑屏
        _detailSlot   = _cursorSlot;
        _detailSeq++;                       // 使在途的隐藏动画收尾失效

        // 顺序：先可见（否则 Measure 返回 0）→ 定宽与复位高度 → 填内容 → 占位与量高
        DetailOverlay.IsVisible        = true;
        ApplyDetailSheetSize();
        UpdateDetailContent(pk);
        ApplyDetailMovesReserve();
        ApplyDetailSheetHeight();
        DetailWithdrawBtn.IsVisible = EnableWithdrawFromDetail;
        _detailRepeat.Stop();
        _detailScrollTarget = 0;                // 新卡从顶部开始
        _ = DetailSheetScroll.ScrollToAsync(0, 0, false);

        // 后台预取叫声，避免第一次按 R 等网络
        {
            var en = EnStrings.specieslist;
            if (pk.Species > 0 && pk.Species < en.Length)
                CryService.Prefetch(CryService.Slug(en[pk.Species]));
        }

        if (Services.BottomScreen.IsRealDual)
        {
            // 双屏 1.4：详情按需打开，铺满上屏（左右 1/2 分栏：左=表头 + 详情 2×2，右=招式 2×2 + 能力 6 项），
            // 下屏切到动作区（Y 叫声 / A 取出到箱子 / 抓取）；不做遮罩/淡入。
            ApplyDualBankDetailLayout(true);
            UpdateDetailContent(pk);
            ApplyDetailMovesReserve();
            Grid.SetRow(DetailOverlay, 0);
            Grid.SetRowSpan(DetailOverlay, 1);
            DetailOverlay.IsVisible        = true;
            DetailOverlay.InputTransparent = false;
            DetailScrim.IsVisible          = false;
            DetailScrim.Opacity            = 0;
            DetailScrim.InputTransparent   = true;
            DetailPanel.HorizontalOptions  = LayoutOptions.Fill;
            DetailPanel.VerticalOptions    = LayoutOptions.Fill;
            DetailPanel.Margin             = new Thickness(4, 4, 4, 4);
            DetailPanel.Opacity            = 1;
            DetailPanel.Scale              = 1;
            DetailPanel.TranslationY       = 0;
            DualDetailTapCatcher.IsVisible = true;
            _detailVisible = true;
            PushBottomBankDetail(pk);
            return;
        }

        DetailPanel.TranslationY = 0;
        DetailScrim.Opacity      = 0;
        DetailPanel.Opacity      = 0;
        DetailPanel.Scale        = 0.96;
        DetailOverlay.InputTransparent = false;
        DetailScrim.InputTransparent   = false;
        _detailVisible = true;              // 先置位：淡入中按返回也能先关卡片

        await Task.WhenAll(
            DetailScrim.FadeToAsync(0.55, 220, Easing.CubicOut),
            DetailPanel.FadeToAsync(1, 220, Easing.CubicOut),
            DetailPanel.ScaleToAsync(1, 220, Easing.CubicOut));
    }

    private async Task HideDetailAsync()
    {
        if (!_detailVisible) return;
        if (Services.BottomScreen.IsRealDual)
        {
            // 双屏 1.4：详情必须真正收起（上屏回到银行格子 + 信息条），下屏回控件区
            _detailSeq++;
            _detailVisible = false;
            _detailRepeat.Stop();
            DetailOverlay.InputTransparent = true;
            DetailOverlay.IsVisible        = false;
            DualDetailTapCatcher.IsVisible = false;
            DetailPanel.Opacity            = 0;
            DetailPanel.Scale              = 1;
            DetailPanel.TranslationY       = 0;
            DetailScrim.Opacity            = 0;
            DetailScrim.InputTransparent   = true;
            _detailPk   = null;
            _detailSlot = -1;
            if (BottomScreenState.Kind == BottomKind.Detail)
                PushBottomBank(newSlots: false, refreshInfo: true);
            return;
        }
        int seq = ++_detailSeq;
        _detailVisible = false;
        _detailRepeat.Stop();
        DetailScrim.InputTransparent = true;

        await Task.WhenAll(
            DetailScrim.FadeToAsync(0, 180, Easing.CubicIn),
            DetailPanel.FadeToAsync(0, 180, Easing.CubicIn),
            DetailPanel.ScaleToAsync(0.96, 200, Easing.CubicIn));

        if (seq != _detailSeq) return;      // 期间又打开了新卡片，别清掉它

        DetailOverlay.InputTransparent = true;
        DetailOverlay.IsVisible        = false;
        DetailPanel.TranslationY       = 0;
        DetailPanel.Scale              = 1;
        _detailPk   = null;
        _detailSlot = -1;
    }

    // ──────────────────────────────────────────────
    //  详情卡上下滚动（长按连发）
    // ──────────────────────────────────────────────

    /// <summary>详情卡长按连发：首延迟 320ms，之后每 90ms 滚一屏的 45%。</summary>
    private const int DetailRepeatDelayMs    = 320;
    private const int DetailRepeatIntervalMs = 90;

    /// <summary>
    /// 详情卡上下滚动。<paramref name="down"/> = true 向下。返回 false 表示已到边界，连发器据此停止。
    /// 目标值自维护、滚动不带动画：连发间隔 90ms，带动画会被下一条指令打断，视口越拖越落后。
    /// </summary>
    private bool ScrollDetailSheet(bool down)
    {
        if (!_detailVisible) return false;

        double viewport = DetailSheetScroll.Height;
        double content  = DetailSheetContent.Height;
        double max      = Math.Max(0, content - viewport);
        double step     = Math.Max(80, viewport * 0.45);
        double y        = Math.Clamp(_detailScrollTarget, 0, max);

        if (down)
        {
            if (y >= max - 0.5) return false;
            double target = Math.Min(max, y + step);
            _detailScrollTarget = target;
            _ = DetailSheetScroll.ScrollToAsync(0, target, false);
            return true;
        }

        if (y <= 0.5) return false;
        double up = Math.Max(0, y - step);
        _detailScrollTarget = up;
        _ = DetailSheetScroll.ScrollToAsync(0, up, false);
        return true;
    }

    /// <summary>手指滑动详情内容时同步目标值，否则再按方向键会从旧位置跳。</summary>
    private void OnDetailSheetScrolled(object? sender, ScrolledEventArgs e)
    {
        if (!_detailRepeat.IsRunning) _detailScrollTarget = e.ScrollY;
    }

    /// <summary>
    /// 卡片尺寸：竖屏按内容撑高（招式块固定 4 招占位），横屏固定 min(屏高×0.94, 760)；
    /// 宽度统一 min(屏宽×0.92, 560)。银行页无底部通栏，行结构为 表头 + 可滚内容。
    /// </summary>
    private void ApplyDetailSheetSize()
    {
        if (Services.BottomScreen.IsRealDual)
        {
            // 双屏：卡片铺满下半屏，由外层 Grid 决定尺寸
            DetailPanel.WidthRequest         = -1;
            DetailPanel.HeightRequest        = -1;
            DetailPanel.MaximumHeightRequest = double.PositiveInfinity;
            DetailPanel.MinimumHeightRequest = -1;
            _detailMaxH  = 0;
            _detailCardH = 0;
            return;
        }
        double w = Width  > 0 ? Width  : (Window?.Width  ?? 400);
        double h = Height > 0 ? Height : (Window?.Height ?? 700);
        DetailPanel.WidthRequest = Math.Min(w * 0.92, 560);
        _detailMaxH = Math.Min(h * 0.94, 760);

        if (_isLandscape)
        {
            DetailPanel.HeightRequest         = _detailMaxH;
            DetailPanel.MaximumHeightRequest  = double.PositiveInfinity;
            DetailPanel.MinimumHeightRequest  = -1;
            _detailCardH = _detailMaxH;
        }
        else
        {
            // 竖屏：先解除高度约束，等内容填完再由 ApplyDetailSheetHeight 实测
            DetailPanel.HeightRequest         = -1;
            DetailPanel.MaximumHeightRequest  = double.PositiveInfinity;
            DetailPanel.MinimumHeightRequest  = -1;
            _detailCardH = 0;
        }
    }

    /// <summary>
    /// 竖屏按内容量高（同箱子页）：内部 Grid 是 Auto,*，受约束测量时 * 行会吃满剩余高度，
    /// 所以必须用无约束测量拿内容高度再 clamp 写回；横屏保持固定高，直接返回。
    /// </summary>
    private void ApplyDetailSheetHeight()
    {
        if (Services.BottomScreen.IsRealDual) { _detailCardH = 0; return; }   // 双屏铺满下半屏，不量高
        if (_isLandscape) { _detailCardH = DetailPanel.HeightRequest; return; }

        double maxH  = _detailMaxH > 0 ? _detailMaxH : 700;
        double cardW = DetailPanel.WidthRequest > 0 ? DetailPanel.WidthRequest : 360;
        double desired = 0;
        try { desired = DetailPanel.Measure(cardW, double.PositiveInfinity).Height; }
        catch { /* 测量失败走兜底 */ }

        double target = desired > 0 ? Math.Clamp(desired, 240, maxH) : maxH;
        DetailPanel.HeightRequest = target;
        _detailCardH = target;
    }

    /// <summary>招式块按 4 招式占位：竖屏用一行实测行高推 2×2 高度，1~4 招卡片高度一致；横屏归零。</summary>
    private void ApplyDetailMovesReserve()
    {
        if (_isLandscape)
        {
            DetailSheetMovesGrid.MinimumHeightRequest = 0;
            return;
        }

        var row  = DetailMoveRow0;
        var name = DetailMoveName0;
        var pp   = DetailMovePP0;
        bool   savedVis  = row.IsVisible;
        string savedName = name.Text;
        string savedPp   = pp.Text;

        double rowH = -1;
        try
        {
            row.IsVisible = true;
            if (string.IsNullOrEmpty(name.Text)) name.Text = "招式";
            if (string.IsNullOrEmpty(pp.Text))   pp.Text   = "PP 99";

            double colW = ((DetailPanel.WidthRequest > 0 ? DetailPanel.WidthRequest : 360) - 32 - 8) / 2;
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

        DetailSheetMovesGrid.MinimumHeightRequest = rowH > 20 ? (rowH * 2 + 6) : 72;
    }

    private void UpdateDetailContent(PKM pk)
    {
        var speciesName = pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species] : pk.Species.ToString();
        var natureName = GameLang.GetNatureName(pk, _strings.natures);

        DetailSpecies.Text         = (pk.IsShiny ? "✦ " : "") + speciesName;
        DetailLevelNature.Text     = $"Lv.{pk.CurrentLevel}  ·  {natureName}";

        EnsureDetailBadges();
        int t1 = GameLang.GetTypeIndex(pk, pk.PersonalInfo.Type1);
        int t2 = GameLang.GetTypeIndex(pk, pk.PersonalInfo.Type2);
        ApplyDetailBadge(_detailBadges![0], t1, visible: true);
        ApplyDetailBadge(_detailBadges![1], t2, visible: t2 != t1);

        var names = new[] { DetailMoveName0, DetailMoveName1, DetailMoveName2, DetailMoveName3 };
        var pps   = new[] { DetailMovePP0,   DetailMovePP1,   DetailMovePP2,   DetailMovePP3 };
        var dots  = new[] { DetailMoveDot0,  DetailMoveDot1,  DetailMoveDot2,  DetailMoveDot3 };
        var rows  = new[] { DetailMoveRow0,  DetailMoveRow1,  DetailMoveRow2,  DetailMoveRow3 };
        int[] moves = [pk.Move1, pk.Move2, pk.Move3, pk.Move4];
        int[] movePps = [pk.Move1_PP, pk.Move2_PP, pk.Move3_PP, pk.Move4_PP];
        // 银行里混存各世代宝可梦：招式属性必须按这只宝可梦自身的世代取表，
        // 不能用当前存档的 Context（初代 Gust/Bite 等属性与后续世代不同）。
        var ctx = pk.Context;
        for (int i = 0; i < 4; i++)
        {
            if (moves[i] == 0) { rows[i].IsVisible = false; continue; }
            rows[i].IsVisible  = true;
            names[i].Text = moves[i] < _strings.movelist.Length
                ? _strings.movelist[moves[i]] : $"Move {moves[i]}";
            pps[i].Text = $"PP {movePps[i]}";
            var moveTypeName = MoveInfo.GetType((ushort)moves[i], ctx) is var mt && mt < _strings.types.Length
                ? _strings.types[mt] : "Normal";
            if (Theme.TypeColors.Map.TryGetValue(moveTypeName, out var tc))
                dots[i].Fill = new SolidColorBrush(
                    Color.FromUint((uint)((tc.Alpha << 24) | (tc.Red << 16) | (tc.Green << 8) | tc.Blue)));
        }

        // 能力 —— 与箱子页同口径：队伍值优先，否则按 种族值+IV+EV+等级+性格 现场计算（[HP,ATK,DEF,SPE,SPA,SPD]）
        {
            ushort[] st = pk.PartyStatsPresent
                ? [ (ushort)pk.Stat_HPMax, (ushort)pk.Stat_ATK, (ushort)pk.Stat_DEF,
                    (ushort)pk.Stat_SPE, (ushort)pk.Stat_SPA, (ushort)pk.Stat_SPD ]
                : pk.GetStats(pk.PersonalInfo);
            DetailStatHP.Text  = st[0].ToString();
            DetailStatATK.Text = st[1].ToString();
            DetailStatDEF.Text = st[2].ToString();
            DetailStatSPE.Text = st[3].ToString();
            DetailStatSPA.Text = st[4].ToString();
            DetailStatSPD.Text = st[5].ToString();
        }

        // 详情
        DetailInfoAbility.Text = pk.Ability >= 0 && pk.Ability < _strings.abilitylist.Length
            ? _strings.abilitylist[pk.Ability] : "—";
        DetailInfoItem.Text = GameLang.GetItemName(pk);
        DetailInfoGender.Text = pk.Gender switch { 0 => "♂ 雄性", 1 => "♀ 雌性", _ => "无性别" };
        DetailInfoBall.Text = pk.Ball < _strings.balllist.Length
            ? _strings.balllist[pk.Ball] : "—";

        DetailSpriteCanvas.InvalidateSurface();
    }

    private void EnsureDetailBadges()
    {
        if (_detailBadges is not null) return;
        _detailBadges = new[] { CreateDetailBadge(), CreateDetailBadge() };
        foreach (var b in _detailBadges) DetailTypeBadges.Add(b);
    }

    private static Border CreateDetailBadge() => new()
    {
        StrokeShape   = new RoundRectangle { CornerRadius = 6 },
        StrokeThickness = 0,
        Padding       = new Thickness(7, 2),
        Content       = new Label
        {
            FontFamily = "NunitoBold", FontSize = 9, TextColor = Colors.White,
        },
    };

    private void ApplyDetailBadge(Border badge, int typeId, bool visible)
    {
        badge.IsVisible = visible;
        if (!visible) return;
        var typeName = (uint)typeId < (uint)_strings.types.Length ? _strings.types[typeId] : "???";
        badge.BackgroundColor = Theme.TypeColors.Map.TryGetValue(typeName, out var c)
            ? Color.FromUint((uint)((c.Alpha << 24) | (c.Red << 16) | (c.Green << 8) | c.Blue))
            : Color.FromArgb("#A8A878");
        ((Label)badge.Content!).Text = typeName.ToUpperInvariant();
    }

    private void OnDetailSpritePaint(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (_detailPk is null) return;
        var sprite  = _sprites.GetSprite(_detailPk);
        float aspect = sprite.Width > 0 ? (float)sprite.Width / sprite.Height : 1f;
        float w = e.Info.Width, h = e.Info.Height;
        float drawW, drawH;
        if (w / h <= aspect) { drawW = w; drawH = w / aspect; }
        else                 { drawH = h; drawW = h * aspect; }
        canvas.DrawBitmap(sprite, SKRect.Create((w - drawW) / 2f, (h - drawH) / 2f, drawW, drawH));
    }

    private void OnDetailScrimTapped(object? sender, TappedEventArgs e)
    {
        _ = HideDetailAsync();
        DeselectSlot();
    }

    /// <summary>双屏 1.4：点击上屏详情卡片不退出（与单屏一致），只吞掉触摸防止穿透到格子；退出走 B / 返回。</summary>
    private void OnDualDetailTapCatcherTapped(object? sender, TappedEventArgs e)
    {
        // 只消费点击，不做任何操作
    }

    private void OnDetailCloseTapped(object? sender, TappedEventArgs e)
    {
        _ = HideDetailAsync();
        DeselectSlot();
    }
    private void OnDetailCryTapped(object? sender, TappedEventArgs e)
    {
        PlayDetailCry();
        Haptic();
    }

    private void OnDetailWithdrawTapped(object? sender, TappedEventArgs e) => _ = WithdrawFromDetailAsync();

    private void OnDetailGrabTapped(object? sender, TappedEventArgs e) => _ = GrabFromDetailAsync();

    private async Task GrabFromDetailAsync()
    {
        var pk = _detailPk;
        if (pk is null) return;
        int box = _boxIndex, slot = _detailSlot;
        await HideDetailAsync();

        _movePk         = pk.Clone();
        _moveSourceBox  = box;
        _moveSourceSlot = slot;
        _moveMode       = true;
        BankCanvas.InvalidateSurface();
        UpdateModeBanner();
        PushBottomBank(newSlots: false, refreshInfo: true);   // 双屏：下屏控件区同步「抓取中」横幅
    }

    private void PlayDetailCry()
    {
        _lastCrySlug = "";   // 同只连按也要能重播
        if (_detailPk is { Species: > 0 } pk) PlayCry((ushort)pk.Species);
    }

    private void PlayCurrentSlotCry()
    {
        _lastCrySlug = "";   // 同只连按也要能重播
        var pk = _cursorSlot < _currentSlots.Length ? _currentSlots[_cursorSlot] : null;
        if (pk is { Species: > 0 }) PlayCry((ushort)pk.Species);
        Haptic();
    }

    private async void PlayCry(ushort species)
    {
        if (species == 0) return;
        var en   = EnStrings.specieslist;
        var name = species < en.Length ? en[species] : "";
        var slug = SpriteCacheService.ToShowdownSlug(name);
        if (string.IsNullOrWhiteSpace(slug)) return;
        if (slug == _lastCrySlug) return;   // 防抖
        _lastCrySlug = slug;

        bool ok = await CryService.PlayAsync(slug);
        if (!ok && _lastCrySlug == slug) _lastCrySlug = "";   // 失败放开防抖，允许重按
    }

    // ──────────────────────────────────────────────
    //  取出到箱子（首版默认关闭）
    // ──────────────────────────────────────────────

    private async Task WithdrawFromDetailAsync()
    {
        var pk = _detailPk;
        if (pk is null) return;
        int box = _boxIndex, slot = _detailSlot;
        await HideDetailAsync();

        // 若手上还挂着「待存入」的那只，先放弃存入（它仍在箱子原位，不会丢）
        ClearPendingDeposit();

        _session.LastDetailPk      = pk;      // 带走之前先记下，箱子页上屏接着显示这只
        _session.PendingMove       = pk.Clone();
        _session.PendingFromBank   = true;
        _session.PendingSourceBox  = box;
        _session.PendingSourceSlot = slot;

        _session.BankSlideDir = -1;
        await GoToBoxPage();
    }

    // ──────────────────────────────────────────────
    //  底部提示徽章（本身就是按键）
    // ──────────────────────────────────────────────

    private void BuildHintBar()
    {
        // 与箱子页竖屏/横屏共用 HintChips 工厂：键名取 KeyMap 的 Glyph，样式与配色只在 HintChips/HintPalette 维护。
        // 铁律：徽章只是触屏入口，点击＝按同一个键（走 GamepadRouter），与手柄走同一套页面逻辑，
        //       禁止在这里写内联逻辑（以前 L2 徽章手写「清 pending + 弹页」、实体 L2 只弹页，两边行为已经不一样了）。
        HintChips.Fill(HintBar,
            new HintSpec(KeyMap.Confirm.Glyph, HintPalette.AccentConfirm, UiText.HintGrabPlace,
                         onPress:   () => GamepadRouter.Press(KeyMap.ConfirmKey),
                         onRelease: () => GamepadRouter.Release(KeyMap.ConfirmKey)),
            new HintSpec(KeyMap.Cry.Glyph,     HintPalette.AccentCry,     UiText.HintCry,    () => GamepadRouter.Tap(KeyMap.CryKey)),
            new HintSpec(KeyMap.Cancel.Glyph,  HintPalette.AccentCancel,  UiText.HintBack,   () => GamepadRouter.Tap(KeyMap.CancelKey)),
            new HintSpec(KeyMap.Menu.Glyph,    HintPalette.AccentSave,    UiText.HintManage, () => GamepadRouter.Tap(KeyMap.MenuKey)));
        // L2「返回」徽章：2026-12-06 按用户要求去掉（L2 键功能保留，仍回箱子页，只是不上提示条）
        // R1「下一箱」徽章按用户反馈取消：箱切换由上方 ◀▶ 箭头承担，底栏不再重复
    }

    /// <summary>顶部「箱子 ▸」/ 横屏底栏同一入口：与 L2 一样落到箱子页（来自首页时会直接压入箱子页）。</summary>
    private void OnToBoxTapped(object? sender, TappedEventArgs e) => _ = GoToBoxPage();

    // ──────────────────────────────────────────────
    //  小工具
    // ──────────────────────────────────────────────

    private Task ShowTipAsync(string message)
    {
#if ANDROID
        Android.Widget.Toast.MakeText(Android.App.Application.Context, message,
            Android.Widget.ToastLength.Short)?.Show();
        Haptic();
#endif
        return Task.CompletedTask;
    }

    private static void Haptic()
    {
        try { HapticFeedback.Default.Perform(HapticFeedbackType.Click); } catch { }
    }
}