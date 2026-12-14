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

    /// <summary>
    /// 只把内容按「与屏框同比例」的设计尺寸等比缩进给定大小（不动宿主容器尺寸）。
    /// 宿主用 AbsoluteLayout 绝对定位时用这个，不要再设宿主的 WidthRequest/HeightRequest。
    /// </summary>
    public static void FitContent(View content, double frameW, double frameH, double designW = DesignW)
    {
        if (frameW <= 0 || frameH <= 0 || designW <= 0) return;

        double designH = designW * frameH / frameW;

        content.WidthRequest      = designW;
        content.HeightRequest     = designH;
        content.HorizontalOptions = LayoutOptions.Center;
        content.VerticalOptions   = LayoutOptions.Center;
        content.AnchorX = 0.5;
        content.AnchorY = 0.5;
        content.Scale   = frameW / designW;
    }

    /// <summary>
    /// 按「屏框高度」定比例：内容高度 = 框高，宽度按框的宽高比铺满，整体不缩放（Scale=1）。
    /// 这样内容和真机分辨率/CDPI 无关 —— 不管真机是 1080×1920 还是别的，上屏内容的字号、
    /// 图标、间距都按「框高」这一个量等比走动，不会再被固定的设计稿宽度（814）压小。
    /// </summary>
    public static void FitByHeight(Grid host, View content, double frameW, double frameH)
    {
        if (frameW <= 0 || frameH <= 0) return;

        host.WidthRequest  = frameW;
        host.HeightRequest = frameH;

        content.WidthRequest      = frameW;     // 框已经是目标宽高比，宽=框宽、高=框高即等比铺满
        content.HeightRequest     = frameH;
        content.HorizontalOptions = LayoutOptions.Fill;
        content.VerticalOptions   = LayoutOptions.Fill;
        content.AnchorX = 0.5;
        content.AnchorY = 0.5;
        content.Scale   = 1;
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
    private AbsoluteLayout? _outer;
    private Grid? _top;
    private Grid? _bottom;
    private View? _content;
    private Color? _oldPageBg;

    private View? _rail;          // 原本的横屏右栏，双屏时搬到下屏
    private Grid? _railParent;    // 右栏原父容器（RootGrid）
    private int _railColumn;
    private int _railRow;
    private int _railRowSpan;
    private int _railColumnSpan;
    private double _railWidth;
    private bool _railVisible;

    public bool IsAttached => _outer is not null;
    public Grid? BottomFrame => _bottom;
    public double BottomWidth  { get; private set; }
    public double BottomHeight { get; private set; }

    /// <summary>页面的横屏右栏：双屏时整块搬到下屏，上屏右列收成 0。</summary>
    public View? Rail { get; set; }

    /// <summary>
    /// 舞台用 AbsoluteLayout 铺满整页，两块屏按绝对坐标摆。
    /// 为什么要绝对定位：之前用固定高度居中的容器，页面会按这个容器的高度收缩，
    /// 页面上方是礼物/图鉴、下面直接把后台还在视图树里的箱子页透出来（截图里那半页「箱子 1」）。
    /// AbsoluteLayout 自身没有内容需求尺寸，页面一定铺满，下层页面不会再漏出来。
    /// </summary>
    public void Apply(ContentPage page, double width = 0, double height = 0)
    {
        // 舞台是页面内容的子布局，坐标系就是「页面内容区」，所以尺寸必须以页面为准。
        // （之前优先取 Window：Window 含状态栏/导航栏，比内容区高，舞台整体下移、比例看着不对。）
        double pw = width  > 0 ? width  : page.Width;
        double ph = height > 0 ? height : page.Height;

        if (pw <= 0 || ph <= 0)
        {
            var win = page.Window;
            if (win is not null && win.Width > 0 && win.Height > 0)
            {
                pw = win.Width;
                ph = win.Height;
            }
        }
        if (pw <= 0) pw = 375;
        if (ph <= 0) ph = 814;

        var (sh, wTop, wBottom) = DualScreenSim.Compute(pw, ph);
        if (sh <= 0) return;

        if (_outer is null) Build(page);
        if (_outer is null) return;

        BottomWidth  = wBottom;
        BottomHeight = sh;

        double stageH = sh * 2 + 2;                 // 两块屏 + 2dp 屏缝
        double yTop   = Math.Max(0, (ph - stageH) / 2);

        AbsoluteLayout.SetLayoutBounds(_top!,
            new Rect((pw - wTop) / 2, yTop, wTop, sh));
        AbsoluteLayout.SetLayoutBounds(_bottom!,
            new Rect((pw - wBottom) / 2, yTop + sh + 2, wBottom, sh));

        if (_content is not null)
            DualScreenFrame.FitContent(_content, wTop, sh);

        // 页面自己可能又把右栏列宽改回来（如礼物页的横屏布局），这里每次都强制收成 0
        if (_rail is not null && _railParent is not null
            && _railParent.ColumnDefinitions.Count > _railColumn)
            _railParent.ColumnDefinitions[_railColumn].Width = new GridLength(0);

        DiagLog.Add($"[DUAL] {page.GetType().Name} pw={pw:F0} ph={ph:F0} sh={sh:F0} top={wTop:F0} bot={wBottom:F0} y={yTop:F0} rail={( _rail is null ? "no" : "yes")}");
    }

    /// <summary>把页级浮层（存档切换等）挂进下屏，跟下屏一起缩放。</summary>
    public void AttachOverlay(View overlay)
    {
        if (_bottom is null || BottomHeight <= 0) return;

        if (overlay.Parent != _bottom)
        {
            (overlay.Parent as Layout)?.Remove(overlay);
            Grid.SetRow(overlay, 0);    Grid.SetRowSpan(overlay, 1);
            Grid.SetColumn(overlay, 0); Grid.SetColumnSpan(overlay, 1);
            _bottom.Children.Add(overlay);
        }

        DualScreenFrame.FitContent(overlay, BottomWidth, BottomHeight);
    }

    private void Build(ContentPage page)
    {
        _content    = page.Content;
        _oldPageBg  = page.BackgroundColor;

        _outer = new AbsoluteLayout
        {
            BackgroundColor   = Colors.Black,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions   = LayoutOptions.Fill,
        };

        _top    = DualScreenFrame.CreateHost();
        _bottom = DualScreenFrame.CreateHost();

        // 下屏底色：比纯黑略亮一点，先把 4:3 的边界露出来
        _bottom.Children.Add(new BoxView
        {
            Color             = Color.FromArgb("#101014"),
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions   = LayoutOptions.Fill,
            InputTransparent  = true,
        });

        _outer.Children.Add(_top);
        _outer.Children.Add(_bottom);

        page.BackgroundColor = Colors.Black;
        page.Content         = _outer;

        if (_content is not null)
            _top.Children.Add(_content);

        MoveRailToBottom();
    }

    /// <summary>把横屏右栏整块搬到下屏：上屏右列收成 0，下屏铺满（按 4:3 的物理尺寸重排）。</summary>
    private void MoveRailToBottom()
    {
        if (Rail is null || _bottom is null) return;

        _rail         = Rail;
        _railParent   = _rail.Parent as Grid;
        _railColumn   = Grid.GetColumn(_rail);
        _railRow      = Grid.GetRow(_rail);
        _railRowSpan  = Grid.GetRowSpan(_rail);
        _railColumnSpan = Grid.GetColumnSpan(_rail);
        _railWidth    = _rail.WidthRequest;
        _railVisible  = _rail.IsVisible;

        _railParent?.Children.Remove(_rail);
        if (_railParent is not null && _railParent.ColumnDefinitions.Count > _railColumn)
            _railParent.ColumnDefinitions[_railColumn].Width = new GridLength(0);

        Grid.SetRow(_rail, 0);    Grid.SetRowSpan(_rail, 1);
        Grid.SetColumn(_rail, 0); Grid.SetColumnSpan(_rail, 1);

        _rail.WidthRequest      = -1;                 // 铺满下屏宽度
        _rail.HeightRequest     = -1;
        _rail.HorizontalOptions = LayoutOptions.Fill;
        _rail.VerticalOptions   = LayoutOptions.Fill;
        _rail.IsVisible         = true;

        _bottom.Children.Add(_rail);
    }

    private void RestoreRail()
    {
        if (_rail is null || _railParent is null) return;

        (_rail.Parent as Layout)?.Remove(_rail);

        _rail.WidthRequest      = _railWidth;
        _rail.HeightRequest     = -1;
        _rail.HorizontalOptions = LayoutOptions.Fill;
        _rail.VerticalOptions   = LayoutOptions.Fill;
        _rail.IsVisible         = _railVisible;

        Grid.SetRow(_rail, _railRow);    Grid.SetRowSpan(_rail, _railRowSpan);
        Grid.SetColumn(_rail, _railColumn); Grid.SetColumnSpan(_rail, _railColumnSpan);

        _railParent.Children.Add(_rail);
        if (_railParent.ColumnDefinitions.Count > _railColumn)
            _railParent.ColumnDefinitions[_railColumn].Width = GridLength.Auto;

        _rail = null;
        _railParent = null;
    }

    /// <summary>退出双屏：页面内容搬回、右栏归位、页面底色还原。</summary>
    public void Detach(ContentPage page)
    {
        if (_outer is null || _top is null || _content is null) return;

        RestoreRail();

        _top.Children.Remove(_content);
        DualScreenFrame.Unfit(_content);

        page.Content         = _content;
        page.BackgroundColor = _oldPageBg;

        _outer = null;
        _top = null;
        _bottom = null;
        _content = null;
        _oldPageBg = null;
    }
}
