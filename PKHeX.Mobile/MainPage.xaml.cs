using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Maui.Networking;
using PKHeX.Core;
using PKHeX.Mobile.Pages;
using PKHeX.Mobile.Services;
using PKHeX.Mobile.Theme;
using SkiaSharp;
using SkiaSharp.Views.Maui;

namespace PKHeX.Mobile;

public partial class MainPage : ContentPage
{
    private readonly ISecondaryDisplay _secondary;
    private readonly SessionState _session;
    private readonly SaveDirectoryService _dirService = new();
    private readonly IFileService _fileService = new FileService();
    private List<SaveCardViewModel> _saveCards = [];

    // Focus zones: 0 = save list, 1 = action bar
    private int _focusSection;
    private int _cardCursor = -1;

    // Action bar sub-focus: 0 = primary button, 1–4 = tiles (Search, Gifts, Export, Bank)
    private int _actionCursor;

    private Border[] _actionTiles = [];
    private Image[]  _partyImages = [];
    private SaveEntry? _selectedSave;
    private bool _gpNavigating;
    private int  _lastHeroDisplayIndex = -2; // -2 = never shown

    // 队伍立绘加载的代际号：切存档/重进时自增，旧任务回来直接丢弃，避免覆盖新图
    private int _partyGen;

    /// <summary>队伍条一格：只带图需要的最小信息，避免把 PKM 对象带出后台线程。</summary>
    private readonly record struct PartySlot(ushort Species, byte Form, bool Shiny);

    // Floating card animation
    private IDispatcherTimer? _floatTimer;
    private DateTime          _floatStart = DateTime.UtcNow;

    // Hero game colors (used by Moiré canvas + glow/stroke accents)
    private Color    _heroColorLight  = Colors.Transparent;
    private Color    _heroColorDark   = Colors.Transparent;
    // Duotone Moiré — set for B2/W2, Empty otherwise
    private SKColor  _moireBase       = SKColor.Empty;
    private SKColor  _moireAccent     = SKColor.Empty;
    // Classic gradient (used when Moiré is disabled)
    private GradientStop? _heroTopStop;
    private GradientStop? _heroMidStop;

    // Moiré renderer — cached to avoid per-frame allocations
    private static readonly string   MoireChars       = " .,-~:;=!*#";
    private static readonly string[] MoireCharStrings = MoireChars.Select(c => c.ToString()).ToArray();
    private static readonly SKTypeface MoireTypeface  =
        SKTypeface.FromFamilyName("monospace") ?? SKTypeface.Default;

    // Hero cross-fade cancellation
    private CancellationTokenSource? _heroAnimCts;

    public MainPage(ISecondaryDisplay secondary, SessionState session)
    {
        _secondary = secondary;
        _session   = session;
        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            // 记录到 crash.log，下次启动可看到真实原因；这里不再往上抛以免整个进程直接死掉
            CrashLog.WriteCrash("MainPage.InitializeComponent", ex);
        }

        // 双击「N 个存档」小字 → 扫描诊断（看清每个文件夹为什么读不到存档）
        try
        {
            EnsureVersionSheet();
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.VersionSheet", ex);
        }
        try
        {
            var tap = new TapGestureRecognizer { NumberOfTapsRequired = 2 };
            tap.Tapped += async (_, _) => await ShowScanReportAsync();
            SaveCountLabel?.GestureRecognizers.Add(tap);
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.ScanReportGesture", ex);
        }
    }

    private void EnsureVersionSheet()
    {
        if (_versionSheet is not null)
            return;
        _versionSheet = new Controls.VersionPickerSheet((entry, version) => _ = ApplyVersionSelectionAsync(entry, version));
        _versionSheet.ZIndex = 200;
        Grid.SetRowSpan(_versionSheet, 2);
        Grid.SetColumnSpan(_versionSheet, 2);
        RootGrid.Add(_versionSheet);
    }

    private async Task OnCardLongPressedAsync(SaveCardViewModel vm)
    {
        Haptic();
        var entry = vm.Entry;
        var options = SaveVersionResolver.GetManualOptions(entry);
        if (options.Count == 0)
        {
            ShowTip("该存档的版本已由数据确定");
            return;
        }
        if (_versionSheet is null)
            EnsureVersionSheet();

        // 长按松手时 CollectionView 可能补发一次选中，拦掉这次误加载
        _suppressCardTapUri = entry.FileUri;
        _suppressCardTapUntil = DateTime.UtcNow.AddMilliseconds(900);

        var manual = SaveVersionResolver.TryGetValidOverrideForEntry(entry, out var mv) && options.Contains(mv)
            ? (GameVersion?)mv
            : null;
        await _versionSheet!.ShowAsync(entry, options, manual, entry.Japanese, vm.TrainerName);
    }

    internal void ShowHomeTip(string text, int ms = 2000) => ShowTip(text, ms);

    /// <summary>长按选择版本（或恢复自动识别）后，统一刷新条目、缓存、正在编辑的 sav 与首页/下屏。</summary>
    internal async Task ApplyVersionSelectionAsync(SaveEntry entry, GameVersion? version)
    {
        try
        {
            if (_session.SaveWriteBusy)
            {
                ShowTip("正在写入存档，请稍后再试");
                return;
            }

            if (version is null)
                SaveVersionOverrideStore.Remove(entry.FileUri);
            else
                SaveVersionOverrideStore.Set(entry.FileUri, version.Value);

            var resolved = version ?? RecomputeAutoVersion(entry);
            var updated = entry with { Version = resolved };

            int idx = _session.LoadedSaves.FindIndex(e => e.FileUri == entry.FileUri);
            if (idx >= 0)
                _session.LoadedSaves[idx] = updated;
            if (_selectedSave?.FileUri == entry.FileUri)
                _selectedSave = updated;

            if (_session.ActiveSave is { } sav && _session.ActiveSaveFileUri == entry.FileUri)
                SaveVersionResolver.SetVersion(sav, resolved);

            SaveIndexCache.Save(_session.LoadedSaves);
            _lastHeroDisplayIndex = -2; // 同一张卡的图标/配色/文案变了，强制重画 Hero
            ApplySaveEntries(_session.LoadedSaves);
            DiagLog.Add($"[HOME] version pick {entry.FileName} -> {resolved} manual={version is not null}");
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.ApplyVersionSelection", ex);
        }
        await Task.CompletedTask;
    }

    private static GameVersion RecomputeAutoVersion(SaveEntry entry)
    {
        try
        {
            var data = entry.RawData.ToArray();
            if (SaveUtil.TryGetSaveFile(data, out var sav) && sav is not null)
                return SaveVersionResolver.ResolveAuto(sav, entry.FileName);
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.RecomputeAutoVersion", ex);
        }
        return entry.Version;
    }

    private async Task ShowScanReportAsync()
    {
        try
        {
            var closeBtn = new Button { Text = "关闭", HorizontalOptions = LayoutOptions.End };
            var permBtn = new Button
            {
                Text = AllFilesAccess.IsGranted() ? "所有文件访问：已授权" : "授予「所有文件访问权限」",
                IsEnabled = !AllFilesAccess.IsGranted(),
            };
            var page = new ContentPage
            {
                Title = "扫描诊断",
                Content = new ScrollView
                {
                    Content = new VerticalStackLayout
                    {
                        Padding = 16,
                        Children =
                        {
                            closeBtn,
                            permBtn,
                            new Label
                            {
                                Text = ScanReport.Text,
                                FontSize = 11,
                                LineBreakMode = LineBreakMode.WordWrap,
                            },
                        },
                    },
                },
            };
            permBtn.Clicked += (_, _) => AllFilesAccess.OpenSettings();
            closeBtn.Clicked += async (_, _) =>
            {
                try { await Shell.Current.Navigation.PopModalAsync(); }
                catch (Exception ex) { CrashLog.Write("MainPage.PopScanReport", ex); }
            };
            await Shell.Current.Navigation.PushModalAsync(page);
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.ShowScanReport", ex);
            await DisplayAlertAsync("扫描诊断", ScanReport.Text.Length > 900
                ? ScanReport.Text[..900] + "\n…"
                : ScanReport.Text, "关闭");
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

#if ANDROID
        // 兜底：首页是"左右=移动光标"的页面。万一设置页/编辑器异常退出没恢复开关，
        // 回到首页时这里强制复位，避免首页左右退化成单步。
        Services.GamepadRouter.HorizontalRepeatPermitted = true;
#endif

        _homeEnterTicks = Stopwatch.GetTimestamp();
        DiagLog.Add("[HOME] appear enter");

        // 副屏窗口里的下屏页靠这个引用拿数据/调动作（首页是多实例的，取最后出现的那个）
        Current = this;

        // 副屏窗口可能比首页先起来：那时绑到的是 null，这里补发一次刷新让下屏重新绑定。
        // 同时把下屏还原成首页：从箱子/银行/图鉴/礼物/设置返回首页时，
        // 下屏不能停在前一页（上屏已经回首页、下屏还定格在箱子页，看着就像「返回没用」）。
        Services.BottomScreenState.ToHome();
        Services.BottomScreenState.Refresh();

        // 有副屏 → 真双屏（上屏铺满主窗口，下屏在副屏窗口）；没副屏 → 单屏。
        TryStep("ApplyDualLayout", () =>
        {
            bool dualNow = Services.BottomScreen.IsRealDual;
            BottomPanel.IsVisible = !dualNow;
            ApplyMainPageLayout(dualNow, Width > Height);
        });

        try
        {
            await OnAppearingCoreAsync();
        }
        catch (Exception ex)
        {
            // 首页初始化出错不允许直接闪退：记录下来并提示，界面仍可用
            CrashLog.Write("MainPage.OnAppearing", ex);
            await ShowCrashAlertAsync("首页初始化异常", ex.Message);
        }

        TryStep("UpdateLinkFsToggle", UpdateLinkFsToggle);

        DiagLog.Add($"[HOME] appear done {HomeMs():F0}ms");
    }

    private long _homeEnterTicks;

    private double HomeMs()
        => _homeEnterTicks == 0 ? 0 : Stopwatch.GetElapsedTime(_homeEnterTicks).TotalMilliseconds;

    private async Task OnAppearingCoreAsync()
    {
        bool showWelcome = false;
        try
        {
            showWelcome = WelcomePage.ShouldShowWelcome();
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.WelcomeCheck", ex);
        }

        if (showWelcome)
        {
            await Shell.Current.GoToAsync(nameof(WelcomePage), false);
            return;
        }

#if ANDROID
        TryStep("GamepadRouter", () =>
        {
            GamepadRouter.KeyReceived -= OnGamepadKey;
            GamepadRouter.KeyReceived += OnGamepadKey;
        });
#endif
        TryStep("ThemeChanged", () =>
        {
            ThemeService.ThemeChanged -= OnThemeChanged;
            ThemeService.ThemeChanged += OnThemeChanged;
        });
        TryStep("Secondary.Show", () => _secondary.Show());

        _actionTiles = [Tile_Gifts, Tile_Export, Tile_Boxes, Tile_Bank, Tile_Dex];
        _partyImages  = [Party0, Party1, Party2, Party3, Party4, Party5];

        TryStep("DualLayout", () =>
        {
            // 真双屏：上屏（HeroPanel）铺满主窗口，存档卡与磁贴归副屏窗口的下屏页；
            // 单屏：两段照旧上下排在同一个窗口里。
            bool dual = Services.BottomScreen.IsRealDual;
            BottomPanel.IsVisible = !dual;
            ApplyMainPageLayout(dual, Width > Height);
        });

        // 主线程卡顿探针：判断「点不动」到底是主线程被占，还是输入/导航本身丢失
        DiagLog.StartWatchdog();

        // 先把上次扫描结果从磁盘缓存读出来：「重进软件」不再面对空白等好几分钟
        bool usedCache = false;
        if (_session.LoadedSaves.Count == 0)
        {
            var tCache = Stopwatch.GetTimestamp();
            var cached = SaveIndexCache.Load();
            DiagLog.Add($"[HOME] cache load {Stopwatch.GetElapsedTime(tCache).TotalMilliseconds:F1}ms -> {cached?.Count ?? 0} 条");
            if (cached is { Count: > 0 })
            {
                // LinkFS 通道被冻结时不铺它的缓存：否则关了开关，卡片还会先冒出来一屏
                if (_dirService.IsLinkFsFrozen())
                {
                    var kept = cached.Where(s => !SaveDirectoryService.IsLinkFsEntry(s)).ToList();
                    if (kept.Count != cached.Count)
                        DiagLog.Add($"[HOME] linkfs frozen: drop {cached.Count - kept.Count} cached entries");
                    cached = kept;
                }
                if (cached.Count > 0)
                {
                    _session.LoadedSaves = cached;
                    usedCache = true;
                }
            }
        }

        // 管理页等页面没有 SessionState 实例，通过静态标记要求重扫
        if (SessionState.PendingFullRescan)
        {
            SessionState.PendingFullRescan = false;
            _session.RescanNeeded = true;
        }

        // 设置里关掉「首页 LinkFS 开关」时，LinkFS 通道按冻结处理：内存里残留的 LinkFS 卡片也要一起清掉，
        // 否则回到首页还会看到它们（扫描与缓存加载那两处都已经跳过）。幂等，每次进首页对一遍即可。
        if (_dirService.IsLinkFsFrozen() && _session.LoadedSaves.Any(SaveDirectoryService.IsLinkFsEntry))
        {
            var kept = _session.LoadedSaves.Where(s => !SaveDirectoryService.IsLinkFsEntry(s)).ToList();
            int dropped = _session.LoadedSaves.Count - kept.Count;
            _session.LoadedSaves = kept;
            TryStep("DropFrozenLinkFs", () => ApplySaveEntries(kept));
            SaveIndexCache.Save(kept);
            DiagLog.Add($"[HOME] linkfs frozen by settings, dropped {dropped}");
        }

        if (SessionState.PendingAddCount > 0)
        {
            // 只处理刚新增的路径：已有卡片先原样铺上，新存档读到一个加一个
            if (_session.LoadedSaves.Count > 0)
                TryStep("ApplySaveEntries", () => ApplySaveEntries(_session.LoadedSaves));
            _ = AddPendingSafeAsync();
        }
        else if (!_homeBootstrapped && _session.LoadedSaves.Count > 0)
        {
            // 冷启动 + 有缓存：卡片立刻上屏，后台只校验「磁盘上变过的文件」，
            // 全量扫描推迟到空闲时再做（负责发现新加进来的存档），
            // 首页第一屏不再等那 6~7 秒的整盘遍历。
            // 注意 RescanNeeded 默认是 true，这里必须一并清掉，否则下次回首页又会立刻全扫。
            _session.RescanNeeded = false;
            TryStep("ApplySaveEntries", () => ApplySaveEntries(_session.LoadedSaves));
            _ = StartupVerifyThenIdleScanAsync();
        }
        else if (_session.RescanNeeded || _session.LoadedSaves.Count == 0)
        {
            // 明确要求重扫（管理页改过路径等）或一个缓存都没有：已有卡片先铺上，后台全量扫
            if (_session.LoadedSaves.Count > 0)
                TryStep("ApplySaveEntries", () => ApplySaveEntries(_session.LoadedSaves));
            _ = RefreshSavesSafeAsync();
        }
        else
        {
            // Returning from GamePage — list is identical, just restore highlights.
            TryStep("RestoreAfterGamePage", RestoreAfterGamePage);
            // 缓存铺出来的列表：后台只校验「有变化的文件」，不改动其它卡片
            if (usedCache) _ = VerifyCachedSafeAsync();
        }
        _homeBootstrapped = true;
        TryStep("UpdateActionHighlight", UpdateActionHighlight);
        TryStep("BindHomeHintTaps", BindHomeHintTaps);

        // 走到这里说明首页已可用，清除「启动未完成」标记
        CrashLog.MarkBootHealthy();

        // 离页/切后台的静默写回失败过：那条路径不能弹窗，只能在这里补一次提示，
        // 否则用户会以为改动已经存住了。
        var writeFail = SessionState.LastWriteFailure;
        if (!string.IsNullOrEmpty(writeFail))
        {
            SessionState.LastWriteFailure = null;
            ShowTip($"上次写回没成功：{writeFail}", 4000);
        }

        // 上次若发生过未捕获异常，这里把摘要亮出来（可截图反馈，也可清理）
        await ShowCrashAlertAsync(null, null);
    }

    /// <summary>执行一个启动步骤，失败只记录不抛出。P-06 E 打点：顺带记每步耗时。</summary>
    private static void TryStep(string tag, Action step)
    {
        var t0 = Stopwatch.GetTimestamp();
        try { step(); }
        catch (Exception ex) { CrashLog.Write($"MainPage.{tag}", ex); }
        DiagLog.Add($"[HOME] step {tag} {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F1}ms");
    }

    private bool _refreshRunning;
    private bool _homeBootstrapped;

    // 转屏重绑保护（见 ScheduleSaveListRebind）
    private bool _saveListRebindPending;
    private bool? _lastLandscape;
    private bool? _lastDual;

    /// <summary>
    /// 冷启动的省时路径：先用缓存卡片上屏，立刻做一次「只查变过的文件」的校验，
    /// 等界面稳定 8 秒后再在后台补一次全量扫描（负责发现新加进来的存档）。
    /// 全程都在后台线程，主线程只接收结果。
    /// </summary>
    private async Task StartupVerifyThenIdleScanAsync()
    {
        await VerifyCachedSafeAsync();
        await Task.Delay(8000);
        if (_refreshRunning)
        {
            DiagLog.Add("[HOME] idle scan skipped (refresh running)");
            return;
        }
        DiagLog.Add("[HOME] idle scan start");
        await RefreshSavesSafeAsync();
    }

    private async Task RefreshSavesSafeAsync()
    {
        // 返回首页会再次触发刷新；上一次还没跑完就直接复用它的结果，不叠第二遍。
        if (_refreshRunning)
        {
            DiagLog.Add("[HOME] refresh skipped (already running)");
            return;
        }

        _refreshRunning = true;
        MarkRefreshing(true);
        var t0 = Stopwatch.GetTimestamp();
        DiagLog.Add("[HOME] refresh start");
        try
        {
            await RefreshSavesAsync();
            DiagLog.Add($"[HOME] refresh done {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.RefreshSavesAsync", ex);
        }
        finally
        {
            _refreshRunning = false;
            MarkRefreshing(false);
        }
    }

    /// <summary>校验缓存列表：只重读被外部改过的文件，其余原样保留。</summary>
    private async Task VerifyCachedSafeAsync()
    {
        MarkRefreshing(true);
        var t0 = Stopwatch.GetTimestamp();
        DiagLog.Add("[HOME] verify start");
        try
        {
            var verified = await Task.Run(async () => await _dirService.VerifyCachedAsync(_session.LoadedSaves));
            DiagLog.Add($"[HOME] verify done {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
            // 全部条目都被判失效时也必须落地：提前 return 会把「miss 已到阈值」的结果每轮丢掉，
            // 列表和缓存里那批死条目因此永远清不掉（回首页、重启都只是原地打转）。
            if (verified.Count == 0)
                DiagLog.Add($"[HOME] verify dropped all {_session.LoadedSaves.Count} entries");
            _session.LoadedSaves = verified;
            ApplySaveEntries(verified);
            var tSave = Stopwatch.GetTimestamp();
            SaveIndexCache.Save(verified);
            DiagLog.Add($"[HOME] cache save {Stopwatch.GetElapsedTime(tSave).TotalMilliseconds:F1}ms");
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.VerifyCached", ex);
        }
        finally
        {
            MarkRefreshing(false);
        }
    }

    /// <summary>刷新期间只在计数旁标注「刷新中…」，不动已有卡片。</summary>
    private void MarkRefreshing(bool refreshing)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var n = Math.Max(_session.LoadedSaves.Count, _saveCards.Count);
            SaveCountLabel.Text = refreshing ? $"{n} 个存档 · 刷新中…" : $"{n} 个存档";
        });
    }

    /// <summary>增量处理「刚新增的存档」，不重扫、不清空、不重读其它文件。</summary>
    private async Task AddPendingSafeAsync()
    {
        var pending = SessionState.TakePendingAdds();
        if (pending.Count == 0) return;

        MarkRefreshing(true);
        var added = 0;
        var duplicates = 0;
        var scanned = 0;
        foreach (var (uri, isFile) in pending)
        {
            try
            {
                var found = await _dirService.ScanSingleAsync(uri, isFile);
                foreach (var e in found)
                {
                    scanned++;
                    if (_session.LoadedSaves.Any(s => s.FileUri == e.FileUri))
                    {
                        // 同一路径重复添加：功能本身没问题（写授权在选择文件时已持久化），
                        // 旧代码把它当成"没识别出存档"报错，才有了问题 2 的假警报。
                        duplicates++;
                        continue;
                    }
                    _session.LoadedSaves.Add(e);
                    added++;
                }
            }
            catch (Exception ex)
            {
                CrashLog.Write("MainPage.AddPending", ex);
            }
        }
        MarkRefreshing(false);

        if (added > 0)
        {
            ApplySaveEntries(_session.LoadedSaves);
            SaveIndexCache.Save(_session.LoadedSaves);
        }
        else if (duplicates > 0)
        {
            await DisplayAlertAsync(
                "这张存档已经在列表里了",
                "同一张存档不用重复添加。\n若存入/取出写不进文件，请改用首页「文件夹管理 → 添加文件夹」把存档所在目录加进来，"
                + "目录授权默认带写权限。",
                "好");
        }
        else if (scanned == 0)
        {
            await DisplayAlertAsync(
                "没读到存档",
                "新增的路径里没有识别出存档。点击首页「N 个存档」小字双击可以打开扫描诊断，看具体原因。",
                "好");
        }
    }

    /// <summary>显示崩溃摘要。title/message 非空时表示本次刚发生错误。</summary>
    private async Task ShowCrashAlertAsync(string? title, string? message)
    {
        try
        {
            if (title is not null)
            {
                await DisplayAlertAsync(title, message ?? "未知错误", "确定");
                return;
            }

            // 只有真崩溃（[CRASH]）才弹；业务异常（[BIZ]，例如写盘失败）只留档。
            // 诊断页已经把同一份记录显示过的，本次启动不再重复弹。
            if (!CrashLog.HasCrashRecord) return;
            if (CrashLog.AlertedThisRun) return;

            // 对外测试版：不把原始堆栈糊到玩家脸上，只说明已记录、怎么反馈。
            var choice = await Controls.ThDialog.ConfirmChoiceAsync(this,
                "上次退出不太正常",
                "上次运行可能异常结束，相关信息已记录下来（不影响存档）。\n\n"
                + "如果之后遇到卡顿或闪退，可以在设置里打开「诊断记录」，再点「导出日志」发给作者。",
                "知道了", "清除这条记录", defaultAccept: true);
            // 只有明确选了「清除这条记录」才清；A 停在「知道了」或 B 关浮层都不动记录
            if (choice == Controls.ThConfirmResult.Cancelled) CrashLog.Clear();
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.ShowCrashAlert", ex);
        }
    }

    // 底部提示徽章 → 真按键（选择 / 返回 / 设置）
    private void BindHomeHintTaps()
    {
        if (HomeHintBar is null) return;
        var actions = new Action[]
        {
            () => _ = OnAPressed(),                 // A 选中
            GoBackOrQuit,                           // B 返回
            () => _ = NavigateTo(nameof(SettingsPage)), // Select 设置
        };
        int count = Math.Min(actions.Length, HomeHintBar.Children.Count);
        for (int i = 0; i < count; i++)
        {
            if (HomeHintBar.Children[i] is not View v) continue;
            if (HasTapGesture(v)) continue; // 子树里已绑（Select 设置片在 XAML 里绑了），别再叠加一次
            int idx = i;
            v.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(() => { Haptic(); actions[idx](); }),
            });
        }
    }

    /// <summary>递归判断某个视图（含其子树）是否已经有 Tap 手势，避免重复绑定导致一次点击触发两次跳转。</summary>
    private static bool HasTapGesture(View view)
    {
        if (view.GestureRecognizers.Count > 0) return true;
        if (view is Layout layout)
        {
            foreach (var child in layout.Children)
                if (child is View cv && HasTapGesture(cv)) return true;
        }
        return false;
    }

    private DateTime _quitPressAt = DateTime.MinValue;
    private int _tipToken;
    private Controls.VersionPickerSheet? _versionSheet;
    private string? _suppressCardTapUri;
    private DateTime _suppressCardTapUntil = DateTime.MinValue;

    internal void GoBackOrQuit()
    {
        // 首页没有上层页面：B 键第一次只提示，同一提示期内再按一次才退出
        var now = DateTime.Now;
        if ((now - _quitPressAt).TotalMilliseconds <= 2500)
        {
            Application.Current?.Quit();
            return;
        }

        _quitPressAt = now;
        ShowTip(UiText.QuitConfirm, 2500);
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
#if ANDROID
        GamepadRouter.KeyReceived -= OnGamepadKey;
#endif
        ThemeService.ThemeChanged -= OnThemeChanged;
        _floatTimer?.Stop();
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width <= 0 || height <= 0) return;

        bool dual      = Services.BottomScreen.IsRealDual;
        bool landscape = width > height;

        // 只有在「方向真的翻转」或「双屏状态变化」时才重绑列表：
        // 每次 OnSizeAllocated 都重绑会让列表反复重建、闪烁并丢滚动位置。
        bool flipped     = _lastLandscape is not null && _lastLandscape.Value != landscape;
        bool dualChanged = _lastDual is not null && _lastDual.Value != dual;
        _lastLandscape = landscape;
        _lastDual      = dual;

        ApplyMainPageLayout(dual, landscape);
        if (flipped || dualChanged) ScheduleSaveListRebind();
    }

    /// <summary>
    /// 转屏后 CollectionView（Android RecyclerView）会沿用旧的测量结果：
    /// 首项被压成窄条（横→竖）或干脆不绘制（竖→横，0 高度窗口期测过一次）。
    /// 统一做法是把 ItemsSource 重挂一遍强制重新测量，再延迟一拍回填框选与选中态。
    /// </summary>
    private void ScheduleSaveListRebind()
    {
        if (_saveListRebindPending) return;
        _saveListRebindPending = true;
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(90), () =>
        {
            _saveListRebindPending = false;
            RebindSaveList();
        });
    }

    private void RebindSaveList(int attempt = 0)
    {
        try
        {
            if (_saveCards.Count == 0) return;

            // 容器还没量出宽度时重绑没有意义（会再次按 0 宽测量），最多补试 3 次。
            if (SaveCardsList.Width <= 0)
            {
                if (attempt >= 3) return;
                _saveListRebindPending = true;
                Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(90), () =>
                {
                    _saveListRebindPending = false;
                    RebindSaveList(attempt + 1);
                });
                return;
            }

            int idx   = Math.Clamp(_cardCursor < 0 ? 0 : _cardCursor, 0, _saveCards.Count - 1);
            var keep  = SaveCardsList.SelectedItem as SaveCardViewModel;

            SaveCardsList.ItemsSource = null;
            SaveCardsList.ItemsSource = _saveCards;

            // 回填框选（只改 IsCursor，不触发加载）
            _cardCursor = -1;
            SetCardCursor(idx);

            // 回填选中态：按存档 URI 找回同一条，_gpNavigating 确保不触发自动载入
            if (keep is not null)
            {
                var match = _saveCards.FirstOrDefault(c => c.Entry.FileUri == keep.Entry.FileUri);
                if (match is not null)
                {
                    _gpNavigating = true;
                    SaveCardsList.SelectedItem = match;
                    _gpNavigating = false;
                }
            }

            if (idx < _saveCards.Count)
                SaveCardsList.ScrollTo(idx, position: ScrollToPosition.MakeVisible, animate: false);

            DiagLog.Add($"[ORIENT] save list rebound (idx={idx}, n={_saveCards.Count}, land={_lastLandscape})");
        }
        catch (Exception ex)
        {
            DiagLog.Add("[ORIENT] rebound failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Portrait single-screen: hero Auto top, save list Star below.
    /// Landscape single-screen: two columns — hero left (*), save list right (*).
    /// Thor (dual): hero fills full screen (Row 0 = *), BottomPanel hidden.
    /// </summary>
    // ──────────────────────────────────────────────
    //  真机双屏：上屏铺满主窗口，下屏在副屏窗口（BottomScreenPage）
    // ──────────────────────────────────────────────

    // ── 下屏（副屏窗口）的对外入口 ───────────────────────────────────────────
    // 副屏窗口里的 BottomScreenPage 直接读这里的数据、调这里的动作：
    // 同一进程、同一份 ViewModel，不跨窗口搬控件。
    internal static MainPage? Current { get; private set; }

    internal int BottomCardCount => _saveCards.Count;
    internal List<SaveCardViewModel> BottomCards => _saveCards;
    internal int BottomCursor => _cardCursor;

    /// <summary>下屏需要重画（列表变化 / 选中变化 / 主题变化）。</summary>
    internal event Action? BottomRefreshNeeded;

    private bool _bottomRefreshPending;

    /// <summary>通知下屏重画：合并同一帧内的多次请求，避免列表刷新时重画多次。</summary>
    internal void NotifyBottomChanged()
    {
        if (_bottomRefreshPending) return;
        _bottomRefreshPending = true;
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(60), () =>
        {
            _bottomRefreshPending = false;
            BottomRefreshNeeded?.Invoke();
        });
    }

    /// <summary>下屏点了 5 个功能格之一（0 礼物 / 1 导出 / 2 箱子 / 3 银行 / 4 图鉴）。</summary>
    internal void BottomTile(int tile) => ActivateTile(tile);

    /// <summary>下屏点了某条存档：光标移过去并加载（与主屏点卡片同一套动作）。</summary>
    internal void BottomPickCard(SaveCardViewModel vm)
    {
        int index = _saveCards.IndexOf(vm);
        if (index < 0) return;
        DiagLog.Add($"[BOTTOM] pick card {index}");
        SetCardCursor(index);
        _ = LoadSaveAsync(vm.Entry);
        NotifyBottomChanged();
    }

    internal void BottomSettings() => _ = NavigateTo(nameof(SettingsPage));
    internal void BottomHintA() => _ = OnAPressed();
    internal void BottomHintB() => GoBackOrQuit();

    private void ApplyMainPageLayout(bool dual, bool landscape)
    {
        // 真双屏（有副屏、副屏窗口在跑）：主窗口只放上屏 Hero 铺满，存档卡/磁贴归副屏窗口的下屏页。
        if (dual)
        {
            if (RootGrid.RowDefinitions.Count != 1)
            {
                RootGrid.RowDefinitions.Clear();
                RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
            }
            if (RootGrid.ColumnDefinitions.Count != 1)
            {
                RootGrid.ColumnDefinitions.Clear();
                RootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            }

            Grid.SetRow(HeroPanel, 0);    Grid.SetRowSpan(HeroPanel, 1);
            Grid.SetColumn(HeroPanel, 0); Grid.SetColumnSpan(HeroPanel, 1);
            HeroPanel.MinimumHeightRequest = 0;
            HeroPanel.IsVisible = true;

            Grid.SetRow(BottomPanel, 0);    Grid.SetColumn(BottomPanel, 0);
            BottomPanel.IsVisible = false;  // 下屏内容在副屏
            RootGrid.BackgroundColor = null;
            return;
        }

        if (RootGrid.RowDefinitions.Count != 2)
        {
            RootGrid.RowDefinitions.Clear();
            RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        }

        if (landscape)
        {
            // Two-column: hero left, save list + action bar right — both fill height
            RootGrid.RowDefinitions[0].Height   = GridLength.Star;
            RootGrid.RowDefinitions[1].Height   = new GridLength(0);
            RootGrid.ColumnDefinitions[0].Width = GridLength.Star;
            RootGrid.ColumnDefinitions[1].Width = GridLength.Star;
            Grid.SetRow(BottomPanel, 0);
            Grid.SetColumn(BottomPanel, 1);
            HeroPanel.MinimumHeightRequest = 0; // height is unconstrained — fills column
        }
        else
        {
            // Portrait: hero Auto on top, save list fills below
            RootGrid.RowDefinitions[0].Height   = GridLength.Auto;
            RootGrid.RowDefinitions[1].Height   = GridLength.Star;
            RootGrid.ColumnDefinitions[0].Width = GridLength.Star;
            RootGrid.ColumnDefinitions[1].Width = new GridLength(0);
            Grid.SetRow(BottomPanel, 1);
            Grid.SetColumn(BottomPanel, 0);
            HeroPanel.MinimumHeightRequest = 190;
        }
    }

    private void OnThemeChanged()
    {
        foreach (var card in _saveCards)
            card.RefreshTheme();
        UpdateActionHighlight();
    }

    // ── Data ─────────────────────────────────────────────────────────────────

    private async Task RefreshSavesAsync()
    {
        // 整条扫描链（SAF 遍历、逐个存档解析、SHA-256 去重）都在主线程上跑过，
        // 实测把 UI 线程占住 6 秒，期间点图鉴、点返回全被吞掉。
        // 现在整段丢到后台线程，主线程只负责最后一次性刷新列表。
        var entries = await Task.Run(async () => await _dirService.ScanAllAsync());

        // 本轮扫描不完整（撞目录/文件上限、有目录读不到）时，不能用它去覆写
        // 首页和缓存：否则又一次出现「刚进来少一条，过一会又回来」。
        if (ScanReport.IsIncomplete && _session.LoadedSaves.Count > 0
            && entries.Count < _session.LoadedSaves.Count)
        {
            DiagLog.Add($"[HOME] refresh incomplete ({ScanReport.IncompleteReason}), keep {_session.LoadedSaves.Count} vs {entries.Count}");
            _session.RescanNeeded = false;
            return;
        }

        _session.LoadedSaves = entries;
        _session.RescanNeeded = false;
        ApplySaveEntries(entries);
        var tSave = Stopwatch.GetTimestamp();
        SaveIndexCache.Save(entries);   // 下次进软件先读缓存，秒开
        DiagLog.Add($"[HOME] cache save {Stopwatch.GetElapsedTime(tSave).TotalMilliseconds:F1}ms");
    }

    private void ApplySaveEntries(List<SaveEntry> entries)
    {
        var t0 = Stopwatch.GetTimestamp();
        DiagLog.Add($"[HOME] apply start {entries.Count} 个");

        // P-06 E 打点：拆开「建对象」「赋 ItemsSource」「定位/高亮」「Hero」「重绑列表」五段
        var tVm = Stopwatch.GetTimestamp();
        _saveCards = entries.Select(e => new SaveCardViewModel(
            e,
            vm => OnSaveCardTapped(vm),
            vm => _ = OnCardLongPressedAsync(vm))).ToList();
        DiagLog.Add($"[HOME] apply.vm {Stopwatch.GetElapsedTime(tVm).TotalMilliseconds:F1}ms");

        var tBind = Stopwatch.GetTimestamp();
        SaveCardsList.ItemsSource = _saveCards;
        SaveCountLabel.Text = $"{_saveCards.Count} 个存档";
        DiagLog.Add($"[HOME] apply.bind {Stopwatch.GetElapsedTime(tBind).TotalMilliseconds:F1}ms");

        var tCursor = Stopwatch.GetTimestamp();

        // Re-clamp cursor and re-apply IsCursor on fresh card objects
        if (_saveCards.Count > 0)
        {
            int clamped = Math.Max(0, Math.Min(_cardCursor < 0 ? 0 : _cardCursor, _saveCards.Count - 1));
            _cardCursor = -1; // force SetCardCursor to treat it as new
            SetCardCursor(clamped);
        }

        // 首次进入：默认选中第一个存档（真正加载，不只是框选）
        if (_session.ActiveSave is null && _saveCards.Count > 0)
        {
            SetCardCursor(0);
            _gpNavigating = true;
            SaveCardsList.SelectedItem = _saveCards[0];
            _gpNavigating = false;
            _ = LoadSaveAsync(_saveCards[0].Entry);
        }

        // Restore active save highlight when returning from GamePage
        if (_session.ActiveSaveFileUri is { Length: > 0 } uri)
        {
            var active = _saveCards.FirstOrDefault(c => c.Entry.FileUri == uri);
            if (active != null)
            {
                active.IsLoaded = true;
                _selectedSave = active.Entry;
                SetCardCursor(_saveCards.IndexOf(active));
                _gpNavigating = true;
                SaveCardsList.SelectedItem = active;
                _gpNavigating = false;
            }
            else
            {
                // 正在玩的那条存档这轮不在列表里（被删 / 扫描没读到）：
                // 必须把选中态和 Hero 一起回落，否则会出现「高亮在旧卡、Hero 是空的」。
                DiagLog.Add("[HOME] active save missing, fallback to first");
                _selectedSave = null;
                _lastHeroDisplayIndex = -2;      // 强制 Hero 重画
                if (_saveCards.Count > 0)
                {
                    SetCardCursor(0);
                    _gpNavigating = true;
                    SaveCardsList.SelectedItem = _saveCards[0];
                    _gpNavigating = false;
                    _ = LoadSaveAsync(_saveCards[0].Entry);
                }
                else
                {
                    _session.ActiveSave          = null;
                    _session.ActiveSaveFileUri   = "";
                    _session.ActiveSaveFileName  = "";
                    _session.ActiveSaveFingerprint = "";
                }
            }
        }

        // Show hero preview for the focused card
        DiagLog.Add($"[HOME] apply.cursor {Stopwatch.GetElapsedTime(tCursor).TotalMilliseconds:F1}ms");

        var tHero = Stopwatch.GetTimestamp();
        UpdateHeroPreview(animate: false);
        UpdateActionHighlight();
        DiagLog.Add($"[HOME] apply.hero {Stopwatch.GetElapsedTime(tHero).TotalMilliseconds:F1}ms");

        // 冷启动「先竖屏后横屏」时，铺数据发生在转屏之后：此时首项可能已被按 0 高度测过一次。
        // 统一在绑定后延迟一拍重绑，强制重新测量（见 ScheduleSaveListRebind）。
        var tRebind = Stopwatch.GetTimestamp();
        ScheduleSaveListRebind();
        DiagLog.Add($"[HOME] apply.rebind {Stopwatch.GetElapsedTime(tRebind).TotalMilliseconds:F1}ms");
        UpdateLinkFsToggle();
        NotifyBottomChanged();
        DiagLog.Add($"[HOME] apply done {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
    }

    /// <summary>
    /// Lightweight return from GamePage: existing save cards stay bound,
    /// only the active-save highlight and cursor are restored.
    /// </summary>
    private void RestoreAfterGamePage()
    {
        if (_saveCards.Count == 0) return;

        StartFloatAnimation();

        // Clear any stale IsLoaded flags from the previous session
        foreach (var c in _saveCards) c.IsLoaded = false;

        if (_session.ActiveSaveFileUri is { Length: > 0 } uri)
        {
            var active = _saveCards.FirstOrDefault(c => c.Entry.FileUri == uri);
            if (active != null)
            {
                active.IsLoaded = true;
                _selectedSave   = active.Entry;
                int idx = _saveCards.IndexOf(active);
                SetCardCursor(idx);
                _gpNavigating = true;
                SaveCardsList.SelectedItem = active;
                _gpNavigating = false;
                SaveCardsList.ScrollTo(idx, -1, ScrollToPosition.MakeVisible, false);
            }
        }

        int shownBefore = _lastHeroDisplayIndex;
        UpdateHeroPreview(animate: false);
        // 显示的存档没变时 UpdateHeroPreview 会早退、不重载队伍条，
        // 之前失败留下的空洞回首页后就永远是空的 —— 这里补一次重载
        if (_lastHeroDisplayIndex == shownBefore
            && _lastHeroDisplayIndex >= 0 && _lastHeroDisplayIndex < _saveCards.Count)
            _ = LoadPartyAsync(_saveCards[_lastHeroDisplayIndex].Entry,
                               _heroAnimCts?.Token ?? CancellationToken.None);
        UpdateActionHighlight();
    }

    // ── Hero preview ──────────────────────────────────────────────────────────

    /// <param name="animate">
    /// 是否做交叉淡入淡出。只有「用户切换光标、Hero 换成另一张卡」才需要；
    /// 数据重建（缓存上屏 / 缓存校验 / 全量扫描 / 选中存档补 Active 标）内容没换人，
    /// 却也会被重置 Opacity=0 再淡入 160ms —— 表现就是首页顶部「画面消失一帧又回来」。
    /// 这类刷新一律传 false：内容原地替换，不重置透明度。
    /// </param>
    private async void UpdateHeroPreview(bool animate = true)
    {
        // Cancel any in-progress cross-fade
        _heroAnimCts?.Cancel();
        _heroAnimCts = new CancellationTokenSource();
        var cts = _heroAnimCts;

        // If a save is actively selected (pressed A), hero stays locked on it
        int displayIndex = _cardCursor;
        if (_selectedSave is not null)
        {
            int sel = _saveCards.FindIndex(c => c.Entry.FileUri == _selectedSave.FileUri);
            if (sel >= 0) displayIndex = sel;
        }

        // Nothing changed — skip the whole update (key for cursor navigation while locked)
        if (displayIndex == _lastHeroDisplayIndex) return;
        _lastHeroDisplayIndex = displayIndex;

        if (displayIndex < 0 || displayIndex >= _saveCards.Count)
        {
            if (HeroPreview.IsVisible)
            {
                await HeroCard.FadeToAsync(0, 100);
                if (cts.IsCancellationRequested) return;
                HeroPreview.IsVisible    = false;
                HeroGridCanvas.IsVisible = false;
                HeroCard.Opacity         = 1;
            }
            HeroEmptyState.IsVisible  = true;
            PartyStrip.IsVisible      = false;
            HeroPanel.Background      = null; // revert to XAML BackgroundColor
            _lastHeroDisplayIndex     = -1;
            StopFloatAnimation();
            return;
        }

        bool wasVisible = HeroPreview.IsVisible;

        // Only cross-fade when the displayed save actually changes
        if (animate && wasVisible && _selectedSave is null)
        {
            await HeroCard.FadeToAsync(0, 100);
            if (cts.IsCancellationRequested) return;
        }
        else if (!wasVisible)
        {
            // no-op: will fade in below
        }

        var card = _saveCards[displayIndex];
        HeroEmptyState.IsVisible = false;
        HeroPreview.IsVisible    = true;
        HeroGridCanvas.IsVisible = true;

        // Game icon: real image when available, gradient badge fallback
        bool hasIcon = card.HasIcon;
        HeroIconGrad.IsVisible        = !hasIcon;
        HeroIconImgBorder.IsVisible   = hasIcon;
        HeroBgIconGrad.IsVisible      = !hasIcon;
        HeroBgIconImgBorder.IsVisible = hasIcon;

        if (hasIcon)
        {
            HeroIconImg.Source   = card.IconSource;
            HeroBgIconImg.Source = card.IconSource;
        }
        else
        {
            HeroBadgeText.Text   = card.GameShortName;
            HeroBgBadgeText.Text = card.GameShortName;
            HeroBadgeGrad0.Color = card.GameColorDark;
            HeroBadgeGrad1.Color = card.GameColorLight;
            HeroBgGrad0.Color    = card.GameColorDark;
            HeroBgGrad1.Color    = card.GameColorLight;
        }

        // Store game colors for the Moiré canvas and accent elements
        _heroColorLight = card.GameColorLight;
        _heroColorDark  = card.GameColorDark;

        bool moireEnabled = Preferences.Default.Get(Pages.SettingsPage.KeyMoireBg, true);
        HeroGridCanvas.IsVisible = moireEnabled;

        if (!moireEnabled)
        {
            // Classic breathing gradient
            if (_heroTopStop is null)
            {
                _heroTopStop = new GradientStop(card.GameColorLight.WithAlpha(55), 0f);
                _heroMidStop = new GradientStop(card.GameColorDark.WithAlpha(20), 0.6f);
                HeroPanel.Background = new LinearGradientBrush
                {
                    StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1),
                    GradientStops = [_heroTopStop, _heroMidStop, new GradientStop(Colors.Transparent, 1f)],
                };
            }
            else
            {
                _heroTopStop.Color  = card.GameColorLight.WithAlpha(55);
                _heroMidStop!.Color = card.GameColorDark.WithAlpha(20);
            }
        }
        else
        {
            // Clear gradient if switching back to Moiré
            if (_heroTopStop is not null)
            {
                HeroPanel.Background = null;
                _heroTopStop = null;
                _heroMidStop = null;
            }
        }

        // Duotone Moiré (B2/W2 only)
        if (card.MoireAccent is { } accent)
        {
            // Base: near-black for B2, near-white for W2 (derived from dark/light game color)
            var dark  = card.GameColorDark;
            bool isBlackGame = dark.Red < 0.3f && dark.Green < 0.3f && dark.Blue < 0.3f;
            _moireBase   = isBlackGame
                ? new SKColor(28, 28, 36)       // near-black base for B2
                : new SKColor(240, 240, 248);    // near-white base for W2
            _moireAccent = accent;
        }
        else
        {
            _moireBase   = SKColor.Empty;
            _moireAccent = SKColor.Empty;
        }

        // Accent glow + card stroke from game color
        HeroGlow0.Color = card.GameColorLight.WithAlpha(64);
        HeroCard.Stroke = new SolidColorBrush(card.GameColorLight.WithAlpha(80));

        // Trainer info
        HeroTrainerName.Text = card.TrainerName;
        HeroGameLabel.Text   = card.VersionLabel;
        HeroTID.Text         = card.Entry.TrainerID.ToString();
        HeroBoxes.Text       = card.Entry.BoxCount.ToString();
        HeroPlaytime.Text    = card.Entry.PlayTime;

        // Active pill
        HeroActivePill.IsVisible = card.IsLoaded;

        // Party strip
        _ = LoadPartyAsync(card.Entry, cts.Token);

        StartFloatAnimation();

        // Fade card in（只有换卡才淡入；数据刷新原地替换，避免顶部闪一帧）
        if (animate)
        {
            HeroCard.Opacity = 0;
            await HeroCard.FadeToAsync(1, 160, Easing.CubicOut);
        }
        else
        {
            HeroCard.Opacity = 1;
        }
    }

    /// <summary>
    /// 填队伍条立绘。全部走本地缓存优先：
    /// 缩略命中 → 立刻出图（零网络、零解码）；未命中 → 后台下载（三源抢答 + 落盘 + 生成缩略）后回填。
    /// 不再用 UriImageSource 直连 raw.githubusercontent，避免个别图永久空白。
    /// </summary>
    private async Task LoadPartyAsync(SaveEntry entry, CancellationToken ct = default)
    {
        int gen = ++_partyGen;
        var swParty = System.Diagnostics.Stopwatch.StartNew();

        PartyStrip.IsVisible = false;
        foreach (var img in _partyImages)
        {
            img.Source    = null;
            img.IsVisible = false;
        }

        // 读档 + 解密放后台：RawData 会被 SwishCrypto 就地解密，必须复制
        PartySlot[] party;
        try
        {
            party = await Task.Run(() =>
            {
                try
                {
                    var data = entry.RawData.ToArray();
                    if (!SaveUtil.TryGetSaveFile(data, out var sav) || sav is null || !sav.HasParty)
                        return Array.Empty<PartySlot>();

                    return sav.PartyData
                              .Where(p => p.Species > 0)
                              .Take(_partyImages.Length)
                              .Select(p => new PartySlot((ushort)p.Species, p.Form, p.IsShiny))
                              .ToArray();
                }
                catch { return Array.Empty<PartySlot>(); }
            }).ConfigureAwait(true);
        }
        catch { return; }

        if (gen != _partyGen || ct.IsCancellationRequested) return;

        if (party.Length == 0)
        {
            Services.DiagLog.Add($"party uri={entry.FileName} n=0 parse={swParty.ElapsedMilliseconds}ms");
            return;
        }
        long tParse = swParty.ElapsedMilliseconds;
        int localHits = 0;

        // 老版本的图可能还躺在旧缓存目录（迁移只在批量下载/精灵包安装时跑过），先补齐
        try { await HomeSpriteCacheService.EnsureMigratedAsync().ConfigureAwait(true); } catch { }

        if (gen != _partyGen) return;

        // 本地命中先全部刷上：切卡片等于瞬出；占位先固定，出图前后宽度不变，不会左右跳
        for (int i = 0; i < party.Length; i++)
        {
            _partyImages[i].IsVisible = true;
            if (HomeSpriteCacheService.TryGetLocalImageSource(party[i].Species, party[i].Form, party[i].Shiny)
                is { } local)
            {
                _partyImages[i].Source = local;
                localHits++;
            }
        }
        PartyStrip.IsVisible = true;
        long tLocal = swParty.ElapsedMilliseconds;

        // 没网就别排队等超时：本地有多少显示多少
        if (!HasInternet())
        {
            Services.DiagLog.Add($"party uri={entry.FileName} n={party.Length} local={localHits}"
                + $" parse={tParse}ms local+ui={tLocal - tParse}ms net=off");
            return;
        }

        // 按 (slug, 闪光) 合并下载：队伍里两只同种只下一次，
        // 也避免被服务层 _inFlight 去重直接返回 null 挡成空格
        var keys    = new List<PartySlot>();
        var indexOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var perSlot = new int[party.Length];
        for (int i = 0; i < party.Length; i++)
        {
            var key = HomeSpriteCacheService.GetHomeSlug(party[i].Species, party[i].Form)
                      + (party[i].Shiny ? "|s" : "|n");
            if (!indexOf.TryGetValue(key, out var idx))
            {
                idx = keys.Count;
                indexOf[key] = idx;
                keys.Add(party[i]);
            }
            perSlot[i] = idx;
        }

        var loaded = new ImageSource?[keys.Count];
        using var gate = new SemaphoreSlim(2);   // 并发 2：够快，又不和图鉴补图抢带宽
        var jobs = new Task[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            int slot = i;
            jobs[i] = Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested) return;
                    loaded[slot] = await HomeSpriteCacheService
                        .GetImageSourceAsync(keys[slot].Species, keys[slot].Form, keys[slot].Shiny, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch { /* 单张失败不影响其它格 */ }
                finally { gate.Release(); }
            });
        }

        try { await Task.WhenAll(jobs).ConfigureAwait(true); }
        catch (OperationCanceledException) { return; }

        if (gen != _partyGen) return;

        for (int i = 0; i < party.Length; i++)
        {
            if (_partyImages[i].Source is null && loaded[perSlot[i]] is { } src)
                _partyImages[i].Source = src;
        }

        Services.DiagLog.Add($"party uri={entry.FileName} n={party.Length} local={localHits} fetch={keys.Count}"
            + $" parse={tParse}ms local+ui={tLocal - tParse}ms net={swParty.ElapsedMilliseconds - tLocal}ms");
    }

    /// <summary>有无可用网络（权限/平台异常按"有"处理，别把图直接掐掉）。</summary>
    private static bool HasInternet()
    {
        try { return Connectivity.Current.NetworkAccess == NetworkAccess.Internet; }
        catch { return true; }
    }

    // ── Floating card animation ──────────────────────────────────────────────

    private void StartFloatAnimation()
    {
        if (_floatTimer is not null && _floatTimer.IsRunning) return;
        _floatStart = DateTime.UtcNow;
        _floatTimer ??= Dispatcher.CreateTimer();
        _floatTimer.Interval = TimeSpan.FromMilliseconds(33); // ~30 fps
        _floatTimer.Tick -= OnFloatTick;
        _floatTimer.Tick += OnFloatTick;
        _floatTimer.Start();
    }

    private void StopFloatAnimation()
    {
        _floatTimer?.Stop();
        if (HeroCard is not null)
        {
            HeroCard.TranslationY = 0;
            HeroCard.RotationX    = 0;
            HeroCard.RotationY    = 0;
        }
    }

    private void OnFloatTick(object? sender, EventArgs e)
    {
        double t = (DateTime.UtcNow - _floatStart).TotalSeconds;

        // Two independent sine waves for organic feel
        double phaseA = t * 2 * Math.PI / 3.5;   // 3.5s bob cycle
        double phaseB = t * 2 * Math.PI / 4.8 + Math.PI / 3; // offset tilt

        HeroCard.TranslationY = 5.0  * Math.Sin(phaseA);
        HeroCard.RotationX    = 3.5  * Math.Sin(phaseA);
        HeroCard.RotationY    = 2.5  * Math.Sin(phaseB);

        if (_heroTopStop is not null && _heroColorLight != Colors.Transparent)
        {
            double breath  = 0.5 + 0.5 * Math.Sin(t * Math.PI * 2 / 4.0);
            byte topAlpha  = (byte)(22 + breath * 90);
            byte midAlpha  = (byte)(8  + breath * 28);
            _heroTopStop.Color  = _heroColorLight.WithAlpha(topAlpha);
            _heroMidStop!.Color = _heroColorDark.WithAlpha(midAlpha);
        }

        HeroGridCanvas.InvalidateSurface();
    }

    // ── Moiré ASCII background ───────────────────────────────────────────────

    private void OnHeroGridPaint(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        if (_heroColorLight == Colors.Transparent) return;

        float pw = e.Info.Width;
        float ph = e.Info.Height;

        // Character cell size in canvas pixels
        const float CW   = 14f;
        const float CH   = 23f;
        const float freq = 0.3f;
        const float thr  = 0.15f;
        const float orb  = 0.3f;

        float t = (float)(DateTime.UtcNow - _floatStart).TotalSeconds;

        int cols = (int)(pw / CW) + 2;
        int rows = (int)(ph / CH) + 2;

        // Three orbiting wave centers (ported from MoireCode.html)
        float nx = cols * 0.5f + MathF.Cos(t * 0.30f)       * cols * orb;
        float ny = rows * 0.5f + MathF.Sin(t * 0.40f)       * rows * orb;
        float ix = cols * 0.5f + MathF.Cos(t * 0.37f + 2f)  * cols * (orb * 0.83f);
        float iy = rows * 0.5f + MathF.Sin(t * 0.29f + 2f)  * rows * (orb * 1.17f);
        float sx = cols * 0.5f + MathF.Sin(t * 0.23f + 4f)  * cols * (orb * 1.17f);
        float sy = rows * 0.5f + MathF.Cos(t * 0.31f + 4f)  * rows * (orb * 0.83f);

        float f1 = freq;
        float f2 = freq * 1.033f;
        float f3 = freq * 0.967f;

        // Resolve game color for this theme
        bool isDark = ThemeService.Current == PkTheme.Dark;
        var mc = isDark ? _heroColorLight : _heroColorDark;
        byte cr = (byte)(mc.Red   * 255);
        byte cg = (byte)(mc.Green * 255);
        byte cb = (byte)(mc.Blue  * 255);

        // Dark theme: boost colors that are too dark to see against a dark background
        float r = cr / 255f, g = cg / 255f, b = cb / 255f;
        if (isDark)
        {
            float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            if (lum < 0.12f)
            {
                float boost = (0.12f - lum) / 0.12f;
                r += (1f - r) * boost;
                g += (1f - g) * boost;
                b += (1f - b) * boost;
            }
        }
        var charBase = new SKColor((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));

        using var font  = new SKFont(MoireTypeface, CW);
        using var paint = new SKPaint { IsAntialias = true };

        for (int row = 0; row < rows; row++)
        {
            float fy = row * CH + CW; // baseline offset
            for (int col = 0; col < cols; col++)
            {
                float fx = col * 0.55f;

                float pb = fx - nx * 0.55f, hb = row - ny;
                float gb = fx - ix * 0.55f, qb = row - iy;
                float vb = fx - sx * 0.55f, yb = row - sy;

                float d1 = MathF.Sqrt(pb * pb + hb * hb);
                float d2 = MathF.Sqrt(gb * gb + qb * qb);
                float d3 = MathF.Sqrt(vb * vb + yb * yb);

                float C = MathF.Sin(d1 * f1 + t)
                        + MathF.Sin(d2 * f2 - t * 0.7f)
                        + MathF.Sin(d3 * f3 + t * 0.5f);
                C = (C + 3f) / 6f;

                if (C < thr || C > 1f - thr) continue;

                float w = 1f - MathF.Abs(C - 0.5f) * 2f;
                int ci = Math.Min(MoireCharStrings.Length - 1, (int)(w * MoireCharStrings.Length));
                if (MoireChars[ci] == ' ') continue;

                float alpha = isDark ? 0.30f + w * 0.70f : 0.75f + w * 0.25f;
                SKColor color;
                if (_moireAccent != SKColor.Empty)
                {
                    // Duotone: lerp from base (black/white) to accent color
                    color = new SKColor(
                        (byte)(_moireBase.Red   + (_moireAccent.Red   - _moireBase.Red)   * w),
                        (byte)(_moireBase.Green + (_moireAccent.Green - _moireBase.Green) * w),
                        (byte)(_moireBase.Blue  + (_moireAccent.Blue  - _moireBase.Blue)  * w));
                }
                else
                {
                    color = charBase;
                }
                paint.Color = color.WithAlpha((byte)(alpha * 255));
                canvas.DrawText(MoireCharStrings[ci], col * CW, fy, font, paint);
            }
        }
    }

    // ── Save loading ─────────────────────────────────────────────────────────

    private async Task LoadSaveAsync(SaveEntry entry)
    {
        try
        {
            // test11 问题7 P1：载入时优先读磁盘真实内容，读不到才回落到卡片缓存字节。
            // 只换基线不换内存会更危险（会拿旧数据覆盖游戏新进度），所以这里连解析用的
            // 字节一起换掉——内存 sav、写回基线、磁盘三者天然一致。
            var swLoad = System.Diagnostics.Stopwatch.StartNew();
            byte[] bytes = entry.RawData.ToArray();
            long tCopy = swLoad.ElapsedMilliseconds;
            string byteSrc = "cache";
            try
            {
                var disk = await new FileService().ReadBackAsync(entry.FileUri);
                if (disk is { Length: > 0 })
                {
                    bytes = disk;
                    byteSrc = "disk";
                }
                else
                    Services.DiagLog.Add($"load-save fallback-to-cache uri={entry.FileName} (disk unreadable)");
            }
            catch (Exception ex)
            {
                Services.DiagLog.Add($"load-save read-disk-failed uri={entry.FileName}: {ex.GetType().Name}");
            }
            long tDisk = swLoad.ElapsedMilliseconds;

            var sav = await Task.Run(() =>
            {
                var data = bytes.ToArray(); // copy — SwishCrypto decrypts in-place
                SaveUtil.TryGetSaveFile(data, out var s);
                if (s is not null)
                    SaveSyncService.ApplyLanguageDetection(s, entry.FileName, entry.FileUri);
                return s;
            });
            long tParse = swLoad.ElapsedMilliseconds;

            if (sav is null)
            {
                await DisplayAlertAsync("加载失败",
                    $"Could not parse \"{entry.FileName}\" ({bytes.Length:N0} bytes). Unsupported format.",
                    "确定");
                return;
            }

            foreach (var card in _saveCards)
                card.IsLoaded = false;

            _session.ActiveSave = sav;
            _session.ActiveSaveFileName = entry.FileName;
            _session.ActiveSaveFileUri = entry.FileUri;
            SaveSyncService.CaptureBaseline(_session, sav);
            long tBase = swLoad.ElapsedMilliseconds;
            _selectedSave = entry;

            var active = _saveCards.FirstOrDefault(c => c.Entry == entry);
            if (active != null) active.IsLoaded = true;

            // Force UpdateHeroPreview to do a full redraw so the Active pill appears.
            // Without this reset it skips the update because the display index didn't change.
            _lastHeroDisplayIndex = -2;
            UpdateHeroPreview(animate: false);
            UpdateActionHighlight();

            long tUi = swLoad.ElapsedMilliseconds;
            Services.DiagLog.Add($"load-save ok uri={entry.FileName} ver={entry.Version} bytes={bytes.Length:N0} src={byteSrc}"
                + $" copy={tCopy}ms disk={tDisk - tCopy}ms parse={tParse - tDisk}ms baseline={tBase - tParse}ms"
                + $" ui={tUi - tBase}ms total={tUi}ms linkfs={SaveDirectoryService.IsLinkFsUri(entry.FileUri)}");
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("加载错误", $"{ex.GetType().Name}: {ex.Message}", "确定");
        }
    }

    // ── Actions ──────────────────────────────────────────────────────────────

    private void ActivatePrimaryButton()
    {
        if (_selectedSave is not null)
        {
            _ = NavigateTo(nameof(GamePage));
            return;
        }
        ShowTip(UiText.PickSave);
    }

    // ── LinkFS 通道开关（首页只有一个图标，触屏可点；手柄暂未绑定）──────────

    /// <summary>
    /// 开关只在监视目录里存在 LinkFS 映射、且设置里打开了「首页 LinkFS 开关」时出现，不写文字：
    /// 连通用实心链路图标，冻结用断链图标 + 降透明度，状态一眼能看出来。
    /// </summary>
    private void UpdateLinkFsToggle()
    {
        try
        {
            bool has = _dirService.HasLinkFsDirectory();
            bool show = has && _dirService.IsLinkFsToggleShown();
            LinkFsToggle.IsVisible = show;
            if (!has) return;

            bool frozen = _dirService.IsLinkFsFrozen();
            if (!show)
            {
                // 设置里关掉了入口：图标没地方恢复，空态文案要改指向设置，别让人以为存档被删了
                EmptyHint.Text = frozen
                    ? "LinkFS 已冻结，可在「设置」→「首页 LinkFS 开关」打开后恢复。"
                    : "没有找到存档，请在「设置」中添加文件夹。";
                return;
            }

            LinkFsIcon.Text = frozen ? Theme.Ph.LinkBreak : Theme.Ph.Link;
            LinkFsIcon.TextColor = frozen
                ? Color.FromArgb("#FF6060")
                : Color.FromArgb("#5CA0FF");
            LinkFsIcon.Opacity = frozen ? 0.85 : 1;

            // 冻结后列表可能变空，空态文案不能再让人以为是存档被删了
            EmptyHint.Text = frozen
                ? "LinkFS 已冻结，点上方图标恢复。"
                : "没有找到存档，请在「设置」中添加文件夹。";
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.UpdateLinkFsToggle", ex);
        }
    }

    private void OnLinkFsToggleTapped(object? sender, TappedEventArgs e) => ToggleLinkFsChannel();

    /// <summary>
    /// 冻结 = 关闭通道：不扫这条映射，卡片与缓存一起清掉（语义是用户主动关掉，
    /// 不是文件丢失）。再点一次 = 打开通道，对该目录强制扫一次并加载回来。
    /// </summary>
    private async void ToggleLinkFsChannel()
    {
        try
        {
            Haptic();

            if (!_dirService.IsLinkFsFrozen())
            {
                _dirService.SetLinkFsFrozen(true);
                int before = _session.LoadedSaves.Count;
                var kept = _session.LoadedSaves
                    .Where(s => !SaveDirectoryService.IsLinkFsEntry(s)).ToList();
                _session.LoadedSaves = kept;
                ApplySaveEntries(kept);
                SaveIndexCache.Save(kept);
                UpdateLinkFsToggle();
                int dropped = before - kept.Count;
                ShowTip(dropped > 0 ? $"LinkFS 已冻结（移出 {dropped} 条）" : "LinkFS 已冻结", 2500);
                DiagLog.Add($"[HOME] linkfs frozen, dropped {dropped}");
                return;
            }

            _dirService.SetLinkFsFrozen(false);
            UpdateLinkFsToggle();
            var linkDirs = _dirService.GetWatchedDirectories()
                .Where(SaveDirectoryService.IsLinkFsUri).ToList();
            foreach (var dir in linkDirs) SessionState.RequestAdd(dir, false);
            ShowTip("LinkFS 已连通，正在扫描…", 2500);
            DiagLog.Add($"[HOME] linkfs unfrozen, rescan {linkDirs.Count} dirs");
            await AddPendingSafeAsync();
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainPage.ToggleLinkFs", ex);
        }
    }

    /// <summary>底部短提示：复用一个浮层，2 秒后自动收起。</summary>
    private void ShowTip(string text, int ms = 2000)    {
        TipLabel.Text = text;
        QuitToast.IsVisible = true;
        QuitToast.Opacity = 1;
        var token = ++_tipToken;
        _ = HideTipAsync(token, ms);
    }

    private async Task HideTipAsync(int token, int ms)
    {
        await Task.Delay(ms);
        if (token != _tipToken) return; // 已被后续提示覆盖
        QuitToast.IsVisible = false;
        TipLabel.Text = UiText.QuitConfirm;
    }

    /// <summary>
    /// 统一的安全跳转：冷启动时 Shell 可能还没完成初始化，GoToAsync 会抛异常且被
    /// 丢弃（表现为"点了没反应"）。这里捕获后短暂等待再重试一次，失败才提示。
    /// </summary>
    private async Task NavigateTo(string route)
    {
        var navT0 = Stopwatch.GetTimestamp();
        DiagLog.Add($"[NAV] start -> {route} @{HomeMs():F0}ms");
        try
        {
            await Shell.Current.GoToAsync(route);
            DiagLog.Add($"[NAV] -> {route} ok {Stopwatch.GetElapsedTime(navT0).TotalMilliseconds:F0}ms");
            return;
        }
        catch (Exception ex)
        {
            CrashLog.Write($"Navigate:{route}", ex);
            DiagLog.Add($"[NAV] -> {route} fail {Stopwatch.GetElapsedTime(navT0).TotalMilliseconds:F0}ms {ex.GetType().Name}");
        }

        await Task.Delay(250);

        try
        {
            await Shell.Current.GoToAsync(route);
            DiagLog.Add($"[NAV] -> {route} retry ok {Stopwatch.GetElapsedTime(navT0).TotalMilliseconds:F0}ms");
        }
        catch (Exception retry)
        {
            CrashLog.Write($"NavigateRetry:{route}", retry);
            await DisplayAlertAsync("跳转失败", $"{route}：{retry.Message}", "确定");
        }
    }

    private void ActivateTile(int tile)
    {
        switch (tile)
        {
            case 0: // Gifts
                _ = NavigateTo(nameof(MysteryGiftDBPage));
                break;
            case 1: // Export
                if (_selectedSave is not null)
                    _ = ExportSaveAsync();
                break;
            case 2: // Boxes（原主按钮「打开箱子」）
                ActivatePrimaryButton();
                break;
            case 3: // Bank
                // 银行统一走 BankPage：Thor 上也走这里，副屏由 BankPage 镜像银行网格
                // （ISecondaryDisplay.ShowBankGrid），与「箱子页 → 银行」完全同一套界面和按键，
                // 不再存在第二套银行页逻辑（BankViewPage 已退出导航）。
                _ = NavigateTo(nameof(BankPage));
                break;
            case 4: // Dex
                _ = NavigateTo(nameof(DexPage));
                break;
        }
    }

    private async Task ExportSaveAsync()
    {
        if (_session.ActiveSave is null || _selectedSave is null) return;
        try
        {
            var data = _session.ActiveSave.Write().ToArray();
            await _fileService.ExportFileAsync(data, _selectedSave.FileName);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("导出错误", ex.Message, "确定");
        }
    }

    // ── Touch handlers ───────────────────────────────────────────────────────

    private void OnSaveCardSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_gpNavigating) return;
        if (e.CurrentSelection.Count == 0) return;
        if (e.CurrentSelection[0] is SaveCardViewModel vm)
        {
            if (_suppressCardTapUri == vm.Entry.FileUri && DateTime.UtcNow <= _suppressCardTapUntil)
            {
                // 刚触发过长按：把这次遗留的选中态还原到当前高亮/已加载的卡，不加载存档
                _suppressCardTapUri = null;
                _suppressCardTapUntil = DateTime.MinValue;
                var keep = _saveCards.FirstOrDefault(c => c.Entry.FileUri == _session.ActiveSaveFileUri)
                           ?? (_cardCursor >= 0 && _cardCursor < _saveCards.Count ? _saveCards[_cardCursor] : null);
                _gpNavigating = true;
                SaveCardsList.SelectedItem = keep;
                _gpNavigating = false;
                return;
            }
            OnSaveCardTapped(vm);
        }
    }

    /// <summary>轻点存档卡：与原先 CollectionView 选中同一套动作（移光标 + 加载；已加载的当前卡不重复加载）。</summary>
    private void OnSaveCardTapped(SaveCardViewModel vm)
    {
        int index = _saveCards.IndexOf(vm);
        if (index < 0)
            return;
        if (vm.IsLoaded && _session.ActiveSaveFileUri == vm.Entry.FileUri)
            return;
        SetCardCursor(index);
        _gpNavigating = true;
        SaveCardsList.SelectedItem = vm;
        _gpNavigating = false;
        _ = LoadSaveAsync(vm.Entry);
    }

    private void OnHeroCardTapped(object? sender, TappedEventArgs e) => ActivatePrimaryButton();
    private void OnBoxesTapped(object? sender, EventArgs e) => ActivateTile(2);
    private void OnSettingsTapped(object? sender, EventArgs e) => _ = NavigateTo(nameof(SettingsPage));
    // 首页 A / B 两片徽章也可点：与手柄同款动作（B = 第一次提示、再点一次退出）
    private void OnHintATapped(object? sender, EventArgs e) => _ = OnAPressed();
    private void OnHintBTapped(object? sender, EventArgs e) => GoBackOrQuit();
    private void OnGiftsTapped(object? sender, EventArgs e) => ActivateTile(0);
    private void OnExportTapped(object? sender, EventArgs e) => ActivateTile(1);
    private void OnBankTapped(object? sender, EventArgs e) => ActivateTile(3);
    private void OnDexTapped(object? sender, EventArgs e)
    {
        DiagLog.Add($"[HOME] dex tap {HomeMs():F0}ms");
        ActivateTile(4);
    }

    // ── Action bar highlight ─────────────────────────────────────────────────

    private void SetCardCursor(int newIndex)
    {
        if (_cardCursor >= 0 && _cardCursor < _saveCards.Count)
            _saveCards[_cardCursor].IsCursor = false;
        _cardCursor = newIndex;
        if (_cardCursor >= 0 && _cardCursor < _saveCards.Count)
            _saveCards[_cardCursor].IsCursor = true;
        NotifyBottomChanged();
    }

    private void UpdateActionHighlight()
    {
        bool light = ThemeService.Current == PkTheme.Light;
        var focusBg      = Color.FromArgb(light ? "#EEF2FF" : "#182242");
        var focusStroke  = Color.FromArgb("#3B8BFF");
        var normalBg     = Color.FromArgb(light ? "#FFFFFF" : "#131B35");
        var normalStroke = Color.FromArgb(light ? "#E0E4EC" : "#0DFFFFFF");

        // Tiles
        for (int i = 0; i < _actionTiles.Length; i++)
        {
            bool focused = _focusSection == 1 && _actionCursor == i;
            _actionTiles[i].BackgroundColor = focused ? focusBg : normalBg;
            _actionTiles[i].Stroke          = focused ? focusStroke : normalStroke;
        }

    }

    // ── Gamepad ──────────────────────────────────────────────────────────────

#if ANDROID
    private void OnGamepadKey(Android.Views.Keycode keyCode, Android.Views.KeyEventActions action)
    {
        if (action != Android.Views.KeyEventActions.Down) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        if (Controls.VersionPickerSheet.Active is { IsOpen: true } picker)
        {
            if (keyCode == Android.Views.Keycode.ButtonB)
                _ = picker.HideAsync();
            return;
        }
        switch (keyCode)
        {
            case Android.Views.Keycode.DpadUp:
                MoveUp(); break;
            case Android.Views.Keycode.DpadDown:
                MoveDown(); break;
            case Android.Views.Keycode.DpadLeft:
                MoveLeft(); break;
            case Android.Views.Keycode.DpadRight:
                MoveRight(); break;
            case Android.Views.Keycode.ButtonA:
                _ = OnAPressed(); break;
            case Android.Views.Keycode.ButtonB:
                GoBackOrQuit(); break;
            // 首页不再绑定 X（搜索入口只在箱子页）
            case Android.Views.Keycode.ButtonL1:
                CycleZone(-1); break;
            case Android.Views.Keycode.ButtonR1:
                CycleZone(1); break;
            case Android.Views.Keycode.ButtonSelect:
            case Android.Views.Keycode.ButtonStart:
                _ = NavigateTo(nameof(SettingsPage)); break;
            case (Android.Views.Keycode)107: // KEYCODE_BUTTON_THUMBR — right stick click
                _ = RefreshSavesAsync(); break;
            default:
                Services.GamepadRouter.NoteUnbound(keyCode, nameof(MainPage));
                break;
        }
    }
#endif

    private void CycleZone(int dir)
    {
        if (dir < 0 && _focusSection == 1)
        {
            _focusSection = 0;
            if (_saveCards.Count > 0 && _cardCursor < 0)
                SetCardCursor(0);
            if (_saveCards.Count > 0)
            {
                _gpNavigating = true;
                SaveCardsList.SelectedItem = _saveCards[_cardCursor];
                _gpNavigating = false;
                SaveCardsList.ScrollTo(_cardCursor, -1, ScrollToPosition.MakeVisible, false);
            }
        }
        else if (dir > 0 && _focusSection == 0)
        {
            _focusSection = 1;
            _actionCursor = 0;
            _gpNavigating = true;
            SaveCardsList.SelectedItem = null;
            _gpNavigating = false;
        }
        UpdateActionHighlight();
    }

    private static void Haptic() { try { HapticFeedback.Default.Perform(HapticFeedbackType.Click); } catch { } }

    private void MoveUp()
    {
        Haptic();
        if (_focusSection == 1)
        {
            // 格子区只有一行：上 = 回到存档卡片区
            CycleZone(-1);
            return;
        }

        if (_saveCards.Count == 0) return;
        SetCardCursor(Math.Max(0, (_cardCursor < 0 ? 0 : _cardCursor) - 1));
        _gpNavigating = true;
        SaveCardsList.SelectedItem = _saveCards[_cardCursor];
        _gpNavigating = false;
        SaveCardsList.ScrollTo(_cardCursor, -1, ScrollToPosition.MakeVisible, false);
        UpdateHeroPreview();
        UpdateActionHighlight();
    }

    private void MoveDown()
    {
        Haptic();
        if (_saveCards.Count == 0) return;
        if (_focusSection == 0)
        {
            if (_saveCards.Count > 0 && _cardCursor < _saveCards.Count - 1)
            {
                SetCardCursor(_cardCursor + 1);
                _gpNavigating = true;
                SaveCardsList.SelectedItem = _saveCards[_cardCursor];
                _gpNavigating = false;
                SaveCardsList.ScrollTo(_cardCursor, -1, ScrollToPosition.MakeVisible, false);
                UpdateHeroPreview();
            }
            // 定稿 §2.9：走到最后一张卡片就停住，不再跨区跳进功能按键区
        }
        // 格子区只有一行，向下不再移动
        UpdateActionHighlight();
    }

    private void MoveLeft()
    {
        Haptic();
        // 定稿 §2.9：卡片区按左右直接切到功能按键区（首次停第 1 个，之后保持上次位置）
        if (_focusSection != 1) { EnterActionSection(); return; }
        _actionCursor = (_actionCursor - 1 + _actionTiles.Length) % _actionTiles.Length;
        UpdateActionHighlight();
    }

    private void MoveRight()
    {
        Haptic();
        if (_focusSection != 1) { EnterActionSection(); return; }
        _actionCursor = (_actionCursor + 1) % _actionTiles.Length;
        UpdateActionHighlight();
    }

    private void EnterActionSection()
    {
        if (_actionTiles.Length == 0) return;
        _focusSection = 1;
        _gpNavigating = true;
        SaveCardsList.SelectedItem = null;
        _gpNavigating = false;
        UpdateActionHighlight();
    }

    private async Task OnAPressed()
    {
        Haptic();
        if (_focusSection == 0)
        {
            if (_cardCursor >= 0 && _cardCursor < _saveCards.Count)
            {
                var card = _saveCards[_cardCursor];
                if (card.IsLoaded)
                    ActivatePrimaryButton();
                else
                    await LoadSaveAsync(card.Entry);
            }
        }
        else
        {
            ActivateTile(_actionCursor);
        }
    }

    // ── SaveCardViewModel ────────────────────────────────────────────────────

    internal sealed class SaveCardViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private static Color ColNormal    => Color.FromArgb(ThemeService.Current == PkTheme.Light ? "#FFFFFF" : "#131B35");
        private static Color ColCursor    => Color.FromArgb(ThemeService.Current == PkTheme.Light ? "#EEF2FF" : "#152040");
        private static Color ColLoaded    => Color.FromArgb(ThemeService.Current == PkTheme.Light ? "#E8F0FF" : "#1C2850");
        private static Color StrokeNone   => Colors.Transparent;
        private static Color StrokeCursor => Color.FromArgb("#5CA0FF");
        private static Color StrokeLoaded => Color.FromArgb("#3B8BFF");

        private bool _isLoaded;
        public bool IsLoaded
        {
            get => _isLoaded;
            set { if (_isLoaded == value) return; _isLoaded = value; OnPropertyChanged(); RefreshCardVisuals(); }
        }

        private bool _isCursor;
        public bool IsCursor
        {
            get => _isCursor;
            set { if (_isCursor == value) return; _isCursor = value; OnPropertyChanged(); RefreshCardVisuals(); }
        }

        private Color _cardBackground = ColNormal;
        public Color CardBackground { get => _cardBackground; private set { _cardBackground = value; OnPropertyChanged(); } }

        private Color _cardStroke = StrokeNone;
        public Color CardStroke { get => _cardStroke; private set { _cardStroke = value; OnPropertyChanged(); } }

        private double _cardStrokeThickness = 1.5;
        public double CardStrokeThickness { get => _cardStrokeThickness; private set { _cardStrokeThickness = value; OnPropertyChanged(); } }

        public void RefreshTheme() => RefreshCardVisuals();

        private void RefreshCardVisuals()
        {
            if (_isLoaded)
            {
                CardBackground      = ColLoaded;
                CardStroke          = StrokeLoaded;
                CardStrokeThickness = 2;
            }
            else if (_isCursor)
            {
                CardBackground      = ColCursor;
                CardStroke          = StrokeCursor;
                CardStrokeThickness = 1.5;
            }
            else
            {
                CardBackground      = ColNormal;
                CardStroke          = StrokeNone;
                CardStrokeThickness = 1.5;
            }
            OnPropertyChanged(nameof(TextPrimary));
            OnPropertyChanged(nameof(TextSecondary));
            OnPropertyChanged(nameof(TextDim));
        }

        public Color TextPrimary   => Color.FromArgb(ThemeService.Current == PkTheme.Light ? "#0D1117" : "#EDF0FF");
        public Color TextSecondary => Color.FromArgb(ThemeService.Current == PkTheme.Light ? "#4A5568" : "#8892B5");
        public Color TextDim       => Color.FromArgb(ThemeService.Current == PkTheme.Light ? "#9AA5B4" : "#3D4A6E");

        public SaveEntry Entry { get; }
        public string TrainerName { get; }
        public string VersionLabel { get; }
        public string DetailLine { get; }
        public string LastModifiedLabel { get; }
        public string GameShortName { get; }

        public Color  GameColorDark { get; }
        public Color  GameColorLight { get; }
        public SKColor? MoireAccent { get; }

        public ImageSource? IconSource { get; }
        public bool HasIcon { get; }
        public bool HasNoIcon { get; }
        public System.Windows.Input.ICommand? LongPressCommand { get; }
        public System.Windows.Input.ICommand? TapCommand { get; }

        public SaveCardViewModel(SaveEntry entry, Action<SaveCardViewModel>? onTap = null,
                                 Action<SaveCardViewModel>? onLongPress = null)
        {
            Entry = entry;
            if (onTap is not null)
                TapCommand = new Command(() => onTap(this));
            if (onLongPress is not null)
                LongPressCommand = new Command(() => onLongPress(this));
            TrainerName = entry.TrainerName;
            bool manual = SaveVersionResolver.IsManualVersion(entry);
            VersionLabel = $"Pokémon {Services.SaveVersionResolver.DisplayCode(entry.Version, entry.Japanese)}  ·  第 {entry.Generation} 世代"
                           + (manual ? "  ·  手动" : "");
            DetailLine = $"ID {entry.TrainerID}  ·  {entry.BoxCount} 箱  ·  {entry.PlayTime}";
            LastModifiedLabel = FormatRelativeTime(entry.LastModified);
            GameShortName = Services.SaveVersionResolver.ShortName(entry.Version, entry.Japanese);

            var colorKey = Services.SaveVersionResolver.ColorKey(entry.Version, entry.Japanese);
            var (dark, light) = GameColors.Get(colorKey);
            MoireAccent = GameColors.GetAccent(colorKey);
            GameColorDark = Color.FromUint((uint)((dark.Alpha << 24) | (dark.Red << 16) | (dark.Green << 8) | dark.Blue));
            GameColorLight = Color.FromUint((uint)((light.Alpha << 24) | (light.Red << 16) | (light.Green << 8) | light.Blue));

            var iconFile = Services.SaveVersionResolver.IconFileName(entry.Version, entry.Japanese);
            if (iconFile != null)
            {
                IconSource = GameIconCache.GetSource(iconFile);
                HasIcon = true;
                HasNoIcon = false;
            }
            else
            {
                HasIcon = false;
                HasNoIcon = true;
            }
        }

        private static string FormatRelativeTime(DateTimeOffset dt)
        {
            var diff = DateTimeOffset.UtcNow - dt;
            if (diff.TotalMinutes < 1)  return "刚刚";
            if (diff.TotalHours   < 1)  return $"{(int)diff.TotalMinutes} 分钟前";
            if (diff.TotalDays    < 1)  return $"{(int)diff.TotalHours} 小时前";
            if (diff.TotalDays    < 7)  return $"{(int)diff.TotalDays} 天前";
            return dt.LocalDateTime.ToString("MMM d");
        }
    }
}
