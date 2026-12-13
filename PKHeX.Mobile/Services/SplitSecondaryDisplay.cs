using PKHeX.Core;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 双屏测试模式下的「假副屏」：IsAvailable 恒为 true，所有推副屏的调用都转发到
/// <see cref="DualSimHost.View"/>——也就是当前页下半屏那块区域。
/// 这样 GamePage / MainPage / WelcomePage 等原有的双屏逻辑可以原样跑，不需要真副屏。
/// </summary>
public sealed class SplitSecondaryDisplay : ISecondaryDisplay
{
    private const string Tag = "[DUAL]";

    // Show() 可能因睡眠/选文件被重复调用，和 Thor 一样保留最后状态用于重放。
    private Action? _restoreAction;

    public bool IsAvailable => AppFlags.DualScreenTest;

    public void Show() { }
    public void Hide() { }

    private void Post(Action action)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try { action(); }
            catch (Exception ex) { DiagLog.Add($"{Tag} push FAIL {ex.GetType().Name}: {ex.Message}"); }
        });
    }

    public void UpdateBoxGrid(
        PKM[] box, int cursorSlot, int selectedSlot,
        bool moveMode, PKM? movePk, int moveSourceBox, int moveSourceSlot,
        int currentBoxIndex, string boxName, bool?[] legalityCache, bool showLegalityBadges)
    {
        _restoreAction = () => DualSimHost.View.UpdateBoxGrid(
            box, cursorSlot, selectedSlot, moveMode, movePk, moveSourceBox, moveSourceSlot,
            currentBoxIndex, boxName, legalityCache, showLegalityBadges);
        Post(() => DualSimHost.View.UpdateBoxGrid(
            box, cursorSlot, selectedSlot, moveMode, movePk, moveSourceBox, moveSourceSlot,
            currentBoxIndex, boxName, legalityCache, showLegalityBadges));
    }

    public void UpdateCursor(int cursorSlot, int selectedSlot, bool moveMode, PKM? movePk, int currentBoxIndex)
        => Post(() => DualSimHost.View.UpdateCursor(cursorSlot, selectedSlot, moveMode, movePk, currentBoxIndex));

    public void InvalidateBoxCanvas() => Post(() => DualSimHost.View.InvalidateBoxCanvas());

    public void ShowMainMenu(IList<object> saves, int cursorIndex)
    {
        _restoreAction = () => DualSimHost.View.ShowMainMenu(saves, cursorIndex);
        Post(() => DualSimHost.View.ShowMainMenu(saves, cursorIndex));
    }

    public void UpdateMainMenuState(int cursorIndex, int focusSection, int actionCursor)
        => Post(() => DualSimHost.View.UpdateMainMenuState(cursorIndex, focusSection, actionCursor));

    public void ShowBankGrid(PKM?[] slots, int cursorSlot, string boxName, int boxIndex, int boxCount)
    {
        _restoreAction = () => DualSimHost.View.ShowBankGrid(slots, cursorSlot, boxName, boxIndex, boxCount);
        Post(() => DualSimHost.View.ShowBankGrid(slots, cursorSlot, boxName, boxIndex, boxCount));
    }

    public void UpdateBankCursor(int cursorSlot) => Post(() => DualSimHost.View.UpdateBankCursor(cursorSlot));

    public void InvalidateBankCanvas() => Post(() => DualSimHost.View.InvalidateBankCanvas());

    public void ShowWelcomeStep(int step, Action<string> onEvent)
    {
        _restoreAction = () => DualSimHost.View.ShowWelcomeStep(step, onEvent);
        Post(() => DualSimHost.View.ShowWelcomeStep(step, onEvent));
    }

    public void NotifyWelcomeSaveFound(string gameName) => Post(() => DualSimHost.View.NotifyWelcomeSaveFound(gameName));

    public void HideWelcome() => Post(() => DualSimHost.View.HideWelcome());

    public void ShowReelSlide(int slideIndex, string headline, string subtext, Action onSkip)
    {
        _restoreAction = () => DualSimHost.View.ShowReelSlide(slideIndex, headline, subtext, onSkip);
        Post(() => DualSimHost.View.ShowReelSlide(slideIndex, headline, subtext, onSkip));
    }

    public void ShowReelTransition() => Post(() => DualSimHost.View.ShowReelTransition());

    public void HideReel() => Post(() => DualSimHost.View.HideReel());

    public void ShowBankManageMenu(int boxIndex, string boxName, int boxCount, Action<string> onAction)
    {
        _restoreAction = () => DualSimHost.View.ShowBankManageMenu(boxIndex, boxName, boxCount, onAction);
        Post(() => DualSimHost.View.ShowBankManageMenu(boxIndex, boxName, boxCount, onAction));
    }

    public void HideBankManageMenu() => Post(() => DualSimHost.View.HideBankManageMenu());

    public void ShowDexStats(int totalCaught, int totalSpecies, int[] caughtPerGen, int[] totalPerGen)
    {
        _restoreAction = () => DualSimHost.View.ShowDexStats(totalCaught, totalSpecies, caughtPerGen, totalPerGen);
        Post(() => DualSimHost.View.ShowDexStats(totalCaught, totalSpecies, caughtPerGen, totalPerGen));
    }

    public void HideDexStats() => Post(() => DualSimHost.View.HideDexStats());
}
