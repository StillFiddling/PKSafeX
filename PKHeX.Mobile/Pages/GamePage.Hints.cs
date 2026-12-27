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
        HintChips.Fill(HintBadges, PageHintSpecs());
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

        // 双屏 1.4：放生二次确认改在下屏用自绘浮层（遮罩 + 面板 + ThActionMenu* 主题 + 自定义列表行），
        // 不再弹原生 DisplayAlert；两步语义与单屏完全一致（继续 → 再次确认）。
        if (Services.BottomScreen.IsRealDual)
        {
            await ReleaseWithDualSheetAsync(pk);
            return;
        }

        var name  = MoveSpeciesName(pk);
        var place = _boxIndex == -1
            ? $"队伍第 {_cursorSlot + 1} 位"
            : $"箱子 {_boxIndex + 1} 第 {_cursorSlot + 1} 格";

        var first = await Controls.ThDialog.ConfirmAsync(this, "放生确认",
            $"{name} Lv.{pk.CurrentLevel}（{place}）即将放生。\n放生会清空这一格，并立刻写入存档文件。",
            "继续", "取消");
        if (!first) return;

        var second = await Controls.ThDialog.ConfirmAsync(this, "再次确认",
            $"{name} 放生后无法恢复，确定放生吗？\n若只是清掉神秘礼物导入的非法宝可梦，建议先备份存档。",
            "确认放生", "取消");
        if (!second) return;

        await HidePhoneDetailSheetAsync();
        DeselectSlot();

        await ApplyReleaseWriteAsync(pk);
    }

    private async Task ReleaseWithDualSheetAsync(PKM pk)
    {
        var prev = BottomScreenState.Payload as BottomDetailModel;
        if (prev is not null) _dualDetailCursor = prev.Cursor;

        var name  = MoveSpeciesName(pk);
        var place = _boxIndex == -1
            ? $"队伍第 {_cursorSlot + 1} 位"
            : $"箱子 {_boxIndex + 1} 第 {_cursorSlot + 1} 格";

        bool first = await ConfirmDualAsync("放生确认",
            $"{name} Lv.{pk.CurrentLevel}（{place}）即将放生。\n放生会清空这一格，并立刻写入存档文件。",
            "继续");
        if (!first)
        {
            PushBottomDetail(pk);
            return;
        }

        bool second = await ConfirmDualAsync("再次确认",
            $"{name} 放生后无法恢复，确定放生吗？\n若只是清掉神秘礼物导入的非法宝可梦，建议先备份存档。",
            "确认放生");
        if (!second)
        {
            PushBottomDetail(pk);
            return;
        }

        await HidePhoneDetailSheetAsync();
        DeselectSlot();
        await ApplyReleaseWriteAsync(pk);
    }

    /// <summary>下屏自绘确认浮层：返回 true = 点了确认行，false = 取消 / B / 点遮罩。</summary>
    private Task<bool> ConfirmDualAsync(string title, string note, string confirmText)
    {
        var tcs = new TaskCompletionSource<bool>();
        BottomScreenState.ToSheet(new BottomSheetModel
        {
            Title = title,
            Note  = note,
            Rows  =
            [
                new BottomSheetRow { Text = confirmText, Tag = "A" },
                new BottomSheetRow { Text = "取消",       Tag = "B" },
            ],
            Cursor = 1,   // 默认停在「取消」那一行（A 执行高亮行）
            OnPick = i => { if (!tcs.Task.IsCompleted) tcs.TrySetResult(i == 0); },
            OnDismiss = () => { if (!tcs.Task.IsCompleted) tcs.TrySetResult(false); },
        });
        return tcs.Task;
    }

    private async Task ApplyReleaseWriteAsync(PKM pk)
    {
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
            await DisplayAlertAsync("放生失败，存档未改动", ex.Message, "确定");
            RefreshCanvasAfterDialog();
        }
    }
}
