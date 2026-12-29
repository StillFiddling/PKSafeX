using System;
using PKHeX.Core;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 存档版本解析（1.4.0）：统一「扫描首页列表」与「打开/切换存档」两处的版本判定。
///
/// 背景（用户反馈红蓝宝石首页图标全是 RS、盒子里能区分但日版不行，顺带初代/二代同类问题）：
/// 1) 首页扫描阶段不做文件名判定，初/二/三代合并版本（RB/GS/RS/FRLG）一律无图标、显示合并徽标；
/// 2) PKHeX 的文件名推断把关键词语言和存档语言绑死，英文命名的日版/韩版存档会被判无效回退；
/// 3) PKHeX 关键词表缺英文 green，英文命名的日版绿版识别不了；
/// 4) 三代 RS/FRLG 可以按队伍+箱内 PK3 的来源版本多数投票判定，不依赖文件名和语言。
///
/// 判定顺序：数据本身可定的（类型/语言/黄版/水晶/宝石类型）→ 三代 PK3 来源多数投票 →
/// 文件名关键词（多语言合并、不受文件名语言限制，只在已定大组内二选一）→ 保留合并版本。
/// 初代红/蓝（国际）与二代金/银的存档字节里没有版本号，PK1/PK2 也不记录来源版本，
/// 这两组只能靠文件名（或后续手动兜底）区分。
/// </summary>
public static class SaveVersionResolver
{
    /// <summary>存档是否为日版结构（初/二/三代按结构判断）。</summary>
    public static bool IsJapanese(SaveFile sav)
        => sav is ILangDeviantSave d ? d.Japanese : sav.Language == (int)LanguageID.Japanese;

    /// <summary>纯解析（扫描阶段用）：返回用于展示/图标的版本，不改 sav。手动覆盖优先级最高。</summary>
    public static GameVersion Resolve(SaveFile sav, string? fileName, string? fileUri = null)
    {
        var baseVersion = sav.Version;
        if (TryGetValidOverride(sav, fileUri, baseVersion, out var manual))
            return manual;
        return ResolveWithBase(sav, fileName, baseVersion);
    }

    /// <summary>忽略手动覆盖，按存档数据 + 文件名重新自动判定（「恢复自动识别」用）。</summary>
    public static GameVersion ResolveAuto(SaveFile sav, string? fileName)
        => ResolveWithBase(sav, fileName, sav.Version);

    /// <summary>
    /// 打开/切换存档时应用：语言沿用核心规则补齐，版本按本类重新判定并写回 sav.Version（不改存档字节）。
    /// 手动覆盖优先于数据投票和文件名规则。
    /// </summary>
    public static void Apply(SaveFile sav, string? fileName, string? fileUri = null)
    {
        if (sav.Generation > 3)
            return;
        // 先记下数据本身判定的基础版本（黄版/水晶/宝石类型），避免核心文件名推断把它覆盖掉
        var baseVersion = sav.Version;
        // 语言仍走核心规则（初/二代需要文件名补语言；日版/韩版以存档结构为准）
        SaveLanguage.TryRevise(sav);

        var resolved = TryGetValidOverride(sav, fileUri, baseVersion, out var manual)
            ? manual
            : ResolveWithBase(sav, fileName, baseVersion);
        SetVersion(sav, resolved);
    }

    /// <summary>把手动选择或自动判定得到的版本写进正在编辑的 sav（不回写存档字节）。</summary>
    public static void SetVersion(SaveFile sav, GameVersion resolved)
    {
        if (resolved == sav.Version)
            return;

        if (sav is SAV3FRLG frlg && resolved is GameVersion.FR or GameVersion.LG)
            frlg.ResetPersonal(resolved); // 同时切个人表并写 Version
        else
            sav.Version = resolved;
    }

    private static bool TryGetValidOverride(SaveFile sav, string? fileUri, GameVersion baseVersion, out GameVersion manual)
    {
        manual = default;
        if (string.IsNullOrWhiteSpace(fileUri) || !SaveVersionOverrideStore.TryGet(fileUri, out var ov))
            return false;
        if (!IsOverrideValid(sav, ov, baseVersion))
            return false;
        manual = ov;
        return true;
    }

    private static bool IsOverrideValid(SaveFile sav, GameVersion ov, GameVersion baseVersion)
    {
        switch (sav)
        {
            case SAV1:
                if (baseVersion == GameVersion.YW)
                    return false;
                if (ov == GameVersion.RD || ov == GameVersion.GN)
                    return true;
                return ov == GameVersion.BU && IsJapanese(sav);
            case SAV2:
                if (baseVersion == GameVersion.C)
                    return false;
                return ov is GameVersion.GD or GameVersion.SI;
            case SAV3RS:
                return ov is GameVersion.R or GameVersion.S;
            case SAV3FRLG:
                return ov is GameVersion.FR or GameVersion.LG;
            default:
                return false;
        }
    }

    /// <summary>某张存档卡片是否可手动选版本，以及可选的版本（仅初/二/三代同结构组）。</summary>
    public static IReadOnlyList<GameVersion> GetManualOptions(SaveEntry entry)
        => GetManualOptions(entry.Version, entry.Generation, entry.Japanese);

    public static IReadOnlyList<GameVersion> GetManualOptions(GameVersion current, int generation, bool japanese)
    {
        switch (generation)
        {
            case 1:
                if (current == GameVersion.YW)
                    return [];
                if (current is GameVersion.RD or GameVersion.GN or GameVersion.BU or GameVersion.RB)
                    return japanese ? [GameVersion.RD, GameVersion.BU, GameVersion.GN] : [GameVersion.RD, GameVersion.GN];
                return [];
            case 2:
                if (current == GameVersion.C)
                    return [];
                if (current is GameVersion.GD or GameVersion.SI or GameVersion.GS)
                    return [GameVersion.GD, GameVersion.SI];
                return [];
            case 3:
                if (current is GameVersion.R or GameVersion.S or GameVersion.RS)
                    return [GameVersion.R, GameVersion.S];
                if (current is GameVersion.FR or GameVersion.LG or GameVersion.FRLG)
                    return [GameVersion.FR, GameVersion.LG];
                return [];
            default:
                return [];
        }
    }

    /// <summary>该存档条目是否存在有效的持久化手动覆盖（用于卡片「手动」标记/选择浮层）。</summary>
    public static bool IsManualVersion(SaveEntry entry)
        => TryGetValidOverrideForEntry(entry, out _);

    /// <summary>按条目信息（代际/结构语言/当前版本组）校验持久化覆盖是否仍然适用，避免文件被替换后沿用旧选择。</summary>
    public static bool TryGetValidOverrideForEntry(SaveEntry entry, out GameVersion manual)
    {
        manual = default;
        if (!SaveVersionOverrideStore.TryGet(entry.FileUri, out var ov))
            return false;

        bool ok = entry.Generation switch
        {
            1 => entry.Version is not GameVersion.YW
                 && ((ov == GameVersion.RD) || (ov == GameVersion.GN) || ((ov == GameVersion.BU) && entry.Japanese)),
            2 => entry.Version is not GameVersion.C && (ov is GameVersion.GD or GameVersion.SI),
            3 => ((entry.Version is GameVersion.R or GameVersion.S or GameVersion.RS)
                  && (ov is GameVersion.R or GameVersion.S))
                 || ((entry.Version is GameVersion.FR or GameVersion.LG or GameVersion.FRLG)
                     && (ov is GameVersion.FR or GameVersion.LG)),
            _ => false,
        };
        if (!ok)
            return false;
        manual = ov;
        return true;
    }

    private static GameVersion ResolveWithBase(SaveFile sav, string? fileName, GameVersion baseVersion)
    {
        return sav switch
        {
            SAV1 s1    => Resolve1(s1, fileName, baseVersion),
            SAV2 s2    => Resolve2(s2, fileName, baseVersion),
            SAV3E      => GameVersion.E,
            SAV3RS s3  => Resolve3RS(s3, fileName, baseVersion),
            SAV3FRLG s3 => Resolve3FRLG(s3, fileName, baseVersion),
            _          => baseVersion,
        };
    }

    // ── 初代 ──────────────────────────────────────────

    private static GameVersion Resolve1(SAV1 sav, string? fileName, GameVersion baseVersion)
    {
        if (baseVersion == GameVersion.YW)
            return GameVersion.YW; // 黄版由数据（初始宝可梦/皮卡丘亲密度）判定，最可靠

        var fromName = InferGen1(fileName, sav.Japanese);
        if (fromName != default)
            return fromName;

        if (baseVersion is GameVersion.RD or GameVersion.GN or GameVersion.BU)
            return baseVersion;

        return GameVersion.RB; // 红/蓝无法从数据区分，保留合并版本
    }

    private static GameVersion InferGen1(string? name, bool japanese)
    {
        if (string.IsNullOrWhiteSpace(name))
            return default;

        // 黄版由数据判定；文件名里的 yellow 不能把红/蓝数据改判成黄版（SAV1 的个人表在构造时已按结构固定，改 Version 不会切表）
        if (HasAny(name, "red", "roug", "rot", "ross", "rojo", "赤", "aka"))
            return GameVersion.RD;

        if (japanese)
        {
            if (HasAny(name, "green", "緑", "mid"))
                return GameVersion.GN;
            if (HasAny(name, "blue", "bleu", "blau", "blu", "azul", "青", "ao"))
                return GameVersion.BU;
        }
        else
        {
            // PKHeX 语义：GN = Green[JP]/Blue[INT]，国际版蓝归入 GN（展示层按语言区分蓝/绿）
            if (HasAny(name, "blue", "bleu", "blau", "blu", "azul"))
                return GameVersion.GN;
        }
        return default;
    }

    // ── 二代 ──────────────────────────────────────────

    private static GameVersion Resolve2(SAV2 sav, string? fileName, GameVersion baseVersion)
    {
        if (baseVersion == GameVersion.C)
            return GameVersion.C; // 水晶版由数据结构判定，最可靠

        var fromName = InferGen2(fileName);
        if (fromName != default)
            return fromName;

        if (baseVersion is GameVersion.GD or GameVersion.SI)
            return baseVersion;

        return GameVersion.GS; // 金/银无法从数据区分，保留合并版本
    }

    private static GameVersion InferGen2(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return default;

        if (HasAny(name, "gold", "golde", "oro", "金", "금", "kin", "geum"))
            return GameVersion.GD;
        if (HasAny(name, "silv", "silb", "plat", "e arg", "arge", "銀", "은", "gin", "eun"))
            return GameVersion.SI;
        // 水晶版由数据判定；文件名 crystal 不能把金/银数据改判成水晶（内部道具/性别等逻辑按 C 分支）
        return default;
    }

    // ── 三代 红/蓝宝石 ────────────────────────────────

    private static GameVersion Resolve3RS(SAV3RS sav, string? fileName, GameVersion baseVersion)
    {
        // 内容优先：队伍+箱子内 PK3 来源版本多数投票（日版、乱命名、英文命名都有效）
        var vote = VoteGen3Origin(sav, GameVersion.R, GameVersion.S);
        if (vote is GameVersion.R or GameVersion.S)
            return vote;

        var fromName = InferGen3RS(fileName);
        if (fromName != default)
            return fromName;

        if (baseVersion is GameVersion.R or GameVersion.S)
            return baseVersion;

        return GameVersion.RS;
    }

    private static GameVersion InferGen3RS(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return default;

        if (HasAny(name, "ruby", "rubí", "rubi", "rubis", "rubin", "rubino", "ルビー", "红宝石", "紅寶石", "axv"))
            return GameVersion.R;
        if (HasAny(name, "sapp", "saphir", "safir", "zafir", "zaffiro", "サファ", "蓝宝石", "藍寶石", "axp"))
            return GameVersion.S;
        return default;
    }

    // ── 三代 火红/叶绿 ────────────────────────────────

    private static GameVersion Resolve3FRLG(SAV3FRLG sav, string? fileName, GameVersion baseVersion)
    {
        // SAV3FRLG 的 Version 默认就是 FR，不能用「已是 FR」当已识别，始终先投票/查文件名
        var vote = VoteGen3Origin(sav, GameVersion.FR, GameVersion.LG);
        if (vote is GameVersion.FR or GameVersion.LG)
            return vote;

        var fromName = InferGen3FRLG(fileName);
        if (fromName != default)
            return fromName;

        return baseVersion == GameVersion.LG ? GameVersion.LG : GameVersion.FR;
    }

    private static GameVersion InferGen3FRLG(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return default;

        if (HasAny(name, "fire", "feuer", "fuoco", "fuego", "rouge", "ファイアレッド", "ファイア", "火红", "火紅"))
            return GameVersion.FR;
        if (HasAny(name, "leaf", "vert", "blatt", "fogli", "hoja", "リーフグリーン", "リーフ", "叶绿", "葉綠"))
            return GameVersion.LG;
        return default;
    }

    /// <summary>队伍 + 全部箱子按 PK3 来源版本多数投票；平票或没有对应来源时返回 default。</summary>
    private static GameVersion VoteGen3Origin(SaveFile sav, GameVersion first, GameVersion second)
    {
        int a = 0, b = 0;

        void Count(PKM pk)
        {
            if (pk.Species == 0)
                return;
            var v = pk.Version;
            if (v == first) a++;
            else if (v == second) b++;
        }

        foreach (var pk in sav.PartyData)
            Count(pk);
        for (int box = 0; box < sav.BoxCount; box++)
        {
            foreach (var pk in sav.GetBoxData(box))
                Count(pk);
        }
        return a > b ? first : b > a ? second : default;
    }

    // ── 展示层统一映射（首页/箱子/图鉴/切换浮层共用） ──

    /// <summary>图标文件名（Resources/Raw/gameicons/ 下）。GN 按语言区分：日版绿用 green_vc，国际版蓝用 blue_vc。</summary>
    public static string? IconFileName(GameVersion v, bool japanese = false) => v switch
    {
        GameVersion.RD  => "red_vc.png",
        GameVersion.BU  => "blue_vc.png",
        GameVersion.GN  => japanese ? "green_vc.png" : "blue_vc.png",
        GameVersion.YW  => "yellow_vc.png",
        GameVersion.GD  => "gold_vc.png",
        GameVersion.SI  => "silver_vc.png",
        GameVersion.C   => "crystal.png",
        GameVersion.D   => "diamond.png",
        GameVersion.P   => "pearl.png",
        GameVersion.R   => "ruby.png",
        GameVersion.S   => "sapphire.png",
        GameVersion.E   => "emerald.png",
        GameVersion.FR  => "fire_red.png",
        GameVersion.LG  => "leaf_green.png",
        GameVersion.Pt  => "platinum.png",
        GameVersion.HG  => "heartgold.png",
        GameVersion.SS  => "soulsilver.png",
        GameVersion.HGSS => "heartgold.png", // fallback: save has no Pokémon to probe
        GameVersion.B   => "black.png",
        GameVersion.W   => "white.png",
        GameVersion.B2  => "black2.png",
        GameVersion.W2  => "white2.png",
        GameVersion.X   => "x.png",
        GameVersion.Y   => "y.png",
        GameVersion.OR  => "omega_ruby.png",
        GameVersion.AS  => "alpha_sapphire.png",
        GameVersion.SN  => "sun.png",
        GameVersion.MN  => "moon.png",
        GameVersion.US  => "ultra_sun.png",
        GameVersion.UM  => "ultra_moon.png",
        GameVersion.GP  => "lets_go_pikachu.jpg",
        GameVersion.GE  => "lets_go_eevee.jpg",
        GameVersion.SW  => "sword.png",
        GameVersion.SH  => "shield.png",
        GameVersion.BD  => "brilliant_diamond.jpg",
        GameVersion.SP  => "shining_pearl.jpg",
        GameVersion.PLA => "legends_arceus.jpg",
        GameVersion.SL  => "scarlet.jpg",
        GameVersion.VL  => "violet.jpg",
        GameVersion.ZA  => "legends_za.png",
        _               => null,
    };

    /// <summary>首页卡片角标短名（无图标时显示）。</summary>
    public static string ShortName(GameVersion v, bool japanese = false) => v switch
    {
        GameVersion.RD  => "Red",
        GameVersion.BU  => "Blue",
        GameVersion.GN  => japanese ? "Green" : "Blue",
        GameVersion.YW  => "Yel",
        GameVersion.GD  => "Gold",
        GameVersion.SI  => "Slvr",
        GameVersion.C   => "Crys",
        GameVersion.R   => "Ruby",
        GameVersion.S   => "Saph",
        GameVersion.E   => "Em",
        GameVersion.FR  => "FR",
        GameVersion.LG  => "LG",
        GameVersion.D   => "D",
        GameVersion.P   => "P",
        GameVersion.Pt  => "Pt",
        GameVersion.HG  => "HG",
        GameVersion.SS  => "SS",
        GameVersion.B   => "BLK",
        GameVersion.W   => "WHT",
        GameVersion.B2  => "BLK2",
        GameVersion.W2  => "WHT2",
        GameVersion.X   => "X",
        GameVersion.Y   => "Y",
        GameVersion.OR  => "OR",
        GameVersion.AS  => "AS",
        GameVersion.SN  => "Sun",
        GameVersion.MN  => "Moon",
        GameVersion.US  => "US",
        GameVersion.UM  => "UM",
        GameVersion.GP  => "LGP",
        GameVersion.GE  => "LGE",
        GameVersion.SW  => "Sw",
        GameVersion.SH  => "Sh",
        GameVersion.PLA => "PLA",
        GameVersion.BD  => "BD",
        GameVersion.SP  => "SP",
        GameVersion.SL  => "SL",
        GameVersion.VL  => "VL",
        _ => v.ToString()[..Math.Min(4, v.ToString().Length)],
    };

    /// <summary>文本显示的版本名：初/二代用可读名，GN 按语言分蓝/绿；其余沿用枚举名。</summary>
    public static string DisplayCode(GameVersion v, bool japanese = false) => v switch
    {
        GameVersion.RD  => "Red",
        GameVersion.BU  => "Blue",
        GameVersion.GN  => japanese ? "Green" : "Blue",
        GameVersion.YW  => "Yellow",
        GameVersion.GD  => "Gold",
        GameVersion.SI  => "Silver",
        GameVersion.C   => "Crystal",
        _               => v.ToString(),
    };

    /// <summary>配色的版本键：国际版蓝（GN + 非日版）走 BU 的蓝色，而不是 GN 的绿色。</summary>
    public static GameVersion ColorKey(GameVersion v, bool japanese)
        => v == GameVersion.GN && !japanese ? GameVersion.BU : v;

    /// <summary>手动选版本浮层里的可读选项名（带中文与英文对照）。</summary>
    public static string OptionLabel(GameVersion v, bool japanese) => v switch
    {
        GameVersion.RD => "红版（Red）",
        GameVersion.GN => japanese ? "绿版（Green · 日版）" : "蓝版（Blue）",
        GameVersion.BU => "蓝版（Blue）",
        GameVersion.YW => "黄版（Yellow）",
        GameVersion.GD => "金版（Gold）",
        GameVersion.SI => "银版（Silver）",
        GameVersion.C  => "水晶版（Crystal）",
        GameVersion.R  => "红宝石（Ruby）",
        GameVersion.S  => "蓝宝石（Sapphire）",
        GameVersion.E  => "绿宝石（Emerald）",
        GameVersion.FR => "火红（FireRed）",
        GameVersion.LG => "叶绿（LeafGreen）",
        _              => DisplayCode(v, japanese),
    };

    // ── 辅助 ──────────────────────────────────────────

    private static bool HasAny(string? name, params string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        foreach (var t in tokens)
        {
            if (name.Contains(t, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}