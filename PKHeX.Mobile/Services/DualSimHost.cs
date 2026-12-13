using PKHeX.Mobile.Pages;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 应用内双区模拟（1.4.0 测试开关）宿主。
///
/// 不依赖系统副屏：把当前 ContentPage 原有内容压到上半屏，下半屏挂载
/// <see cref="SecondScreenView"/>（原本给 Thor 副屏用的那套 UI，代码不变）。
/// 换页时需要先 Detach 再 Attach —— 同一个 View 只能有一个父级。
/// </summary>
public static class DualSimHost
{
    /// <summary>上下等分；想改比例（比如主区 60 / 副区 40）只改这两个值。</summary>
    private const double TopStars = 1;
    private const double BottomStars = 1;

    private static SecondScreenView? _view;
    private static ContentPage?      _page;
    private static View?             _originalContent;
    private static Grid?             _wrapper;

    /// <summary>唯一的副屏视图实例（懒建，首次调用须在主线程）。</summary>
    public static SecondScreenView View => _view ??= CreateView();

    public static bool IsAttached => _page is not null;

    /// <summary>当前挂在下屏的页面；它同时是下屏触摸动作的接收方。</summary>
    private static ISecondaryInputSink? Sink => _page as ISecondaryInputSink;

    private static SecondScreenView CreateView()
    {
        var view = new SecondScreenView();

        // 下屏触摸（1.4.0 方案 A）：视图只判定命中，动作交给当前页面。
        view.SlotTapped   += i => { try { Sink?.OnSecondarySlotTap(i); } catch (Exception ex) { DiagLog.Add($"[DUAL] slot tap FAIL: {ex.Message}"); } };
        view.SlotHold     += i => { try { Sink?.OnSecondarySlotHold(i); } catch (Exception ex) { DiagLog.Add($"[DUAL] slot hold FAIL: {ex.Message}"); } };
        view.MenuRowTapped += i => { try { Sink?.OnSecondaryMenuTap(i); } catch (Exception ex) { DiagLog.Add($"[DUAL] menu tap FAIL: {ex.Message}"); } };
        view.MenuTileTapped += t => { try { Sink?.OnSecondaryMenuTileTap(t); } catch (Exception ex) { DiagLog.Add($"[DUAL] tile tap FAIL: {ex.Message}"); } };

        return view;
    }

    /// <summary>把指定页切成上/下两区，并在下半屏挂载副屏视图。重复调用同一页是空操作。</summary>
    public static void Attach(ContentPage page)
    {
        if (!AppFlags.DualScreenTest) return;
        if (page is null) return;
        if (ReferenceEquals(_page, page)) return;

        Detach();

        var content = page.Content;
        if (content is null)
        {
            DiagLog.Add($"[DUAL] attach skip {page.GetType().Name} (content null)");
            return;
        }

        var view = View;
        var wrapper = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(new GridLength(TopStars, GridUnitType.Star)),
                new RowDefinition(new GridLength(BottomStars, GridUnitType.Star)),
            },
            RowSpacing      = 2,
            BackgroundColor = Color.FromArgb("#2A2A2A"),   // 两区之间的分隔线颜色
        };

        try
        {
            page.Content = null;
            wrapper.Add(content);              // 上半屏：页面原内容
            Grid.SetRow(view, 1);
            wrapper.Add(view);                 // 下半屏：副屏内容
            page.Content = wrapper;
        }
        catch (Exception ex)
        {
            DiagLog.Add($"[DUAL] attach FAIL {page.GetType().Name}: {ex.Message}");
            try { page.Content = content; } catch { }
            return;
        }

        _page            = page;
        _originalContent = content;
        _wrapper         = wrapper;
        DiagLog.Add($"[DUAL] attach ok {page.GetType().Name}");
    }

    /// <summary>拆掉双区外壳，恢复页面的原始内容（视图摘回宿主，等下一次 Attach）。</summary>
    public static void Detach()
    {
        if (_page is null) return;

        try
        {
            if (_view is not null && ReferenceEquals(_view.Parent, _wrapper))
                _wrapper?.Remove(_view);
            if (ReferenceEquals(_page.Content, _wrapper))
                _page.Content = _originalContent;
        }
        catch (Exception ex)
        {
            DiagLog.Add($"[DUAL] detach FAIL: {ex.Message}");
        }

        DiagLog.Add($"[DUAL] detach {_page.GetType().Name}");
        _page            = null;
        _originalContent = null;
        _wrapper         = null;
    }
}
