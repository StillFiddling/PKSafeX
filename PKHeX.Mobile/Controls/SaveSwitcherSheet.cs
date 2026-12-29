using Microsoft.Maui.Controls.Shapes;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile.Controls;

/// <summary>
/// 存档切换浮层。
/// 2026-12-06 按用户要求从「底部抽屉」改成与箱子页 Start 编辑菜单同款的**居中浮层**：
/// 同一套主题资源（ThActionMenuPanel / Stroke / ThSettingsRow / ThSettingsRowFocus / ThAccent），
/// 同样的圆角与光标高亮；十字上下选（可长按连滚）、A 切换、B 关闭、点遮罩关闭。
/// 由代码构建，箱子页与银行页共用同一外观与行为。
/// </summary>
public sealed class SaveSwitcherSheet : Grid
{
    private readonly SessionState _session;
    private readonly Func<SaveEntry, Task> _onPick;
    /// <summary>「当前」是哪一个 —— 图鉴页看的是它自己的查看存档，不是首页 ActiveSave。</summary>
    private readonly Func<string?>? _activeUri;
    private readonly BoxView _scrim;
    private readonly Border _panel;
    private readonly VerticalStackLayout _list;
    private readonly ScrollView _scroll;
    private readonly Label _note;
    private readonly Label _title;

    private readonly List<(Border Row, SaveEntry Entry)> _rows = new();
    private int _cursor;
    /// <summary>显隐动画序号：快速 B/B 时上一次的收尾不能把这一次的状态改掉。</summary>
    private int _anim;

    private static readonly Color Accent = Color.FromArgb("#3B8BFF");

    public bool IsOpen { get; private set; }

    /// <summary>当前存档的 Uri（图鉴页传自己的查看存档，其它页就是首页 ActiveSave）。</summary>
    private string ActiveUri => _activeUri?.Invoke() ?? _session.ActiveSaveFileUri;

    public SaveSwitcherSheet(SessionState session, Func<SaveEntry, Task> onPick, string? note = null,
                             Func<string?>? activeUriProvider = null)
    {
        _session = session;
        _onPick  = onPick;
        _activeUri = activeUriProvider;

        IsVisible        = false;
        InputTransparent = true;
        BackgroundColor  = Colors.Transparent;

        _scrim = new BoxView { BackgroundColor = Colors.Black, Opacity = 0, InputTransparent = true };
        _scrim.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => _ = HideAsync()) });
        Add(_scrim);

        _list = new VerticalStackLayout { Spacing = 6 };
        _note = new Label
        {
            Text          = note ?? UiText.BankSwitchNote,
            FontSize      = 11,
            LineBreakMode = LineBreakMode.WordWrap,
        };
        _note.SetDynamicResource(Label.TextColorProperty, "ThTextDim");

        _title = new Label
        {
            Text      = "切换存档",
            FontFamily = "NunitoExtraBold",
            FontSize   = 15,
            HorizontalTextAlignment = TextAlignment.Center,
        };
        _title.SetDynamicResource(Label.TextColorProperty, "ThActionMenuTitle");

        _scroll = new ScrollView
        {
            Orientation          = ScrollOrientation.Vertical,
            MaximumHeightRequest = 340,
            Content              = _list,
        };

        // 居中面板：与箱子页 Start「导出 / 道具」菜单同一套外观（圆角 14、同样描边）
        _panel = new Border
        {
            HorizontalOptions   = LayoutOptions.Center,
            VerticalOptions     = LayoutOptions.Center,
            StrokeShape         = new RoundRectangle { CornerRadius = 14 },
            StrokeThickness     = 1,
            Padding             = new Thickness(14, 12, 14, 14),
            MinimumWidthRequest = 260,
            MaximumWidthRequest = 420,
            Margin              = new Thickness(24, 0),
            Content = new VerticalStackLayout
            {
                Spacing = 10,
                Children =
                {
                    _title,
                    _scroll,
                    _note,
                },
            },
        };
        _panel.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThActionMenuPanel");
        _panel.SetDynamicResource(Border.StrokeProperty, "ThActionMenuStroke");
        Add(_panel);
    }

    public async Task ShowAsync()
    {
        if (IsOpen) return;
        BuildRows();
        _cursor = ActiveIndex();

        // 先置位再动画：180ms 的进场动画期间按键也必须被浮层吃掉，
        // 否则这期间按 B 会落到页面的「空闲 → 回上一页」。
        IsOpen = true;

        IsVisible        = true;
        InputTransparent = false;
        _scrim.InputTransparent = false;

        UpdateHighlight();

        _panel.Scale   = 0.94;
        _panel.Opacity = 0;
        _scrim.Opacity = 0;
        int seq = ++_anim;
        await Task.WhenAll(
            _scrim.FadeToAsync(0.55, 180, Easing.CubicOut),
            _panel.FadeToAsync(1, 180, Easing.CubicOut),
            _panel.ScaleToAsync(1, 180, Easing.CubicOut));

        if (seq == _anim) ScrollToCursor();
    }

    public async Task HideAsync()
    {
        if (!IsOpen) return;
        IsOpen = false;
        _scrim.InputTransparent = true;

        int seq = ++_anim;
        await Task.WhenAll(
            _scrim.FadeToAsync(0, 140, Easing.CubicIn),
            _panel.FadeToAsync(0, 140, Easing.CubicIn),
            _panel.ScaleToAsync(0.94, 140, Easing.CubicIn));

        if (seq != _anim) return;      // 这期间又被打开了：别把新状态收掉
        InputTransparent = true;
        IsVisible        = false;
        _panel.Scale     = 1;
    }

    /// <summary>十字上下：返回 false 表示已经到头（连发器据此自停）。</summary>
    public bool MoveCursor(int delta)
    {
        if (!IsOpen || _rows.Count == 0) return false;

        int next = Math.Clamp(_cursor + delta, 0, _rows.Count - 1);
        if (next == _cursor) return false;

        _cursor = next;
        UpdateHighlight();
        ScrollToCursor();
        return true;
    }

    /// <summary>A / 点行：切换存档。选中的就是当前存档时只关浮层，不重复切换。</summary>
    public async Task ActivateAsync()
    {
        if (!IsOpen || _cursor < 0 || _cursor >= _rows.Count) return;
        if (_session.SaveWriteBusy) return;          // 写盘中不响应

        var entry = _rows[_cursor].Entry;
        if (entry.FileUri == ActiveUri)              // 选的就是当前：关掉即可
        {
            await HideAsync();
            return;
        }

        await HideAsync();
        await _onPick(entry);
    }

    private int ActiveIndex()
    {
        int i = _rows.FindIndex(r => r.Entry.FileUri == ActiveUri);
        return i < 0 ? 0 : i;
    }

    private void ScrollToCursor()
    {
        if (_cursor < 0 || _cursor >= _rows.Count) return;
        // 行数超出面板高度时跟着光标滚（用户选的「面板内滚动跟随光标」）
        _ = _scroll.ScrollToAsync(_rows[_cursor].Row, ScrollToPosition.Center, false);
    }

    private void UpdateHighlight()
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            bool focused = i == _cursor;
            _rows[i].Row.SetDynamicResource(VisualElement.BackgroundColorProperty,
                                            focused ? "ThSettingsRowFocus" : "ThSettingsRow");
            _rows[i].Row.Stroke = focused ? Accent : Colors.Transparent;
        }
    }

    private void BuildRows()
    {
        _list.Clear();
        _rows.Clear();

        if (_session.LoadedSaves.Count == 0)
        {
            var empty = new Label
            {
                Text      = "还没有导入其它存档。",
                FontSize  = 13,
                Margin    = new Thickness(2, 8, 2, 8),
            };
            empty.SetDynamicResource(Label.TextColorProperty, "ThTextDim");
            _list.Add(empty);
            return;
        }

        foreach (var entry in _session.LoadedSaves)
        {
            var row = BuildRow(entry);
            _rows.Add((row, entry));
            _list.Add(row);
        }

        // 单文件添加但不在列表里的情况：告诉用户当前存档是哪一个。
        // 图鉴页（自带 activeUriProvider）用文件名兜底，避免显示成首页那个存档的名字。
        if (_session.LoadedSaves.All(e => e.FileUri != ActiveUri))
        {
            string? name = _activeUri is null
                ? _session.ActiveSaveFileName
                : System.IO.Path.GetFileName(Uri.UnescapeDataString(ActiveUri));
            if (string.IsNullOrWhiteSpace(name)) return;

            var current = new Label
            {
                Text      = $"当前：{name}（未在列表中）",
                FontSize  = 11,
                Margin    = new Thickness(2, 4, 2, 0),
            };
            current.SetDynamicResource(Label.TextColorProperty, "ThTextDim");
            _list.Add(current);
        }
    }

    /// <summary>副标题口径与图鉴页一致：版本 · 训练家ID · 游戏时间 · 箱子数。
    /// 字段为空时退化回文件名，避免拼出「Y ·  ·  · 0箱」这种空档。</summary>
    private static string BuildMeta(SaveEntry entry)
    {
        var parts = new List<string>(4);
        var versionText = SaveVersionResolver.DisplayCode(entry.Version, entry.Japanese);
        if (!string.IsNullOrWhiteSpace(versionText))
            parts.Add(versionText);
        if (!string.IsNullOrWhiteSpace(entry.TrainerID))
            parts.Add(entry.TrainerID);
        if (!string.IsNullOrWhiteSpace(entry.PlayTime))
            parts.Add(entry.PlayTime);
        if (entry.BoxCount > 0)
            parts.Add($"{entry.BoxCount}箱");

        if (parts.Count <= 1)
            return string.IsNullOrWhiteSpace(entry.FileName) ? string.Empty : entry.FileName;
        return string.Join(" · ", parts);
    }

    private Border BuildRow(SaveEntry entry)
    {
        bool active = entry.FileUri == ActiveUri;

        // 行首游戏图标（与图鉴页视觉一致）
        var icon = new Image
        {
            WidthRequest    = 30,
            HeightRequest   = 30,
            Aspect          = Aspect.AspectFill,
            VerticalOptions = LayoutOptions.Center,
        };
        var iconFile = Pages.GamePage.GetTrainerIconFile(entry.Version, entry.Japanese);
        if (iconFile is not null)
        {
            icon.Source = Services.GameIconCache.GetSource(iconFile);
        }

        var name = new Label
        {
            Text          = string.IsNullOrWhiteSpace(entry.TrainerName) ? entry.FileName : entry.TrainerName,
            FontFamily    = "NunitoExtraBold",
            FontSize      = 14,
            MaxLines      = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
        };
        name.SetDynamicResource(Label.TextColorProperty, "ThTextPrimary");

        var sub = new Label
        {
            Text          = BuildMeta(entry),
            FontFamily    = "Nunito",
            FontSize      = 10,
            MaxLines      = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
        };
        sub.SetDynamicResource(Label.TextColorProperty, "ThTextDim");

        var check = new Label
        {
            Text            = active ? "当前" : string.Empty,
            FontFamily      = "NunitoBold",
            FontSize        = 11,
            TextColor       = Accent,
            VerticalOptions = LayoutOptions.Center,
            Margin          = new Thickness(6, 0, 0, 0),
        };

        var text = new VerticalStackLayout
        {
            Spacing         = 2,
            VerticalOptions = LayoutOptions.Center,
            Children        = { name, sub },
        };

        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
            ColumnSpacing = 9,
            Padding       = new Thickness(10, 8),
        };
        grid.Add(icon, 0);
        grid.Add(text, 1);
        grid.Add(check, 2);

        var border = new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness = 1,
            Content         = grid,
        };
        // 光标高亮由 UpdateHighlight 统一切换，和 Start 菜单一致
        border.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThSettingsRow");

        border.GestureRecognizers.Add(new TapGestureRecognizer
        {
            Command = new Command(async () =>
            {
                if (!IsOpen) return;
                int index = _rows.FindIndex(r => ReferenceEquals(r.Row, border));
                if (index >= 0) { _cursor = index; UpdateHighlight(); }
                await ActivateAsync();
            }),
        });

        return border;
    }
}