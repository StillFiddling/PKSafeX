using System.ComponentModel;
using System.Text;
using PKHeX.Core;
using PKHeX.Mobile.Controls;
using PKHeX.Mobile.Models;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile.Pages;

public partial class MysteryGiftDBPage : ContentPage
{
    private readonly GameStrings _strings = GameLang.Strings;
    private List<GiftEntry> _all = [];
    private List<GiftEntry> _filtered = [];
    private int _gpIndex = -1;
    private GiftEntry? _highlightedEntry;
    private DateTime _lastListNav = DateTime.MinValue;
    private CancellationTokenSource? _spriteCts;

    private readonly SessionState _session;

    public MysteryGiftDBPage(SessionState session)
    {
        _session = session;
        InitializeComponent();

        // 存档切换：右栏与竖屏底部的两个 chip 都进同一个浮层
        RailSaveChip.Tapped   += (_, _) => _ = OpenSaveSwitcherAsync();
        BottomSaveChip.Tapped += (_, _) => _ = OpenSaveSwitcherAsync();
    }

    /// <summary>
    /// 两个存档 chip 的内容跟随当前存档（图标 / 训练家名 / 版本·ID·箱数）。
    /// 与图鉴右栏同一款控件，所以样式只用一份。
    /// </summary>
    private void SyncSaveChips()
    {
        var sav  = _session.ActiveSave;
        var name = Controls.SaveChipView.NameFor(sav);
        var meta = Controls.SaveChipView.MetaFor(sav);
        var icon = Controls.SaveChipView.IconFor(sav);

        RailSaveChip.SetSave(name, meta, icon);
        BottomSaveChip.SetSave(name, meta, icon);
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
#if ANDROID
        // 先 - 再 +：避免页面复用/重复进入时挂上第二份订阅
        GamepadRouter.KeyReceived -= OnGamepadKey;
        GamepadRouter.KeyReceived += OnGamepadKey;
#endif
        // 系统返回/手势返回与手柄 B 走同一个出口：浮层开着先关浮层
        BackCoordinator.Bind(HandleBackAction);
        // 真双屏：礼物搜索框也统一「键盘在下屏」（重复调用是幂等的）
        Services.EntryImeProxy.Attach(SearchEntry, "搜索礼物");
        MysteryGiftLibraryService.EnsureLoaded();
        UpdateLibraryBar();
        SyncSaveChips();

        if (_all.Count == 0)
            BuildIndex();
        ApplyFilter();
        UpdateSupportBanner();
        StartShinySpriteTopUps();

        // 真双屏：主窗口列表铺满，右栏与底栏归副屏窗口的下屏页
        if (Services.BottomScreen.IsRealDual)
            ApplyGiftRealDualLayout();
    }

    /// <summary>
    /// 提前把「当前存档不支持接收」讲清楚，别等点了确认才说暂不支持。
    /// Gen8/9 没有实现礼物槽写入接口，只能浏览。
    /// </summary>
    private void UpdateSupportBanner()
    {
        var sav = _session.ActiveSave;
        if (sav is null)
        {
            SupportBanner.IsVisible = true;
            SupportBannerLabel.Text = "还没加载存档：回首页选一个存档后再来，才能接收礼物。";
            return;
        }

        if (sav is IMysteryGiftStorageProvider)
        {
            SupportBanner.IsVisible = false;
            return;
        }

        int gen = 0;
        try { gen = sav.Generation; } catch { }
        SupportBanner.IsVisible = true;
        SupportBannerLabel.Text = gen > 0
            ? $"当前存档是第 {gen} 世代，没有可写入的礼物槽，这里只能浏览卡片。剑/盾、晶灿钻石·明亮珍珠、传说 阿尔宙斯、朱/紫 暂不支持接收礼物。"
            : "当前存档没有可写入的礼物槽，这里只能浏览卡片。剑/盾、朱/紫 等新世代暂不支持接收礼物。";
    }

    private void UpdateLibraryBar()
    {
        var count = MysteryGiftLibraryService.CountFiles();
        LibraryCountLabel.Text = count > 0
            ? $"自备礼物卡：{count} 张（已并入列表）"
            : "自备礼物卡：0 张，点右侧导入";

        // 横屏右栏同一份信息
        RailCountLabel.Text = count > 0 ? $"{count} 张（已并入列表）" : "0 张";

        PushBottomGift();
    }

    /// <summary>把礼物库状态推给下屏（方案 A：副屏窗口里的独立页面照着画）。</summary>
    private void PushBottomGift()
    {
        if (!Services.BottomScreen.IsRealDual) return;

        BottomScreenState.ToGift(new BottomGiftModel
        {
            Title         = "神秘礼物",
            Count         = RailCountLabel.Text,
            PrimaryText   = "导入礼物卡",
            SecondaryText = "已领取的礼物",
            StatusText    = _all.Count > 0
                ? $"当前列表 {_filtered.Count} 张 / 共 {_all.Count} 张卡片"
                : (SupportBanner.IsVisible ? SupportBannerLabel.Text : "还没有可浏览的礼物卡"),
            OnPrimary     = () => OnImportTapped(this, null!),
            OnSecondary   = () => OnReceivedTapped(this, null!),
            HasSearch     = true,
            SearchText    = SearchEntry.Text ?? "",
            SearchHint    = UiText.SearchGift,
            OnSearch      = BottomSearchChanged,
            OnClearSearch = BottomClearSearch,
            SaveName      = Controls.SaveChipView.NameFor(_session.ActiveSave),
            SaveMeta      = Controls.SaveChipView.MetaFor(_session.ActiveSave),
            SaveIcon      = Controls.SaveChipView.IconFor(_session.ActiveSave),
            OnSaveChip    = () => _ = OpenSaveSwitcherAsync(),
            Hints         = new[]
            {
                // 徽章＝按同一个键：X 导入礼物卡、Y 我接收的礼物、B 返回（与主屏按键同一套逻辑）
                new BottomHint { Spec = new HintSpec("X", HintPalette.AccentSave,   "导入礼物卡",   () => GamepadRouter.Tap(KeyMap.AltKey)) },
                new BottomHint { Spec = new HintSpec("Y", HintPalette.AccentCry,    "已领取的礼物", () => GamepadRouter.Tap(KeyMap.CryKey)) },
                new BottomHint { Spec = new HintSpec("B", HintPalette.AccentCancel, UiText.HintBack, () => GamepadRouter.Tap(KeyMap.CancelKey)) },
            },
        });
    }

    /// <summary>
    /// 下屏 B：先收起下屏的「已领取的礼物」浮层，再收上屏那个已领取面板，
    /// 再清搜索，都没事才返回上一页 —— 与手柄 B 逐层返回的口径一致，不会一下把页面退掉。
    /// </summary>
    internal void BottomBack()
    {
        if (Services.BottomScreen.IsRealDual && Services.BottomScreenState.Kind == BottomKind.Sheet)
        {
            PushBottomGift();          // 浮层 → 回礼物库
            return;
        }
        if (ReceivedOverlay.IsVisible)
        {
            ReceivedOverlay.IsVisible = false;
            return;
        }
        if (!string.IsNullOrEmpty(SearchEntry.Text))
        {
            SearchEntry.Text = "";
            return;
        }
        _ = Shell.Current.GoToAsync("..", false);
    }

    /// <summary>下屏搜索框输入 → 同步到上屏搜索框（过滤逻辑仍只有一份）。</summary>
    internal void BottomSearchChanged(string text)
    {
        if (SearchEntry.Text == text) return;
        SearchEntry.Text = text;
    }

    internal void BottomClearSearch()
    {
        if (string.IsNullOrEmpty(SearchEntry.Text)) return;
        SearchEntry.Text = "";
    }

    private async void OnImportTapped(object? sender, TappedEventArgs e)
    {
#if ANDROID
        var picker = new Platforms.Android.AndroidFilePicker();
        var uri = await picker.PickFileAsync();
        if (string.IsNullOrEmpty(uri)) return;

        var (ok, message) = await MysteryGiftLibraryService.ImportAsync(uri);
        if (!ok)
        {
            await DisplayAlertAsync("未导入", message, "确定");
            UpdateLibraryBar();
            return;
        }

        _all = [];
        BuildIndex();
        UpdateLibraryBar();
        ApplyFilter();
        StartShinySpriteTopUps();

        await DisplayAlertAsync("已导入", $"{message}。当前自备卡 {MysteryGiftLibraryService.CountFiles()} 张。", "确定");
#endif
    }

    private bool? _landscape;
    private int _orientToken;
    private int _topIndex;

    // ── 真双屏：主窗口列表铺满，右栏（自备卡信息/导入/切换存档/我接收的礼物）归副屏窗口 ──
    private SaveSwitcherSheet? _saveSwitcher;

    /// <summary>把浮层搬回 RootGrid 原位（整页盖满），单屏用；已在原位则什么都不做。</summary>
    private void ReturnOverlayHome(View overlay, int rowSpan, int columnSpan)
    {
        if (overlay.Parent == RootGrid) return;

        (overlay.Parent as Layout)?.Remove(overlay);
        Grid.SetRow(overlay, 0);    Grid.SetRowSpan(overlay, rowSpan);
        Grid.SetColumn(overlay, 0); Grid.SetColumnSpan(overlay, columnSpan);
        RootGrid.Children.Add(overlay);
    }

    private void ApplyGiftRealDualLayout(double width = 0, double height = 0)
    {
        // 屏框宽度固定按横屏逻辑宽布局，这里必须钉死横屏，别让整屏竖屏尺寸把右栏关掉
        _landscape = true;
        _orientToken++;
        ApplyOrientationLayout(true);

        // 右栏（自备卡信息 / 导入 / 切换存档 / 我接收的礼物）已经在副屏窗口的下屏页里，
        // 主窗口只放礼物卡列表铺满。
        ApplyGiftRailLayout(false);
        SideRail.IsVisible = false;
        // 搜索框整条只归副屏：上屏这里藏起来，但实例留着 —— 下屏打字仍写进 SearchEntry.Text
        // 走同一条过滤链路，不能删控件也不能设成 null。
        FilterBar.IsVisible = false;
    }

    /// <summary>
    /// 右栏首段只有两套排布：
    /// 横屏单屏（dual=false）—— 标题 / 张数 / 整宽导入 / 提示，逐行往下；
    /// 双屏（dual=true）—— 提示在最上，标题+张数+导入同一行，搜索框单独占下一整行。
    /// 只在双屏进入/退出时切换，单屏横屏永远走 XAML 里那一套。
    /// </summary>
    /// <summary>双屏下屏栏里「交互控件」相对单屏的缩放比例（44 → ≈31 高，字 11 → 9）。</summary>
    private const double DualRailScale = 0.7;
    /// <summary>单屏搜索栏的设计高度（与 XAML 横屏 44 一致）；双屏按比例缩。</summary>
    private const double FilterBarDesignHeight = 44;
    /// <summary>上屏内容整体缩放比。1.4.0 基准统一（814 → 640）：原定稿 0.461 同比换算 = 0.461 × 814/640 ≈ 0.586。</summary>
    private const double TopContentScale = 0.461 * (814.0 / 640.0);

    private void ApplyGiftRailLayout(bool dual)
    {
        if (!dual)
        {
            Grid.SetRow(RailHint, 4);      Grid.SetColumn(RailHint, 0);     Grid.SetColumnSpan(RailHint, 4);
            RailHint.Margin = new Thickness(0, 4, 0, 0);
            RailHint.FontSize = 8.5;

            // 标题和「N 张」同一行
            Grid.SetRow(RailTitleLabel, 0); Grid.SetColumn(RailTitleLabel, 0); Grid.SetColumnSpan(RailTitleLabel, 1);
            Grid.SetRow(RailCountLabel, 0); Grid.SetColumn(RailCountLabel, 1); Grid.SetColumnSpan(RailCountLabel, 1);
            RailCountLabel.Margin = new Thickness(8, 0, 0, 0);


            Grid.SetRow(RailImportBtn, 2);  Grid.SetColumn(RailImportBtn, 0);  Grid.SetColumnSpan(RailImportBtn, 4);
            RailImportBtn.Padding     = new Thickness(10, 8);
            RailImportBtn.HeightRequest = -1;
            RailImportLabel.FontSize  = 11;
            RailTitleLabel.FontSize   = 10;     // 单屏原值
            RailCountLabel.FontSize   = 11;
            RailReceivedBtn.HeightRequest = 34; // 单屏原值
            RailReceivedBtn.Padding       = new Thickness(8, 6);
            RailReceivedLabel.FontSize    = 9.5;

            RailSaveChip.Compact = false;

            // 下段：横屏单屏 = 两行上下（存档 chip 在上，我接收的礼物紧贴在下）
            ApplyRailActionRows(dual: false);
            ApplyFilterBarPlacement(false);   // 单屏：搜索框留在页面原处（RootGrid 第 2 行）
            return;
        }

        // 下段：双屏 = 同一行两列（左 chip，右我接收的礼物）
        ApplyRailActionRows(dual: true);

        // 双屏：提示置顶
        Grid.SetRow(RailHint, 0);          Grid.SetColumn(RailHint, 0);     Grid.SetColumnSpan(RailHint, 4);
        RailHint.Margin = new Thickness(0);
        RailHint.FontSize = 7.0;   // 双屏下屏提示字号（横屏单屏仍是 8.5）

        // 标题、张数、导入同一行，导入贴最右
        Grid.SetRow(RailTitleLabel, 1);    Grid.SetColumn(RailTitleLabel, 0); Grid.SetColumnSpan(RailTitleLabel, 1);
        Grid.SetRow(RailCountLabel, 1);    Grid.SetColumn(RailCountLabel, 1); Grid.SetColumnSpan(RailCountLabel, 1);
        RailCountLabel.Margin = new Thickness(8, 0, 0, 0);

        // 纯文字类按 0.461 对齐上屏（上屏礼物卡 4.6~6.5dp），交互控件按 0.7 保触摸
        RailTitleLabel.FontSize = 10 * TopContentScale;    // 4.6
        RailCountLabel.FontSize = 11 * TopContentScale;    // 5.1

        Grid.SetRow(RailImportBtn, 1);     Grid.SetColumn(RailImportBtn, 3);  Grid.SetColumnSpan(RailImportBtn, 1);
        RailImportBtn.Padding       = new Thickness(7, 3);
        RailImportBtn.HeightRequest = FilterBarDesignHeight * DualRailScale;   // 与搜索框同高
        RailImportLabel.FontSize    = 9;

        // 「我接收的礼物」按钮与搜索框、导入按钮同一高度基准
        RailReceivedBtn.HeightRequest = FilterBarDesignHeight * DualRailScale;
        RailReceivedBtn.Padding       = new Thickness(6, 3);
        RailReceivedLabel.FontSize    = 9;


        RailSaveChip.Compact = true;

        // 7-2 定稿：双屏时搜索框从页面上半部分挪进右栏，占「自备礼物卡 / N 张」下一整行
        ApplyFilterBarPlacement(true);
    }

    /// <summary>
    /// 7-2 定稿：搜索框只在双屏时从页面上半部分移进右栏，占「自备礼物卡 / N 张」下一行的整行；
    /// 竖屏 / 横屏（单屏）永远留在 RootGrid 第 2 行原位，什么都不动。
    /// 同一实例搬运，输入文字和「可兼容」开关状态自动保留；退出双屏必须搬回，否则单屏丢搜索框。
    /// </summary>
    private void ApplyFilterBarPlacement(bool dual)
    {
        if (dual)
        {
            if (FilterBar.Parent == RailHeadGrid) return;

            (FilterBar.Parent as Layout)?.Remove(FilterBar);
            FilterBar.IsVisible   = true;
            Grid.SetRow(FilterBar, 2);    Grid.SetColumn(FilterBar, 0); Grid.SetColumnSpan(FilterBar, 4);
            FilterBar.Margin      = new Thickness(0, 3, 0, 0);
            FilterBar.Padding     = new Thickness(8, 2);
            // 高度按单屏 44 的比例算（不是写死值）：写死 24 会被 Entry / Switch 的平台最小高度顶开，
            // 结果框撑到 30+ 而字只有 7.5，看着又扁又空，这就是「搜索栏比例不对」的根因。
            double barH = FilterBarDesignHeight * DualRailScale;
            FilterBar.HeightRequest   = barH;
            SearchEntry.FontSize      = 9;
            SearchEntry.HeightRequest = barH - 6;
            CompatLabel.FontSize      = 8.5;
            RailHeadGrid.Children.Add(FilterBar);
        }
        else
        {
            if (FilterBar.Parent == RootGrid) { FilterBar.IsVisible = true; return; }

            (FilterBar.Parent as Layout)?.Remove(FilterBar);
            FilterBar.IsVisible   = true;
            Grid.SetRow(FilterBar, 2);    Grid.SetColumn(FilterBar, 0); Grid.SetColumnSpan(FilterBar, 1);
            FilterBar.Margin      = new Thickness(14, 8, 14, 4);
            FilterBar.Padding     = new Thickness(12, 2);
            SearchEntry.FontSize  = -1;    // 还原平台默认字号，与 XAML 一致
            SearchEntry.HeightRequest = -1;
            FilterBar.HeightRequest = -1;
            CompatLabel.FontSize  = 12;
            RootGrid.Children.Add(FilterBar);
        }
    }


    /// <summary>
    /// 右栏下段排布，三套布局互不影响：
    /// dual=false（横屏单屏）—— 两行上下：第 0 行「切换存档」chip，第 1 行「我接收的礼物」紧贴在下；
    /// dual=true（双屏下屏）—— 同一行两列：左 chip，右「我接收的礼物」。
    /// 竖屏时 SideRail 整体 IsVisible=False，这里设什么都看不到，不参与竖屏布局。
    /// </summary>
    private void ApplyRailActionRows(bool dual)
    {
        // 行列定义整个重建，避免上一套残留把元素挤到看不见的位置
        RailActionGrid.RowDefinitions.Clear();
        RailActionGrid.ColumnDefinitions.Clear();
        RailActionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        if (dual)
        {
            RailActionGrid.RowSpacing = 0;
            RailActionGrid.ColumnSpacing = 8;
            RailActionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            RailActionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });

            Grid.SetRow(RailSaveChip, 0);    Grid.SetColumn(RailSaveChip, 0);    Grid.SetColumnSpan(RailSaveChip, 1);
            Grid.SetRow(RailReceivedBtn, 0); Grid.SetColumn(RailReceivedBtn, 1); Grid.SetColumnSpan(RailReceivedBtn, 1);
            RailReceivedBtn.Margin = new Thickness(0);
            return;
        }

        RailActionGrid.RowSpacing = 6;
        RailActionGrid.ColumnSpacing = 0;
        RailActionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RailActionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });

        Grid.SetRow(RailSaveChip, 0);    Grid.SetColumn(RailSaveChip, 0);    Grid.SetColumnSpan(RailSaveChip, 1);
        Grid.SetRow(RailReceivedBtn, 1); Grid.SetColumn(RailReceivedBtn, 0); Grid.SetColumnSpan(RailReceivedBtn, 1);
        RailReceivedBtn.Margin = new Thickness(0);
    }

    // ── 下屏右栏 / 竖屏底部的「切换存档」入口（1.4.0） ──
    // 两个入口都是 Controls/SaveChipView，事件在构造函数里挂到 OpenSaveSwitcherAsync。

    private async Task OpenSaveSwitcherAsync()
    {
        if (_session.SaveWriteBusy)
        {
            await DisplayAlertAsync("正在写入存档", "等这次写入完成再切换，避免写进错的存档。", "好");
            return;
        }

        // 真双屏：存档切换浮层定稿落「下屏」，按下屏数据重建一份
        if (TryPushSaveSwitcherSheet()) return;

        if (_saveSwitcher is null)
            _saveSwitcher = new SaveSwitcherSheet(_session, OnSavePickedAsync, UiText.GiftSwitchNote);

        if (Content is Grid host)
        {
            // 第二次点开时它已经是 host 的子元素，再 Add 会抛
            // IllegalStateException: The specified child already has a parent
            if (_saveSwitcher.Parent != host)
            {
                (_saveSwitcher.Parent as Layout)?.Remove(_saveSwitcher);

                Grid.SetRow(_saveSwitcher, 0);
                Grid.SetColumn(_saveSwitcher, 0);
                Grid.SetRowSpan(_saveSwitcher, Math.Max(1, host.RowDefinitions.Count));
                Grid.SetColumnSpan(_saveSwitcher, Math.Max(1, host.ColumnDefinitions.Count));
                host.Add(_saveSwitcher);
            }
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
            Note   = UiText.GiftSwitchNote,
            Cursor = 0,
            Rows   = rows,
            OnPick = i =>
            {
                PushBottomGift();   // 先把下屏还原成礼物库
                if ((uint)i >= (uint)saves.Count) return;
                if (saves[i].FileUri == _session.ActiveSaveFileUri) return;
                _ = OnSavePickedAsync(saves[i]);
            },
            OnDismiss = () => PushBottomGift(),
        });
        return true;
    }

    /// <summary>选了别的存档：切过去后重建列表（卡片的世代/合法性跟存档走）。</summary>
    private async Task OnSavePickedAsync(SaveEntry entry)
    {
        var err = await SaveSwitchService.SwitchAsync(_session, entry);
        if (err is not null)
        {
            await DisplayAlertAsync("切换失败", err, "确定");
            return;
        }

        UpdateSupportBanner();
        UpdateLibraryBar();
        SyncSaveChips();
        _all = [];
        BuildIndex();
        ApplyFilter();
        StartShinySpriteTopUps();
    }

    /// <summary>方向滞回阈值：长短边差不到 20% 就当「中间态」，保持原方向不动。</summary>
    private const double OrientRatio = 1.2;

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width <= 0 || height <= 0) return;

        // 真双屏：主窗口列表铺满右栏归副屏，方向钉死横屏，不再按整屏尺寸判横竖屏
        if (Services.BottomScreen.IsRealDual)
        {
            ApplyGiftRealDualLayout(width, height);
            return;
        }

        // 不用计时器猜方向：转屏过程中会连着来几个中间尺寸（如 375×340），
        // 那些尺寸长短边差不多，用倍数阈值直接挡住；
        // 只有明确超过 20% 才算换方向，避免中途套错一次横屏把列表量窄。
        bool landscape;
        if (_landscape is null)
        {
            // 首次没有「原方向」可参考：长短边明确就按阈值定；
            // 落在死角（近方形窗口 / 分屏）才问系统方向，绝不靠猜。
            if (width >= height * OrientRatio)
                landscape = true;
            else if (height >= width * OrientRatio)
                landscape = false;
            else
                landscape = DeviceDisplay.Current.MainDisplayInfo.Orientation
                            == DisplayOrientation.Landscape;
        }
        else if (width >= height * OrientRatio)
            landscape = true;
        else if (height >= width * OrientRatio)
            landscape = false;
        else
            return;

        if (_landscape == landscape) return;
        var first = _landscape is null;   // 首次进来只定方向，不动列表
        _landscape = landscape;
        _orientToken++;   // 作废上一次还没跑的滚动还原
        ApplyOrientationLayout(landscape);
        if (!first) RebuildGiftItems();
    }

    /// <summary>
    /// 横屏：右栏（150）出来，自备礼物卡信息 + 导入 + 我接收的礼物都在右栏，
    /// 左边只剩搜索条和卡片列表；竖屏第 1 列直接给 0 宽，等于不存在。
    /// 竖屏这里不能用 Auto：右栏虽然 IsVisible=false，Auto 还是可能按它的
    /// WidthRequest=150 占位；显式 0 最稳。
    /// 目标宽度和现状一致时（竖屏首进就是 XAML 默认的 *,0）什么都不碰，
    /// 免得在首屏那一次布局里重建列定义，把列表量成空白。
    /// </summary>
    private void ApplyOrientationLayout(bool landscape)
    {
        // 真双屏：右栏整块在副屏，主窗口不留那 150dp 的列，否则卡片列表右边空一条不到底
        var realDual = Services.BottomScreen.IsRealDual;
        var target = (landscape && !realDual) ? 150d : 0d;
        var current = RootGrid.ColumnDefinitions.Count == 2
            ? RootGrid.ColumnDefinitions[1].Width.Value
            : double.NaN;
        if (!current.Equals(target))
        {
            RootGrid.ColumnDefinitions.Clear();
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(target)));
        }

        SideRail.IsVisible      = landscape && !realDual;
        HeaderBar.IsVisible     = !landscape;
        LibraryBar.IsVisible    = !landscape;
        ImportButton.IsVisible  = !landscape;
        ReceivedEntry.IsVisible = !landscape;
        BottomBar.IsVisible     = !landscape;   // 竖屏那一行（左存档 chip / 右我接收的礼物）

        // 右栏内容排布：横屏单屏保持原样（真双屏时右栏已经不在主窗口）
        ApplyGiftRailLayout(false);
    }

    /// <summary>
    /// 列宽变了以后，Android 那边的列表项未必会按新宽度重新量，
    /// 会保持上一次量到的窄宽度。换一个 ItemsSource 实例强制重建一轮，
    /// 再把滚动位置还原回去。
    /// 重建要等这一轮布局跑完再做，不能塞在 OnSizeAllocated 里同步改，
    /// 否则首屏会拿到一次非法测量，表现就是卡片整片空白。
    /// </summary>
    private void RebuildGiftItems()
    {
        if (_filtered.Count == 0) return;
        var top = _topIndex;
        var token = _orientToken;
        Dispatcher.Dispatch(() =>
        {
            if (token != _orientToken) return;
            GiftList.ItemsSource = _filtered.ToList();
            if (top > 0 && top < _filtered.Count)
            {
                Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(80), () =>
                {
                    if (token != _orientToken) return;   // 期间又转屏/退出页面，就别再滚了
                    GiftList.ScrollTo(top, -1, ScrollToPosition.Start, false);
                });
            }
        });
    }

    private void OnGiftListScrolled(object? sender, ItemsViewScrolledEventArgs e)
    {
        if (e.FirstVisibleItemIndex >= 0) _topIndex = e.FirstVisibleItemIndex;
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        // 搜索框的下屏代理输入还挂着就收掉
        Services.EntryImeProxy.EndActive();
        // 作废还没跑完的转屏延迟回调，别在已离场的页面上动列表
        _orientToken++;
        // 补图任务随页面退出取消，别再往已离场的行上写数据
        _spriteCts?.Cancel();
        _spriteCts?.Dispose();
        _spriteCts = null;
#if ANDROID
        GamepadRouter.KeyReceived -= OnGamepadKey;
#endif
        BackCoordinator.Unbind(HandleBackAction);
    }

    /// <summary>系统返回 / 预测性返回：浮层开着先关浮层（返回 true 表示已消费），空闲时交回默认返回。</summary>
    private bool HandleBackAction()
    {
        // 搜索框的下屏代理输入进行中：返回先收输入，不动页面
        if (Services.EntryImeProxy.TryEndActive()) return true;

        if (GiftDetailOverlay.IsVisible)   // 自绘详情面板开着先关它
        {
            _giftDetailTcs?.TrySetResult(false);
            return true;
        }

        if (ReceivedOverlay.IsVisible)
        {
            ReceivedOverlay.IsVisible = false;
            return true;
        }
        return false;
    }

#if ANDROID
    private void OnGamepadKey(Android.Views.Keycode keyCode, Android.Views.KeyEventActions action)
    {
        // 真双屏：下屏浮层（切换存档 / 我接收的礼物）开着时由浮层独占手柄键 —— 十字选、A 执行、B 关闭，其余键全吃。
        if (Services.BottomScreen.IsRealDual && Services.BottomScreenState.Kind == BottomKind.Sheet)
        {
            if (action == Android.Views.KeyEventActions.Down)
                MainThread.BeginInvokeOnMainThread(() => Services.BottomScreenState.HandleSheetKey(keyCode));
            return;
        }

        if (action != Android.Views.KeyEventActions.Down) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        if (GiftDetailOverlay.IsVisible)
        {
            if (keyCode == Android.Views.Keycode.ButtonB)
                _giftDetailTcs?.TrySetResult(false);
            return;
        }

        if (ReceivedOverlay.IsVisible)
        {
            if (keyCode == Android.Views.Keycode.ButtonB)
                ReceivedOverlay.IsVisible = false;
            return;
        }

        switch (keyCode)
        {
            case Android.Views.Keycode.ButtonB:
                // 真双屏下屏还停在浮层（如「已领取的礼物」）时，B 先收浮层，不整个退页
                if (Services.BottomScreen.IsRealDual && Services.BottomScreenState.Kind == BottomKind.Sheet)
                {
                    PushBottomGift();
                    break;
                }
                _ = Shell.Current.GoToAsync(".."); break;

            case Android.Views.Keycode.DpadUp:
                MoveListCursor(-1); break;

            case Android.Views.Keycode.DpadDown:
                MoveListCursor(+1); break;

            case Android.Views.Keycode.ButtonA:
                if (_gpIndex >= 0 && _gpIndex < _filtered.Count)
                    _ = InjectGift(_filtered[_gpIndex]);
                break;

            // 定稿 §2.5：X ＝ 导入礼物卡，Y ＝ 我接收的礼物（搜索不再绑手柄）
            case Android.Views.Keycode.ButtonX:
                OnImportTapped(this, null!); break;

            case Android.Views.Keycode.ButtonY:
                OnReceivedTapped(this, null!); break;

            default:
                GamepadRouter.NoteUnbound(keyCode, nameof(MysteryGiftDBPage));
                break;
        }
    }
#endif

    private void MoveListCursor(int delta)
    {
        if ((DateTime.UtcNow - _lastListNav).TotalMilliseconds < 150) return;
        _lastListNav = DateTime.UtcNow;

        if (_filtered.Count == 0) return;
        if (_highlightedEntry is not null) _highlightedEntry.IsHighlighted = false;
        _gpIndex = Math.Clamp(_gpIndex + delta, 0, _filtered.Count - 1);
        _highlightedEntry = _filtered[_gpIndex];
        _highlightedEntry.IsHighlighted = true;

        GiftList.ScrollTo(_gpIndex, -1, ScrollToPosition.MakeVisible, false);
    }

    private void BuildIndex()
    {
        _all = [];
        foreach (var gift in EncounterEvent.GetAllEvents())
        {
            var title = gift.CardHeader;
            string subInfo;
            ImageSource? sprite = null;

            if (gift.IsEntity && gift.Species > 0)
            {
                var speciesName = gift.Species < _strings.specieslist.Length
                    ? _strings.specieslist[gift.Species] : gift.Species.ToString();
                subInfo = $"{speciesName}  Lv.{gift.Level}";

                sprite = LocalSpriteFirst(gift.Species, gift.Form, gift.IsShiny);
            }
            else if (!gift.IsEntity)
            {
                subInfo = "道具礼物";
            }
            else
            {
                subInfo = "";
            }

            _all.Add(new GiftEntry(gift, title, subInfo, $"Gen {gift.Generation}", sprite));
        }
    }

    /// <summary>
    /// 同步取图，只碰本地文件，**绝不返回网络 Uri**：
    /// 闪光 → 闪光本地图；没有就退普通本地图占位，等 <see cref="TopUpShinySpritesAsync"/> 补真图。
    /// （之前这里回落到 UriImageSource 直连 raw.githubusercontent，那域名在国内不通，
    /// 结果没本地缓存的闪光礼物整片空白。）
    /// </summary>
    private static ImageSource? LocalSpriteFirst(ushort species, byte form, bool shiny)
    {
        if (HomeSpriteCacheService.TryGetLocalImageSource(species, form, shiny) is { } local)
            return local;

        // 闪光图还没落盘：先用普通图顶着，避免空白格；真图到了会替换掉
        return shiny ? HomeSpriteCacheService.TryGetLocalImageSource(species, form, false) : null;
    }

    /// <summary>
    /// 后台把缺的闪光图补下来（走统一管线：三源抢答 → 落盘 → 生成缩略）。
    /// 礼包库里同一只宝可梦重复几十条，先按 slug 去重，只下真正缺的那几张。
    /// </summary>
    private void StartShinySpriteTopUps()
    {
        _spriteCts?.Cancel();
        _spriteCts?.Dispose();
        var cts = new CancellationTokenSource();
        _spriteCts = cts;
        _ = TopUpShinySpritesAsync(cts.Token);
    }

    private async Task TopUpShinySpritesAsync(CancellationToken ct)
    {
        var groups = new Dictionary<string, List<GiftEntry>>(StringComparer.Ordinal);
        foreach (var e in _all)
        {
            if (!e.IsShiny || e.Gift.Species == 0) continue;
            if (HomeSpriteCacheService.TryGetLocalImageSource(e.Gift.Species, e.Gift.Form, true) is not null) continue;

            var key = HomeSpriteCacheService.GetHomeSlug(e.Gift.Species, e.Gift.Form);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add(e);
        }
        if (groups.Count == 0) return;

        using var gate = new SemaphoreSlim(3);
        var tasks = new List<Task>(groups.Count);
        try
        {
            foreach (var list in groups.Values)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                var group = list; // 闭包捕获
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var first = group[0];
                        var src = await HomeSpriteCacheService
                            .GetImageSourceAsync(first.Gift.Species, first.Gift.Form, true, ct)
                            .ConfigureAwait(false);
                        if (src is null || ct.IsCancellationRequested) return;

                        // 每条 GiftEntry 各自绑定，替换只影响自己那一行；
                        // 但 PropertyChanged 必须回主线程发，否则 Android 上改绑定会炸。
                        MainThread.BeginInvokeOnMainThread(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            foreach (var e in group) e.SpriteSource = src;
                        });
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { DiagLog.Add("[gift] 闪光图失败 " + ex.Message); }
                    finally { gate.Release(); }
                }, ct));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private void ApplyFilter()
    {
        var sav = _session.ActiveSave;
        var text = SearchEntry.Text?.Trim() ?? "";
        var compatOnly = CompatibleOnly.IsToggled && sav is not null;

        _filtered = _all.Where(e =>
        {
            if (text.Length > 0 &&
                !e.Title.Contains(text, StringComparison.OrdinalIgnoreCase) &&
                !e.SubInfo.Contains(text, StringComparison.OrdinalIgnoreCase))
                return false;

            if (compatOnly && !e.Gift.IsCardCompatible(sav!, out _))
                return false;

            return true;
        }).ToList();

        if (_highlightedEntry is not null) { _highlightedEntry.IsHighlighted = false; _highlightedEntry = null; }
        _gpIndex = -1;
        _topIndex = 0;   // 筛选后列表从顶部开始，转屏时别把旧位置还原回来
        GiftList.ItemsSource = _filtered;
        PushBottomGift();
    }

    private void OnFilterChanged(object sender, EventArgs e) => ApplyFilter();

    private async void OnGiftSelected(object sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not GiftEntry entry)
            return;
        GiftList.SelectedItem = null;
        await InjectGift(entry);
    }

    private async Task InjectGift(GiftEntry entry)
    {
        GiftList.SelectedItem = null;

        var sav = _session.ActiveSave;
        if (sav is null)
        {
            await ShowGiftDetailAsync("没有存档", "请先在首页加载一个存档，再来接收礼物。");
            return;
        }

        var gift = entry.Gift;
        var detail = BuildGiftDetail(gift);

        // 只有「数据卡」（直接来自 .wc7/.pcd 等文件）才能写进礼物槽
        if (gift is not DataMysteryGift dataGift)
        {
            await ShowGiftDetailAsync("无法写入",
                detail + "\n这一类卡片没有可写入的原始数据，暂时不能写进礼物槽。");
            return;
        }

        // 第八/九世代没有可写礼物槽
        if (!TryGetStorage(sav, out var storage, out var slotError))
        {
            await ShowGiftDetailAsync(gift.CardTitle, detail + "\n\n" + slotError);
            return;
        }

        if (!CardTypeSupported(storage, dataGift, out var expected))
        {
            await ShowGiftDetailAsync("卡片格式不匹配",
                $"{detail}\n这张卡是 {gift.GetType().Name} 格式，当前存档的礼物槽只接受 {expected}。\n跨世代的卡不能直接写入礼物槽。");
            return;
        }

        int freeSlot = FindEmptyGiftSlot(storage);
        if (freeSlot < 0)
        {
            await ShowGiftDetailAsync("礼物槽已满",
                "当前存档的礼物槽已经装满。\n可以先在「我接收的礼物」里删掉不需要的卡，再来接收。");
            return;
        }

        if (GiftAlreadyPresent(storage, gift, out var existingIndex))
            detail += $"\n\n提示：礼物槽第 {existingIndex + 1} 格里已经有这张卡。";

        var confirm = await ShowGiftDetailAsync(gift.CardTitle,
            detail +
            $"\n\n接收后会写入礼物槽第 {freeSlot + 1} 格。\n回游戏里打开神秘礼物 / 找配信员领取，宝可梦由游戏生成。",
            "接收礼物", true);
        if (!confirm) return;

        int writtenSlot = -1;
        try
        {
            var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
            {
                if (s is not IMysteryGiftStorageProvider provider) return;
                var st = provider.MysteryGiftStorage;

                int idx = FindEmptyGiftSlot(st);
                if (idx < 0) return;

                st.SetMysteryGift(idx, dataGift);
                ClearReceivedFlag(st, gift);
                if (st is MysteryBlock4 gen4)
                    gen4.IsDeliveryManActive = true; // 四代要手动点亮配信员

                writtenSlot = idx;
            });

            switch (result)
            {
                case SaveWriteResult.Written when writtenSlot >= 0:
                    await ShowGiftDetailAsync("已接收",
                        $"已写入礼物槽第 {writtenSlot + 1} 格，存档已保存。\n回游戏里打开神秘礼物 / 找配信员领取。");
                    break;

                case SaveWriteResult.MergedIntoLatest when writtenSlot >= 0:
                    await ShowGiftDetailAsync("已接收（含并最新进度）",
                        "检测到你在游戏里已经保存过比软件更新的存档。\n" +
                        $"本次只把「礼物槽第 {writtenSlot + 1} 格」合并进最新存档，其它进度没有被覆盖。\n回游戏里领取即可。");
                    break;

                case SaveWriteResult.NoUri:
                    await ShowGiftDetailAsync("无法写入",
                        "找不到原存档文件位置（可能是从压缩包加载的存档）。\n请在首页导出存档后再试。");
                    break;

                default:
                    await ShowGiftDetailAsync("无法写入",
                        "存档已被游戏更新且无法解析，或礼物槽已满。\n请回首页重新加载存档后再试。");
                    break;
            }
        }
        catch (Exception ex)
        {
            await ShowGiftDetailAsync("接收失败，存档未改动", ex.Message);
        }
    }

    // ──────────────────────────────────────────────
    //  礼物卡详情面板（样式同宝可梦详情卡；竖屏/横屏/双屏共用，双屏时挂上屏）
    // ──────────────────────────────────────────────

    private TaskCompletionSource<bool>? _giftDetailTcs;

    private async Task<bool> ShowGiftDetailAsync(string title, string body,
                                                 string okText = "知道了", bool canCancel = false)
    {
        GiftDetailTitle.Text          = title;
        GiftDetailBody.Text           = body;
        GiftDetailOkLabel.Text        = okText;
        GiftDetailOkBtn.IsVisible     = canCancel;       // 纯提示时只留 ✕
        GiftDetailCancelBtn.IsVisible = canCancel;

        _giftDetailTcs?.TrySetResult(false);
        _giftDetailTcs = new TaskCompletionSource<bool>();

        // 7-3 定稿：竖屏 / 横屏统一用这一块居中悬浮面板，彻底不用系统弹窗。
        ReturnOverlayHome(GiftDetailOverlay, rowSpan: 6, columnSpan: 2);
        GiftDetailPanel.MaximumWidthRequest  = 360;   // XAML 原值
        GiftDetailPanel.MaximumHeightRequest = 460;
        GiftDetailPanel.Margin = new Thickness(0);

        GiftDetailOverlay.IsVisible = true;

        var result = await _giftDetailTcs.Task;

        GiftDetailOverlay.IsVisible = false;
        return result;
    }

    private void OnGiftDetailOkTapped(object? sender, TappedEventArgs e)
        => _giftDetailTcs?.TrySetResult(true);

    private void OnGiftDetailCancelTapped(object? sender, TappedEventArgs e)
        => _giftDetailTcs?.TrySetResult(false);

    private void OnGiftDetailBackdropTapped(object? sender, TappedEventArgs e)
        => _giftDetailTcs?.TrySetResult(false);

    private void OnGiftDetailPanelTapped(object? sender, TappedEventArgs e) { }

    // ──────────────────────────────────────────────
    //  礼物槽读写
    // ──────────────────────────────────────────────

    private static bool TryGetStorage(SaveFile sav, out IMysteryGiftStorage storage, out string error)
    {
        storage = null!;
        error   = "";

        if (sav is not IMysteryGiftStorageProvider provider)
        {
            error = $"《{PKHeX.Mobile.Services.SaveVersionResolver.DisplayCode(sav.Version, PKHeX.Mobile.Services.SaveVersionResolver.IsJapanese(sav))}》这一代存档没有可写入的礼物槽（第八、九世代暂不支持）。";
            return false;
        }

        storage = provider.MysteryGiftStorage;
        return true;
    }

    private static bool CardTypeSupported(IMysteryGiftStorage storage, DataMysteryGift gift, out string expected)
    {
        var allowed = new HashSet<Type>();
        for (int i = 0; i < storage.GiftCountMax; i++)
            allowed.Add(storage.GetMysteryGift(i).GetType());

        expected = string.Join(" / ", allowed.Select(t => t.Name));
        return allowed.Contains(gift.GetType());
    }

    private static int FindEmptyGiftSlot(IMysteryGiftStorage storage)
    {
        for (int i = 0; i < storage.GiftCountMax; i++)
        {
            if (storage.GetMysteryGift(i).IsEmpty) return i;
        }
        return -1;
    }

    private static void ClearReceivedFlag(IMysteryGiftStorage storage, MysteryGift gift)
    {
        if (storage is not IMysteryGiftFlags flags) return;
        if (gift.CardID <= 0 || gift.CardID >= flags.MysteryGiftReceivedFlagMax) return;
        flags.SetMysteryGiftReceivedFlag(gift.CardID, false);
    }

    private static bool GiftAlreadyPresent(IMysteryGiftStorage storage, MysteryGift gift, out int index)
    {
        index = -1;
        if (gift.CardID <= 0) return false;

        for (int i = 0; i < storage.GiftCountMax; i++)
        {
            var card = storage.GetMysteryGift(i);
            if (card.IsEmpty || card is not MysteryGift m) continue;
            if (m.CardID != gift.CardID) continue;

            index = i;
            return true;
        }
        return false;
    }

    // ──────────────────────────────────────────────
    //  我接收的礼物
    // ──────────────────────────────────────────────

    private async void OnReceivedTapped(object? sender, TappedEventArgs e)
    {
        var sav = _session.ActiveSave;
        if (sav is null)
        {
            await DisplayAlertAsync("没有存档", "请先在首页加载一个存档。", "确定");
            return;
        }

        if (!TryGetStorage(sav, out var storage, out var error))
        {
            await DisplayAlertAsync("暂不支持", error, "确定");
            return;
        }

        BuildReceivedRows(sav, storage);

        // 真双屏：下屏是独立窗口，挂在上屏的浮层在下屏看不见也点不到。
        // 定稿 7-4：「我接收的礼物」浮层落「下屏」——在下屏窗口按同一份数据重建。
        if (Services.BottomScreen.IsRealDual)
        {
            PushReceivedSheet(sav, storage);
            ReceivedOverlay.IsVisible = false;
            return;
        }

        // 7-4 定稿：单屏用居中悬浮卡片（高度随内容）。
        // 高度上限交给 XAML：面板不设 MaximumHeightRequest（默认 PositiveInfinity），
        // 由 ReceivedScroll 的 MaximumHeightRequest=420 封顶。切勿给面板赋 -1 之类的负值，
        // 负值会让竖向测量约束溢出成 2^24，面板变成一千六百多万像素高、居中后整块飘到屏幕外。
        ReturnOverlayHome(ReceivedOverlay, rowSpan: 6, columnSpan: 2);
        ReceivedOverlay.IsVisible = true;
    }

    /// <summary>
    /// 真双屏：把「我接收的礼物」推成下屏浮层。行文案与上屏那张卡逐字一致，
    /// 点一行＝上屏点一行（删除该卡，仍走带确认的 <see cref="DeleteReceivedGiftAsync"/>）。
    /// </summary>
    private void PushReceivedSheet(SaveFile sav, IMysteryGiftStorage storage)
    {
        var rows  = new List<BottomSheetRow>();
        var slots = new List<int>();
        for (int i = 0; i < storage.GiftCountMax; i++)
        {
            var card = storage.GetMysteryGift(i);
            if (card.IsEmpty) continue;

            string title, sub;
            if (card is MysteryGift m)
            {
                title = m.CardHeader;
                sub = m.IsEntity && m.Species > 0
                    ? $"{SpeciesName(m.Species)} Lv.{m.Level} · Gen {m.Generation}"
                    : $"道具礼物 · Gen {m.Generation}";
            }
            else
            {
                title = $"第 {i + 1} 格";
                sub   = "无法识别的卡片";
            }

            rows.Add(new BottomSheetRow { Text = $"{i + 1}. {title}", Sub = sub });
            slots.Add(i);
        }

        BottomScreenState.ToSheet(new BottomSheetModel
        {
            Title = $"我接收的礼物（{rows.Count}）",
            Note  = $"{PKHeX.Mobile.Services.SaveVersionResolver.DisplayCode(sav.Version, PKHeX.Mobile.Services.SaveVersionResolver.IsJapanese(sav))} · 礼物槽 {storage.GiftCountMax} 格，点一行可删除",
            Rows  = rows,
            OnPick = i =>
            {
                if ((uint)i >= (uint)slots.Count) return;
                _ = DeleteReceivedGiftAsync(slots[i]);
            },
            OnDismiss = () => PushBottomGift(),
        });
    }

    private void OnReceivedCloseTapped(object? sender, TappedEventArgs e)
        => ReceivedOverlay.IsVisible = false;

    // 点浮层外的灰底：关闭浮层（不再穿透到底下的礼物列表）
    private void OnReceivedBackdropTapped(object? sender, TappedEventArgs e)
        => ReceivedOverlay.IsVisible = false;

    // 点浮层本体：什么都不做，避免冒泡到灰底把自己关掉
    private void OnReceivedPanelTapped(object? sender, TappedEventArgs e)
    {
    }

    private void BuildReceivedRows(SaveFile sav, IMysteryGiftStorage storage)
    {
        ReceivedList.Children.Clear();

        int count = 0;
        for (int i = 0; i < storage.GiftCountMax; i++)
        {
            var card = storage.GetMysteryGift(i);
            if (card.IsEmpty) continue;
            count++;

            string title, sub;
            if (card is MysteryGift m)
            {
                title = m.CardHeader;
                sub = m.IsEntity && m.Species > 0
                    ? $"{SpeciesName(m.Species)} Lv.{m.Level} · Gen {m.Generation}"
                    : $"道具礼物 · Gen {m.Generation}";
            }
            else
            {
                title = $"第 {i + 1} 格";
                sub   = "无法识别的卡片";
            }

            int slotIndex = i;

            var stack = new VerticalStackLayout { Spacing = 1 };
            stack.Add(new Label
            {
                Text = $"{i + 1}. {title}",
                FontFamily = "NunitoBold", FontSize = 11,
                TextColor = Res("ThTextPrimary", "#EDF0FF"),
                LineBreakMode = LineBreakMode.TailTruncation,
            });
            stack.Add(new Label
            {
                Text = sub,
                FontFamily = "Nunito", FontSize = 10,
                TextColor = Res("ThTextSecondary", "#8B97B0"),
            });

            var border = new Border
            {
                StrokeShape     = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 },
                BackgroundColor = Res("ThHintBg", "#132038"),
                Stroke          = Res("ThHintStroke", "#2A3A5A"),
                StrokeThickness = 1,
                Padding         = new Thickness(10, 7),
                Content         = stack,
            };
            border.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(() => _ = DeleteReceivedGiftAsync(slotIndex)),
            });

            ReceivedList.Children.Add(border);
        }

        if (count == 0)
        {
            ReceivedList.Children.Add(new Label
            {
                Text = "礼物槽是空的，还没有接收过任何卡片。",
                FontFamily = "Nunito", FontSize = 11,
                TextColor = Res("ThTextSecondary", "#8B97B0"),
                Margin = new Thickness(2, 6, 2, 6),
            });
        }

        ReceivedTitle.Text = $"我接收的礼物（{count}）";
        ReceivedHint.Text  = $"{PKHeX.Mobile.Services.SaveVersionResolver.DisplayCode(sav.Version, PKHeX.Mobile.Services.SaveVersionResolver.IsJapanese(sav))} · 礼物槽 {storage.GiftCountMax} 格，点一行可删除";
    }

    private async Task DeleteReceivedGiftAsync(int index)
    {
        var sav = _session.ActiveSave;
        if (sav is null) return;
        if (!TryGetStorage(sav, out var storage, out _)) return;

        var card = storage.GetMysteryGift(index);
        if (card.IsEmpty) return;

        var name = card is MysteryGift m ? m.CardHeader : $"第 {index + 1} 格";
        if (!await Controls.ThDialog.ConfirmAsync(this, "删除礼物卡",
            $"{name}\n删除后回游戏里就领不到这张卡了，确定删除吗？", "删除", "取消"))
            return;

        try
        {
            var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
            {
                if (s is not IMysteryGiftStorageProvider provider) return;
                var st = provider.MysteryGiftStorage;

                var empty = st.GetMysteryGift(index);
                empty.Clear();
                st.SetMysteryGift(index, empty);
            });

            if (result is SaveWriteResult.NoUri or SaveWriteResult.StaleUnreadable)
            {
                await DisplayAlertAsync("删除失败，存档未改动",
                    result == SaveWriteResult.NoUri
                        ? "找不到原存档文件位置，请改用「导出」。"
                        : "存档已被游戏更新且无法解析，请回首页重新加载存档后再试。", "确定");
            }
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("删除失败，存档未改动", ex.Message, "确定");
        }

        var latest = _session.ActiveSave;
        if (latest is not null && TryGetStorage(latest, out var refreshed, out _))
        {
            BuildReceivedRows(latest, refreshed);
            // 真双屏：浮层在下屏，删完按下屏新数据重推（否则还显示已删掉那一行）
            if (Services.BottomScreen.IsRealDual && Services.BottomScreenState.Kind == Services.BottomKind.Sheet)
                PushReceivedSheet(latest, refreshed);
        }
    }

    private static Color Res(string key, string fallback)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color c)
            return c;
        return Color.FromArgb(fallback);
    }

    private string SpeciesName(ushort species)
        => species > 0 && species < _strings.specieslist.Length
            ? _strings.specieslist[species]
            : species.ToString();

    private string BuildGiftDetail(MysteryGift gift)
    {
        var sb = new StringBuilder();
        sb.Append("卡片：").AppendLine(gift.CardHeader);
        sb.Append("世代：").Append(gift.Generation).Append("    版本：").AppendLine(gift.Version.ToString());

        var name = gift.Species > 0 && gift.Species < _strings.specieslist.Length
            ? _strings.specieslist[gift.Species] : gift.Species.ToString();

        sb.Append("宝可梦：").Append(name).Append("    等级：").AppendLine(gift.Level.ToString());
        sb.Append("原训练家：").Append(gift.OriginalTrainerName)
          .Append("    ID：").Append(gift.TID16).Append('/').AppendLine(gift.SID16.ToString());
        sb.Append("携带道具：").AppendLine(gift.HeldItem > 0 ? gift.HeldItem.ToString() : "无");
        sb.Append("闪光：").Append(ShinyLabel(gift.Shiny))
          .Append("    命运相遇：").AppendLine(gift.FatefulEncounter ? "是" : "否");

        return sb.ToString();
    }

    private static string ShinyLabel(Shiny shiny) => shiny switch
    {
        Shiny.Never       => "锁定不闪",
        Shiny.Always      => "必定闪光",
        Shiny.AlwaysStar  => "必定闪光（星）",
        Shiny.AlwaysSquare => "必定闪光（方）",
        Shiny.FixedValue  => "固定 PID",
        _                 => "随机",
    };

}

public class GiftEntry(MysteryGift gift, string title, string subInfo,
    string genLabel, ImageSource? spriteSource) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public MysteryGift Gift    { get; } = gift;
    public string Title        { get; } = title;
    public string SubInfo      { get; } = subInfo;
    public string GenLabel     { get; } = genLabel;

    /// <summary>「必定闪光」的卡：左侧星标绑这个，别再各处重复算 Gift.IsShiny。</summary>
    public bool IsShiny { get; } = gift.IsShiny;

    private ImageSource? _spriteSource = spriteSource;
    /// <summary>可替换：闪光图是异步补下来的，到手后替换掉占位的普通图。</summary>
    public ImageSource? SpriteSource
    {
        get => _spriteSource;
        set
        {
            if (ReferenceEquals(_spriteSource, value)) return;
            _spriteSource = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SpriteSource)));
        }
    }

    private bool _isHighlighted;
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set
        {
            if (_isHighlighted == value) return;
            _isHighlighted = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsHighlighted)));
        }
    }
}
