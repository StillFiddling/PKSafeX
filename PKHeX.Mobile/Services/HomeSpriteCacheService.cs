using System.Net;
using SkiaSharp;

namespace PKHeX.Mobile.Services;

/// <summary>
/// Downloads Pokémon HOME-style sprites from the PokeAPI sprites repository
/// on first request, then caches them on disk for fully offline reuse.
///
/// Cache layout:
///   CacheDirectory/home_sprites/{slug}.png
///   CacheDirectory/home_sprites/shiny/{slug}.png
/// where {slug} is the PokeAPI path segment, e.g. "666", "666-archipelago".
///
/// URL pattern (public GitHub raw, no API key needed):
///   https://raw.githubusercontent.com/PokeAPI/sprites/master/sprites/pokemon/other/home/{slug}.png
///   https://raw.githubusercontent.com/PokeAPI/sprites/master/sprites/pokemon/other/home/shiny/{slug}.png
/// </summary>
public static class HomeSpriteCacheService
{
    // 之前存 CacheDirectory（系统可随时清理），现改存 AppDataDirectory 以保住用户导入的图
    private static readonly string CacheRoot =
        Path.Combine(FileSystem.AppDataDirectory, "home_sprites");

    private static readonly string LegacyRoot =
        Path.Combine(FileSystem.CacheDirectory, "home_sprites");

    /// <summary>缓存根目录（供 ZIP 导入器写入同一位置）。</summary>
    public static string CacheRootPath => CacheRoot;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(4),
    };

    // Decoded bitmaps kept in memory so GetCached() is zero-allocation on hot path
    // 256px 缩略约 256 KB/张：120 张 ≈ 30 MB；200 张 ≈ 50 MB
    // 200 是为了让图鉴"抬手一次预热整段行程"（用力甩约 13 行 × 7 列 ≈ 126 格）装得下，
    // 否则硬甩会把当前视野的图挤出去，滑到一半全是问号。
    private static readonly Dictionary<string, SKBitmap> _mem = new();
    private static readonly List<string>                 _memOrder = new();   // 末尾＝最近使用
    private const int MemCapacity = 200;

    // ── 缩略缓存：256px WebP，按显示尺寸解码，避免每次读盘都解码 512 原图 ──
    private const int ThumbSize = 256;
    private static readonly string ThumbRoot = Path.Combine(FileSystem.AppDataDirectory, "home_thumbs");

    private static readonly HashSet<string>              _inFlight = [];
    // 会话级负缓存：只有「所有源都明确 404」才写入，避免把"当时没网"也当成不存在
    private static readonly HashSet<string>              _failed = [];
    // 网络类失败后的退避时间：到期自动重试
    private static readonly Dictionary<string, DateTime> _retryAt = [];
    private static readonly object                       _lock = new();

    // ── Form slug table ───────────────────────────────────────────────────────
    // Maps (species, form) → PokeAPI HOME path segment for alternate forms.
    // Only includes forms that have distinct sprites in the PokeAPI HOME set.
    // All unlisted forms fall back to the base species number (form 0 sprite).
    // NOTE: Furfrou trims are intentionally omitted — PokeAPI HOME only has the
    //       Natural form; trims have no HOME sprite variant.
    private static readonly Dictionary<(ushort Species, byte Form), string> FormSlugs = new()
    {
        // Flabébé (669) — flower colours
        { (669, 1), "669-yellow" }, { (669, 2), "669-orange" },
        { (669, 3), "669-blue"   }, { (669, 4), "669-white"  },

        // Floette (670) — flower colours + Eternal Flower
        { (670, 1), "670-yellow" }, { (670, 2), "670-orange" },
        { (670, 3), "670-blue"   }, { (670, 4), "670-white"  },
        { (670, 5), "670-eternal" },

        // Florges (671) — flower colours
        { (671, 1), "671-yellow" }, { (671, 2), "671-orange" },
        { (671, 3), "671-blue"   }, { (671, 4), "671-white"  },

        // Shellos (422) / Gastrodon (423) — East Sea
        { (422, 1), "422-east" }, { (423, 1), "423-east" },

        // Basculin (550) — Blue-Striped
        { (550, 1), "550-blue-striped" },

        // Deerling (585) / Sawsbuck (586) — seasons
        { (585, 1), "585-summer" }, { (585, 2), "585-autumn" }, { (585, 3), "585-winter" },
        { (586, 1), "586-summer" }, { (586, 2), "586-autumn" }, { (586, 3), "586-winter" },

        // Pumpkaboo (710) / Gourgeist (711) — sizes
        { (710, 1), "710-small" }, { (710, 2), "710-large" }, { (710, 3), "710-super" },
        { (711, 1), "711-small" }, { (711, 2), "711-large" }, { (711, 3), "711-super" },

        // Vivillon (666) — 20 wing patterns
        { (666,  1), "666-polar"       }, { (666,  2), "666-tundra"      },
        { (666,  3), "666-continental" }, { (666,  4), "666-garden"      },
        { (666,  5), "666-elegant"     }, { (666,  6), "666-meadow"      },
        { (666,  7), "666-modern"      }, { (666,  8), "666-marine"      },
        { (666,  9), "666-archipelago" }, { (666, 10), "666-high-plains" },
        { (666, 11), "666-sandstorm"   }, { (666, 12), "666-river"       },
        { (666, 13), "666-monsoon"     }, { (666, 14), "666-savanna"     },
        { (666, 15), "666-sun"         }, { (666, 16), "666-ocean"       },
        { (666, 17), "666-jungle"      }, { (666, 18), "666-fancy"       },
        { (666, 19), "666-pokeball"    },

        // Rotom (479) appliance forms
        { (479, 1), "479-heat"  }, { (479, 2), "479-wash"  },
        { (479, 3), "479-frost" }, { (479, 4), "479-fan"   },
        { (479, 5), "479-mow"   },

        // Oricorio (741) dance styles
        { (741, 1), "741-pom-pom" }, { (741, 2), "741-pau" }, { (741, 3), "741-sensu" },

        // Lycanroc (745)
        { (745, 1), "745-midnight" }, { (745, 2), "745-dusk" },

        // Meowstic (678) — female
        { (678, 1), "678-f" },

        // Indeedee (876) — female
        { (876, 1), "876-f" },

        // Basculegion (902) — female
        { (902, 1), "902-f" },

        // Oinkologne (916) — female
        { (916, 1), "916-f" },

        // Urshifu (892) — Rapid Strike style
        { (892, 1), "892-rapid-strike" },

        // Calyrex riders (898)
        { (898, 1), "898-ice" }, { (898, 2), "898-shadow" },

        // Zacian (888) / Zamazenta (889) — Crowned (corrected slugs)
        { (888, 1), "888-crowned-sword" }, { (889, 1), "889-crowned-shield" },

        // Eiscue (875) — No-Ice face
        { (875, 1), "875-noice" },

        // Morpeko (877) — Hangry mode
        { (877, 1), "877-hangry" },

        // Necrozma (800) — fused / Ultra forms (corrected slugs)
        { (800, 1), "800-dusk-mane" }, { (800, 2), "800-dawn-wings" }, { (800, 3), "800-ultra" },
    };

    /// <summary>
    /// Returns the PokeAPI HOME path segment (slug) for a given species+form.
    /// Returns <c>null</c> for non-zero forms that are not in the slug table,
    /// meaning no form-specific HOME sprite is available.
    /// </summary>
    public static string GetHomeSlug(ushort species, byte form)
    {
        if (form == 0) return $"{species}";
        // Unknown form variants fall back to the base species sprite
        return FormSlugs.TryGetValue((species, form), out var slug) ? slug : $"{species}";
    }

    /// <summary>
    /// Returns the full PokeAPI HOME sprite URL for a species/form/shiny combination.
    /// Returns <c>null</c> if no HOME sprite is available for this form.
    /// </summary>
    public static string GetHomeUrl(ushort species, byte form, bool shiny)
    {
        var slug = GetHomeSlug(species, form);
        return SpriteSourceConfig.ForHome(slug, shiny)[0];
    }

    // ── 旧缓存迁移 ────────────────────────────────────────────────────────────

    private static Task? _migration;

    /// <summary>
    /// 把旧版存在 CacheDirectory 的 HOME 图迁到 AppDataDirectory（只做一次）。
    /// 迁移失败不影响使用：旧目录仍能被读取逻辑忽略，重新下载/导入即可。
    /// </summary>
    public static Task EnsureMigratedAsync()
    {
        _migration ??= Task.Run(MigrateLegacy);
        return _migration;
    }

    private static void MigrateLegacy()
    {
        try
        {
            if (!Directory.Exists(LegacyRoot)) return;

            foreach (var src in Directory.EnumerateFiles(LegacyRoot, "*.png", SearchOption.AllDirectories))
            {
                if (new FileInfo(src).Length <= 100) continue;
                var rel = Path.GetRelativePath(LegacyRoot, src);
                var dst = Path.Combine(CacheRoot, rel);
                if (File.Exists(dst)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Move(src, dst, overwrite: false);
            }

            try { Directory.Delete(LegacyRoot, recursive: true); } catch { }
        }
        catch { /* 迁移失败留待下次，或用户重新导入 */ }
    }

    /// <summary>
    /// 只读磁盘缓存（不发起网络）：命中则解码进内存。图鉴首帧/离线场景用这个。
    /// </summary>
    public static SKBitmap? TryGetFromDisk(ushort species, byte form, bool shiny)
    {
        if (species == 0) return null;
        var slug = GetHomeSlug(species, form);
        var mkey = MemKey(slug, shiny);

        lock (_lock)
            if (MemGet(mkey) is { } hit) return hit;

        var bmp = LoadFromDisk(slug, shiny);
        if (bmp is not null)
        {
            lock (_lock) MemPut(mkey, bmp);
            return bmp;
        }
        return null;
    }

    /// <summary>
    /// 绘制路径专用快路径：内存 → 已有缩略 → **按目标尺寸直接解码原图**（scaled decode）。
    /// 不再"全尺寸解码 + 缩放"（那是 512×512 全像素的活），也不再写盘阻塞绘制；
    /// 换了新图/缩略缺失时仍能立刻画出，缩略补齐交给后台。
    /// </summary>
    public static SKBitmap? TryGetFast(ushort species, byte form, bool shiny)
    {
        if (species == 0) return null;
        var slug = GetHomeSlug(species, form);
        var mkey = MemKey(slug, shiny);

        lock (_lock)
            if (MemGet(mkey) is { } hit) return hit;

        var thumb = ThumbPath(slug, shiny);
        try
        {
            if (File.Exists(thumb) && SKBitmap.Decode(thumb) is { } cached)
            {
                lock (_lock) MemPut(mkey, cached);
                return cached;
            }

            // 缩略还没生成：原图在就直接按 256 解码（省掉全尺寸解码的大头）
            var src = DiskPath(slug, shiny);
            if (!File.Exists(src) || new FileInfo(src).Length <= 100) return null;

            var bmp = DecodeScaled(src, ThumbSize);
            if (bmp is null) return null;

            lock (_lock) MemPut(mkey, bmp);

            // 落缩略留给后台，别占绘制线程；成功后下次直接走文件快路径
            var copy = bmp.Copy();
            if (copy is not null)
                _ = Task.Run(() =>
                {
                    try { SaveThumb(thumb, copy); } finally { copy.Dispose(); }
                });

            return bmp;
        }
        catch { return null; }
    }

    /// <summary>缩略写盘闸门：预热会批量产生"缺缩略"的格子，不设上限会一次排上百个写盘任务。</summary>
    private static readonly SemaphoreSlim _thumbSaveGate = new(2, 2);

    /// <summary>
    /// 图鉴滑行预热池专用：解码一张 HOME 缩略并交给调用方<b>独占</b>（不写 LRU、不联网）。
    /// LRU 里已有则返回 null——绘制时本来就会命中 LRU，不必再进池。
    /// <para>
    /// 为什么单开一个池：一次滑行要吃 100+ 张，塞进 LRU 会把可见窗口和箱子页的图全挤出去，
    /// 且每张被挤掉的都要等 GC finalize 才还内存（实机测过 native 堆能堆到 300MB）。
    /// 池由调用方整批释放，不产生"淘汰后待回收"的垃圾。
    /// </para>
    /// </summary>
    public static SKBitmap? TryDecodeForPool(ushort species, byte form, bool shiny)
    {
        if (species == 0) return null;
        var slug = GetHomeSlug(species, form);

        lock (_lock)
            if (MemGet(MemKey(slug, shiny)) is not null) return null;

        var thumb = ThumbPath(slug, shiny);
        try
        {
            if (File.Exists(thumb) && SKBitmap.Decode(thumb) is { } cached) return cached;

            var src = DiskPath(slug, shiny);
            if (!File.Exists(src) || new FileInfo(src).Length <= 100) return null;

            var bmp = DecodeScaled(src, ThumbSize);
            if (bmp is null) return null;

            // 缩略还空着：后台补一份，下次滑到这片区域就只剩 3~5ms 的解码
            var copy = bmp.Copy();
            if (copy is not null)
                _ = Task.Run(async () =>
                {
                    await _thumbSaveGate.WaitAsync().ConfigureAwait(false);
                    try { SaveThumb(thumb, copy); }
                    finally { _thumbSaveGate.Release(); copy.Dispose(); }
                });
            return bmp;
        }
        catch { return null; }
    }

    /// <summary>
    /// 按最长边 <paramref name="targetLongest"/> 直接解码（SKCodec 分块缩放解码）。
    /// 512×512 → 256×256 只需要 1/4 的像素量，绘制线程上也够快。
    /// </summary>
    private static SKBitmap? DecodeScaled(string path, int targetLongest)
    {
        try
        {
            using var data  = SKData.Create(path);
            if (data is null) return null;
            using var codec = SKCodec.Create(data);
            if (codec is null) return null;

            var info    = codec.Info;
            int longest = Math.Max(info.Width, info.Height);
            if (longest <= 0) return null;

            float k = longest > targetLongest ? (float)targetLongest / longest : 1f;
            var   sized = codec.GetScaledDimensions(k);
            int   w = Math.Max(1, sized.Width);
            int   h = Math.Max(1, sized.Height);

            var target = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
            return SKBitmap.Decode(codec, target);
        }
        catch { return null; }
    }

    // ── Bulk download state ───────────────────────────────────────────────────

    public static bool IsBulkDownloading { get; private set; }

    /// <summary>(Downloaded, Total, Failed) — updated during bulk download.</summary>
    public static (int Done, int Total, int Failed) BulkProgress { get; private set; }

    /// <summary>Fired on the main thread each time a sprite completes during bulk download.</summary>
    public static event Action<int, int>? BulkProgressChanged; // done, total

    /// <summary>Fired on the main thread for each completed slug. bool = success.</summary>
    public static event Action<string, bool>? SlugCompleted;

    private const int MaxSpecies  = 1025;
    private const int Concurrency = 5;

    private static CancellationTokenSource? _bulkCts;

    /// <summary>用户点"停止"或离开页面时中止批量下载。</summary>
    public static void StopBulk()
    {
        try { _bulkCts?.Cancel(); } catch { }
    }

    /// <summary>缓存已占磁盘容量（MB），含原图与 256 缩略。</summary>
    public static double CacheSizeMb()
    {
        try
        {
            long total = 0;
            if (Directory.Exists(CacheRoot))
                foreach (var f in Directory.EnumerateFiles(CacheRoot, "*.png", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            if (Directory.Exists(ThumbRoot))
                foreach (var f in Directory.EnumerateFiles(ThumbRoot, "*.webp", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            return total / 1024.0 / 1024.0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Downloads all regular + shiny HOME sprites that aren't already on disk,
    /// including known form variants, using a sliding window of 5 concurrent requests.
    /// Safe to fire-and-forget; progress is observable via <see cref="BulkProgressChanged"/>.
    /// </summary>
    public static async Task BulkDownloadAsync(CancellationToken ct = default)
    {
        if (IsBulkDownloading) return;

        await EnsureMigratedAsync().ConfigureAwait(false);
        ClearFailures();   // 用户主动补下载：给之前失败的 slug 一次重试机会
        _bulkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = _bulkCts.Token;

        // Build queue: base forms for all species + all known form variants
        var queue = new List<(string Slug, bool Shiny)>(MaxSpecies * 2 + FormSlugs.Count * 2);
        for (ushort sp = 1; sp <= MaxSpecies; sp++)
        {
            var slug = $"{sp}";
            if (!File.Exists(DiskPath(slug, false))) queue.Add((slug, false));
            if (!File.Exists(DiskPath(slug, true)))  queue.Add((slug, true));
        }
        foreach (var (_, slug) in FormSlugs)
        {
            if (!File.Exists(DiskPath(slug, false))) queue.Add((slug, false));
            if (!File.Exists(DiskPath(slug, true)))  queue.Add((slug, true));
        }

        int total  = queue.Count;
        int done   = 0;
        int failed = 0;

        IsBulkDownloading = true;
        BulkProgress      = (0, total, 0);
        MainThread.BeginInvokeOnMainThread(() => BulkProgressChanged?.Invoke(0, total));

        if (total > 0)
        {
            using var sem = new SemaphoreSlim(Concurrency);
            var tasks = queue.Select(async item =>
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                bool ok = false;
                try
                {
                    if (ct.IsCancellationRequested) return;
                    var (bytes, _) = await DownloadAsync(item.Slug, item.Shiny).ConfigureAwait(false);
                    if (bytes is not null)
                    {
                        var disk = DiskPath(item.Slug, item.Shiny);
                        await SaveBytesAsync(disk, bytes, ct).ConfigureAwait(false);
                        ok = true;
                    }
                    else
                        Interlocked.Increment(ref failed);
                }
                catch { Interlocked.Increment(ref failed); }
                finally
                {
                    sem.Release();
                    int d = Interlocked.Increment(ref done);
                    BulkProgress = (d, total, failed);
                    string logSlug = item.Shiny ? $"{item.Slug} (shiny)" : item.Slug;
                    bool  logOk   = ok;
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        BulkProgressChanged?.Invoke(d, total);
                        SlugCompleted?.Invoke(logSlug, logOk);
                    });
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        IsBulkDownloading = false;
        BulkProgress      = (done, total, failed);
        MainThread.BeginInvokeOnMainThread(() => BulkProgressChanged?.Invoke(done, total));
    }

    /// <summary>How many regular sprites are already on disk.</summary>
    public static int CountCached()
    {
        int count = 0;
        for (ushort sp = 1; sp <= MaxSpecies; sp++)
            if (File.Exists(DiskPath($"{sp}", false))) count++;
        return count;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    // ── UI 直用入口：ImageSource（调用方永不接触 SKBitmap） ────────────────────

    /// <summary>
    /// 同步用本地文件生成 <see cref="ImageSource"/>：不联网、不解码、不进 LRU。
    /// 优先 256 缩略（webp），缩略缺失或比原图旧时退回原图。可在 UI 线程直接调用。
    /// </summary>
    public static ImageSource? TryGetLocalImageSource(ushort species, byte form, bool shiny)
    {
        if (species == 0) return null;
        var slug = GetHomeSlug(species, form);

        try
        {
            var thumb   = ThumbPath(slug, shiny);
            var full    = DiskPath(slug, shiny);
            bool hasFull  = File.Exists(full)  && new FileInfo(full).Length  > 100;
            bool hasThumb = File.Exists(thumb) && new FileInfo(thumb).Length > 100;

            if (hasThumb && (!hasFull
                || File.GetLastWriteTimeUtc(thumb) >= File.GetLastWriteTimeUtc(full)))
                return ImageSource.FromFile(thumb);

            if (hasFull) return ImageSource.FromFile(full);
        }
        catch { /* 文件被删/无权限：当作没有，交给网络管线 */ }

        return null;
    }

    /// <summary>
    /// 取 HOME 图的 <see cref="ImageSource"/>：本地命中直接返回；否则走下载管线
    /// （三源抢答 → 落盘 → 生成缩略）后重新取本地文件。
    /// 返回 null = 本会话确认无图（全源 404）或无网且无缓存。
    /// <para>
    /// 所有权说明：内部拿到的 <see cref="SKBitmap"/> 在这里用完即 Dispose，
    /// 调用方只拿到 ImageSource，不存在“共享位图被误释放”的风险。
    /// </para>
    /// </summary>
    public static async Task<ImageSource?> GetImageSourceAsync(
        ushort species, byte form, bool shiny, CancellationToken ct = default)
    {
        if (species == 0) return null;
        if (TryGetLocalImageSource(species, form, shiny) is { } local) return local;

        var bmp = await GetOrDownloadAsync(species, form, shiny, keepInMemory: false)
                        .ConfigureAwait(false);
        // keepInMemory:false ⇒ 这张位图归调用方独占，不释放就是每次进页面漏 256 KB
        bmp?.Dispose();

        if (ct.IsCancellationRequested) return null;
        return TryGetLocalImageSource(species, form, shiny);
    }

    /// <summary>
    /// Returns a cached <see cref="SKBitmap"/> if the sprite has already been
    /// loaded this session, otherwise <c>null</c> (non-blocking).
    /// </summary>
    public static SKBitmap? GetCached(ushort species, byte form, bool shiny)
    {
        var slug = GetHomeSlug(species, form);
        lock (_lock)
            return MemGet(MemKey(slug, shiny));
    }

    /// <summary>这一箱里是否还有内存取不到的 HOME 图（供后台补图循环判断是否继续重试）。</summary>
    public static bool HasMissing(IEnumerable<(ushort species, byte form, bool shiny)> slots)
    {
        foreach (var s in slots)
        {
            if (s.species == 0) continue;
            var slug = GetHomeSlug(s.species, s.form);
            lock (_lock)
            {
                if (MemGet(MemKey(slug, s.shiny)) is null)
                    return true;
            }
        }
        return false;
    }

    // 用户主动重试（退回首页再进来）时清掉 10 秒退避；同一只 3 秒内只放行一次，防止反复进出打死网络
    private static readonly Dictionary<string, DateTime> _lastManualRetry = [];
    private const int ManualRetryMinIntervalSeconds = 3;

    /// <summary>
    /// 视为"用户主动重试"：清掉这些 key 的网络退避，让重新进页面时立刻再试一次。
    /// 只清退避，不动 <see cref="_failed"/>（那些是全源确认 404，重试没有意义）。
    /// </summary>
    public static void ResetBackoff(IEnumerable<(ushort species, byte form, bool shiny)> slots)
    {
        var now = DateTime.UtcNow;
        foreach (var s in slots)
        {
            if (s.species == 0) continue;
            var slug = GetHomeSlug(s.species, s.form);
            var mkey = MemKey(slug, s.shiny);
            lock (_lock)
            {
                if (_lastManualRetry.TryGetValue(mkey, out var last)
                    && (now - last).TotalSeconds < ManualRetryMinIntervalSeconds)
                    continue;
                _lastManualRetry[mkey] = now;
                _retryAt.Remove(mkey);
            }
        }
    }

    /// <summary>
    /// Returns the HOME sprite for <paramref name="species"/>/<paramref name="form"/>,
    /// downloading it on first access and caching to disk.
    /// Returns <c>null</c> if the download fails or no HOME sprite exists for this form.
    /// </summary>
    public static async Task<SKBitmap?> GetOrDownloadAsync(ushort species, byte form, bool shiny, bool keepInMemory = true)
    {
        if (species == 0) return null;

        var slug = GetHomeSlug(species, form); // always non-null; unknown forms use base slug
        var mkey = MemKey(slug, shiny);

        // 1. Memory cache
        //    keepInMemory:false 的调用方是"借完就 Dispose"（见 GetImageSourceAsync），
        //    直接给它共享实例会把 LRU 里正在被绘制的那张释放掉，所以命中时要给副本。
        lock (_lock)
        {
            if (MemGet(mkey) is { } hit)
                return keepInMemory ? hit : hit.Copy();
        }

        // 2. Disk cache（优先读 256 缩略，缺失才从原图生成）
        if (LoadFromDisk(slug, shiny) is { } diskBmp)
        {
            if (keepInMemory) lock (_lock) MemPut(mkey, diskBmp);
            return diskBmp;
        }

        // 3. Network download (deduplicated)
        lock (_lock)
        {
            if (_inFlight.Contains(mkey)) return null;
            if (_failed.Contains(mkey)) return null;   // 全源明确 404：本会话不再试
            if (_retryAt.TryGetValue(mkey, out var at) && DateTime.UtcNow < at) return null;  // 退避中
            _inFlight.Add(mkey);
        }

        try
        {
            var (bytes, definitive404) = await DownloadAsync(slug, shiny).ConfigureAwait(false);

            // 形态在 PokeAPI 没有独立图（如舞步形态 741-pom-pom 实测 404）时，
            // 回退基础形态的高清图并写回形态缓存，避免永远掉到内置像素图。
            if (bytes is null && form != 0)
                (bytes, definitive404) = await DownloadBaseFormAsync(species, shiny, keepInMemory).ConfigureAwait(false);

            if (bytes is null)
            {
                lock (_lock)
                {
                    if (definitive404) _failed.Add(mkey);
                    else _retryAt[mkey] = DateTime.UtcNow.AddSeconds(NetworkRetryDelaySeconds);
                }
                return null;
            }

            lock (_lock)
            {
                _failed.Remove(mkey);
                _retryAt.Remove(mkey);
            }

            await SaveBytesAsync(DiskPath(slug, shiny), bytes).ConfigureAwait(false);

            // 落盘后统一走缩略管线：能生成 256 缩略就只留缩略在内存，避免常驻 512 原图
            var saved = LoadFromDisk(slug, shiny);
            if (saved is not null && keepInMemory)
                lock (_lock) MemPut(mkey, saved);
            return saved;
        }
        finally
        {
            lock (_lock) _inFlight.Remove(mkey);
        }
    }

    /// <summary>
    /// 基础形态（form 0）的 HOME 图：先读磁盘，没有再联网下载并落盘。
    /// 返回值第二项同 <see cref="DownloadAsync"/>：只有全源 404 才允许写负缓存。
    /// </summary>
    private static async Task<(byte[]? Bytes, bool Definitive404)> DownloadBaseFormAsync(ushort species, bool shiny, bool keepInMemory = true)
    {
        var baseSlug = species.ToString();
        var basePath = DiskPath(baseSlug, shiny);

        try
        {
            if (File.Exists(basePath) && new FileInfo(basePath).Length > 100)
                return (await File.ReadAllBytesAsync(basePath).ConfigureAwait(false), false);
        }
        catch { }

        var mkey = MemKey(baseSlug, shiny);
        lock (_lock)
        {
            if (_inFlight.Contains(mkey)) return (null, false);   // 别处正在下，稍后重试即可
            if (_failed.Contains(mkey)) return (null, true);
            if (_retryAt.TryGetValue(mkey, out var at) && DateTime.UtcNow < at) return (null, false);
            _inFlight.Add(mkey);
        }
        try
        {
            var (bytes, definitive404) = await DownloadAsync(baseSlug, shiny).ConfigureAwait(false);
            if (bytes is not null)
            {
                await SaveBytesAsync(basePath, bytes).ConfigureAwait(false);
                lock (_lock)
                {
                    _failed.Remove(mkey);
                    _retryAt.Remove(mkey);
                }
                var saved = LoadFromDisk(baseSlug, shiny);
                if (saved is not null)
                {
                    // 调用方不要共享缓存时，这份只为回退字节而解码，留下来就是泄漏
                    if (keepInMemory) lock (_lock) MemPut(mkey, saved);
                    else saved.Dispose();
                }
            }
            else
            {
                lock (_lock)
                {
                    if (definitive404) _failed.Add(mkey);
                    else _retryAt[mkey] = DateTime.UtcNow.AddSeconds(NetworkRetryDelaySeconds);
                }
            }
            return (bytes, definitive404);
        }
        catch
        {
            return (null, false);
        }
        finally
        {
            lock (_lock) _inFlight.Remove(mkey);
        }
    }

    /// <summary>清空会话级负缓存（用户点"补下载"或网络恢复时调用）。</summary>
    public static void ClearFailures()
    {
        lock (_lock)
        {
            _failed.Clear();
            _retryAt.Clear();
        }
    }

    /// <summary>
    /// Preloads HOME sprites for a box in parallel（最多 8 只同时下载，避免开箱瞬间堆几十条慢连接）。
    /// onSlotDone 每补好一只就回调一次（线程池线程），用于渐进重绘。
    /// </summary>
    public static async Task PreloadAsync(
        IEnumerable<(ushort species, byte form, bool shiny)> slots,
        Action? onSlotDone = null,
        int concurrency = PreloadConcurrency,
        bool keepInMemory = true,
        CancellationToken ct = default)
    {
        var list = slots.Where(s => s.species != 0).Distinct().ToList();
        if (list.Count == 0) return;

        using var sem = new SemaphoreSlim(Math.Max(1, concurrency));
        var tasks = list.Select(async s =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                await GetOrDownloadAsync(s.species, s.form, s.shiny, keepInMemory).ConfigureAwait(false);
            }
            finally
            {
                sem.Release();
                if (onSlotDone is not null)
                {
                    try { onSlotDone(); } catch { /* 回调失败不影响补图 */ }
                }
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    // ── Internals ─────────────────────────────────────────────────────────────

    /// <summary>网络类失败后的默认退避秒数（联网恢复事件会提前清零）。</summary>
    private const int NetworkRetryDelaySeconds = 10;

    private const int PreloadConcurrency = 8;

    /// <summary>
    /// 多源并发抢答：主源 → gh-proxy 镜像 → jsDelivr 同时发出，谁先拿到有效内容就用谁。
    /// 原来是一个源等满 8 秒×2 次再换下一个，国内直连 GitHub raw 时单只最坏 48 秒，这就是"开箱很久才出图"的主因。
    /// Definitive404 只有在「每个源都明确 404 / 返回空内容、且没有任何超时或连接错误」时才为真。
    /// </summary>
    private static async Task<(byte[]? Bytes, bool Definitive404)> DownloadAsync(string slug, bool shiny)
    {
        var urls = SpriteSourceConfig.ForHome(slug, shiny).ToArray();
        if (urls.Length == 0) return (null, true);

        var pending = urls.Select(FetchSourceAsync).ToList();
        bool softFailure = false;

        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(finished);
            var (bytes, notFound) = await finished.ConfigureAwait(false);
            if (bytes is not null) return (bytes, false);
            if (!notFound) softFailure = true;
        }
        return (null, !softFailure);
    }

    /// <summary>单源取图：单次尝试、3 秒超时（断网时快速失败，避免几十个格子排队等超时）。NotFound 只代表"这一个源明确没有"。</summary>
    private static async Task<(byte[]? Bytes, bool NotFound)> FetchSourceAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var bytes = await Http.GetByteArrayAsync(url, cts.Token).ConfigureAwait(false);
            return bytes.Length > 100 ? (bytes, false) : (null, true);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
        {
            return (null, true);
        }
        catch
        {
            return (null, false);
        }
    }

    /// <summary>写入缓存：先写 .part 再改名，避免半截文件被当成有效缓存。</summary>
    internal static async Task SaveBytesAsync(string path, byte[] bytes, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".part";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    // ── LRU / 缩略 ────────────────────────────────────────────────────────────

    /// <summary>LRU 读取：命中即挪到队尾。</summary>
    private static SKBitmap? MemGet(string key)
    {
        if (!_mem.TryGetValue(key, out var bmp)) return null;
        _memOrder.Remove(key);
        _memOrder.Add(key);
        return bmp;
    }

    /// <summary>
    /// LRU 写入，超限只摘引用不 Dispose：绘制可能正好用到被淘汰的那张，
    /// 直接释放会让 Skia 在画布上读到已释放内存。交给 GC 回收即可。
    /// </summary>
    private static void MemPut(string key, SKBitmap bmp)
    {
        if (_mem.TryGetValue(key, out var old) && ReferenceEquals(old, bmp)) return;
        _mem[key] = bmp;
        _memOrder.Remove(key);
        _memOrder.Add(key);
        while (_memOrder.Count > MemCapacity)
        {
            var victim = _memOrder[0];
            _memOrder.RemoveAt(0);
            _mem.Remove(victim);
        }
    }

    /// <summary>读磁盘：有 256 缩略且不比原图旧就直接用，否则从原图生成一次并落盘。</summary>
    private static SKBitmap? LoadFromDisk(string slug, bool shiny)
    {
        try
        {
            var src = DiskPath(slug, shiny);
            if (!File.Exists(src) || new FileInfo(src).Length <= 100) return null;

            var thumb = ThumbPath(slug, shiny);
            if (File.Exists(thumb) && File.GetLastWriteTimeUtc(thumb) >= File.GetLastWriteTimeUtc(src))
            {
                var cachedThumb = SKBitmap.Decode(thumb);
                if (cachedThumb is not null) return cachedThumb;
            }

            var full = SKBitmap.Decode(src);
            if (full is null) return null;
            var reduced = MakeThumb(full);
            if (reduced is null) return full;   // 缩放失败就直接用原图，功能优先
            full.Dispose();
            SaveThumb(thumb, reduced);
            return reduced;
        }
        catch { return null; }
    }

    /// <summary>按最长边缩到 256（HOME 立绘是 512×512）。</summary>
    private static SKBitmap? MakeThumb(SKBitmap src)
    {
        int longest = Math.Max(src.Width, src.Height);
        int w = src.Width, h = src.Height;
        if (longest > ThumbSize)
        {
            double k = (double)ThumbSize / longest;
            w = Math.Max(1, (int)Math.Round(src.Width * k));
            h = Math.Max(1, (int)Math.Round(src.Height * k));
        }
        if (w == src.Width && h == src.Height) return src.Copy();
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
#pragma warning disable CS0618 // SKFilterQuality 在当前 SkiaSharp 版本仍可用，仅标记过时
        return src.Resize(info, SKFilterQuality.High);
#pragma warning restore CS0618
    }

    /// <summary>写 WebP q90 缩略（alpha 由 libwebp 无损保存）。失败不影响主流程，下次再试。</summary>
    private static void SaveThumb(string path, SKBitmap bmp)
    {
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Webp, 90);
            if (data is null) return;
            // 临时名带 Guid：滑行预热、窗口预热、后台补图可能同时写同一张，固定名会互相踩掉
            tmp = $"{path}.{Guid.NewGuid():N}.part";
            using (var fs = File.Create(tmp)) data.SaveTo(fs);
            File.Move(tmp, path, overwrite: true);
            tmp = null; // 已改名，不需要清理
        }
        catch
        {
            if (tmp is not null)
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    /// <summary>精灵包重导入后调用：丢掉旧缩略与内存副本，下次按新图重建。</summary>
    public static void Forget(string slug, bool shiny)
    {
        var mkey = MemKey(slug, shiny);
        lock (_lock)
        {
            _mem.Remove(mkey);
            _memOrder.Remove(mkey);
        }
        try { File.Delete(ThumbPath(slug, shiny)); } catch { }
    }

    private static string ThumbPath(string slug, bool shiny)
        => shiny
            ? Path.Combine(ThumbRoot, "shiny", $"{slug}.webp")
            : Path.Combine(ThumbRoot, $"{slug}.webp");

    private static string MemKey(string slug, bool shiny)
        => shiny ? $"s:{slug}" : $"n:{slug}";

    private static string DiskPath(string slug, bool shiny)
        => shiny
            ? Path.Combine(CacheRoot, "shiny", $"{slug}.png")
            : Path.Combine(CacheRoot, $"{slug}.png");
}
