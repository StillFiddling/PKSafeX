using Microsoft.Maui.Controls.Shapes;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile.Controls;

/// <summary>
/// 按键提示徽章的唯一工厂：竖屏底部提示条、横屏单栏底栏、银行页提示条全部走这里。
/// 换样式 / 换配色只改本文件与 <see cref="HintPalette"/>，不要再在 XAML 里手写一份。
/// </summary>
public static class HintChips
{
    private static readonly Color CaptionColor = Color.FromArgb("#C8D2E8");

    /// <summary>旧签名（十六进制字符串色），保留给已有调用点。</summary>
    public static Border Create(string key, string keyColorHex, string caption, Action? onTap = null)
        => Create(key, Color.FromArgb(keyColorHex), caption, onTap);

    /// <summary>
    /// 构建一枚按键徽章。<paramref name="onTap"/> 为空时徽章只作提示、不可点；
    /// 新的徽章一定要传动作，别再出现「看着像按钮点了没反应」。
    /// </summary>
    public static Border Create(string key, Color keyColor, string caption, Action? onTap = null)
    {
        var keyChip = new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = 4 },
            BackgroundColor = HintPalette.KeyCapBg,
            StrokeThickness = 0,
            Padding         = new Thickness(5, 2),
        };
        keyChip.Content = new Label
        {
            Text              = key,
            FontFamily        = "NunitoExtraBold",
            FontSize          = 9,
            TextColor         = keyColor,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions   = LayoutOptions.Center,
        };

        var inner = new HorizontalStackLayout { Spacing = 4, VerticalOptions = LayoutOptions.Center };
        inner.Add(keyChip);
        inner.Add(new Label
        {
            Text            = caption,
            FontFamily      = "Nunito",
            FontSize        = 11,
            TextColor       = CaptionColor,
            VerticalOptions = LayoutOptions.Center,
        });

        var chip = new Border
        {
            StrokeShape     = new RoundRectangle { CornerRadius = 5 },
            BackgroundColor = Res("ThHintBg", HintPalette.HintFallbackBg),
            Stroke          = Res("ThHintStroke", HintPalette.HintFallbackStroke),
            StrokeThickness = 1,
            Padding         = new Thickness(8, 4),
            Content         = inner,
        };

        if (onTap is not null)
        {
            chip.GestureRecognizers.Add(new TapGestureRecognizer
            {
                Command = new Command(() => onTap()),
            });
        }

        return chip;
    }

    /// <summary>一条提示条的全部内容：清空容器后按顺序重建。页面只需描述「哪个键、什么颜色、什么字、点了做什么」。</summary>
    public static void Fill(Layout host, params HintSpec[] specs)
    {
        host.Children.Clear();
        foreach (var s in specs)
            host.Children.Add(Create(s.Key, s.Accent, s.Caption, s.OnTap));
    }

    private static Color Res(string key, Color fallback)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var v) == true && v is Color c)
            return c;
        return fallback;
    }
}

/// <summary>一枚提示徽章的定义。</summary>
public readonly struct HintSpec
{
    public readonly string  Key;
    public readonly Color   Accent;
    public readonly string  Caption;
    public readonly Action? OnTap;

    public HintSpec(string key, Color accent, string caption, Action? onTap = null)
    {
        Key     = key;
        Accent  = accent;
        Caption = caption;
        OnTap   = onTap;
    }
}