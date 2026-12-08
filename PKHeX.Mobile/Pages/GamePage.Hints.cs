using Microsoft.Maui.Controls.Shapes;
using PKHeX.Core;
using PKHeX.Mobile.Controls;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile.Pages;

// 箱子页：底部提示徽章本身就是按键 + 详情浮层右上角的三个小按键
public partial class GamePage
{
    private GameStrings? _enStrings;
    private GameStrings EnStrings => _enStrings ??= GameLang.English;

    // ──────────────────────────────────────────────
    //  底部提示徽章 → 真按键
    // ──────────────────────────────────────────────

    /// <summary>
    /// 竖屏底部提示条。徽章一律由 <see cref="HintChips"/> 生成，与横屏底栏、银行页同一套样式与工厂，
    /// 不再是 XAML 里手写的一份拷贝（改键位/文案只改这里一处）。
    /// </summary>
    private void BuildPortraitHints()
    {
        HintChips.Fill(HintBadges,
            new HintSpec("A", HintPalette.AccentConfirm, UiText.HintGrabPlace, () => OnHintKeyPressed("A")),
            new HintSpec("Y", HintPalette.AccentCry,     UiText.HintCry,       () => OnHintKeyPressed("Y")),
            new HintSpec("B", HintPalette.AccentCancel,  UiText.HintBack,      () => OnHintKeyPressed("B")),
            new HintSpec(UiText.KeyStartChar, HintPalette.AccentSave, UiText.HintEdit, OpenActionMenu));
    }

    // 右上角「银行 ▸」：箱子 → 银行
    private async void OnToBankTapped(object? sender, TappedEventArgs e)
    {
        Haptic();
        await SwapToBank(-1);
    }

    // 徽章本身也是按键：点一下就等于按对应的手柄键（1.3.0 定稿 §2.1 的键位）
    private void OnHintKeyPressed(string key)
    {
        Haptic();
        switch (key)
        {
            case "A":  PrimaryAction();         break;
            case "Y":  PlayCryForCurrentSlot(); break;
            case "B":  BackAction();            break;
        }
    }

    // ──────────────────────────────────────────────
    //  详情浮层右上角：Y 叫声 / X 存入银行 / 放生（触屏）
    //  「抓起」已取消：触屏点格子本身就是抓起，卡片里再放一枚会误触。
    // ──────────────────────────────────────────────

    private void OnPhoneSheetCryTapped(object? sender, TappedEventArgs e) => OnPhoneSheetCry();

    private void OnPhoneSheetCry()
    {
        var pk = _phoneSheetPk;
        if (pk is null || pk.Species == 0) return;
        Haptic();
        var en = EnStrings.specieslist;
        var name = pk.Species < en.Length ? en[pk.Species] : "";
        if (string.IsNullOrWhiteSpace(name)) return;
        _lastCrySlug = "";
        PlayCry(name);
    }

    private async void OnPhoneSheetDepositTapped(object? sender, TappedEventArgs e)
    {
        var pk = _phoneSheetPk;
        if (pk is null) return;
        Haptic();
        await HidePhoneDetailSheetAsync();
        DeselectSlot();

        _session.PendingMove       = pk.Clone();
        _session.PendingFromBank   = false;
        _session.PendingSourceBox  = _boxIndex == -1 ? -2 : _boxIndex;
        _session.PendingSourceSlot = _cursorSlot;
        _session.BankSlideDir      = -1;
        _session.BankFromGame      = true;   // 银行页据此知道自己是从箱子页来的

        if (!await CommitBoxDirtyAsync()) return;
        await Shell.Current.GoToAsync(nameof(BankPage), false);
    }

    // 放生：清空这一格并安全写回存档。只在这里（箱子/队伍详情）提供，银行页没有。
    private async void OnPhoneSheetReleaseTapped(object? sender, TappedEventArgs e)
    {
        if (!await CommitBoxDirtyAsync()) return;
        var pk = _phoneSheetPk;
        if (pk is null || pk.Species == 0) return;
        Haptic();

        var name  = MoveSpeciesName(pk);
        var place = _boxIndex == -1
            ? $"队伍第 {_cursorSlot + 1} 位"
            : $"箱子 {_boxIndex + 1} 第 {_cursorSlot + 1} 格";

        var first = await DisplayAlertAsync("放生确认",
            $"{name} Lv.{pk.CurrentLevel}（{place}）即将放生。\n放生会清空这一格，并立刻写入存档文件。",
            "继续", "取消");
        if (!first) return;

        var second = await DisplayAlertAsync("再次确认",
            $"{name} 放生后无法恢复，确定放生吗？\n若只是清掉神秘礼物导入的非法宝可梦，建议先备份存档。",
            "确认放生", "取消");
        if (!second) return;

        await HidePhoneDetailSheetAsync();
        DeselectSlot();

        var box  = _boxIndex == -1 ? -2 : _boxIndex;
        var slot = _cursorSlot;

        try
        {
            var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
            {
                if (box == -2)
                    s.SetPartySlotAtIndex(s.BlankPKM, slot);
                else
                    s.SetBoxSlotAtIndex(s.BlankPKM, box, slot);
            });

            if (result is SaveWriteResult.NoUri or SaveWriteResult.StaleUnreadable)
                throw new InvalidOperationException(result == SaveWriteResult.NoUri
                    ? "找不到原存档文件位置，请改用「导出」。"
                    : "存档已被游戏更新且无法解析，请回首页重新加载存档后再试。");

            _sav = _session.ActiveSave ?? _sav;
            LoadBox(_boxIndex);

            if (result == SaveWriteResult.MergedIntoLatest)
            {
                // test11 问题7：合并改轻提示，不再弹窗打断
                Toast("已合并到最新存档");
                RefreshCanvasAfterDialog();
            }
        }
        catch (Exception ex)
        {
            // 同上：回滚换了 SaveFile 实例，_sav 要重新指向会话里那份
            _sav = _session.ActiveSave ?? _sav;
            LoadBox(_boxIndex);
            await DisplayAlertAsync("放生失败，存档未改动", ex.Message, "OK");
            RefreshCanvasAfterDialog();
        }
    }
}
