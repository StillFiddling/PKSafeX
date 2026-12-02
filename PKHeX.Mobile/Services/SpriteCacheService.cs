using System.Net;
using PKHeX.Core;

namespace PKHeX.Mobile.Services;

/// <summary>
/// Downloads animated sprites from the Pokémon Showdown CDN on first request
/// and caches them in AppDataDirectory for fully offline reuse.
///
/// Cache layout:
///   AppDataDirectory/sprites/ani/{slug}.gif
///   AppDataDirectory/sprites/ani-shiny/{slug}.gif
/// </summary>
public static class SpriteCacheService
{
    private static readonly string CacheRoot =
        Path.Combine(FileSystem.AppDataDirectory, "sprites");

    /// <summary>缓存根目录（供 ZIP 导入器写入同一位置）。</summary>
    public static string CacheRootPath => CacheRoot;

    private const string BaseUrl = "https://play.pokemonshowdown.com/sprites";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private const int CdnCooldownSeconds = 60;

    // In-flight deduplication: maps cache key → shared download Task.
    // Callers that arrive while a download is in progress await the same Task
    // rather than returning null, so the sprite appears for all of them on completion.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<string?>> _inFlight = new();

    // 「确认不存在」的 slug（四源全 404 或空内容，且整轮没有任何超时/连接错误）。
    // 只跳过这一只，不牵连其他宝可梦——以前这里会置整会话熔断，导致"点几次都不下载"。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _knownMissing = new();

    // 网络类失败后的冷却期（不是整会话熔断）：到期自动恢复重试。
    private static DateTime _cdnCooldownUntil = DateTime.MinValue;
    private static bool CdnCoolingDown => DateTime.UtcNow < _cdnCooldownUntil;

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

    /// <summary>中止批量下载。</summary>
    public static void StopBulk()
    {
        try { _bulkCts?.Cancel(); } catch { }
    }

    /// <summary>缓存已占磁盘容量（MB）。</summary>
    public static double CacheSizeMb()
    {
        try
        {
            if (!Directory.Exists(CacheRoot)) return 0;
            long total = 0;
            foreach (var f in Directory.EnumerateFiles(CacheRoot, "*.gif", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
            return total / 1024.0 / 1024.0;
        }
        catch { return 0; }
    }

    /// <summary>写入缓存：先写 .part 再改名，避免半截文件被当成有效缓存。</summary>
    private static async Task SaveBytesAsync(string path, byte[] bytes, CancellationToken ct = default)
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

    /// <summary>
    /// Downloads all animated sprites that aren't already cached on disk,
    /// enumerating species 1–<see cref="MaxSpecies"/> plus all known form variants.
    /// Safe to fire-and-forget; progress is observable via <see cref="BulkProgressChanged"/>.
    /// </summary>
    public static async Task BulkDownloadAllAsync(CancellationToken ct = default)
    {
        if (IsBulkDownloading) return;

        _bulkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = _bulkCts.Token;

        var queue = BuildSlugQueue();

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
                    var bytes = await DownloadAsync(item.Slug, item.Shiny).ConfigureAwait(false);
                    if (bytes is not null)
                    {
                        var path = CachePath(item.Slug, item.Shiny);
                        await SaveBytesAsync(path, bytes, ct).ConfigureAwait(false);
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

    /// <summary>How many regular animated sprites are already on disk.</summary>
    public static int CountCached()
    {
        int count = 0;
        var strings = GameInfo.GetStrings("en");
        for (ushort sp = 1; sp <= MaxSpecies; sp++)
        {
            var slug = ToShowdownSlug(strings.Species[sp]);
            if (IsCached(slug, false)) count++;
        }
        return count;
    }

    private static List<(string Slug, bool Shiny)> BuildSlugQueue()
    {
        var seen  = new HashSet<string>(StringComparer.Ordinal);
        var queue = new List<(string Slug, bool Shiny)>(MaxSpecies * 2 + 500);
        var strings = GameInfo.GetStrings("en");

        for (ushort sp = 1; sp <= MaxSpecies; sp++)
        {
            var info     = PersonalTable.SV.GetFormEntry(sp, 0);
            var baseSlug = ToShowdownSlug(strings.Species[sp]);

            EnqueueSlug(baseSlug, seen, queue);

            for (byte form = 1; form < info.FormCount; form++)
            {
                var formName   = ShowdownParsing.GetStringFromForm(form, strings, sp, EntityContext.Gen9);
                var formSuffix = ToShowdownFormSuffix(formName);
                if (formSuffix.Length == 0) continue;

                var slug = $"{baseSlug}-{formSuffix}";
                EnqueueSlug(slug, seen, queue);
            }
        }

        return queue;

        static void EnqueueSlug(string slug, HashSet<string> seen, List<(string, bool)> queue)
        {
            if (!seen.Add(slug)) return;
            if (!IsCached(slug, false)) queue.Add((slug, false));
            if (!IsCached(slug, true))  queue.Add((slug, true));
        }
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns a base64 data URI for the sprite GIF, or <c>null</c> if the
    /// sprite is unavailable (missing from CDN and not cached).
    /// Caches the file on first successful download.
    /// </summary>
    public static async Task<string?> GetDataUriAsync(string slug, bool shiny)
    {
        var cachePath = CachePath(slug, shiny);

        // Cache hit — always serve from disk even when CDN is cooling down
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 50)
            return ToDataUri(await File.ReadAllBytesAsync(cachePath));

        var cacheKey = shiny ? $"ani-shiny/{slug}" : $"ani/{slug}";

        // 这一只在 CDN 上确实没有：直接放弃，不再重复请求
        if (_knownMissing.ContainsKey(cacheKey)) return null;

        // 网络失败后的短暂冷却（60 秒），期间不发起新请求
        if (CdnCoolingDown) return null;

        // Deduplicate concurrent requests for the same slug.
        // GetOrAdd is atomic: all callers for the same key share the same Task and
        // all receive the result when the download completes — no caller gets null
        // just because a download was already in progress.
        var task = _inFlight.GetOrAdd(cacheKey, _ => DownloadAndCacheAsync(slug, shiny, cachePath));
        return await task;
    }

    private enum DownloadOutcome { Ok, NotFound, NetworkError }

    private static async Task<string?> DownloadAndCacheAsync(string slug, bool shiny, string cachePath)
    {
        var cacheKey = shiny ? $"ani-shiny/{slug}" : $"ani/{slug}";
        try
        {
            var (bytes, outcome) = await DownloadAsyncEx(slug, shiny).ConfigureAwait(false);
            if (bytes is null)
            {
                // 只有"四源都明确没有"才记负缓存；网络失败交给冷却期，之后还能重试
                if (outcome == DownloadOutcome.NotFound)
                    _knownMissing[cacheKey] = 1;
                return null;
            }

            await SaveBytesAsync(cachePath, bytes).ConfigureAwait(false);
            _knownMissing.TryRemove(cacheKey, out _);
            return ToDataUri(bytes);
        }
        finally
        {
            // Remove from dictionary so a future request (e.g. after CDN recovers) can retry.
            _inFlight.TryRemove(cacheKey, out _);
        }
    }

    /// <summary>Whether a sprite is already on disk (no network needed).</summary>
    public static bool IsCached(string slug, bool shiny)
    {
        var path = CachePath(slug, shiny);
        return File.Exists(path) && new FileInfo(path).Length > 50;
    }

    // ── Slug helpers (also used by GamePage) ─────────────────────────────────

    /// <summary>
    /// Converts a species display name to a Showdown CDN slug.
    /// E.g. "Mr. Mime" → "mrmime", "Nidoran♀" → "nidoranf".
    /// </summary>
    public static string ToShowdownSlug(string speciesName)
    {
        var s = speciesName.ToLowerInvariant()
            .Replace("♀", "f").Replace("♂", "m")
            .Replace("é", "e");
        return System.Text.RegularExpressions.Regex.Replace(s, "[^a-z0-9]", "");
    }

    /// <summary>
    /// Converts a PKHeX form display name to a Showdown CDN form suffix.
    /// E.g. "Origin Forme" → "origin", "Sandy Cloak" → "sandy".
    /// Returns empty string if no usable suffix can be derived.
    /// </summary>
    public static string ToShowdownFormSuffix(string formName)
    {
        if (string.IsNullOrWhiteSpace(formName)) return "";

        var s = formName.ToLowerInvariant()
            .Replace("é", "e")
            .Replace("♀", "f")
            .Replace("♂", "m");

        string[] dropSuffixes = [" forme", " form", " mode", " cloak", " style",
                                  " size", " rider", " pattern", " face", " plumage"];
        foreach (var suffix in dropSuffixes)
        {
            if (s.EndsWith(suffix, StringComparison.Ordinal))
            {
                s = s[..^suffix.Length];
                break;
            }
        }

        s = s.Replace(' ', '-').Replace('_', '-');
        s = System.Text.RegularExpressions.Regex.Replace(s, "[^a-z0-9-]", "");
        return s.Trim('-');
    }

    // ── Internals ─────────────────────────────────────────────────────────────

    /// <summary>批量下载等只要字节的调用方：网络失败与"确实没有"都返回 null。</summary>
    private static async Task<byte[]?> DownloadAsync(string slug, bool shiny)
        => (await DownloadAsyncEx(slug, shiny).ConfigureAwait(false)).Bytes;

    /// <summary>
    /// 多源逐个尝试：ani → gen5ani → 各自 gh-proxy 镜像，每源最多 2 次。
    /// 返回结果区分三类：拿到字节 / 四源明确没有 / 网络失败（超时、连接错误）。
    /// 只有"明确没有"才允许写 slug 级负缓存；网络失败只进 60 秒冷却，之后仍可重试。
    /// </summary>
    private static async Task<(byte[]? Bytes, DownloadOutcome Outcome)> DownloadAsyncEx(string slug, bool shiny)
    {
        bool sawNetworkError = false;

        foreach (var url in SpriteSourceConfig.ForAnim(slug, shiny))
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                    if (bytes.Length > 50) return (bytes, DownloadOutcome.Ok);
                    break; // 内容无效，换下一个源
                }
                catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound)
                {
                    break; // 404 = 该源确实没有这只，换下一个源
                }
                catch (HttpRequestException)
                {
                    sawNetworkError = true;
                    if (attempt == 0) { await Task.Delay(400).ConfigureAwait(false); continue; }
                    break;
                }
                catch (TaskCanceledException)
                {
                    // 超时属于网络问题，绝不能当成"这只不存在"
                    sawNetworkError = true;
                    if (attempt == 0) { await Task.Delay(400).ConfigureAwait(false); continue; }
                    break;
                }
                catch
                {
                    sawNetworkError = true;
                    break;
                }
            }
        }

        if (sawNetworkError)
        {
            _cdnCooldownUntil = DateTime.UtcNow.AddSeconds(CdnCooldownSeconds);
            return (null, DownloadOutcome.NetworkError);
        }

        return (null, DownloadOutcome.NotFound);
    }

    private static string CachePath(string slug, bool shiny)
    {
        var folder = shiny ? "ani-shiny" : "ani";
        return Path.Combine(CacheRoot, folder, $"{slug}.gif");
    }

    private static string ToDataUri(byte[] gif)
        => $"data:image/gif;base64,{Convert.ToBase64String(gif)}";
}
