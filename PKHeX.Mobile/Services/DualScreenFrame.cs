namespace PKHeX.Mobile.Services;

/// <summary>
/// 双屏模拟的「屏框」：把一整块页面内容按固定设计尺寸布局，再整体等比缩放进屏框。
/// 缩放走 VisualElement.Scale，所以字号、徽章、按键、立绘全部同比例变小，
/// 不需要逐个改 FontSize / 尺寸。
/// </summary>
public static class DualScreenFrame
{
    // 设计基准 = 手机横屏逻辑尺寸，即所有页面「本来」被布局成的尺寸
    public const double DesignW = 814;
    public const double DesignH = 375;

    /// <summary>新建一个裁剪用的屏框（黑底、居中、切掉溢出部分）。</summary>
    public static Grid CreateHost() => new()
    {
        BackgroundColor   = Colors.Black,
        IsClippedToBounds = true,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions   = LayoutOptions.Center,
    };

    /// <summary>把屏框设为指定尺寸，并把内容按设计尺寸缩进去（等比，留黑居中）。</summary>
    public static void Fit(Grid host, View content, double frameW, double frameH,
                           double designW = DesignW, double designH = DesignH)
    {
        host.WidthRequest  = frameW;
        host.HeightRequest = frameH;

        content.WidthRequest      = designW;
        content.HeightRequest     = designH;
        content.HorizontalOptions = LayoutOptions.Center;
        content.VerticalOptions   = LayoutOptions.Center;
        content.AnchorX = 0.5;
        content.AnchorY = 0.5;
        content.Scale   = Math.Min(frameW / designW, frameH / designH);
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
