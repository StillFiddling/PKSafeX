using PKHeX.Core;
using PKHeX.Mobile.Services;

namespace PKHeX.Mobile.Pages;

// Move-mode logic: grab, cancel, execute, swap to bank.
public partial class GamePage
{
    // ──────────────────────────────────────────────
    //  Move mode
    // ──────────────────────────────────────────────

    private void EnterMoveMode()
    {
        if (_sav is null) return;
        if (_cursorSlot >= _currentBox.Length) return;
        if (_currentBox[_cursorSlot].Species == 0) return;
        _movePk         = _currentBox[_cursorSlot].Clone();
        _moveSourceBox  = _boxIndex == -1 ? -2 : _boxIndex; // -2 = party, -1 = bank (reserved)
        _moveSourceSlot = _cursorSlot;
        _moveMode       = true;
        BoxCanvas.InvalidateSurface();
        PushBottomBox(false);   // 下屏同步画「抓起中」的格子（与主屏同一份状态）
    }

    private void CancelMoveMode()
    {
        _moveMode = false;
        _movePk   = null;
        _session.PendingSourceBox = -1; // release bank reference if cancelled
        BoxCanvas.InvalidateSurface();
        PushBottomBox(false);
    }

    /// <summary>
    /// B / 系统返回：从银行取出的搬运（_moveSourceBox == -1）→ 取消取出并**直接回银行页**（一次按到底）。
    /// 银行源格在落地（A 放进箱子）之前一直没被改动，所以取消等于丢掉手上这份副本，不会丢宝可梦。
    /// 2026-12-06 用户要求与银行页的 B 统一：带宝可梦时按 B 不再只取消、停在原页。
    /// </summary>
    private void CancelBankCarryAndReturnToBank()
    {
        // 银行页是否还在栈下面（从首页 → 银行 → push 箱子页 的形态）。
        // 是就直接 pop 回那一页，别用 "../BankPage"（弹一层再压入一个新的银行页，
        // 中间会露出旧银行页 → 就是那一下"闪一下银行页"）。
        bool bankBeneath = BankIsBeneath();

        CancelMoveMode();
        _session.PendingFromBank     = false;
        _session.PendingSourceSlot   = -1;
        _session.PendingCursorToEmpty = false;   // 取消取出，别再让光标跳到空格
        _ = NavigateBackToBankAsync(bankBeneath);
    }

    /// <summary>栈下面那一页是不是银行页（Shell 的 NavigationStack 取倒数第二页）。</summary>
    private static bool BankIsBeneath()
    {
        try
        {
            var stack = Shell.Current?.Navigation?.NavigationStack;
            return stack is { Count: >= 2 } && stack[stack.Count - 2] is BankPage;
        }
        catch { return false; }
    }

    private async Task NavigateBackToBankAsync(bool popOnly = false)
    {
        if (popOnly)
        {
            try { await Shell.Current.GoToAsync("..", false); }
            catch (Exception ex) { CrashLog.Write("Game:BackToBankPop", ex); }
            return;
        }

        try
        {
            await Shell.Current.GoToAsync($"../{nameof(BankPage)}", false);
        }
        catch (Exception ex)
        {
            // 与银行页 GoToBoxPage 同样的两级降级：先弹一层，再压入银行页
            CrashLog.Write("Game:BackToBank", ex);
            try { await Shell.Current.GoToAsync("..", false); } catch { /* 已在首页 */ }
            try { await Shell.Current.GoToAsync(nameof(BankPage), false); }
            catch (Exception retry) { CrashLog.Write("Game:BackToBankRetry", retry); }
        }
    }

    private bool _moveExecuting;

    private async void ExecuteMove()
    {
        if (_moveExecuting) return;
        if (_movePk is null || _sav is null) return;

        if (_moveSourceBox == -1)
        {
            await ExecuteBankWithdrawAsync();
            return;
        }

        // Box-to-box (or party) swap
        var destPk = _currentBox[_cursorSlot];

        if (_boxIndex == -1)
            _sav.SetPartySlotAtIndex(_movePk, _cursorSlot);
        else
            _sav.SetBoxSlotAtIndex(_movePk, _boxIndex, _cursorSlot);

        if (_moveSourceBox == -2)
            _sav.SetPartySlotAtIndex(destPk, _moveSourceSlot);
        else
            _sav.SetBoxSlotAtIndex(destPk, _moveSourceBox, _moveSourceSlot);

        _boxDirty = true;   // 箱内交换只改内存，落盘交给离开/写盘前的统一 flush

        CancelMoveMode();
        DeselectSlot();
        _previewSpecies = -1;
        LoadBox(_boxIndex);
    }

    // ──────────────────────────────────────────────
    //  从银行取出：确认 → 先写存档 → 再清银行
    // ──────────────────────────────────────────────

    private string MoveSpeciesName(PKM pk)
        => pk.Species > 0 && pk.Species < _strings.specieslist.Length
            ? _strings.specieslist[pk.Species]
            : "?";

    private string MoveNamesOf(IReadOnlyList<int> ids)
        => string.Join("、", ids.Select(id =>
            id > 0 && id < _strings.movelist.Length ? _strings.movelist[id] : $"招式 {id}"));

    /// <summary>
    /// 取出前的确认（1.3.3）：蛋要孵化后传入 / 第一世代不存在的招式要清除后传入。
    /// 「确认」= 按提示处理并继续取出；「取消」= 中止，银行与存档都不动。
    /// </summary>
    private async Task<bool> ConfirmWithdrawConvertAsync(BankService.WithdrawConvertPlan plan, string who)
    {
        var parts = new List<string>();
        if (plan.HatchedEgg)
            parts.Add("这是一颗蛋：官方途径不能传送蛋，确认后会先孵化（昵称变为种类名）再作为普通宝可梦传入。");
        if (plan.ClearedMoves.Count > 0)
            parts.Add($"带有第一世代不存在的招式：{MoveNamesOf(plan.ClearedMoves)}。\n确认后会清除这些招式再传入。");

        var msg = $"{who}\n\n" + string.Join("\n\n", parts) + "\n取消后：宝可梦原样留在银行，不做任何改动。";

        var eggOnly   = plan.HatchedEgg && plan.ClearedMoves.Count == 0;
        var movesOnly = !plan.HatchedEgg && plan.ClearedMoves.Count > 0;
        var title  = eggOnly ? "这是一颗蛋" : movesOnly ? "有时光胶囊无法传回的招式" : "取出前需确认";
        var accept = eggOnly ? "孵化后传入" : movesOnly ? "清除招式后传入" : "按提示处理并传入";

        return await Controls.ThDialog.ConfirmAsync(this, title, msg, accept, "取消");
    }

    private async Task ExecuteBankWithdrawAsync()
    {
        if (!await CommitBoxDirtyAsync()) return;
        var bank = BankService.Instance;
        var pk   = _movePk!;

        // 1) 转换判定（1.3.3：Gen1/2 时光胶囊 / Gen7+ VC 规则 / Gen1-2→Gen3-6 直接拦截；不通过则中止，银行完全不动）
        var plan = BankService.PlanWithdrawConvert(pk, _sav!);
        if (plan.Error is not null)
        {
            await DisplayAlertAsync("无法取出", plan.Error, "确定");
            CancelMoveMode();
            return;
        }
        if (plan.NeedsConfirm &&
            !await ConfirmWithdrawConvertAsync(plan, $"这只宝可梦（{MoveSpeciesName(pk)}）"))
        {
            // 取消：宝可梦仍在银行（内存与磁盘都没动）
            CancelMoveMode();
            LoadBox(_boxIndex);
            return;
        }
        var target = plan.Target!;

        var dest     = _currentBox[_cursorSlot];
        var destName = _boxIndex == -1
            ? $"队伍第 {_cursorSlot + 1} 位"
            : $"箱子 {_boxIndex + 1} 第 {_cursorSlot + 1} 格";

        // 问题3【严重】目标位置已有宝可梦：直接拦下。
        // 旧行为是把被顶出来的那只"换回银行原格"，看起来就是两只调换；
        // 用户定稿改为与存入同一套提示，换位置再放。银行与存档都不动。
        if (dest is not null && dest.Species > 0)
        {
            var empty   = FirstEmptySlotInBox();
            var hint    = _boxIndex == -1 ? "请更换一个位置" : "请更换一个空格";
            await DisplayAlertAsync("这个位置已有宝可梦",
                $"当前位置已有 {MoveSpeciesName(dest)}，{hint}", "好");

            if (empty >= 0 && empty != _cursorSlot)
            {
                _cursorSlot = empty;
                UpdateTopPanel();
                UpdateInfoBar();
                BoxCanvas.InvalidateSurface();
                _secondary.UpdateCursor(_cursorSlot, _selectedSlot, _moveMode, _movePk, _boxIndex);
                Haptic();   // S4：跳格给一次触觉反馈
            }

            RefreshCanvasAfterDialog();
            return;   // 保持取出模式，宝可梦仍在手上、银行未改
        }

        var msg = $"{MoveSpeciesName(pk)} Lv.{pk.CurrentLevel} 将从银行取出，放入{destName}。";

        msg += "\n\n确认后：先写回存档，成功后才清空银行原格。\n取消后：宝可梦原样留在银行，不做任何改动。";

        bool ok = await Controls.ThDialog.ConfirmAsync(this, "确认取出？", msg, "确认取出", "取消", defaultAccept: true);
        if (!ok)
        {
            // 取消：宝可梦仍在银行（内存与磁盘都没动）
            CancelMoveMode();
            LoadBox(_boxIndex);
            return;
        }

        _moveExecuting = true;
        _session.SaveWriteBusy = true;
        bool merged = false;
        bool bankClearFailed = false;
        try
        {
            // 2) 放入目标格，并安全写回：若磁盘存档比内存新（玩家在游戏里又存过），
            //    只把"放入这一格"合并到最新存档，绝不整份覆盖游戏进度。
            // 1.3.3：写盘前回读校验——落盘字节重新解析后，目标格真的出现这只宝可梦才算成功。
            // 箱子按「非空只数 + 1」判定（不按槽位：Gen1/2 重打包会前移）；
            // 队伍按落盘压缩后的真实落点判定（Gen3+ 落点就是目标槽位）。
            var destBox   = _boxIndex;
            var destSlot  = _cursorSlot;
            var boxBefore = destBox >= 0 && _sav is not null ? SaveSyncService.CountBoxOccupied(_sav, destBox) : 0;
            // Gen1/2 写盘后会压缩重排：箱子落点按当前快照先算（用于成功后光标跟随）；
            // 队伍落点在写入回调里按实际存档布局计算（兼顾 stale merge），并同时用于校验和光标跟随。
            int landedSlot = destSlot;
            if (_sav is not null && _sav.Generation is 1 or 2 && destBox >= 0)
            {
                int before = 0;
                for (int i = 0; i < destSlot && i < _sav.BoxSlotCount; i++)
                {
                    if (_sav.GetBoxSlotAtIndex(destBox, i).Species != 0) before++;
                }
                landedSlot = before;
            }
            var result = await SaveSyncService.ApplyAndWriteAsync(_session, s =>
            {
                if (destBox == -1)
                {
                    landedSlot = destSlot;
                    if (s.Generation is 1 or 2)
                    {
                        int before = 0;
                        for (int i = 0; i < destSlot && i < 6; i++)
                        {
                            if (s.GetPartySlotAtIndex(i).Species != 0) before++;
                        }
                        landedSlot = before;
                    }
                    s.SetPartySlotAtIndex(target, destSlot);
                }
                else
                {
                    s.SetBoxSlotAtIndex(target, destBox, destSlot);
                }
            }, s => destBox == -1
                ? s.PartyCount > landedSlot && s.GetPartySlotAtIndex(landedSlot).Species == target.Species
                : SaveSyncService.CountBoxOccupied(s, destBox) == boxBefore + 1);

            if (result is SaveWriteResult.NoUri or SaveWriteResult.StaleUnreadable)
                throw new InvalidOperationException(result == SaveWriteResult.NoUri
                    ? "找不到原存档文件位置，请改用「导出」。"
                    : "存档已被游戏更新且无法解析，请回首页重新加载存档后再试。");

            merged = result == SaveWriteResult.MergedIntoLatest;
            _sav = _session.ActiveSave ?? _sav;
            if (_sav?.Generation is 1 or 2)
                _cursorSlot = landedSlot;

            // 3) 存档已落盘，才处理银行来源槽
            var srcBox  = _session.PendingSourceBox;
            var srcSlot = _session.PendingSourceSlot;
            if (srcBox >= 0)
            {
                if (dest?.Species > 0)
                    bank.Deposit(srcBox, srcSlot, dest, persist: false); // 目标格原来那只换回银行
                else
                    bank.ClearSlot(srcBox, srcSlot, persist: false);

                // 1.1.1 R3：银行这一步失败不能让异常冒到 catch——那里写的是
                // 「箱子没有变化」，而此刻存档其实已经写成功了，是假话。
                if (!await bank.TrySaveAsync())
                {
                    // 内存恢复成「银行还留着这只」，与磁盘保持一致；
                    // 用取出的原始 pk（不是形态转换后的 target），字节才不变。
                    bank.Deposit(srcBox, srcSlot, pk, persist: false);
                    bankClearFailed = true;
                }
            }

            _session.PendingSourceBox  = -1;
            _session.PendingSourceSlot = -1;
            _session.PendingFromBank   = false;
        }
        catch (Exception ex)
        {
            // 内存存档已由 SaveSyncService 回滚，但回滚会换新的 SaveFile 实例，
            // 这里必须把 _sav 重新指向会话里的那份，否则界面会继续画被改脏的旧对象
            _sav = _session.ActiveSave ?? _sav;

            CancelMoveMode();
            LoadBox(_boxIndex);

            await DisplayAlertAsync("取出失败，已回退",
                $"写回存档失败，宝可梦仍留在银行，箱子没有变化。\n\n{ex.Message}", "确定");
            RefreshCanvasAfterDialog();
            return;
        }
        finally
        {
            _moveExecuting = false;
            _session.SaveWriteBusy = false;
        }

        CancelMoveMode();
        DeselectSlot();
        _previewSpecies = -1;
        LoadBox(_boxIndex);

        if (bankClearFailed)
        {
            await DisplayAlertAsync("已取出，但仓库没清理",
                $"宝可梦已写入{destName}，存档写回成功。\n\n"
                + "软件仓库（bank.json）保存失败，银行原格仍留着同一只的副本。"
                + "请到银行页把那一格删掉，避免重复。",
                "确定");
            RefreshCanvasAfterDialog();
            return;
        }

        if (merged)
        {
            // test11 问题7：合并本身是正常兜底，不该用弹窗打断，改成轻提示
            Toast("已合并到最新存档");
            RefreshCanvasAfterDialog();
        }
    }

    /// <summary>本次箱子里第一个空格的下标；没有空格返回 -1。</summary>
    private int FirstEmptySlotInBox()
    {
        for (int i = 0; i < _currentBox.Length; i++)
        {
            var pk = _currentBox[i];
            if (pk is null || pk.Species == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// 弹窗遮罩撤下后补一次重绘：弹窗打开前调用的 LoadBox 重绘会被遮罩盖住，
    /// 遮罩撤走时 Skia 不会自动重画，会留下半截格子的残影。
    /// </summary>
    private void RefreshCanvasAfterDialog()
    {
        BoxCanvas.InvalidateSurface();
        Dispatcher.Dispatch(async () =>
        {
            await Task.Delay(40);
            BoxCanvas.InvalidateSurface();
        });
    }

    private async Task SwapToBank(int dir)
    {
        if (_moveMode && _movePk != null)
        {
            _session.PendingMove     = _movePk;
            _session.PendingFromBank = _moveSourceBox == -1;
            if (!_session.PendingFromBank)
            {
                _session.PendingSourceBox  = _moveSourceBox;
                _session.PendingSourceSlot = _moveSourceSlot;
            }
            _moveMode = false;
            _movePk   = null;
        }

        _session.BankSlideDir = dir;
        if (!await CommitBoxDirtyAsync()) return;
        await Shell.Current.GoToAsync(nameof(BankPage), false);
    }
}
