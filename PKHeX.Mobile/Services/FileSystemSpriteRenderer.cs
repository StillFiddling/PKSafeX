using PKHeX.Core;
using PKHeX.Drawing.Mobile.Sprites;
using SkiaSharp;

namespace PKHeX.Mobile.Services;

/// <summary>
/// Loads Pokémon sprites from MAUI raw assets bundled in the APK.
/// Sprites are accessed via FileSystem.OpenAppPackageFileAsync("sprites/{name}.png").
/// </summary>
public sealed class FileSystemSpriteRenderer : PKHeX.Drawing.Mobile.Sprites.ISpriteRenderer
{
    private readonly Dictionary<string, SKBitmap> _cache = new();
    private SKBitmap? _empty;

    public int Width => 68;
    public int Height => 56;

    /// <summary>
    /// Pre-loads sprites for all non-empty slots in a box so painting is cache-hit only.
    /// HOME sprites are downloaded in parallel first; bundled sprites fill any gaps.
    /// Call this before InvalidateSurface.
    /// </summary>
    public async Task PreloadBoxAsync(PKM[] box, Action? onSlotDone = null)
        => await PreloadAsync(box, allowNetwork: true, CancellationToken.None, onSlotDone).ConfigureAwait(false);

    /// <summary>
    /// 离线优先预加载：只读磁盘已有 HOME 图 + APK 内置图，绝不发起网络请求。
    /// 图鉴/首页首帧用这个，避免在境外源不可达时进页面卡住。
    /// </summary>
    public Task PreloadLocalAsync(PKM[] box, CancellationToken ct = default)
        // 缩略生成（Decode 512px + Resize + 写盘）是 CPU 活，必须离开 UI 线程：
        // 调用方（箱子页/银行页）即使 await 也不该被它卡住首帧。
        => Task.Run(() => PreloadAsync(box, allowNetwork: false, ct), ct);

    /// <summary>
    /// 只补网络（不碰内置图），给图鉴的"后台全量补图"用：并发压到 1–2、不写内存缓存，
    /// 免得把可见窗口的图从 LRU 里挤掉。
    /// </summary>
    public Task PreloadNetworkOnlyAsync(
        IEnumerable<(ushort species, byte form, bool shiny)> slots,
        int concurrency,
        CancellationToken ct)
        => HomeSpriteCacheService.PreloadAsync(slots, null, concurrency, keepInMemory: false, ct);

    /// <summary>是否为空白占位图（用于画"缺图"提示）。</summary>
    public bool IsBlank(SKBitmap bmp) => _empty is not null && ReferenceEquals(bmp, _empty);

    private async Task PreloadAsync(PKM[] box, bool allowNetwork, CancellationToken ct, Action? onSlotDone = null)
    {
        // 有网模式下先并行取 HOME（网络或磁盘），离线模式只读磁盘
        if (allowNetwork)
        {
            var homeSlots = box
                .Where(pk => pk.Species != 0)
                .Select(pk => ((ushort)pk.Species, pk.Form, pk.IsShiny));
            await HomeSpriteCacheService.PreloadAsync(homeSlots, onSlotDone).ConfigureAwait(false);
        }

        // Fall back: load bundled sprites for anything HOME couldn't provide
        foreach (var pk in box)
        {
            ct.ThrowIfCancellationRequested();
            if (pk.Species == 0)
                continue;

            // Skip bundled load if HOME already has this one (磁盘缓存即可，不联网)
            // 未知图腾例外：HOME 图集里没有字母形态，预处理时必须把内置的 b_201-N 装进缓存，
            // 否则箱子里 28 种形态会一起回落成同一张基础图。
            if (pk.Species != 201 && HomeSpriteCacheService.TryGetFromDisk((ushort)pk.Species, pk.Form, pk.IsShiny) is not null)
                continue;

            var key = BuildKey(pk);
            if (!_cache.ContainsKey(key))
            {
                var bmp = await TryLoadAsync(key);
                // Form sprite missing — alias to form 0 so slot isn't blank
                if (bmp is null && pk.Form != 0)
                {
                    var baseKey = BuildBaseKey(pk);
                    if (!_cache.ContainsKey(baseKey))
                        await TryLoadAsync(baseKey);
                    if (_cache.TryGetValue(baseKey, out var baseBmp))
                        _cache[key] = baseBmp;
                }
            }
        }
    }

    public SKBitmap GetSprite(PKM pk)
    {
        // 未知图腾：HOME 图集没有字母形态（HomeSpriteCacheService.GetHomeSlug 对 form!=0 一律回落 201），
        // 若优先取 HOME，箱子里 28 种形态会长得一模一样。内置 2D 图有 b_201-N，优先用它才能按字母区分。
        if (pk.Species is 201 && _cache.TryGetValue(BuildKey(pk), out var unown))
            return unown;

        // Prefer high-quality HOME sprite for all forms
        var home = HomeSpriteCacheService.GetCached((ushort)pk.Species, pk.Form, pk.IsShiny);
        if (home is not null) return home;

        // 内存里被 LRU 挤掉了（图鉴滚动/多箱来回切）：只读已有缩略，缺失就回落内置图。
        // 绘制线程不得生成缩略（那是 Decode + Resize + 写盘），交给后台预热。
        home = HomeSpriteCacheService.TryGetFast((ushort)pk.Species, pk.Form, pk.IsShiny);
        if (home is not null) return home;

        // Fall back to bundled 2D sprite
        var key = BuildKey(pk);
        if (_cache.TryGetValue(key, out var bmp)) return bmp;
        if (pk.Form != 0 && _cache.TryGetValue(BuildBaseKey(pk), out var baseBmp))
            return baseBmp;
        return GetEmptySprite();
    }

    public SKBitmap GetSprite(ushort species, byte form, byte gender, uint formArg, bool shiny, EntityContext context)
    {
        // 图鉴/形态列表同样按形态出图：未知图腾的字母形态只在内置图里，先查内置。
        if (species is 201)
        {
            var formKey = "b" + SpriteName.GetResourceStringSprite(species, form, gender, formArg, context, shiny);
            if (_cache.TryGetValue(formKey, out var unown))
                return unown;
        }

        // 图鉴等只给物种信息的调用：内存 → 已有缩略（同步、不联网、不生成）
        var home = HomeSpriteCacheService.TryGetFast(species, form, shiny);
        if (home is not null) return home;

        var key = "b" + SpriteName.GetResourceStringSprite(species, form, gender, formArg, context, shiny);
        return _cache.GetValueOrDefault(key) ?? GetEmptySprite();
    }

    public SKBitmap GetBallSprite(byte ball)
    {
        var key = SpriteName.GetResourceStringBall(ball);
        return _cache.GetValueOrDefault(key) ?? GetEmptySprite();
    }

    public SKBitmap GetEmptySprite()
    {
        if (_empty is not null)
            return _empty;
        var bmp = new SKBitmap(Width, Height);
        bmp.Erase(SKColors.Transparent);
        return _empty = bmp;
    }

    private static string BuildKey(PKM pk)
    {
        uint formArg = pk is IFormArgument fa ? fa.FormArgument : 0u;
        return "b" + SpriteName.GetResourceStringSprite(pk.Species, pk.Form, pk.Gender, formArg, pk.Context, pk.IsShiny);
    }

    // Fallback key: form 0, no formArg — used when a form-specific sprite file is absent
    private static string BuildBaseKey(PKM pk)
        => "b" + SpriteName.GetResourceStringSprite(pk.Species, 0, pk.Gender, 0u, pk.Context, pk.IsShiny);

    private async Task<SKBitmap?> TryLoadAsync(string name)
    {
        var bmp = await TryDecodeAsync($"sprites/{name}.png");
        if (bmp is not null)
        {
            _cache[name] = bmp;
            return bmp;
        }

        // 内置 PokeSprite 资源里「物种_形态」用连字符（b_201-1.png、b_479-2.png），
        // 而 SpriteName 生成的是下划线（b_201_1），形态图会全部落空。
        // 精确名没命中时，再试一次「物种-形态」候选名（缓存仍按原键存放，调用方无需改动）。
        var alt = ToHyphenFormName(name);
        if (!string.Equals(alt, name, StringComparison.Ordinal))
        {
            bmp = await TryDecodeAsync($"sprites/{alt}.png");
            if (bmp is not null)
            {
                _cache[name] = bmp;
                return bmp;
            }
        }

        // Gen9（906 起）没有内置像素图标，回退到内置官绘缩略（68x56，与像素图同尺寸）。
        // 对齐上游 PKHeX 的设计：SpriteBuilder5668a 对 SV/ZA 本就用 Artwork，HasFallbackMethod = true。
        // 缓存仍以 b_ 键存放，所有读取点无需改动。
        if (name.Length > 1 && name[0] == 'b')
        {
            var artName = 'a' + name[1..];
            bmp = await TryDecodeAsync($"sprites_gen9/{artName}.png");

            // 官绘没有闪光变体：b_1000s 回退 a_1000s 会落空，去掉尾部 s 用普通配色，
            // 否则第 9 世代的闪光会显示成空白。
            if (bmp is null && artName.Length > 2 && artName[^1] == 's')
                bmp = await TryDecodeAsync($"sprites_gen9/{artName[..^1]}.png");

            if (bmp is not null)
            {
                _cache[name] = bmp;
                return bmp;
            }
        }

        return null;
    }

    /// <summary>
    /// 把 SpriteName 的「物种_形态」键换成内置资源里的「物种-形态」文件名。
    /// 只动第一处形态分隔符，闪光 s、性别 f、Cosplay c 等后缀原样保留。
    /// </summary>
    private static string ToHyphenFormName(string name)
    {
        if (name.Length < 5 || name[0] != 'b' || name[1] != '_')
            return name;
        int second = name.IndexOf('_', 2);
        if (second < 0)
            return name;
        return string.Concat(name.AsSpan(0, second), "-", name.AsSpan(second + 1));
    }

    private static async Task<SKBitmap?> TryDecodeAsync(string packagePath)
    {
        try
        {
            await using var stream = await FileSystem.OpenAppPackageFileAsync(packagePath);
            return SKBitmap.Decode(stream);
        }
        catch
        {
            return null;
        }
    }
}
