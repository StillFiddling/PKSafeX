using PKHeX.Core;
using PKHeX.Drawing.Mobile.Sprites;
using PKHeX.Mobile.Services;
using static PKHeX.Mobile.Services.ThemeService;

#if ANDROID
using PKHeX.Mobile.Platforms.Android;
#endif

namespace PKHeX.Mobile.Pages;

public partial class SettingsPage : ContentPage
{
    public const string KeyLanguage        = "language";
    public const string KeyShinySprites    = "shiny_sprites";
    public const string KeyAnimated3D      = "animated_3d";
    public const string KeyRadarAdaptive   = "radar_adaptive";
    public const string KeyLegalityBadge   = "legality_badge";
    public const string KeyMoireBg         = "hero_bg_moire";
    public const string KeyAlwaysShowWelcome = "always_welcome";
    public const string KeyAutoScanAll       = "auto_scan_all";

    private static readonly string[] LanguageCodes = ["ja", "en", "fr", "it", "de", "es", "es-419", "ko", "zh-Hans", "zh-Hant"];
    private static readonly string[] LanguageNames = ["日本語", "English", "Français", "Italiano", "Deutsch", "Español", "Español (LATAM)", "한국어", "中文 (简)", "中文 (繁)"];

    /// <summary>屏幕方向三态，顺序即 Picker 顺序。</summary>
    private static readonly string[] OrientationModes = ["auto", "portrait", "landscape"];
    private static readonly string[] OrientationNames = ["跟随系统", "强制竖屏", "强制横屏"];

    private bool _loading;
    private int _focusRow = 0;
    private Border[] _rows = [];

    // 双屏测试入口（1.4.0）：版本号连点 5 次。连点期间不弹窗，否则弹窗会吞掉后续点击，
    // 所以单次点击先等 350ms 确认没有后续，再显示版本信息。
    private int  _versionTapCount;
    private long _versionTapTick;

    private readonly SessionState _session;
    private readonly SaveDirectoryService _dirService = new();
#if ANDROID
    private readonly IDirectoryPicker _dirPicker = new AndroidDirectoryPicker();
    private readonly ISaveFilePicker _filePicker = new AndroidFilePicker();
#else
    private readonly IDirectoryPicker _dirPicker = new NullDirectoryPicker();
    private readonly ISaveFilePicker _filePicker = new NullSaveFilePicker();
#endif

    /// <summary>当前唯一开放的语言：简体中文。其它语言后续再放开。</summary>
    public const string SupportedLanguage = "zh-Hans";

    public SettingsPage(SessionState session)
    {
        _session = session;
        InitializeComponent();

        // 只开放简体中文，其余语言列表照原样列出但标注「暂未支持」并不可选
        for (int i = 0; i < LanguageNames.Length; i++)
        {
            var name = LanguageNames[i];
            LanguagePicker.Items.Add(
                LanguageCodes[i] == SupportedLanguage ? name : name + "（暂未支持）");
        }

        foreach (var name in OrientationNames)
            OrientationPicker.Items.Add(name);
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
#if ANDROID
        GamepadRouter.KeyReceived -= OnGamepadKey;
        GamepadRouter.KeyReceived += OnGamepadKey;
        // 本页左右是 AdjustRow（改值），不允许摇杆左右连发，否则会一路滚到底
        GamepadRouter.HorizontalRepeatPermitted = false;
#endif
        _loading = true;

        var lang = Preferences.Default.Get(KeyLanguage, SupportedLanguage);
        var idx = Array.IndexOf(LanguageCodes, lang);
        LanguagePicker.SelectedIndex = idx >= 0 ? idx : Array.IndexOf(LanguageCodes, SupportedLanguage);

#if ANDROID
        var orient = Array.IndexOf(OrientationModes,
            Platforms.Android.ScreenOrientationService.Current);
        OrientationPicker.SelectedIndex = orient >= 0
            ? orient
            : Array.IndexOf(OrientationModes, Platforms.Android.ScreenOrientationService.DefaultMode);
#endif

        ShinySwitch.IsToggled         = Preferences.Default.Get(KeyShinySprites, true);
        Animated3DSwitch.IsToggled    = Preferences.Default.Get(KeyAnimated3D, true);
        RadarAdaptiveSwitch.IsToggled = Preferences.Default.Get(KeyRadarAdaptive, false);
        LegalitySwitch.IsToggled      = Preferences.Default.Get(KeyLegalityBadge, false);
        ThemeSwitch.IsToggled         = ThemeService.Current == PkTheme.Light;
        MoireSwitch.IsToggled         = Preferences.Default.Get(KeyMoireBg, true);
        AutoScanSwitch.IsToggled      = Preferences.Default.Get(KeyAutoScanAll, false);
        LinkFsShowSwitch.IsToggled    = _dirService.IsLinkFsToggleShown();
        DiagSwitch.IsToggled          = DiagLog.Enabled;

        _loading = false;

        BuildRows();
        UpdateHighlight();
        UpdateSpriteSummaries();
        UpdateBackupSummary();
        UpdateVersionInfo();
    }

    /// <summary>
    /// 测试包多，设置页顶部固定显示当前版本（显示名 + versionCode），点一下看完整信息。
    /// </summary>
    private void UpdateVersionInfo()
    {
        try
        {
            var name = AppInfo.Current.VersionString;
            var vc   = AppInfo.Current.BuildString;
            var text = string.IsNullOrWhiteSpace(vc) ? $"版本 {name}" : $"版本 {name} · vc{vc}";
            // 双屏测试模式开着时直接标出来，免得测完忘了自己还开着
            if (AppFlags.DualScreenTest) text += " · 双屏测试";
            VersionLabel.Text = text;
        }
        catch
        {
            VersionLabel.Text = "版本未知";
        }
    }

    private async void OnVersionTapped(object? sender, TappedEventArgs e)
    {
        // 连点 5 次进「双屏测试模式」，单次点击照旧看版本信息
        long now = Environment.TickCount64;
        if (now - _versionTapTick > 1200) _versionTapCount = 0;
        _versionTapTick = now;
        int count = ++_versionTapCount;

        if (count >= 5)
        {
            _versionTapCount = 0;
            await ShowDualScreenTestDialogAsync();
            return;
        }

        await Task.Delay(350);
        if (_versionTapCount != count) return;   // 后面还有连点，交给最后一下处理

        try
        {
            var name  = AppInfo.Current.VersionString;
            var vc    = AppInfo.Current.BuildString;
            var pkg   = AppInfo.Current.PackageName;
            var model = DeviceInfo.Current.Model;
            var os    = $"{DeviceInfo.Current.Platform} {DeviceInfo.Current.VersionString}";

            await DisplayAlertAsync("版本信息",
                $"版本：{name}\nversionCode：{vc}\n包名：{pkg}\n设备：{model}\n系统：{os}", "好");
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("版本信息", "读取失败：" + ex.Message, "好");
        }
    }

    /// <summary>
    /// 双屏测试模式开关（1.4.0）：只有「设置页版本号连点 5 次」可达，不放可见设置项。
    /// 切换只写 Preferences，MauiProgram 启动时读一次，所以必须重启 App 才生效。
    /// </summary>
    private async Task ShowDualScreenTestDialogAsync()
    {
        bool on = AppFlags.DualScreenTest;
        string body = on
            ? "当前：已开启，副屏通道已放出（ThorSecondaryDisplay）。\n\n关闭后重启 App 恢复单屏。"
            : "开启后重启 App 生效：启动时注册 ThorSecondaryDisplay，配合「开发者选项 → 模拟辅助显示设备」或真 Thor 验证副屏。\n\n没有副屏的设备打开也照样走单屏。";
        bool go = await DisplayAlertAsync("双屏测试模式", body, on ? "关闭" : "开启", "取消");
        if (!go) return;

        Preferences.Default.Set(AppFlags.KeyDualScreenTest, !on);
        DiagLog.Add($"[DUAL] test mode = {!on}");
        await DisplayAlertAsync("双屏测试模式",
            !on ? "已开启，重启 App 生效。" : "已关闭，重启 App 恢复单屏。", "好");
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
#if ANDROID
        GamepadRouter.KeyReceived -= OnGamepadKey;
        GamepadRouter.HorizontalRepeatPermitted = true;
#endif
    }

    private void BuildRows()
    {
        _rows = [Row_Language, Row_Orientation, Row_Shiny, Row_Radar, Row_Folders, Row_LinkFsShow, Row_AutoScan,
                 Row_Legality, Row_Theme, Row_HeroBg, Row_Animated3D, Row_Sprites, Row_AnimSprites,
                 Row_ExportDiag, Row_DiagSwitch, Row_SaveBackup];
    }

    /// <summary>两行入口各显示一行缓存概况，具体操作在二级页完成。</summary>
    private void UpdateSpriteSummaries()
    {
        int homeCount = HomeSpriteCacheService.CountCached();
        int animCount = SpriteCacheService.CountCached();

        HomeSpriteSummaryLabel.Text = homeCount > 0
            ? $"已缓存 {homeCount} 张 · 下载或导入"
            : "下载或导入 HOME 立绘";
        AnimSpriteSummaryLabel.Text = animCount > 0
            ? $"已缓存 {animCount} 张 · 下载或导入"
            : "下载或导入动态立绘";
    }

    private async void OnHomeSpritesTapped(object? sender, EventArgs e)
        => await OpenSpriteSourcePage("home");

    private async void OnAnimSpritesTapped(object? sender, EventArgs e)
        => await OpenSpriteSourcePage("anim");

    private async Task OpenSpriteSourcePage(string kind)
    {
        try { await Shell.Current.GoToAsync($"{nameof(SpriteSourcePage)}?kind={kind}"); }
        catch (Exception ex) { CrashLog.Write("SettingsPage.OnSpritesTapped", ex); }
    }

    private void UpdateHighlight()
    {
        var focusedBg     = Color.FromArgb(ThemeService.Current == PkTheme.Light ? "#EEF2FF" : "#182845");
        var focusedStroke = Color.FromArgb("#4F80FF");
        var normalBg      = Color.FromArgb(ThemeService.Current == PkTheme.Light ? "#FFFFFF" : "#111827");

        for (int i = 0; i < _rows.Length; i++)
        {
            bool focused = i == _focusRow;
            _rows[i].BackgroundColor = focused ? focusedBg : normalBg;
            _rows[i].Stroke          = focused ? focusedStroke : Colors.Transparent;
        }
    }

    private void MoveFocus(int delta)
    {
        _focusRow = Math.Clamp(_focusRow + delta, 0, _rows.Length - 1);
        UpdateHighlight();
        ScrollRowIntoView(_focusRow);
    }

    private void ScrollRowIntoView(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _rows.Length) return;
        var row = _rows[rowIndex];
        _ = RootScroll.ScrollToAsync(row, ScrollToPosition.MakeVisible, false);
    }

#if ANDROID
    private void OnGamepadKey(Android.Views.Keycode keyCode, Android.Views.KeyEventActions action)
    {
        if (action != Android.Views.KeyEventActions.Down) return;
        MainThread.BeginInvokeOnMainThread(() => HandleGamepadKey(keyCode));
    }

    private void HandleGamepadKey(Android.Views.Keycode keyCode)
    {
        switch (keyCode)
        {
            case Android.Views.Keycode.ButtonB:
                _ = Shell.Current.GoToAsync(".."); break;

            case Android.Views.Keycode.DpadUp:
                MoveFocus(-1); break;

            case Android.Views.Keycode.DpadDown:
                MoveFocus(+1); break;

            case Android.Views.Keycode.DpadLeft:
                AdjustRow(-1); break;

            case Android.Views.Keycode.DpadRight:
                AdjustRow(+1); break;

            case Android.Views.Keycode.ButtonA:
                ActivateRow(); break;

            default:
                GamepadRouter.NoteUnbound(keyCode, nameof(SettingsPage));
                break;
        }
    }
#endif

    private void AdjustRow(int delta)
    {
        switch (_focusRow)
        {
            case 0: // Language — left/right cycles through options
                int count = LanguagePicker.Items.Count;
                if (count == 0) return;
                LanguagePicker.SelectedIndex = Math.Clamp(LanguagePicker.SelectedIndex + delta, 0, count - 1);
                break;

            case 1: // 屏幕方向 — 三态，◀▶ 逐档切换
                CycleOrientation(delta);
                break;

            case 2:  SetToggle(ShinySwitch,         delta); break;
            case 3:  SetToggle(RadarAdaptiveSwitch, delta); break;
            case 5:  SetToggle(AutoScanSwitch,      delta); break;
            case 6:  SetToggle(LegalitySwitch,      delta); break;
            case 7:  SetToggle(ThemeSwitch,         delta); break;
            case 8:  SetToggle(MoireSwitch,         delta); break;
            case 9:  SetToggle(Animated3DSwitch,    delta); break;
        }

        static void SetToggle(Switch sw, int delta)
        {
            // Right = on, Left = off
            if (delta > 0 && !sw.IsToggled) sw.IsToggled = true;
            else if (delta < 0 && sw.IsToggled) sw.IsToggled = false;
        }
    }

    /// <summary>在当前三态里往前走/往后走一格（真循环，两端能接上）。</summary>
    private void CycleOrientation(int delta)
    {
        int count = OrientationPicker.Items.Count;
        if (count == 0) return;
        int cur = OrientationPicker.SelectedIndex < 0 ? 0 : OrientationPicker.SelectedIndex;
        OrientationPicker.SelectedIndex = ((cur + delta) % count + count) % count;
    }

    private void ActivateRow()
    {
        switch (_focusRow)
        {
            case 0: // Language — A cycles forward (wraps)
                int count = LanguagePicker.Items.Count;
                if (count > 0)
                    LanguagePicker.SelectedIndex = (LanguagePicker.SelectedIndex + 1) % count;
                break;
            case 1:
                CycleOrientation(+1);
                break;
            case 2:
                ShinySwitch.IsToggled = !ShinySwitch.IsToggled;
                break;
            case 3:
                RadarAdaptiveSwitch.IsToggled = !RadarAdaptiveSwitch.IsToggled;
                break;
            case 4:
                _ = Shell.Current.GoToAsync(nameof(FolderManagerPage));
                break;
            case 5:
                AutoScanSwitch.IsToggled = !AutoScanSwitch.IsToggled;
                break;
            case 6:
                LegalitySwitch.IsToggled = !LegalitySwitch.IsToggled;
                break;
            case 7:
                ThemeSwitch.IsToggled = !ThemeSwitch.IsToggled;
                break;
            case 8:
                MoireSwitch.IsToggled = !MoireSwitch.IsToggled;
                break;
            case 9:
                Animated3DSwitch.IsToggled = !Animated3DSwitch.IsToggled;
                break;
            case 10:
                _ = OpenSpriteSourcePage("home");
                break;
            case 11:
                _ = OpenSpriteSourcePage("anim");
                break;
            case 12:
                _ = ExportDiagAsync();
                break;
            case 13:
                DiagSwitch.IsToggled = !DiagSwitch.IsToggled;
                break;
            case 14:
                _ = ShowBackupInfoAsync();
                break;
        }
    }

#if ANDROID
    /// <summary>
    /// 选了就立刻生效：写偏好 + 改 RequestedOrientation，不用重启。
    /// 「跟随系统」这一档在部分 ROM 上会把玩家自己的旋转锁重新读回来，属预期。
    /// </summary>
    private void OnOrientationChanged(object sender, EventArgs e)
    {
        if (_loading || OrientationPicker.SelectedIndex < 0) return;
        var mode = OrientationModes[OrientationPicker.SelectedIndex];
        Platforms.Android.ScreenOrientationService.Set(mode);
    }
#endif

    /// <summary>
    /// 首页 LinkFS 入口开关：关 = 通道按冻结处理（不扫、不显示它的存档）；开 = 连通并补扫。
    /// 首页回来时会自己按新状态对齐（清掉残留的 LinkFS 卡片），这里只改标记与请求重扫。
    /// </summary>
    private void OnLinkFsShowToggled(object? sender, ToggledEventArgs e)
    {
        if (_loading) return;
        _dirService.SetLinkFsToggleShown(e.Value);
        DiagLog.Add($"[SETTINGS] linkfs entry {(e.Value ? "on" : "off")}");
        if (!e.Value) return;

        // 打开通道：只请求重扫 LinkFS 目录，别为它触发整盘全量扫描
        var linkDirs = _dirService.GetWatchedDirectories()
            .Where(SaveDirectoryService.IsLinkFsUri).ToList();
        foreach (var dir in linkDirs) SessionState.RequestAdd(dir, false);
    }

    private void OnDiagSwitchToggled(object? sender, ToggledEventArgs e)
    {
        if (_loading) return;
        DiagLog.Enabled = e.Value;
    }

    private async void OnSaveBackupTapped(object? sender, TappedEventArgs e)
        => await ShowBackupInfoAsync();

    private void UpdateBackupSummary()
    {
        int n = SaveBackupService.Count();
        SaveBackupSummaryLabel.Text = n == 0
            ? "每次写回存档前都会自动留一份，最多保留 20 份（目前还没有备份）"
            : $"已保留 {n} 份备份 · 最近一次 {SaveBackupService.LastName}";
    }

    /// <summary>告诉玩家备份在哪、留了几份；不提供「一键恢复」（避免误覆盖）。</summary>
    private async Task ShowBackupInfoAsync()
    {
        int n = SaveBackupService.Count();
        var body = n == 0
            ? "还没有备份。之后每次往存档写东西（存银行、放生、接收礼物）之前，都会自动留一份。"
            : $"共 {n} 份，最多保留 20 份，超出后自动删最早的。\n\n"
              + $"最近一次：{SaveBackupService.LastName}\n最早一次：{SaveBackupService.OldestName}\n\n"
              + "备份放在应用私有目录里，不会污染模拟器的存档文件夹。";

        if (n == 0)
        {
            await DisplayAlertAsync("存档备份", body, "好");
            return;
        }

        // 有备份时多给一个导出入口：把最近一份复制到用户选中的公共目录
        bool export = await DisplayAlertAsync("存档备份", body + "\n\n可以复制最近一份到你自己选的文件夹。",
            "导出最近一份", "不用了");
        if (export) await ExportLatestBackupAsync();
    }

    /// <summary>
    /// 导出最近一份备份：SAF 选目录（复用「添加存档文件夹」同一套选择器），
    /// 在该目录下新建同名文件并写入，不覆盖已有文件（同名时由 provider 自动改名）。
    /// </summary>
    private async Task ExportLatestBackupAsync()
    {
        var newest = SaveBackupService.NewestPath;
        if (string.IsNullOrEmpty(newest) || !File.Exists(newest))
        {
            await DisplayAlertAsync("导出备份", "没找到可导出的备份文件。", "好");
            return;
        }

        var fileName = Path.GetFileName(newest);
        long size = 0;
        try { size = new FileInfo(newest).Length; } catch { }

#if ANDROID
        string? dirUri;
        try
        {
            dirUri = await _dirPicker.PickDirectoryAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("导出备份", "打开目录选择器失败：" + ex.Message, "好");
            return;
        }

        if (string.IsNullOrEmpty(dirUri)) return;   // 用户取消

        try
        {
            var tree     = global::Android.Net.Uri.Parse(dirUri);
            var resolver = global::Android.App.Application.Context.ContentResolver;
            if (tree is null || resolver is null)
            {
                await DisplayAlertAsync("导出备份", "读不到目标目录。", "好");
                return;
            }

            var treeDocId = global::Android.Provider.DocumentsContract.GetTreeDocumentId(tree);
            var parentUri = global::Android.Provider.DocumentsContract.BuildDocumentUriUsingTree(tree, treeDocId);
            if (parentUri is null)
            {
                await DisplayAlertAsync("导出备份", "目标目录不可用（可能没有写权限）。", "好");
                return;
            }

            var docUri = global::Android.Provider.DocumentsContract.CreateDocument(
                resolver, parentUri, "application/octet-stream", fileName);
            if (docUri is null)
            {
                await DisplayAlertAsync("导出备份", "目标文件夹不允许新建文件，换一个位置再试。", "好");
                return;
            }

            await using (var output = resolver.OpenOutputStream(docUri))
            {
                if (output is null)
                {
                    await DisplayAlertAsync("导出备份", "打不开目标文件。", "好");
                    return;
                }
                await using var input = File.OpenRead(newest);
                await input.CopyToAsync(output);
            }

            await DisplayAlertAsync("导出备份",
                $"已导出：{fileName}\n大小：{FormatSize(size)}\n可在你刚选的文件夹里找到。", "好");
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("导出备份", "导出失败：" + ex.Message, "好");
        }
#else
        await DisplayAlertAsync("导出备份", "当前平台暂不支持导出。", "好");
        await Task.CompletedTask;
#endif
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "未知";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    private async void OnExportDiagTapped(object? sender, TappedEventArgs e)
        => await ExportDiagAsync();

    /// <summary>诊断（临时）：崩溃记录 + 布局日志一并写文件（应用外部目录）+ 复制到剪贴板，两条路都留。
    /// 崩溃记录不需要「诊断记录」开关，一律带上；诊断日志仍要开关打开才有内容。</summary>
    private async Task ExportDiagAsync()
    {
        try
        {
            var crash = CrashLog.ReadText();
            var diag = DiagLog.Enabled ? DiagLog.Text() : string.Empty;

            if (string.IsNullOrEmpty(crash) && string.IsNullOrEmpty(diag))
            {
                if (!DiagLog.Enabled)
                {
                    await DisplayAlertAsync("诊断记录没开",
                        "正式版默认不记录诊断。要反馈问题的话，先把下面「诊断记录」打开，再复现一次卡顿，然后回来点这里导出。", "好");
                }
                else
                {
                    await DisplayAlertAsync("还没有日志",
                        "诊断已打开，但还没记录到内容。请复现一次卡顿（比如冷启动后立刻点图鉴），再回来导出。", "好");
                }
                return;
            }

            var sep = Environment.NewLine + Environment.NewLine;
            var text = string.Empty;
            if (!string.IsNullOrEmpty(crash))
                text += "=== 崩溃记录 crash.log ===" + Environment.NewLine + crash + sep;
            if (!string.IsNullOrEmpty(diag))
                text += "=== 布局诊断 diag.log ===" + Environment.NewLine + diag;

            await Clipboard.Default.SetTextAsync(text);
            var path = DiagLog.Dump(text); // 同时写一份文件（应用外部目录优先），方便直接取走

            var items = crash.Length > 0 ? "崩溃记录" : string.Empty;
            if (!string.IsNullOrEmpty(diag))
            {
                var diagPart = $"诊断日志 {DiagLog.Count} 行";
                items = items.Length > 0 ? items + " + " + diagPart : diagPart;
            }

            await DisplayAlertAsync("日志已保存并复制",
                $"内容：{items}\n\n已复制到剪贴板，可直接粘贴发送。\n文件也已保存到：\n{path}", "好");
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("复制失败", ex.Message, "好");
        }
    }

    private void OnLanguageChanged(object sender, EventArgs e)
    {
        if (_loading || LanguagePicker.SelectedIndex < 0) return;
        var lang = LanguageCodes[LanguagePicker.SelectedIndex];

        // 其余语言暂不开放：选中后自动退回简体中文
        if (lang != SupportedLanguage)
        {
            _loading = true;
            LanguagePicker.SelectedIndex = Array.IndexOf(LanguageCodes, SupportedLanguage);
            _loading = false;
            _ = DisplayAlertAsync("暂未支持",
                "目前只开放简体中文，其它语言会陆续加入。", "好");
            return;
        }

        Preferences.Default.Set(KeyLanguage, lang);
        GameInfo.CurrentLanguage = lang;
    }

    private void OnShinySwitchToggled(object sender, ToggledEventArgs e)
    {
        if (_loading) return;
        Preferences.Default.Set(KeyShinySprites, e.Value);
        SpriteName.AllowShinySprite = e.Value;
    }

    private void OnAnimated3DSwitchToggled(object sender, ToggledEventArgs e)
    {
        if (_loading) return;
        Preferences.Default.Set(KeyAnimated3D, e.Value);
    }

    private void OnRadarAdaptiveToggled(object sender, ToggledEventArgs e)
    {
        if (_loading) return;
        Preferences.Default.Set(KeyRadarAdaptive, e.Value);
    }

    private void OnLegalitySwitchToggled(object sender, ToggledEventArgs e)
    {
        if (_loading) return;
        Preferences.Default.Set(KeyLegalityBadge, e.Value);
    }

    private async void OnAutoScanSwitchToggled(object sender, ToggledEventArgs e)
    {
        if (_loading) return;
        Preferences.Default.Set(KeyAutoScanAll, e.Value);
        _session.RescanNeeded = true;

        if (!e.Value) return;

        // 开启时必须先拿到「所有文件访问权限」，否则扫不到 Android/data
        if (AllFilesAccess.IsGranted())
        {
            await DisplayAlertAsync("已开启", "回首页后会重新扫描一次。", "好");
            return;
        }

        bool go = await DisplayAlertAsync(
            "还需要一个权限",
            "自动扫描需要「所有文件访问权限」，否则读不到 Android/data 里的模拟器存档。\n\n"
            + "不想授权的话，把这个开关关掉，改用「新增存档」逐个添加即可。",
            "去授权", "先算了");
        if (go) AllFilesAccess.OpenSettings();
        else
        {
            _loading = true;
            AutoScanSwitch.IsToggled = false;
            _loading = false;
            Preferences.Default.Set(KeyAutoScanAll, false);
        }
    }

    private void OnMoireSwitchToggled(object sender, ToggledEventArgs e)
    {
        if (_loading) return;
        Preferences.Default.Set(KeyMoireBg, e.Value);
    }



    private async void OnThemeSwitchToggled(object sender, ToggledEventArgs e)
    {
        if (_loading) return;
        ThemeService.Apply(e.Value ? PkTheme.Light : PkTheme.Dark);
        UpdateHighlight();
        await DisplayAlertAsync("主题已更改", "重启应用后完全生效。", "OK");
    }

    // ── 存档文件夹入口，有多少个模拟器就点多少次）────────────────────────

    /// <summary>点击「管理存档文件夹」进入管理页（手柄和触摸都能进）。</summary>
    private async void OnFoldersTapped(object? sender, EventArgs e)
    {
        try
        {
            await Shell.Current.GoToAsync(nameof(FolderManagerPage));
        }
        catch (Exception ex)
        {
            CrashLog.Write("SettingsPage.OnFoldersTapped", ex);
        }
    }


    // ── Stub pickers for non-Android ─────────────────────────────────────────

    private sealed class NullSaveFilePicker : ISaveFilePicker
    {
        public Task<string?> PickFileAsync() => Task.FromResult<string?>(null);
    }

    private sealed class NullDirectoryPicker : IDirectoryPicker
    {
        public Task<string?> PickDirectoryAsync() => Task.FromResult<string?>(null);
    }

    // ── Startup ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Apply persisted settings on app startup.
    /// </summary>
    public static void ApplyOnStartup()
    {
        // 强制简体中文：老用户偏好里存的 "en"（或其它语言）一次性迁移过来
        var lang = Preferences.Default.Get(KeyLanguage, SupportedLanguage);
        if (lang != SupportedLanguage)
        {
            lang = SupportedLanguage;
            Preferences.Default.Set(KeyLanguage, lang);
        }
        GameInfo.CurrentLanguage = lang;
        SpriteName.AllowShinySprite = Preferences.Default.Get(KeyShinySprites, true);
    }
}
