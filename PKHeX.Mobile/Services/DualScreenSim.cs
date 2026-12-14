namespace PKHeX.Mobile.Services;

/// <summary>
/// 双屏模拟（1.4.0 比例验证用）：把单屏手机竖着切成上下两块「屏幕」，
/// 上屏 16:9、下屏 4:3，两块等高，等比缩放后居中，其余区域留黑。
/// 这里只算尺寸，不碰任何控件。
/// </summary>
public static class DualScreenSim
{
    public const double TopAspect    = 16.0 / 9.0;   // 宽 : 高
    public const double BottomAspect = 4.0 / 3.0;

    /// <summary>
    /// 返回 (屏高, 上屏宽, 下屏宽)。两块等高；
    /// 屏高同时受「半个视口高」和「视口宽 ÷ 16:9」限制，保证两块都不越界。
    /// </summary>
    public static (double h, double wTop, double wBottom) Compute(double viewW, double viewH)
    {
        if (viewW <= 0 || viewH <= 0) return (0, 0, 0);
        double h = Math.Min(viewH / 2.0, viewW / TopAspect);
        return (h, h * TopAspect, h * BottomAspect);
    }

    /// <summary>
    /// 按页面算尺寸。优先用 Window 的整窗尺寸：页面首次出现（OnAppearing）时
    /// ContentPage.Width/Height 还是 0 或转场中间值（比如 406），拿它算会把屏框算小、
    /// 之后尺寸不再变化就永远停在错误值。Window 尺寸是稳定的全屏 dp 尺寸。
    /// </summary>
    public static (double h, double wTop, double wBottom) ComputeFor(Page page,
                                                                    double width = 0, double height = 0)
    {
        double w = width, h = height;

        var win = page.Window;
        if (win is not null && win.Width > 0 && win.Height > 0)
        {
            w = win.Width;
            h = win.Height;
        }
        else if (w <= 0 || h <= 0)
        {
            w = page.Width;
            h = page.Height;
        }

        if (w <= 0) w = 375;
        if (h <= 0) h = 814;
        return Compute(w, h);
    }
}
