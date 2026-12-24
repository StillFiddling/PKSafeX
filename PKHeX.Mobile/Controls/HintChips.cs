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
    public static Border Create(string key, Color keyColor, string caption, Action? onTap = null,
                                Action? onPress = null, Action? onRelease = null)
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

        // 需要长按语义的键（A）用按下/抬起两段：徽章真的"按住"就是手柄按住。
        // 兜底：某些设备/版本指针事件不派发，这时只靠"按住"会让徽章变哑；
        // 所以额外留一条 tap 通道 —— 只要这次触摸已经走过按下/抬起，就丢掉这次 tap，绝不双触发。
        bool pressSeen = false;
        if (onPress is not null || onRelease is not null)
        {
            var press = new PointerGestureRecognizer();
            if (onPress is not null)
                press.PointerPressed += (_, _) => { pressSeen = true; onPress(); };
            if (onRelease is not null)
                press.PointerReleased += (_, _) => onRelease();
            chip.GestureRecognizers.Add(press);

            var fallback = onTap ?? onPress;
            if (fallback is not null)
            {
                chip.GestureRecognizers.Add(new TapGestureRecognizer
                {
                    Command = new Command(() =>
                    {
                        if (pressSeen) { pressSeen = false; return; }   // 已经按过按下/抬起，别再来一遍
                        fallback();
                        onRelease?.Invoke();
                    }),
                });
            }
        }

        return chip;
    }

    /// <summary>一条提示条的全部内容：清空容器后按顺序重建。页面只需描述「哪个键、什么颜色、什么字、点了做什么」。</summary>
    public static void Fill(Layout host, params HintSpec[] specs)
    {
        host.Children.Clear();
        foreach (var s in specs)
            host.Children.Add(Create(s.Key, s.Accent, s.Caption, s.OnTap, s.OnPress, s.OnRelease));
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
    /// <summary>需要长按语义的键（A）用这一段：按住＝手柄按住，抬起＝手柄松开。</summary>
    public readonly Action? OnPress;
    public readonly Action? OnRelease;

    public HintSpec(string key, Color accent, string caption, Action? onTap = null,
                    Action? onPress = null, Action? onRelease = null)
    {
        Key       = key;
        Accent    = accent;
        Caption   = caption;
        OnTap     = onTap;
        OnPress   = onPress;
        OnRelease = onRelease;
    }
}