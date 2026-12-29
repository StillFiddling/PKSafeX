using Microsoft.Maui.Controls.Shapes;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile.Controls;

/// <summary>
/// 存档切换胶囊：20×20 存档图标 + 训练家名 + 副信息（版本 · ID · 箱数），点击弹存档切换浮层。
///
/// 1.4.0：图鉴右栏、礼物页右栏、礼物页竖屏底部共用这一个控件，样式只有一份，
/// 以后调外观只改这里。视觉参数按图鉴原 RailSaveChip 复刻（高 46、圆角 9、内边距 6,4、
/// 图标与文字间距 5、名称 11 号 NunitoExtraBold、副信息 8.5 号 Nunito）。
/// </summary>
public sealed class SaveChipView : ContentView
{
    private readonly Image _icon = new()
    {
        WidthRequest  = 20,
        HeightRequest = 20,
        Aspect        = Aspect.AspectFill,
    };

    private readonly Label _name = new()
    {
        FontFamily    = "NunitoExtraBold",
        FontSize      = 11,
        MaxLines      = 1,
        LineBreakMode = LineBreakMode.TailTruncation,
    };

    private readonly Label _meta = new()
    {
        FontFamily    = "Nunito",
        FontSize      = 8.5,
        MaxLines      = 1,
        LineBreakMode = LineBreakMode.TailTruncation,
    };

    /// <summary>点击整个胶囊时触发（各页面自己决定弹哪个浮层）。</summary>
    public event EventHandler? Tapped;

    private readonly Border _iconFrame;
    private readonly Border _frame;
    private bool _compact;

    /// <summary>
    /// 紧凑模式（1.4.0）：高 46→34、图标 20→14、名称 11→9.5、副信息 8.5→7.5、内边距收窄。
    /// 双屏下屏（图鉴右栏、礼物右栏）把它和旁边按钮做成同一档尺寸时用。
    /// </summary>
    public bool Compact
    {
        get => _compact;
        set
        {
            if (_compact == value) return;
            _compact = value;
            ApplyCompact();
        }
    }

    public SaveChipView()
    {
        _name.SetDynamicResource(Label.TextColorProperty, "ThTextPrimary");
        _meta.SetDynamicResource(Label.TextColorProperty, "ThTextDim");

        _iconFrame = new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = 6 },
            Stroke          = Color.FromArgb("#14FFFFFF"),
            StrokeThickness = 1,
            WidthRequest    = 20,
            HeightRequest   = 20,
            VerticalOptions = LayoutOptions.Center,
            Content         = _icon,
        };

        var text = new VerticalStackLayout
        {
            Spacing         = 0,
            VerticalOptions = LayoutOptions.Center,
            Children        = { _name, _meta },
        };

        var row = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(new GridLength(5)),
                new ColumnDefinition(GridLength.Star),
            },
        };
        row.Add(_iconFrame, 0, 0);
        row.Add(text,       2, 0);

        _frame = new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = 9 },
            StrokeThickness = 1,
            Padding         = new Thickness(6, 4),
            HeightRequest   = 46,
            Content         = row,
        };
        _frame.SetDynamicResource(Border.BackgroundColorProperty, "ThCardBg");
        _frame.SetDynamicResource(Border.StrokeProperty, "ThHintStroke");

        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, e) => Tapped?.Invoke(this, e);
        _frame.GestureRecognizers.Add(tap);

        HorizontalOptions = LayoutOptions.Fill;
        Content           = _frame;
    }

    private void ApplyCompact()
    {
        double icon = _compact ? 14 : 20;

        _icon.WidthRequest  = icon;
        _icon.HeightRequest = icon;

        _iconFrame.WidthRequest  = icon;
        _iconFrame.HeightRequest = icon;
        if (_iconFrame.StrokeShape is RoundRectangle iconShape)
            iconShape.CornerRadius = _compact ? 4 : 6;

        _name.FontSize = _compact ? 9.5 : 11;
        _meta.FontSize = _compact ? 7.5 : 8.5;

        if (_frame.StrokeShape is RoundRectangle frameShape)
            frameShape.CornerRadius = _compact ? 8 : 9;

        _frame.Padding       = _compact ? new Thickness(5, 3) : new Thickness(6, 4);
        _frame.HeightRequest = _compact ? 34 : 46;
    }

    /// <summary>填内容。name/meta 传 null 时显示占位文案，与图鉴空态一致。</summary>
    public void SetSave(string? name, string? meta, ImageSource? icon)
    {
        _name.Text  = string.IsNullOrWhiteSpace(name) ? "未加载存档" : name;
        _meta.Text  = string.IsNullOrWhiteSpace(meta) ? "点此选择" : meta;
        _icon.Source = icon;
    }

    /// <summary>该存档的图标（训练家头像），取不到就留空。</summary>
    public static ImageSource? IconFor(PKHeX.Core.SaveFile? sav)
    {
        if (sav is null) return null;

        var iconFile = Pages.GamePage.GetTrainerIconFile(sav);
        return iconFile is null ? null : GameIconCache.GetSource(iconFile);
    }

    /// <summary>副信息统一格式：「版本 · N箱」，与图鉴一致（ID 一段按定稿取消，单屏双屏一样）。</summary>
    public static string MetaFor(PKHeX.Core.SaveFile? sav)
        => sav is null ? "点此选择"
         : $"{SaveVersionResolver.DisplayCode(sav.Version, SaveVersionResolver.IsJapanese(sav))} · {sav.BoxCount}箱";

    /// <summary>
    /// 存档入口显示的名字。三态分开，别把「没加载」和「名字空」混成一句：
    /// sav 为空才是没加载；有存档但 OT 读出来是空串（GB 存档名字段为空/字符表外的字）
    /// 仍是一个正常加载的存档，走「未命名训练家」——与图鉴页原有口径一致。
    /// </summary>
    public static string NameFor(PKHeX.Core.SaveFile? sav)
        => sav is null ? "未加载存档"
         : string.IsNullOrWhiteSpace(sav.OT) ? "未命名训练家"
         : sav.OT;
}
