using System.Text.Json;
using PKHeX.Core;

namespace PKHeX.Mobile.Services;

public class BankService
{
    public const int SlotsPerBox = 30;
    private const string FileName = "bank.json";

    /// <summary>
    /// 全应用唯一实例。银行是全局数据，任何页面都必须用它读写，
    /// 否则各页面各自持有一份快照，整份覆盖写会把别人刚存进去的条目抹掉。
    /// </summary>
    public static BankService Instance { get; } = new();

    private static string FilePath =>
        Path.Combine(FileSystem.AppDataDirectory, FileName);

    private List<BankBox> _boxes;
    public IReadOnlyList<BankBox> Boxes => _boxes;

    public BankService() => _boxes = Load();

    // ── Persistence ───────────────────────────────────────────────
    //
    // 写盘改为「先写 .tmp，备份旧文件为 .bak，再原子替换」，
    // 避免写到一半被杀进程导致 bank.json 截断、整库归零。
    // 所有写操作经同一把锁串行，调用顺序即落盘顺序。

    private static readonly SemaphoreSlim _ioLock = new(1, 1);

    /// <summary>最近一次保存失败的原因；成功时清空。</summary>
    public string? LastError { get; private set; }

#if DEBUG
    /// <summary>仅调试构建生效：强制让下一次保存失败，用来验证存入/取出里的容错分支。</summary>
    public static bool SimulateSaveFailure { get; set; }
#endif

    /// <summary>异步保存；不抛异常，失败只记诊断（普通 UI 操作使用）。</summary>
    public async Task SaveAsync() => await SaveCoreAsync().ConfigureAwait(false);

    /// <summary>
    /// 关键流程（存入/取出）必须用这个：返回是否真的落盘。
    /// 1.1.1 之前这里静默吞异常，调用方以为「银行已保存」，接着去清箱子源格，
    /// 结果宝可梦只活在内存里，重启即消失。
    /// </summary>
    public Task<bool> TrySaveAsync() => SaveCoreAsync();

    private async Task<bool> SaveCoreAsync()
    {
        await _ioLock.WaitAsync().ConfigureAwait(false);
        try
        {
#if DEBUG
            if (SimulateSaveFailure)
                throw new IOException("调试开关：模拟 bank.json 写入失败。");
#endif
            var json = JsonSerializer.Serialize(_boxes);

            var dir = Path.GetDirectoryName(FilePath);
            if (dir is not null) Directory.CreateDirectory(dir);

            var tmp = FilePath + ".tmp";
            await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);

            try
            {
                if (File.Exists(FilePath))
                    File.Copy(FilePath, FilePath + ".bak", overwrite: true);
            }
            catch { /* 备份失败不阻断主流程 */ }

            File.Move(tmp, FilePath, overwrite: true);
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            DiagLog.Add($"bank-save-failed {ex.GetType().Name}: {ex.Message}");
            try { if (File.Exists(FilePath + ".tmp")) File.Delete(FilePath + ".tmp"); } catch { }
            return false;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>即发即忘的保存（普通 UI 操作使用）。</summary>
    public void Save() => _ = SaveAsync();

    // ── Corruption warning ────────────────────────────────────────

    /// <summary>
    /// If bank.json was corrupt on last load, returns the path of the backup file
    /// and resets the flag so the warning is only shown once.
    /// Returns null if no corruption was detected.
    /// </summary>
    public static string? TakeCorruptionWarning()
    {
        var path = _corruptBackupPath;
        _corruptBackupPath = null;
        return path;
    }

    private static string? _corruptBackupPath;

    // ── Persistence ───────────────────────────────────────────────

    private static List<BankBox> Load()
    {
        if (File.Exists(FilePath))
        {
            try
            {
                var json = File.ReadAllText(FilePath);
                var data = JsonSerializer.Deserialize<List<BankBox>>(json);
                if (data is { Count: > 0 }) return data;
            }
            catch
            {
                // 主文件损坏：先把坏文件留档，再尝试用上一次的完整备份恢复，
                // 避免用户看到「银行被清空」。
                try
                {
                    var backupPath = FilePath + ".bak";
                    File.Copy(FilePath, FilePath + ".corrupt", overwrite: true);

                    if (File.Exists(backupPath))
                    {
                        var bakJson = File.ReadAllText(backupPath);
                        var bakData = JsonSerializer.Deserialize<List<BankBox>>(bakJson);
                        if (bakData is { Count: > 0 })
                        {
                            _corruptBackupPath = backupPath;
                            return bakData;
                        }
                    }

                    _corruptBackupPath = FilePath + ".corrupt";
                }
                catch { /* 备份失败 — 仍回退默认箱 */ }
            }
        }

        // 主文件不存在但备份存在：直接用备份恢复
        try
        {
            var backupPath = FilePath + ".bak";
            if (!File.Exists(FilePath) && File.Exists(backupPath))
            {
                var bakJson = File.ReadAllText(backupPath);
                var bakData = JsonSerializer.Deserialize<List<BankBox>>(bakJson);
                if (bakData is { Count: > 0 })
                {
                    _corruptBackupPath = backupPath;
                    return bakData;
                }
            }
        }
        catch { }

        return DefaultBoxes();
    }

    private static List<BankBox> DefaultBoxes()
        => Enumerable.Range(0, 5).Select(i => new BankBox { Name = $"Bank {i + 1}" }).ToList();

    // ── Box data ──────────────────────────────────────────────────

    /// <summary>Deserialise one bank box into PKM? array for rendering.</summary>
    public PKM?[] GetBoxData(int box)
    {
        var result = new PKM?[SlotsPerBox];
        if (box >= _boxes.Count) return result;
        var slots = _boxes[box].Slots;
        for (int i = 0; i < Math.Min(slots.Count, SlotsPerBox); i++)
            result[i] = slots[i]?.ToPKM();
        return result;
    }

    // ── Deposit / withdraw ────────────────────────────────────────

    /// <param name="persist">false 时不自动落盘，由调用方 await <see cref="SaveAsync"/> 统一提交。</param>
    public void Deposit(int box, int slot, PKM pk, bool persist = true)
    {
        EnsureBox(box);
        EnsureSlots(_boxes[box]);
        _boxes[box].Slots[slot] = BankSlot.FromPKM(pk);
        AutoExpand();
        if (persist) Save();
    }

    public void ClearSlot(int box, int slot, bool persist = true)
    {
        if (box >= _boxes.Count) return;
        EnsureSlots(_boxes[box]);
        _boxes[box].Slots[slot] = null;
        if (persist) Save();
    }

    public BankSlot? GetSlot(int box, int slot)
    {
        if (box >= _boxes.Count) return null;
        EnsureSlots(_boxes[box]);
        return slot < _boxes[box].Slots.Count ? _boxes[box].Slots[slot] : null;
    }

    /// <summary>Returns index of the first empty slot in the box (0 if box is full).</summary>
    public int FindFirstEmpty(int box)
    {
        if (box >= _boxes.Count) return 0;
        EnsureSlots(_boxes[box]);
        var idx = _boxes[box].Slots.FindIndex(s => s == null);
        return idx < 0 ? 0 : idx;
    }

    // ── Box management ────────────────────────────────────────────

    /// <param name="persist">false 时不立刻落盘，由调用方统一提交（整箱存入新建空箱用）。</param>
    /// <returns>新箱在列表中的索引。</returns>
    public int CreateBox(string name, bool persist = true)
    {
        _boxes.Add(new BankBox { Name = name });
        if (persist) Save();
        return _boxes.Count - 1;
    }

    public void RenameBox(int box, string name)
    {
        if (box >= _boxes.Count) return;
        _boxes[box].Name = name;
        Save();
    }

    public bool IsBoxEmpty(int box)
    {
        if (box >= _boxes.Count) return true;
        EnsureSlots(_boxes[box]);
        return _boxes[box].Slots.All(s => s == null);
    }

    /// <summary>第一个整箱为空的银行箱；没有则返回 -1（整箱存入找落点用）。</summary>
    public int FindFirstEmptyBox()
    {
        for (int i = 0; i < _boxes.Count; i++)
            if (IsBoxEmpty(i)) return i;
        return -1;
    }

    /// <summary>移除最后一个箱子（整箱存入失败时回滚新建出来的那个箱）。</summary>
    public void RemoveLastBox(bool persist = true)
    {
        if (_boxes.Count <= 1) return;
        _boxes.RemoveAt(_boxes.Count - 1);
        if (persist) Save();
    }

    public void RemoveBox(int box)
    {
        if (box >= _boxes.Count || _boxes.Count <= 1) return;
        _boxes.RemoveAt(box);
        Save();
    }

    // ── Helpers ───────────────────────────────────────────────────

    private void EnsureBox(int box)
    {
        while (_boxes.Count <= box)
            _boxes.Add(new BankBox { Name = $"Bank {_boxes.Count + 1}" });
    }

    private static void EnsureSlots(BankBox box)
    {
        while (box.Slots.Count < SlotsPerBox)
            box.Slots.Add(null);
    }

    private void AutoExpand()
    {
        var last = _boxes[^1];
        EnsureSlots(last);
        if (last.Slots.All(s => s != null))
            _boxes.Add(new BankBox { Name = $"Bank {_boxes.Count + 1}" });
    }

    // ── 取出转换判定（1.3.3）──────────────────────────────────────
    //
    // Gen1/2 的规则：
    //   · 传回 Gen1/2：同形态直接放；跨代一律按「时光胶囊」（PKHeX ConvertToType：PK1 ↔ PK2）。
    //   · 传 Gen3～6：官方没有通道 → 直接拒绝。
    //   · 传 Gen7 及以上：按官方 VC 传送规则（PKHeX ConvertToPK7 路线，字段会按规则重算）。
    //   · 需要用户确认的：蛋（官方不能传蛋 → 确认后孵化再传）、被转换器清掉的招式（如 Gen2 招 → Gen1）。
    //   · 其它 IsConvertibleToFormat == false 的跨代（含 PK4→SAV3 这类会让 PKHeX 转换器死循环的路径）也一律拒绝。

    /// <summary>取出到当前存档前的转换判定结果。调用方负责把 Error / 确认文案弹给用户。</summary>
    public sealed class WithdrawConvertPlan
    {
        /// <summary>可直接写入存档的目标形态；NeedsConfirm 时是「用户确认后使用」的结果。</summary>
        public PKM? Target { get; init; }
        /// <summary>非空 = 不允许取出，文案原样展示。</summary>
        public string? Error { get; init; }
        /// <summary>需确认：这是蛋，将孵化后传入（昵称变为种类名）。</summary>
        public bool HatchedEgg { get; init; }
        /// <summary>需确认：这些招式第一世代不存在，会被清除后再传入。</summary>
        public IReadOnlyList<int> ClearedMoves { get; init; } = [];
        public bool NeedsConfirm => HatchedEgg || ClearedMoves.Count > 0;
    }

    public static WithdrawConvertPlan PlanWithdrawConvert(PKM pk, SaveFile sav)
    {
        if (pk.GetType() == sav.PKMType)
            return new WithdrawConvertPlan { Target = pk };

        var gen = sav.Generation;

        // 官方无路径：Gen1/2 只能经 VC 传送到 Gen7 及以上，进不了 Gen3～6
        if (pk.Format <= 2 && gen is >= 3 and <= 6)
            return new WithdrawConvertPlan
            {
                Error = "第一、第二世代的宝可梦没有官方途径传入第三～第六世代，无法取出。\n银行未做任何改动。",
            };

        // 非官方转移路径（倒代等）一律拒绝；也避免 PKHeX 转换器对 →PK3 死循环
        if (!EntityConverter.IsConvertibleToFormat(pk, gen))
            return new WithdrawConvertPlan
            {
                Error = $"这只宝可梦（{pk.GetType().Name}）不符合官方转移路径，无法传送到当前游戏（{sav.PKMType.Name}）。\n银行未做任何改动。",
            };

        PKM? converted;
        try { converted = EntityConverter.ConvertToType(pk, sav.PKMType, out _); }
        catch { converted = null; }
        if (converted is null)
            return new WithdrawConvertPlan
            {
                Error = $"这只宝可梦（{pk.GetType().Name}）无法传送到当前游戏（{sav.PKMType.Name}）。\n银行未做任何改动。",
            };

        // 转换前后招式对比：被转换器清掉的招式（PK2→PK1 时 Gen1 不存在的招式会被清并前移）
        var before = MovesOf(pk);
        var after  = MovesOf(converted);
        var cleared = new List<int>();
        foreach (var m in before)
        {
            if (m == 0 || cleared.Contains(m) || after.Contains(m))
                continue;
            cleared.Add(m);
        }

        return new WithdrawConvertPlan
        {
            Target       = converted,
            HatchedEgg   = pk.IsEgg,
            ClearedMoves = cleared,
        };
    }

    private static int[] MovesOf(PKM pk) => [pk.Move1, pk.Move2, pk.Move3, pk.Move4];
}

// ── Data model ─────────────────────────────────────────────────────

public class BankBox
{
    public string Name { get; set; } = "";
    public List<BankSlot?> Slots { get; set; } = [];
}

public class BankSlot
{
    public byte[]  Data        { get; set; } = [];
    public string  TypeExt     { get; set; } = "pk9"; // e.g. "pk9", "pa8", "pb7"
    public int     Species     { get; set; }
    public int     Level       { get; set; }
    public bool    IsShiny     { get; set; }
    public string  Nickname    { get; set; } = "";
    /// <summary>UTC timestamp when this slot was deposited (ISO 8601). Null for legacy entries.</summary>
    public string? DepositedAt { get; set; }

    public static BankSlot FromPKM(PKM pk) => new()
    {
        Data        = StoredData(pk),
        TypeExt     = pk.GetType().Name.ToLower(),
        Species     = pk.Species,
        Level       = pk.CurrentLevel,
        IsShiny     = pk.IsShiny,
        Nickname    = pk.Nickname,
        DepositedAt = DateTime.UtcNow.ToString("o"),
    };

    /// <summary>
    /// 1.3.3 起：Gen1/2 存「单格列表格式」（PK1 → PokeList1.WrapSingle 59/69 字节，PK2 → PokeList2.WrapSingle 63/73 字节）。
    /// 1.3.1 及之前直接存了内存实体 pk.Data（44/48 字节），它不是 PKHeX 认得的实体文件格式，
    /// 读回时 FileUtil.TryGetPKM 永远失败 → 银行格显示为空、取不出（Gen1/2 专属缺陷）。
    /// 其它世代保持原样。
    /// </summary>
    private static byte[] StoredData(PKM pk) => pk switch
    {
        PK1 p1 => PokeList1.WrapSingle(p1),
        PK2 p2 => PokeList2.WrapSingle(p2),
        _      => pk.Data.ToArray(),
    };

    public PKM? ToPKM()
    {
        try
        {
            if (FileUtil.TryGetPKM(Data.AsMemory(), out var pk, ("." + TypeExt).AsSpan()) && pk is not null)
                return pk;
        }
        catch { /* fall through to legacy */ }

        return LegacyFromData();
    }

    /// <summary>
    /// 兼容 1.3.1 及之前存入的 Gen1/2 旧记录：Data 是 44/48 字节裸实体，里面没有昵称/初训家字节
    /// （昵称当时另存进了 <see cref="Nickname"/>）。能还原种类/等级/招式/个体/EX​P 等，昵称用 Nickname 补，
    /// 初训家（OT）当时就没存，补不回来。Japanese 标记也没存，只能按昵称是否含非 ASCII 推断。
    /// </summary>
    private PKM? LegacyFromData()
    {
        var jp = IsLikelyJapanese(Nickname);
        if (TypeExt == "pk1" && Data.Length == 44)
        {
            var p = new PK1(Data.ToArray(), jp);
            if (!string.IsNullOrEmpty(Nickname)) p.Nickname = Nickname;
            return p;
        }
        if (TypeExt == "pk2" && Data.Length == 48)
        {
            var p = new PK2(Data.ToArray(), jp);
            if (!string.IsNullOrEmpty(Nickname)) p.Nickname = Nickname;
            return p;
        }
        return null;
    }

    private static bool IsLikelyJapanese(string nickname)
    {
        foreach (var c in nickname)
        {
            if (c > 0x7F) return true;
        }
        return false;
    }
}

/// <summary>银行数据没能落盘。调用方据此走「银行侧失败」的处理分支，不要把宝可梦从箱子里清掉。</summary>
public class BankSaveFailedException : Exception
{
    public BankSaveFailedException(string? message) : base(message ?? "银行数据写入失败") { }
}
