using PKHeX.Core;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 统一的字符串表：界面与数据默认走简体中文（PKHeX.Core 自带 zh-Hans 全量表），
/// 需要英文名的场景（叫声/立绘 slug）单独走 <see cref="English"/>。
/// </summary>
public static class GameLang
{
    public static readonly GameStrings English = GameInfo.GetStrings("en");

    public static readonly GameStrings Strings = LoadChinese();

    private static GameStrings LoadChinese()
    {
        foreach (var lang in new[] { "zh-Hans", "zh", "en" })
        {
            try
            {
                var s = GameInfo.GetStrings(lang);
                if (s is not null) return s;
            }
            catch { /* 该语言表不可用时继续尝试下一个 */ }
        }
        return English;
    }

    /// <summary>
    /// 按宝可梦所属世代取携带道具名；Gen1-3 使用本代原始编号表，Gen4+ 使用全局表。
    /// </summary>
    public static string GetItemName(PKM pk) => GetItemName(pk.Context, pk.Version, pk.HeldItem);

    /// <summary>
    /// 按存档/实体世代取道具名，用于背包、详情等直接持有本代原始编号的场景。
    /// </summary>
    public static string GetItemName(EntityContext context, GameVersion version, int itemId)
    {
        if (itemId <= 0) return "无";
        var names = Strings.GetItemStrings(context, version);
        return (uint)itemId < (uint)names.Length && !string.IsNullOrWhiteSpace(names[itemId])
            ? names[itemId] : $"#{itemId}";
    }

    /// <summary>
    /// Gen1/2 个人表属性编号含有 Bird/未使用槽位，需要转换到通用属性表下标。
    /// </summary>
    public static int GetTypeIndex(PKM pk, int rawType)
        => GetTypeIndex(pk.Generation, rawType);

    /// <summary>按世代转换原始属性编号（图鉴等没有 PKM 实例、只有存档世代的场景）。</summary>
    public static int GetTypeIndex(byte generation, int rawType)
        => (int)((MoveType)rawType).GetMoveTypeGeneration(generation);

    /// <summary>
    /// 性格显示名：Gen1/2 没有性格机制（Nature 恒为 0），不能显示成「勤奋」。
    /// </summary>
    public static string GetNatureName(PKM pk, string[] natures)
        => pk.Format <= 2 ? "—"
            : (uint)(int)pk.Nature < (uint)natures.Length ? natures[(int)pk.Nature] : "";
}
