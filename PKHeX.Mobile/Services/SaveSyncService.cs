using System.Security.Cryptography;
using System.Threading.Tasks;
using PKHeX.Core;

namespace PKHeX.Mobile.Services;

public enum SaveWriteResult
{
    /// <summary>磁盘上的存档与内存基线一致，已直接写回内存版本。</summary>
    Written,

    /// <summary>磁盘上的存档已被游戏/其它程序更新，已把本次改动合并到最新副本后写回。</summary>
    MergedIntoLatest,

    /// <summary>磁盘上的存档已更新且无法解析，未做任何写入（需用户重新加载）。</summary>
    StaleUnreadable,

    /// <summary>没有可用的文件 URI。</summary>
    NoUri,
}

/// <summary>
/// 存档读写同步。核心原则：<b>绝不把内存里的旧快照整份覆盖到已被游戏更新过的文件上</b>。
///
/// 典型场景：软件加载存档 → 玩家进游戏继续玩并保存 → 回软件操作（存入/取出银行、编辑）
/// → 若直接 Write() 内存快照，玩家在游戏里的进度会被整段覆盖。
///
/// 这里的做法：写回前先读磁盘当前内容并比对指纹；
/// 若发现文件已变，则把「本次改动」重新应用到磁盘最新副本上，再写回。
/// </summary>
public static class SaveSyncService
{
    /// <summary>计算存档内容指纹（SHA-256 十六进制）。</summary>
    public static string Fingerprint(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data));

    /// <summary>
    /// 内容指纹：把存档对象重新序列化（含重算校验）后取哈希。
    /// test11 问题7：比「文件原始字节」更稳——不受容器包装（.dsv 等）或 provider
    /// 写入方式影响，语义就是「存档内容有没有被改过」。
    /// </summary>
    public static string ContentFingerprint(SaveFile sav)
        => Fingerprint(sav.Write().ToArray());

    /// <summary>
    /// 磁盘内容是否仍等于基线。优先按内容比对（解析磁盘字节后重新序列化），
    /// 磁盘解析失败时才退回原始字节比对（此时后续 merge 也会判 StaleUnreadable）。
    /// </summary>
    public static bool MatchesBaseline(byte[] disk, string baseline)
    {
        var copy = disk.ToArray();   // TryGetSaveFile 可能原地解密，必须拷贝
        if (SaveUtil.TryGetSaveFile(copy, out var diskSav) && diskSav is not null)
            return ContentFingerprint(diskSav) == baseline;

        return Fingerprint(disk) == baseline;
    }

    /// <summary>读取磁盘上当前的存档内容；不可读时返回 null。</summary>
    public static async Task<byte[]?> ReadDiskBytesAsync(SessionState session)
    {
        if (string.IsNullOrEmpty(session.ActiveSaveFileUri)) return null;
        try
        {
            return await new FileService().ReadBackAsync(session.ActiveSaveFileUri);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>磁盘文件是否已被外部（游戏/其它工具）改写过。</summary>
    public static async Task<bool> IsStaleAsync(SessionState session)
    {
        if (string.IsNullOrEmpty(session.ActiveSaveFingerprint)) return false;
        var disk = await ReadDiskBytesAsync(session);
        return disk is not null && !MatchesBaseline(disk, session.ActiveSaveFingerprint);
    }

    /// <summary>
    /// 应用一处改动并安全写回。
    /// <paramref name="applyDelta"/> 会先在内存存档上执行一次（保证界面立即可见），
    /// 若检测到磁盘已被更新，同一个操作会再应用到磁盘最新副本上，然后写回文件。
    /// <paramref name="verify"/>（1.3.3，可选）：写盘前把待写字节重新解析回来，核对本次改动是否真的写进了字节里；
    /// 返回 false 视为写盘失败（抛错 → 走下面的事务回滚），不再把被序列化吞掉的改动当成功。
    /// </summary>
    public static async Task<SaveWriteResult> ApplyAndWriteAsync(
        SessionState session,
        Action<SaveFile> applyDelta,
        Func<SaveFile, bool>? verify = null)
    {
        var sav = session.ActiveSave;
        if (sav is null) return SaveWriteResult.NoUri;
        if (string.IsNullOrEmpty(session.ActiveSaveFileUri)) return SaveWriteResult.NoUri;

        // 事务快照：applyDelta 会先把内存存档改掉（界面立即生效），
        // 之后任何一步失败都必须把内存还原，否则界面与磁盘长期不一致，
        // 而且下一次成功写回会把这份「脏」结果整份落盘，造成真实丢档。
        var baselineFingerprint = session.ActiveSaveFingerprint;
        var snapshot = sav.Write().ToArray();

        try
        {
            applyDelta(sav);

            var disk = await ReadDiskBytesAsync(session);
            bool stale = disk is not null
                         && session.ActiveSaveFingerprint.Length > 0
                         && !MatchesBaseline(disk, session.ActiveSaveFingerprint);

            // P4 诊断：把判定依据的前 8 位记下来，再遇到疑难时可以直接对照
            try
            {
                DiagLog.Add($"save-write uri={session.ActiveSaveFileName} size={(disk?.Length ?? -1)} " +
                            $"disk={(disk is null ? "null" : Fingerprint(disk)[..8])} " +
                            $"base={(session.ActiveSaveFingerprint.Length > 0 ? session.ActiveSaveFingerprint[..8] : "empty")} " +
                            $"stale={stale} at={DateTime.Now:HH:mm:ss}");
            }
            catch { /* 诊断失败不影响写入 */ }

            if (!stale)
            {
                var bytes = sav.Write().ToArray();
                EnsureVerified(bytes, verify);
                if (disk is not null)
                    await Task.Run(() => SaveBackupService.Backup(session.ActiveSaveFileUri, session.ActiveSaveFileName, disk));
                await new FileService().WriteBackAsync(bytes, session.ActiveSaveFileUri);
                RefreshGen12Layout(sav);
                session.ActiveSaveFingerprint = ContentFingerprint(sav);
                return SaveWriteResult.Written;
            }

            // 磁盘已被更新：在最新副本上重放同一处改动，绝不覆盖游戏进度
            var copy = disk!.ToArray();
            if (!SaveUtil.TryGetSaveFile(copy, out var latest) || latest is null)
            {
                // 这条是「正常返回」而不是异常，但内存已经被 applyDelta 改脏了，
                // 必须同样还原，否则回到页面看到的是没落盘的改动。
                RestoreFromSnapshot(session, snapshot, baselineFingerprint);
                return SaveWriteResult.StaleUnreadable;
            }

            ApplyLanguageDetection(latest, session.ActiveSaveFileName, session.ActiveSaveFileUri);
            applyDelta(latest);
            var merged = latest.Write().ToArray();
            EnsureVerified(merged, verify);
            await Task.Run(() => SaveBackupService.Backup(session.ActiveSaveFileUri, session.ActiveSaveFileName, copy));
            await new FileService().WriteBackAsync(merged, session.ActiveSaveFileUri);

            RefreshGen12Layout(latest);
            session.ActiveSave           = latest;
            session.ActiveSaveFingerprint = ContentFingerprint(latest);
            return SaveWriteResult.MergedIntoLatest;
        }
        catch
        {
            RestoreFromSnapshot(session, snapshot, baselineFingerprint);
            throw;
        }
    }

    /// <summary>
    /// 写盘前回读校验（1.3.3）：把即将落盘的字节重新解析成存档，用调用方给的谓词确认「本次改动真的写进了字节」。
    /// 解析失败或谓词为假都抛错，由 <see cref="ApplyAndWriteAsync"/> 的 catch 做事务回滚，调用方按写盘失败处理。
    /// </summary>
    private static void EnsureVerified(byte[] bytes, Func<SaveFile, bool>? verify)
    {
        if (verify is null)
            return;
        if (!SaveUtil.TryGetSaveFile(bytes.ToArray(), out var parsed) || parsed is null || !verify(parsed))
            throw new InvalidOperationException("写盘校验未通过：本次改动没有真正写进存档文件（宝可梦仍在原处，银行未做改动）。");
    }

    /// <summary>
    /// Gen1/2 写盘后把内存槽位重新对齐到压缩后的磁盘布局（PKSafeX 1.3.3）。
    /// 只重载箱子/队伍/寄养缓存，不改存档字节；Gen3+ 不做任何处理。
    /// </summary>
    public static void RefreshGen12Layout(SaveFile sav)
    {
        switch (sav)
        {
            case SAV1 s1: s1.ReloadFromData(); break;
            case SAV2 s2: s2.ReloadFromData(); break;
        }
    }

    /// <summary>
    /// 补做存档语言识别 + 版本细分：应用解析存档时只传了字节没有传文件名，
    /// Gen1/2 国际版 SAV1/SAV2.Language 会一直停在 0。这里补上文件名，
    /// 语言沿用核心规则，版本改用 <see cref="SaveVersionResolver"/> 统一判定
    /// （初/二/三代合并版本按数据优先 + 多语言文件名关键词细分，1.4.0）。
    /// </summary>
    public static void ApplyLanguageDetection(SaveFile sav, string? fileName, string? fileUri = null)
    {
        if (sav.Generation > 3)
            return;
        if (!string.IsNullOrWhiteSpace(fileName))
            sav.Metadata.SetExtraInfo(fileName);
        SaveVersionResolver.Apply(sav, fileName, fileUri);
    }

    /// <summary>Gen1/2 单只实体内容键（含 Data 与昵称/初训家原始字节），用于校验清格前后内容。</summary>
    public static string EntityKey(PKM pk)
        => pk.Species == 0
            ? string.Empty
            : $"{pk.Species}|{(pk.IsEgg ? 1 : 0)}|{Convert.ToHexString(pk.Data)}|{Convert.ToHexString(pk.NicknameTrash)}|{Convert.ToHexString(pk.OriginalTrainerTrash)}";

    /// <summary>按槽位顺序返回箱内每格内容键，空槽为空串。</summary>
    public static string[] GetBoxSlotKeys(SaveFile sav, int box)
    {
        if (box < 0 || box >= sav.BoxCount)
            return [];
        int slots = sav.BoxSlotCount;
        var keys = new string[slots];
        for (int i = 0; i < slots; i++)
            keys[i] = EntityKey(sav.GetBoxSlotAtIndex(box, i));
        return keys;
    }

    /// <summary>按槽位顺序返回队伍每格内容键，空槽为空串。</summary>
    public static string[] GetPartySlotKeys(SaveFile sav)
    {
        const int maxParty = 6;
        var keys = new string[maxParty];
        for (int i = 0; i < maxParty; i++)
            keys[i] = EntityKey(sav.GetPartySlotAtIndex(i));
        return keys;
    }

    /// <summary>把每格键里非空项按顺序提取为列表（Gen1/2 写盘后会压缩前移）。</summary>
    public static List<string> CompactKeys(string[] slotKeys)
    {
        var list = new List<string>(slotKeys.Length);
        foreach (var key in slotKeys)
        {
            if (key.Length > 0)
                list.Add(key);
        }
        return list;
    }

    /// <summary>两个内容列表是否完全相同（顺序敏感）。</summary>
    public static bool KeysEqual(List<string> a, List<string> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 统计某个箱子里非空宝可梦的只数（1.3.3 写盘校验用）。
    /// 不依赖具体槽位：Gen1/2 重打包时非空项会前移，校验只数才可靠。
    /// </summary>
    public static int CountBoxOccupied(SaveFile sav, int box)
    {
        if (box < 0 || box >= sav.BoxCount)
            return 0;
        int n = 0;
        int slots = sav.BoxSlotCount;
        for (int i = 0; i < slots; i++)
        {
            if (sav.GetBoxSlotAtIndex(box, i).Species != 0)
                n++;
        }
        return n;
    }

    /// <summary>
    /// 把内存存档还原到事务开始前的状态（失败时用）。
    /// 快照本身就是 <see cref="SaveFile.Write"/> 的输出，必然可重新解析；
    /// 万一解析失败，至少把指纹复位回基线，避免下一轮比对把脏内存当成有效基线。
    /// </summary>
    private static void RestoreFromSnapshot(SessionState session, byte[] snapshot, string baselineFingerprint)
    {
        try
        {
            var copy = snapshot.ToArray();
            if (SaveUtil.TryGetSaveFile(copy, out var restored) && restored is not null)
            {
                ApplyLanguageDetection(restored, session.ActiveSaveFileName, session.ActiveSaveFileUri);
                session.ActiveSave = restored;
            }
        }
        catch { /* 解析失败就保持原对象，仅复位指纹 */ }

        session.ActiveSaveFingerprint = baselineFingerprint;
    }

    /// <summary>
    /// 强制把内存存档整份写回（用户明确选择覆盖时使用）。
    /// </summary>
    public static async Task ForceWriteAsync(SessionState session)
    {
        var sav = session.ActiveSave;
        if (sav is null || string.IsNullOrEmpty(session.ActiveSaveFileUri)) return;

        var bytes = sav.Write().ToArray();
        var disk = await ReadDiskBytesAsync(session);
        if (disk is not null)
            await Task.Run(() => SaveBackupService.Backup(session.ActiveSaveFileUri, session.ActiveSaveFileName, disk));
        await new FileService().WriteBackAsync(bytes, session.ActiveSaveFileUri);
        session.ActiveSaveFingerprint = ContentFingerprint(sav);
    }

    /// <summary>
    /// 从磁盘重新加载存档（放弃软件内的未保存改动）。
    /// 成功返回 true，并把 <paramref name="session"/>.ActiveSave 换成最新解析结果。
    /// </summary>
    public static async Task<bool> ReloadFromDiskAsync(SessionState session)
    {
        var disk = await ReadDiskBytesAsync(session);
        if (disk is null) return false;

        var copy = disk.ToArray();
        if (!SaveUtil.TryGetSaveFile(copy, out var latest) || latest is null)
            return false;

        ApplyLanguageDetection(latest, session.ActiveSaveFileName, session.ActiveSaveFileUri);
        session.ActiveSave            = latest;
        session.ActiveSaveFingerprint = ContentFingerprint(latest);
        return true;
    }

    /// <summary>
    /// 加载存档时调用，记录基线指纹。
    /// test11 问题7：基线改用「内容指纹」，且必须传入<b>真正用于这次载入</b>的那个 sav 对象
    /// （即内存里正在编辑的那一份），否则又会退化成「拿旧字节当基线」的老问题。
    /// </summary>
    public static void CaptureBaseline(SessionState session, SaveFile sav)
    {
        session.ActiveSaveFingerprint = ContentFingerprint(sav);
    }
}

