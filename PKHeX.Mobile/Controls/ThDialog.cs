using Microsoft.Maui.Controls.Shapes;
#if ANDROID
using PKHeX.Mobile.Services;
#endif

namespace PKHeX.Mobile.Controls;

/// <summary>
/// 自绘确认 / 输入浮层（遮罩 + 居中面板 + ThActionMenu* 主题 + 自定义行）。
/// 外观与 <see cref="SaveSwitcherSheet"/>、Start 编辑菜单同一套：圆角 14、1px 描边、Accent 高亮。
///
/// 用途：把原本弹系统原生 DisplayAlert / DisplayPrompt 的「二次确认」和「输入」换掉。
/// 单屏、双屏都能用 —— 浮层挂在调用页面自己的根布局上，页面在哪个 display 就显示在哪个屏。
///
/// 交互：
///   · 触摸：点按钮 / 点遮罩取消；输入框点进去弹软键盘。
///   · 手柄：A 执行「当前高亮那颗」、B 只关浮层（不执行任何一颗）、十字左右切换高亮。
///     浮层打开期间在 GamepadRouter 上装一个模态拦截器，其它键一律吞掉，避免落到页面
///     （比如按 B 变成返回上一页）。
/// </summary>
/// <summary>确认浮层的三种结果。</summary>
public enum ThConfirmResult
{
    /// <summary>B / 点遮罩关闭：只关浮层，什么都没执行。</summary>
    Dismissed,
    /// <summary>执行了 cancel 一侧（① ，默认在左）。</summary>
    Cancelled,
    /// <summary>执行了 accept 一侧（② ，默认在右）。</summary>
    Accepted,
}

public static class ThDialog
{
    private static readonly Color Accent = Color.FromArgb("#3B8BFF");

    /// <summary>
    /// 当前打开着的浮层（同一时刻只可能有一个）。系统返回 / 手势返回不走手柄键拦截（ModalInterceptor
    /// 只吃得掉硬件 KeyEvent），所以由 <see cref="Services.BackCoordinator"/> 通过这里先关浮层，
    /// 否则返回会被当成「关闭详情 / 返回上一页」，浮层却还挂在页面上。
    /// </summary>
    private static Action? _closeCurrent;

    public static bool IsOpen => _closeCurrent is not null;

    /// <summary>系统返回 / 手势返回：关掉当前浮层（等同按 B），返回 true 表示确实关掉了一个。</summary>
    public static bool CloseCurrent()
    {
        var close = _closeCurrent;
        if (close is null) return false;
        _closeCurrent = null;    // 先摘掉，避免退场动画期间被重复触发
        try { close(); } catch { /* 页面已销毁 */ }
        return true;
    }

    /// <summary>
    /// 二次确认。返回 true = 执行了 accept 一侧（A 停在 accept 上时按 A，或直接点 accept 按钮）。
    /// <paramref name="defaultAccept"/> = 打开时光标是否默认停在 accept 一侧，默认 false（停在取消侧）。
    /// 注：B 关浮层与点 cancel 都返回 false，需要区分三种意图时改用 <see cref="ConfirmChoiceAsync"/>。
    /// </summary>
    public static async Task<bool> ConfirmAsync(ContentPage page, string title, string message,
                                                string accept, string cancel, bool defaultAccept = false)
        => await ShowConfirmAsync(page, title, message, accept, cancel, defaultAccept) == ThConfirmResult.Accepted;

    /// <summary>
    /// 二次确认（三态）。区分「执行 accept」「执行 cancel」「B 关浮层什么都没执行」三种意图。
    /// 只用在 B 必须等于「什么都不做」而 cancel 本身有副作用的地方。
    /// </summary>
    public static Task<ThConfirmResult> ConfirmChoiceAsync(ContentPage page, string title, string message,
                                                           string accept, string cancel, bool defaultAccept = false)
        => ShowConfirmAsync(page, title, message, accept, cancel, defaultAccept);

    /// <summary>单行输入。返回 null = 取消，否则是输入结果（可能为空串）。</summary>
    public static Task<string?> PromptAsync(ContentPage page, string title, string message,
                                            string? initial = null, int maxLength = 24,
                                            string accept = "确定", string cancel = "取消")
        => PKHeX.Mobile.Services.BottomScreen.IsRealDual
            ? ShowPromptDualAsync(page, title, message, initial, maxLength, accept, cancel)
            : ShowPromptSingleAsync(page, title, message, initial, maxLength, accept, cancel);

    // ── 确认 ────────────────────────────────────────────────────────────
    /// <summary>
    /// 确认浮层核心：光标默认停在 <paramref name="defaultAccept"/> 指定的一侧，
    /// A 执行「当前高亮那颗」，B / 遮罩只关浮层（Dismissed，不执行任何一颗）。
    /// </summary>
    private static async Task<ThConfirmResult> ShowConfirmAsync(ContentPage page, string title, string message,
                                                                string accept, string cancel, bool defaultAccept)
    {
        var tcs = new TaskCompletionSource<ThConfirmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = OverlayHost(page);
        var layer = new Grid { InputTransparent = false };

        var scrim = new BoxView { BackgroundColor = Colors.Black, Opacity = 0 };
        scrim.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => tcs.TrySetResult(ThConfirmResult.Dismissed)) });
        layer.Add(scrim);

        bool focusAccept = defaultAccept;
        Border acceptBtn = null!, cancelBtn = null!;

        void UpdateFocus()
        {
            StyleButton(acceptBtn, focusAccept);
            StyleButton(cancelBtn, !focusAccept);
        }

        acceptBtn = BuildButton(accept, () => tcs.TrySetResult(ThConfirmResult.Accepted));
        cancelBtn = BuildButton(cancel, () => tcs.TrySetResult(ThConfirmResult.Cancelled));

        var buttons = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star) },
            ColumnSpacing = 10,
            Margin = new Thickness(0, 4, 0, 0),
        };
        buttons.Add(cancelBtn, 0);
        buttons.Add(acceptBtn, 1);

        var panel = BuildPanel(title, message, buttons);
        layer.Add(panel);

        AttachLayer(host, layer);
        UpdateFocus();

        return await RunAsync(layer, scrim, panel, tcs.Task,
            // A = 执行当前高亮那颗；B = 只关浮层，不执行任何一颗
            onKeyActivate: () => tcs.TrySetResult(focusAccept ? ThConfirmResult.Accepted : ThConfirmResult.Cancelled),
            onKeyCancel: () => tcs.TrySetResult(ThConfirmResult.Dismissed),
            onKeyMove: () => { focusAccept = !focusAccept; UpdateFocus(); });
    }

    // ── 多行选择 ────────────────────────────────────────────────────────
    /// <summary>
    /// 多行选择浮层（N 行列表，替代系统 DisplayActionSheet）。
    /// 返回选中行下标；B / 点遮罩返回 -1（只关浮层，不执行任何一行）。
    /// <paramref name="defaultIndex"/> = 打开时高亮哪一行；-1 = 不落任何行，方向键第一次按才落到首/末行，
    /// 落行之前按 A 不执行任何一行（与下屏浮层的 Cursor = -1 同一套语义）。
    /// </summary>
    public static async Task<int> ChooseAsync(ContentPage page, string title, string message,
                                              IReadOnlyList<string> options, int defaultIndex = -1)
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = OverlayHost(page);
        var layer = new Grid { InputTransparent = false };

        var scrim = new BoxView { BackgroundColor = Colors.Black, Opacity = 0 };
        scrim.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => tcs.TrySetResult(-1)) });
        layer.Add(scrim);

        int cursor = options.Count == 0 ? -1 : Math.Min(defaultIndex, options.Count - 1);
        var rows = new Border[options.Count];

        void UpdateFocus()
        {
            for (int i = 0; i < rows.Length; i++) StyleButton(rows[i], i == cursor);
        }

        var list = new VerticalStackLayout { Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        for (int i = 0; i < options.Count; i++)
        {
            int index = i;
            var row = BuildRow(options[i], () => tcs.TrySetResult(index));
            rows[i] = row;
            list.Add(row);
        }

        var panel = BuildPanel(title, message, list);
        layer.Add(panel);

        AttachLayer(host, layer);
        UpdateFocus();

        void Move(int dir)
        {
            if (rows.Length == 0) return;
            cursor = cursor < 0
                ? (dir > 0 ? 0 : rows.Length - 1)
                : Math.Clamp(cursor + dir, 0, rows.Length - 1);
            UpdateFocus();
        }

        return await RunAsync(layer, scrim, panel, tcs.Task,
            onKeyActivate: () => { if (cursor >= 0) tcs.TrySetResult(cursor); },
            onKeyCancel: () => tcs.TrySetResult(-1),
            onKeyMove: () => { },
            onKeyMoveDir: Move);
    }

    // ── 输入 ────────────────────────────────────────────────────────────
    // ── 输入（真双屏：键盘在下屏） ──────────────────────────────────────────
    /// <summary>
    /// 双屏版输入浮层：上屏只负责显示（不聚焦、不弹键盘），字符由下屏的隐藏 Entry 收，
    /// 键盘因此弹在下屏，上屏浮层不会被顶掉。
    /// </summary>
    private static async Task<string?> ShowPromptDualAsync(ContentPage page, string title, string message,
                                                           string? initial, int maxLength,
                                                           string accept, string cancel)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var host  = OverlayHost(page);
        var layer = new Grid { InputTransparent = false };

        var scrim = new BoxView { BackgroundColor = Colors.Black, Opacity = 0 };
        scrim.GestureRecognizers.Add(new TapGestureRecognizer
        {
            Command = new Command(() => tcs.TrySetResult(null)),
        });
        layer.Add(scrim);

        string text = initial ?? string.Empty;

        var valueLabel = new Label
        {
            FontFamily          = "Nunito",
            FontSize            = 15,
            LineBreakMode       = LineBreakMode.TailTruncation,
            MaxLines            = 1,
            VerticalTextAlignment = TextAlignment.Center,
        };
        valueLabel.SetDynamicResource(Label.TextColorProperty, "ThTextPrimary");

        var hint = new Label
        {
            Text                = "下屏键盘输入",
            FontFamily          = "Nunito",
            FontSize            = 10,
            VerticalTextAlignment = TextAlignment.Center,
        };
        hint.SetDynamicResource(Label.TextColorProperty, "ThTextDim");

        var valueRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection
            {
                new(GridLength.Star), new(GridLength.Auto),
            },
        };
        valueRow.Add(valueLabel, 0, 0);
        valueRow.Add(hint, 1, 0);

        var valueFrame = new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness = 1,
            Padding         = new Thickness(10, 0),
            HeightRequest   = 44,
            Content         = valueRow,
            Margin          = new Thickness(0, 2, 0, 0),
        };
        valueFrame.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThSettingsRow");
        valueFrame.SetDynamicResource(Border.StrokeProperty, "ThActionMenuStroke");
        // 点一下文字区 = 把下屏键盘重新叫出来（键盘被收起后再点一下就能继续打）
        valueFrame.GestureRecognizers.Add(new TapGestureRecognizer
        {
            Command = new Command(() => PKHeX.Mobile.Services.BottomScreenInput.Start(text, maxLength)),
        });

        void Sync()
        {
            valueLabel.Text = string.IsNullOrEmpty(text) ? "…" : text;
        }
        Sync();

        bool focusAccept = true;
        Border acceptBtn = null!, cancelBtn = null!;

        void UpdateFocus()
        {
            StyleButton(acceptBtn, focusAccept);
            StyleButton(cancelBtn, !focusAccept);
        }

        acceptBtn = BuildButton(accept, () => tcs.TrySetResult(text));
        cancelBtn = BuildButton(cancel, () => tcs.TrySetResult(null));

        var buttons = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star) },
            ColumnSpacing = 10,
            Margin = new Thickness(0, 4, 0, 0),
        };
        buttons.Add(cancelBtn, 0);
        buttons.Add(acceptBtn, 1);

        var panel = BuildPanel(title, message, valueFrame, buttons);
        layer.Add(panel);

        AttachLayer(host, layer);
        UpdateFocus();

        void OnText(string t) { text = t; Sync(); }
        void OnDone()         { tcs.TrySetResult(text); }

        PKHeX.Mobile.Services.BottomScreenInput.TextChanged += OnText;
        PKHeX.Mobile.Services.BottomScreenInput.Done        += OnDone;
        PKHeX.Mobile.Services.BottomScreenInput.Start(text, maxLength);

        try
        {
            return await RunAsync<string?>(layer, scrim, panel, tcs.Task,
                onKeyActivate: () => tcs.TrySetResult(text),
                onKeyCancel:   () => tcs.TrySetResult(null),
                onKeyMove:     () => { focusAccept = !focusAccept; UpdateFocus(); });
        }
        finally
        {
            PKHeX.Mobile.Services.BottomScreenInput.Stop();
        }
    }

    // ── 输入（单屏：上屏浮层自带 Entry） ────────────────────────────────────
    /// <summary>单屏输入浮层：面板自带 Entry，聚焦后本机弹键盘。</summary>
    private static async Task<string?> ShowPromptSingleAsync(ContentPage page, string title, string message,
                                                             string? initial, int maxLength,
                                                             string accept, string cancel)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = OverlayHost(page);
        var layer = new Grid { InputTransparent = false };

        var scrim = new BoxView { BackgroundColor = Colors.Black, Opacity = 0 };
        scrim.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => tcs.TrySetResult(null)) });
        layer.Add(scrim);

        var entry = new Entry
        {
            Text      = initial ?? string.Empty,
            MaxLength = maxLength,
            FontFamily = "Nunito",
            FontSize   = 14,
            HeightRequest = 44,
            ReturnType = ReturnType.Done,
        };
        entry.SetDynamicResource(Entry.TextColorProperty, "ThTextPrimary");
        entry.SetDynamicResource(Entry.PlaceholderColorProperty, "ThTextDim");
        entry.Completed += (_, _) => tcs.TrySetResult(entry.Text ?? string.Empty);

        var entryFrame = new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness = 1,
            Padding         = new Thickness(10, 0),
            Content         = entry,
            Margin          = new Thickness(0, 2, 0, 0),
        };
        entryFrame.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThSettingsRow");
        entryFrame.SetDynamicResource(Border.StrokeProperty, "ThActionMenuStroke");

        bool focusAccept = true;
        Border acceptBtn = null!, cancelBtn = null!;

        void UpdateFocus()
        {
            StyleButton(acceptBtn, focusAccept);
            StyleButton(cancelBtn, !focusAccept);
        }

        acceptBtn = BuildButton(accept, () => tcs.TrySetResult(entry.Text ?? string.Empty));
        cancelBtn = BuildButton(cancel, () => tcs.TrySetResult(null));

        var buttons = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star) },
            ColumnSpacing = 10,
            Margin = new Thickness(0, 4, 0, 0),
        };
        buttons.Add(cancelBtn, 0);
        buttons.Add(acceptBtn, 1);

        var panel = BuildPanel(title, message, entryFrame, buttons);
        layer.Add(panel);

        AttachLayer(host, layer);
        UpdateFocus();

        var task = RunAsync<string?>(layer, scrim, panel, tcs.Task,
            onKeyActivate: () => tcs.TrySetResult(entry.Text ?? string.Empty),
            onKeyCancel: () => tcs.TrySetResult(null),
            onKeyMove: () => { focusAccept = !focusAccept; UpdateFocus(); },
            keepAboveKeyboard: true);

        // 面板入场后再抢焦点，软键盘才会跟着弹（太早焦点会被页面重建吃掉）
        _ = Task.Run(async () =>
        {
            await Task.Delay(220);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                try { entry.Focus(); } catch { /* 页面已关 */ }
            });
        });

        return await task;
    }

    // ── 公共外壳 ────────────────────────────────────────────────────────
    private static Border BuildPanel(string title, string message, params View[] children)
    {
        var titleLabel = new Label
        {
            Text = title,
            FontFamily = "NunitoExtraBold",
            FontSize = 15,
            HorizontalTextAlignment = TextAlignment.Center,
        };
        titleLabel.SetDynamicResource(Label.TextColorProperty, "ThActionMenuTitle");

        var msgLabel = new Label
        {
            Text = message,
            FontFamily = "Nunito",
            FontSize = 12.5,
            LineBreakMode = LineBreakMode.WordWrap,
        };
        msgLabel.SetDynamicResource(Label.TextColorProperty, "ThTextPrimary");

        var stack = new VerticalStackLayout
        {
            Spacing  = 10,
            Children = { titleLabel, msgLabel },
        };
        foreach (var child in children) stack.Children.Add(child);

        // 正文过长、或软键盘把可用高度压小的时候，整块面板内容可滚动（见 FitToAvailableHeight）
        var bodyScroll = new ScrollView
        {
            Orientation               = ScrollOrientation.Vertical,
            VerticalScrollBarVisibility = ScrollBarVisibility.Never,
            VerticalOptions           = LayoutOptions.Start,
            Content                   = stack,
        };

        var panel = new Border
        {
            HorizontalOptions   = LayoutOptions.Center,
            VerticalOptions     = LayoutOptions.Center,
            StrokeShape         = new RoundRectangle { CornerRadius = 14 },
            StrokeThickness     = 1,
            Padding             = new Thickness(14, 12, 14, 14),
            MinimumWidthRequest = 260,
            MaximumWidthRequest = 420,
            Margin              = new Thickness(24, 0),
            Content             = bodyScroll,
        };
        panel.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThActionMenuPanel");
        panel.SetDynamicResource(Border.StrokeProperty, "ThActionMenuStroke");
        return panel;
    }

    private static Border BuildButton(string text, Action onTap)
    {
        var label = new Label
        {
            Text = text,
            FontFamily = "NunitoBold",
            FontSize = 13,
            HorizontalTextAlignment = TextAlignment.Center,
            VerticalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.TailTruncation,
            MaxLines = 1,
        };
        label.SetDynamicResource(Label.TextColorProperty, "ThTextPrimary");

        var border = new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness = 1,
            HeightRequest   = 40,
            Padding         = new Thickness(6, 0),
            Content         = label,
        };
        border.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThSettingsRow");
        border.Stroke = Colors.Transparent;

        border.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(onTap) });
        return border;
    }

    /// <summary>列表行：与按钮同款，但允许两行文字（存档冲突这类选项文案较长，不能被截断）。</summary>
    private static Border BuildRow(string text, Action onTap)
    {
        var label = new Label
        {
            Text = text,
            FontFamily = "NunitoBold",
            FontSize = 13,
            HorizontalTextAlignment = TextAlignment.Center,
            VerticalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.WordWrap,
            MaxLines = 2,
        };
        label.SetDynamicResource(Label.TextColorProperty, "ThTextPrimary");

        var border = new Border
        {
            StrokeShape         = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness     = 1,
            MinimumHeightRequest = 40,
            Padding             = new Thickness(10, 8),
            Content             = label,
        };
        border.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThSettingsRow");
        border.Stroke = Colors.Transparent;

        border.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(onTap) });
        return border;
    }

    private static void StyleButton(Border button, bool focused)
    {
        button.SetDynamicResource(VisualElement.BackgroundColorProperty, focused ? "ThSettingsRowFocus" : "ThSettingsRow");
        button.Stroke = focused ? Accent : Colors.Transparent;
    }

    /// <summary>页面根布局：能直接用 Grid 就叠加在上面，否则包一层 Grid 再叠。</summary>
    private static Layout OverlayHost(ContentPage page)
    {
        if (page.Content is Grid grid) return grid;

        var inner = page.Content;
        var root = new Grid();
        page.Content = null;
        if (inner is not null) root.Add(inner);
        page.Content = root;
        return root;
    }

    private static void AttachLayer(Layout host, View layer)
    {
        if (host is Grid grid)
        {
            int rows = Math.Max(1, grid.RowDefinitions.Count);
            int cols = Math.Max(1, grid.ColumnDefinitions.Count);
            Grid.SetRow(layer, 0);
            Grid.SetColumn(layer, 0);
            Grid.SetRowSpan(layer, rows);
            Grid.SetColumnSpan(layer, cols);
        }
        host.Add(layer);
    }

    /// <summary>
    /// 显示 → 等结果 → 收起。含手柄模态拦截、入场/退场动画与清理。
    /// </summary>
    private static async Task<T> RunAsync<T>(Grid layer, BoxView scrim, Border panel,
                                             Task<T> result,
                                             Action onKeyActivate, Action onKeyCancel, Action onKeyMove,
                                             bool keepAboveKeyboard = false,
                                             Action<int>? onKeyMoveDir = null)
    {
#if ANDROID
        GamepadRouter.ModalInterceptor = (key, action) =>
        {
            if (action != Android.Views.KeyEventActions.Down) return true;

            switch (key)
            {
                case Android.Views.Keycode.ButtonA:
                case Android.Views.Keycode.DpadCenter:
                    onKeyActivate();
                    return true;
                case Android.Views.Keycode.ButtonB:
                case Android.Views.Keycode.Back:
                    onKeyCancel();
                    return true;
                case Android.Views.Keycode.DpadLeft:
                case Android.Views.Keycode.DpadUp:
                    if (onKeyMoveDir is not null) onKeyMoveDir(-1); else onKeyMove();
                    return true;
                case Android.Views.Keycode.DpadRight:
                case Android.Views.Keycode.DpadDown:
                    if (onKeyMoveDir is not null) onKeyMoveDir(+1); else onKeyMove();
                    return true;
                default:
                    return true;   // 浮层期间吞掉其余键，别落到页面
            }
        };
#endif

        layer.Opacity = 0;
        panel.Scale   = 0.94;

        // 登记成「当前浮层」：手势返回时 BackCoordinator 靠它先关浮层（嵌套时保留外层）
        var prevClose = _closeCurrent;
        _closeCurrent = onKeyCancel;

        FitToAvailableHeight(layer, panel, keepAboveKeyboard);

        try
        {
            await Task.WhenAll(
                scrim.FadeToAsync(0.55, 160, Easing.CubicOut),
                layer.FadeToAsync(1, 160, Easing.CubicOut),
                panel.ScaleToAsync(1, 160, Easing.CubicOut));

            return await result;
        }
        finally
        {
            if (_closeCurrent == onKeyCancel) _closeCurrent = prevClose;   // 只摘自己那一层
#if ANDROID
            GamepadRouter.ModalInterceptor = null;
#endif
            _ = FadeOutAndRemoveAsync(layer, scrim, panel);
        }
    }

    /// <summary>
    /// 软键盘弹起会吃掉屏幕下半部分。两种处理：
    ///   · 带输入框的浮层（keepAboveKeyboard）：一开始就放在屏幕上部并限高。放在上部是关键 ——
    ///     焦点框本来就在键盘上方，Android 就不会把整个窗口往上推（adjustPan），浮层不会被顶出屏幕。
    ///   · 纯确认浮层：居中，只有页面确实被压矮时才改成顶对齐 + 内容可滚动。
    /// </summary>
    private static void FitToAvailableHeight(Grid layer, Border panel, bool keepAboveKeyboard)
    {
        void Fit()
        {
            var h = layer.Height;
            if (h <= 0) return;

            var sv = panel.Content as ScrollView;

            if (keepAboveKeyboard)
            {
                panel.VerticalOptions = LayoutOptions.Start;
                panel.Margin          = new Thickness(24, Math.Max(12, h * 0.10), 24, 10);
                if (sv is not null) sv.MaximumHeightRequest = Math.Max(140, h * 0.42);
                return;
            }

            bool tight = h < 380;
            panel.VerticalOptions = tight ? LayoutOptions.Start : LayoutOptions.Center;
            panel.Margin          = tight ? new Thickness(24, 10, 24, 10) : new Thickness(24, 0);
            if (sv is not null) sv.MaximumHeightRequest = Math.Max(140, h - (tight ? 48 : 0));
        }

        layer.SizeChanged += (_, _) => Fit();
        Fit();
    }

    private static async Task FadeOutAndRemoveAsync(Grid layer, BoxView scrim, Border panel)
    {
        try
        {
            await Task.WhenAll(
                scrim.FadeToAsync(0, 120, Easing.CubicIn),
                layer.FadeToAsync(0, 120, Easing.CubicIn),
                panel.ScaleToAsync(0.94, 120, Easing.CubicIn));
        }
        catch { /* 页面已销毁 */ }

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            try { (layer.Parent as Layout)?.Remove(layer); } catch { }
        });
    }
}
