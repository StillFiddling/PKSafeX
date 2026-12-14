namespace PKHeX.Mobile.Services;

/// <summary>
/// 双屏模拟的「屏框」：把一整块页面内容按固定设计尺寸布局，再整体等比缩放进屏框。
/// 缩放走 VisualElement.Scale，所以字号、徽章、按键、立绘全部同比例变小，
/// 不需要逐个改 FontSize / 尺寸。
/// </summary>
public static class DualScreenFrame
{
    // 设计基准 = 内容按这个宽度布局（手机横屏逻辑宽），高度由屏框比例反推，保证铺满不留黑边
    public const double DesignW = 814;

    /// <summary>新建一个裁剪用的屏框（黑底、居中、切掉溢出部分）。</summary>
    public static Grid CreateHost() => new()
    {
        BackgroundColor   = Colors.Black,
        IsClippedToBounds = true,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions   = LayoutOptions.Center,
    };

    /// <summary>
    /// 把屏框设为指定尺寸，并把内容按「与屏框同比例」的设计尺寸等比缩进去。
    /// 设计高 = DesignW × 框高 / 框宽，所以内容正好铺满屏框（下屏 4:3 就是 4:3，不夹黑边）。
    /// </summary>
    public static void Fit(Grid host, View content, double frameW, double frameH,
                           double designW = DesignW)
    {
        if (frameW <= 0 || frameH <= 0 || designW <= 0) return;

        double designH = designW * frameH / frameW;   // 与屏框同比例

        host.WidthRequest  = frameW;
        host.HeightRequest = frameH;

        content.WidthRequest      = designW;
        content.HeightRequest     = designH;
        content.HorizontalOptions = LayoutOptions.Center;
        content.VerticalOptions   = LayoutOptions.Center;
        content.AnchorX = 0.5;
        content.AnchorY = 0.5;
        content.Scale   = frameW / designW;
    }

    /// <summary>恢复内容在普通布局下的尺寸约束（退出双屏模拟时调用）。</summary>
    public static void Unfit(View content)
    {
        content.WidthRequest      = -1;
        content.HeightRequest     = -1;
        content.HorizontalOptions = LayoutOptions.Fill;
        content.VerticalOptions   = LayoutOptions.Fill;
        content.AnchorX = 0.5;
        content.AnchorY = 0.5;
        content.Scale   = 1;
    }
}

/// <summary>
/// 只做「整页展示」、没有上下屏分工的页面（图鉴、神秘礼物等）：
/// 把整页缩进上屏（16:9），下屏留黑，其余留黑，和箱子/银行页的物理屏外观一致。
/// </summary>
public sealed class DualScreenSinglePageHost
{
    private Grid? _outer;
    private Grid? _top;
    private Grid? _bottom;
    private View? _content;

    public void Apply(ContentPage page, double width = 0, double height = 0)
    {
        double w = width  > 0 ? width  : page.Width;
        double h = height > 0 ? height : page.Height;
        if (w <= 0) w = 375;
        if (h <= 0) h = 814;

        var (sh, wTop, _) = DualScreenSim.Compute(w, h);
        if (sh <= 0) return;

        if (_outer is null)
        {
            _content = page.Content;

            _outer = new Grid
            {
                BackgroundColor = Colors.Black,
                RowSpacing      = 2,
                ColumnSpacing   = 0,
            };
            for (int i = 0; i < 4; i++)
                _outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });

            _top    = DualScreenFrame.CreateHost();
            _bottom = DualScreenFrame.CreateHost();
            Grid.SetRow(_top, 1);
            Grid.SetRow(_bottom, 2);
            _outer.Children.Add(_top);
            _outer.Children.Add(_bottom);

            page.Content = _outer;

            if (_content is not null)
                _top.Children.Add(_content);
        }

        Fit(wTop, sh);
    }

    private void Fit(double wTop, double sh)
    {
        if (_outer is null || _top is null || _content is null) return;

        _outer.RowDefinitions[1].Height = sh;
        _outer.RowDefinitions[2].Height = sh;
        DualScreenFrame.Fit(_top, _content, wTop, sh);
    }
}
