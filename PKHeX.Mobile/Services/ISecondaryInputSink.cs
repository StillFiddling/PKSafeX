namespace PKHeX.Mobile.Services;

/// <summary>
/// 下屏触摸动作的接收方：当前挂在下屏的页面（GamePage / MainPage …）实现它。
/// 下屏视图只做命中判定和手势判定，动作必须落回页面自己的存档状态，
/// 否则会出现两份光标/选中状态互相打架。
/// 默认全部返回 false（不处理），页面只需实现自己关心的那几个。
/// </summary>
public interface ISecondaryInputSink
{
    /// <summary>下屏箱子格子被轻点，与手柄 A / 主屏触屏同语义（抓取 / 放入）。</summary>
    bool OnSecondarySlotTap(int index) => false;

    /// <summary>下屏箱子格子被长按（详情）。</summary>
    bool OnSecondarySlotHold(int index) => false;

    /// <summary>下屏存档列表某一行被轻点。</summary>
    bool OnSecondaryMenuTap(int index) => false;

    /// <summary>下屏五个功能键被轻点（0=礼包 1=导出 2=箱子 3=银行 4=图鉴）。</summary>
    bool OnSecondaryMenuTileTap(int tile) => false;
}
