using Microsoft.Maui.Controls.Shapes;
using PKHeX.Core;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile.Controls;

/// <summary>
/// 首页存档卡长按后的「选择版本」浮层（1.4.0，仅初/二/三代）。
/// 自绘居中浮层：遮罩 + 面板 + ThActionMenu* 主题 + 自定义列表行，与 SaveSwitcherSheet 同一套外观。
/// 只列当前存档结构内可成立的候选版本；底部提供「恢复自动识别」。
/// </summary>
public sealed class VersionPickerSheet : Grid
{
    private static readonly Color Accent = Color.FromArgb("#3B8BFF");

    private readonly Action<SaveEntry, GameVersion?> _onPick;
    private readonly BoxView _scrim;
    private readonly Border _panel;
    private readonly Label _title;
    private readonly Label _subtitle;
    private readonly Label _status;
    private readonly VerticalStackLayout _list;
    private readonly Label _note;

    private SaveEntry? _entry;
    private int _anim;

    public static VersionPickerSheet? Active { get; private set; }
    public bool IsOpen { get; private set; }

    public VersionPickerSheet(Action<SaveEntry, GameVersion?> onPick)
    {
        _onPick = onPick;

        IsVisible        = false;
        InputTransparent = true;
        BackgroundColor  = Colors.Transparent;

        _scrim = new BoxView { BackgroundColor = Colors.Black, Opacity = 0, InputTransparent = true };
        _scrim.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => _ = HideAsync()) });
        Add(_scrim);

        _title = new Label
        {
            Text = "选择版本",
            FontFamily = "NunitoExtraBold",
            FontSize = 15,
            HorizontalTextAlignment = TextAlignment.Center,
        };
        _title.SetDynamicResource(Label.TextColorProperty, "ThActionMenuTitle");

        _subtitle = new Label
        {
            FontFamily = "Nunito",
            FontSize = 10,
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
            HorizontalTextAlignment = TextAlignment.Center,
        };
        _subtitle.SetDynamicResource(Label.TextColorProperty, "ThTextDim");

        _status = new Label
        {
            FontFamily = "NunitoBold",
            FontSize = 10.5,
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
            HorizontalTextAlignment = TextAlignment.Center,
        };
        _status.SetDynamicResource(Label.TextColorProperty, "ThTextSecondary");

        _list = new VerticalStackLayout { Spacing = 5 };

        _note = new Label
        {
            Text = "只调整识别、图标和编辑器里的版本，不会修改存档进度。",
            FontFamily = "Nunito",
            FontSize = 10,
            LineBreakMode = LineBreakMode.WordWrap,
            HorizontalTextAlignment = TextAlignment.Center,
        };
        _note.SetDynamicResource(Label.TextColorProperty, "ThTextDim");

        _panel = new Border
        {
            HorizontalOptions   = LayoutOptions.Center,
            VerticalOptions     = LayoutOptions.Center,
            StrokeShape         = new RoundRectangle { CornerRadius = 14 },
            StrokeThickness     = 1,
            Padding             = new Thickness(12, 10, 12, 12),
            MinimumWidthRequest = 290,
            MaximumWidthRequest = 400,
            Margin              = new Thickness(18, 12),
            Content = new VerticalStackLayout
            {
                Spacing = 6,
                Children =
                {
                    _title,
                    _subtitle,
                    _status,
                    new ScrollView
                    {
                        Orientation = ScrollOrientation.Vertical,
                        MaximumHeightRequest = 270,
                        Content = _list,
                    },
                    _note,
                },
            },
        };
        _panel.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThActionMenuPanel");
        _panel.SetDynamicResource(Border.StrokeProperty, "ThActionMenuStroke");
        Add(_panel);
    }

    public async Task ShowAsync(SaveEntry entry, IReadOnlyList<GameVersion> options,
                               GameVersion? manualVersion, bool japanese, string? trainerName)
    {
        if (IsOpen)
            return;

        _entry = entry;
        BuildRows(entry, options, manualVersion, japanese, trainerName);

        IsOpen = true;
        Active = this;
        IsVisible = true;
        InputTransparent = false;
        _scrim.InputTransparent = false;

        _panel.Scale = 0.94;
        _panel.Opacity = 0;
        _scrim.Opacity = 0;
        int seq = ++_anim;
        await Task.WhenAll(
            _scrim.FadeToAsync(0.55, 160, Easing.CubicOut),
            _panel.FadeToAsync(1, 160, Easing.CubicOut),
            _panel.ScaleToAsync(1, 160, Easing.CubicOut));
        _ = seq;
    }

    public async Task HideAsync()
    {
        if (!IsOpen)
            return;
        IsOpen = false;
        if (ReferenceEquals(Active, this))
            Active = null;
        _scrim.InputTransparent = true;

        int seq = ++_anim;
        await Task.WhenAll(
            _scrim.FadeToAsync(0, 120, Easing.CubicIn),
            _panel.FadeToAsync(0, 120, Easing.CubicIn),
            _panel.ScaleToAsync(0.94, 120, Easing.CubicIn));

        if (seq != _anim)
            return;
        InputTransparent = true;
        IsVisible = false;
        _panel.Scale = 1;
    }

    private void BuildRows(SaveEntry entry, IReadOnlyList<GameVersion> options,
                           GameVersion? manualVersion, bool japanese, string? trainerName)
    {
        _list.Clear();
        if (string.IsNullOrWhiteSpace(trainerName))
            trainerName = "未命名训练家";
        _subtitle.Text = $"{trainerName} · {entry.FileName}";
        _status.Text = manualVersion is { } mv
            ? $"当前：手动选择（{SaveVersionResolver.OptionLabel(mv, japanese)}）"
            : $"当前：自动识别（{SaveVersionResolver.DisplayCode(entry.Version, japanese)}）";

        var selected = manualVersion ?? entry.Version;
        foreach (var option in options)
        {
            var opt = option;
            _list.Add(BuildOptionRow(opt, japanese, opt == selected, () => _ = ActivateAsync(opt)));
        }

        if (manualVersion is not null)
            _list.Add(BuildRestoreRow(() => _ = ActivateAsync(null)));
    }

    private View BuildOptionRow(GameVersion option, bool japanese, bool selected, Action onTap)
    {
        var iconFile = SaveVersionResolver.IconFileName(option, japanese);
        var icon = new Image
        {
            WidthRequest = 24,
            HeightRequest = 24,
            Aspect = Aspect.AspectFill,
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Center,
            Source = iconFile is null ? null : GameIconCache.GetSource(iconFile),
        };
        var iconFrame = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 7 },
            Stroke = Color.FromArgb("#22FFFFFF"),
            StrokeThickness = 1,
            WidthRequest = 28,
            HeightRequest = 28,
            VerticalOptions = LayoutOptions.Center,
            Content = icon,
        };

        var label = new Label
        {
            Text = SaveVersionResolver.OptionLabel(option, japanese),
            FontFamily = "NunitoBold",
            FontSize = 12.5,
            VerticalOptions = LayoutOptions.Center,
            MaxLines = 1,
            LineBreakMode = LineBreakMode.TailTruncation,
        };
        label.SetDynamicResource(Label.TextColorProperty, "ThTextPrimary");

        var mark = new Label
        {
            Text = "当前",
            FontFamily = "NunitoBold",
            FontSize = 10,
            TextColor = Accent,
            VerticalOptions = LayoutOptions.Center,
            IsVisible = selected,
        };

        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
            ColumnSpacing = 10,
        };
        grid.Add(iconFrame, 0, 0);
        grid.Add(label, 1, 0);
        grid.Add(mark, 2, 0);

        var row = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness = selected ? 1.5 : 1,
            Stroke = selected ? Accent : Colors.Transparent,
            Padding = new Thickness(9, 6),
            Content = grid,
        };
        row.SetDynamicResource(VisualElement.BackgroundColorProperty, selected ? "ThSettingsRowFocus" : "ThSettingsRow");
        row.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(onTap) });
        return row;
    }

    private View BuildRestoreRow(Action onTap)
    {
        var label = new Label
        {
            Text = "恢复自动识别",
            FontFamily = "NunitoBold",
            FontSize = 12,
            HorizontalTextAlignment = TextAlignment.Center,
            VerticalOptions = LayoutOptions.Center,
            VerticalTextAlignment = TextAlignment.Center,
        };
        label.SetDynamicResource(Label.TextColorProperty, "ThTextSecondary");
        var row = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            StrokeThickness = 1,
            Stroke = Colors.Transparent,
            Padding = new Thickness(9, 7),
            Content = label,
        };
        row.SetDynamicResource(VisualElement.BackgroundColorProperty, "ThSettingsRow");
        row.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(onTap) });
        return row;
    }

    private async Task ActivateAsync(GameVersion? version)
    {
        if (!IsOpen || _entry is null)
            return;
        var entry = _entry;
        _entry = null;
        await HideAsync();
        _onPick(entry, version);
    }
}