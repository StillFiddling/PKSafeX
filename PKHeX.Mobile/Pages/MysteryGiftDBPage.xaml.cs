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
        MysteryGiftLibraryService.EnsureLoaded();
        UpdateLibraryBar();

        if (_all.Count == 0)
            BuildIndex();
        ApplyFilter();
        UpdateSupportBanner();
        StartShinySpriteTopUps();
        ApplyGiftDualFrame();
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
        LibraryPathLabel.Text = MysteryGiftLibraryService.LibraryPath;

        // 横屏右栏同一份信息
        RailCountLabel.Text = count > 0 ? $"{count} 张（已并入列表）" : "0 张";
        RailPathLabel.Text  = MysteryGiftLibraryService.LibraryPath;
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
            await DisplayAlertAsync("未导入", message, "OK");
            UpdateLibraryBar();
            return;
        }

        _all = [];
        BuildIndex();
        UpdateLibraryBar();
        ApplyFilter();
        StartShinySpriteTopUps();

        await DisplayAlertAsync("已导入", $"{message}。当前自备卡 {MysteryGiftLibraryService.CountFiles()} 张。", "OK");
#endif
    }

    private bool? _landscape;
    private int _orientToken;
    private int _topIndex;

    // ── 双屏模拟：整页缩进上屏 16:9，右栏下沉到下屏（1.4.0 比例测试） ──
    private readonly DualScreenSinglePageHost _dualHost = new();
    private SaveSwitcherSheet? _saveSwitcher;

    private void ApplyGiftDualFrame(double width = 0, double height = 0)
    {
        if (!AppFlags.DualScreenTest) return;

        // 屏框宽度固定按横屏逻辑宽布局，这里必须钉死横屏，别让整屏竖屏尺寸把右栏关掉
        _landscape = true;
        _orientToken++;
        ApplyOrientationLayout(true);

        _dualHost.Rail = SideRail;      // 右栏（自备卡信息/导入/切换存档/我接收的礼物）整块下沉
        _dualHost.Apply(this, width, height);

        if (_saveSwitcher is not null) _dualHost.AttachOverlay(_saveSwitcher);
    }

    // ── 下屏右栏的「切换存档」入口（1.4.0 双屏） ──
    private void OnSwitchSaveTapped(object? sender, TappedEventArgs e) => _ = OpenSaveSwitcherAsync();

    private async Task OpenSaveSwitcherAsync()
    {
        if (_session.SaveWriteBusy)
        {
            await DisplayAlertAsync("正在写入存档", "等这次写入完成再切换，避免写进错的存档。", "好");
            return;
        }

        if (_saveSwitcher is null)
            _saveSwitcher = new SaveSwitcherSheet(_session, OnSavePickedAsync, UiText.BoxSwitchNote);

        if (AppFlags.DualScreenTest && _dualHost.BottomFrame is not null)
        {
            _dualHost.AttachOverlay(_saveSwitcher);
        }
        else if (Content is Grid host)
        {
            Grid.SetRow(_saveSwitcher, 0);
            Grid.SetColumn(_saveSwitcher, 0);
            Grid.SetRowSpan(_saveSwitcher, Math.Max(1, host.RowDefinitions.Count));
            Grid.SetColumnSpan(_saveSwitcher, Math.Max(1, host.ColumnDefinitions.Count));
            host.Add(_saveSwitcher);
        }

        await _saveSwitcher.ShowAsync();
    }

    /// <summary>选了别的存档：切过去后重建列表（卡片的世代/合法性跟存档走）。</summary>
    private async Task OnSavePickedAsync(SaveEntry entry)
    {
        var err = await SaveSwitchService.SwitchAsync(_session, entry);
        if (err is not null)
        {
            await DisplayAlertAsync("切换失败", err, "OK");
            return;
        }

        UpdateSupportBanner();
        UpdateLibraryBar();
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

        // 双屏模拟：尺寸固定死在屏框上，不再按整屏尺寸判横竖屏（否则会被判成竖屏把右栏关掉）
        if (AppFlags.DualScreenTest)
        {
            ApplyGiftDualFrame(width, height);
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
        var target = landscape ? 150d : 0d;
        var current = RootGrid.ColumnDefinitions.Count == 2
            ? RootGrid.ColumnDefinitions[1].Width.Value
            : double.NaN;
        if (!current.Equals(target))
        {
            RootGrid.ColumnDefinitions.Clear();
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            RootGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(target)));
        }

        SideRail.IsVisible      = landscape;
        HeaderBar.IsVisible     = !landscape;
        LibraryBar.IsVisible    = !landscape;
        ImportButton.IsVisible  = !landscape;
        ReceivedEntry.IsVisible = !landscape;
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
        if (action != Android.Views.KeyEventActions.Down) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        if (ReceivedOverlay.IsVisible)
        {
            if (keyCode == Android.Views.Keycode.ButtonB)
                ReceivedOverlay.IsVisible = false;
            return;
        }

        switch (keyCode)
        {
            case Android.Views.Keycode.ButtonB:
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
            await DisplayAlertAsync("没有存档", "请先在首页加载一个存档，再来接收礼物。", "OK");
            return;
        }

        var gift = entry.Gift;
        var detail = BuildGiftDetail(gift);

        // 只有「数据卡」（直接来自 .wc7/.pcd 等文件）才能写进礼物槽
        if (gift is not DataMysteryGift dataGift)
        {
            await DisplayAlertAsync("无法写入", detail + "\n这一类卡片没有可写入的原始数据，暂时不能写进礼物槽。", "OK");
            return;
        }

        // 第八/九世代没有可写礼物槽
        if (!TryGetStorage(sav, out var storage, out var slotError))
        {
            await DisplayAlertAsync(gift.CardTitle, detail + "\n\n" + slotError, "OK");
            return;
        }

        if (!CardTypeSupported(storage, dataGift, out var expected))
        {
            await DisplayAlertAsync("卡片格式不匹配",
                $"{detail}\n这张卡是 {gift.GetType().Name} 格式，当前存档的礼物槽只接受 {expected}。\n跨世代的卡不能直接写入礼物槽。",
                "OK");
            return;
        }

        int freeSlot = FindEmptyGiftSlot(storage);
        if (freeSlot < 0)
        {
            await DisplayAlertAsync("礼物槽已满",
                "当前存档的礼物槽已经装满。\n可以先在「我接收的礼物」里删掉不需要的卡，再来接收。", "OK");
            return;
        }

        if (GiftAlreadyPresent(storage, gift, out var existingIndex))
            detail += $"\n\n提示：礼物槽第 {existingIndex + 1} 格里已经有这张卡。";

        var confirm = await DisplayAlertAsync(gift.CardTitle,
            detail +
            $"\n\n接收后会写入礼物槽第 {freeSlot + 1} 格。\n回游戏里打开神秘礼物 / 找配信员领取，宝可梦由游戏生成。",
            "接收礼物", "取消");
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
                    await DisplayAlertAsync("已接收",
                        $"已写入礼物槽第 {writtenSlot + 1} 格，存档已保存。\n回游戏里打开神秘礼物 / 找配信员领取。",
                        "OK");
                    break;

                case SaveWriteResult.MergedIntoLatest when writtenSlot >= 0:
                    await DisplayAlertAsync("已接收（含并最新进度）",
                        "检测到你在游戏里已经保存过比软件更新的存档。\n" +
                        $"本次只把「礼物槽第 {writtenSlot + 1} 格」合并进最新存档，其它进度没有被覆盖。\n回游戏里领取即可。",
                        "OK");
                    break;

                case SaveWriteResult.NoUri:
                    await DisplayAlertAsync("无法写入",
                        "找不到原存档文件位置（可能是从压缩包加载的存档）。\n请在首页导出存档后再试。", "OK");
                    break;

                default:
                    await DisplayAlertAsync("无法写入",
                        "存档已被游戏更新且无法解析，或礼物槽已满。\n请回首页重新加载存档后再试。", "OK");
                    break;
            }
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("接收失败，存档未改动", ex.Message, "OK");
        }
    }

    // ──────────────────────────────────────────────
    //  礼物槽读写
    // ──────────────────────────────────────────────

    private static bool TryGetStorage(SaveFile sav, out IMysteryGiftStorage storage, out string error)
    {
        storage = null!;
        error   = "";

        if (sav is not IMysteryGiftStorageProvider provider)
        {
            error = $"《{sav.Version}》这一代存档没有可写入的礼物槽（第八、九世代暂不支持）。";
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
            await DisplayAlertAsync("没有存档", "请先在首页加载一个存档。", "OK");
            return;
        }

        if (!TryGetStorage(sav, out var storage, out var error))
        {
            await DisplayAlertAsync("暂不支持", error, "OK");
            return;
        }

        BuildReceivedRows(sav, storage);
        ReceivedOverlay.IsVisible = true;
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
        ReceivedHint.Text  = $"{sav.Version} · 礼物槽 {storage.GiftCountMax} 格，点一行可删除";
    }

    private async Task DeleteReceivedGiftAsync(int index)
    {
        var sav = _session.ActiveSave;
        if (sav is null) return;
        if (!TryGetStorage(sav, out var storage, out _)) return;

        var card = storage.GetMysteryGift(index);
        if (card.IsEmpty) return;

        var name = card is MysteryGift m ? m.CardHeader : $"第 {index + 1} 格";
        if (!await DisplayAlertAsync("删除礼物卡",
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
                        : "存档已被游戏更新且无法解析，请回首页重新加载存档后再试。", "OK");
            }
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("删除失败，存档未改动", ex.Message, "OK");
        }

        var latest = _session.ActiveSave;
        if (latest is not null && TryGetStorage(latest, out var refreshed, out _))
            BuildReceivedRows(latest, refreshed);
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
