using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 游戏图标（Resources/Raw/gameicons/*.png / *.jpg）的统一取图入口。
///
/// 背景：这些图标是 MauiAsset，只能走 OpenAppPackageFileAsync 流读取。此前各处直接
/// 用 ImageSource.FromStream(打开 asset)，而 StreamImageSource 每次被 Image 加载时都会
/// 重新调用工厂——于是「快速切存档」和「转屏重绑」时每个 Image 都要重新读一次 asset
/// 再解码，界面会出现图标短暂空白。
///
/// 这里做一层字节缓存：每个图标只从 asset 读一次，之后每次取图只是把内存字节包成
/// MemoryStream，省掉 asset 打开/解压那一段（512px 图标差别最明显）。全部 39 张都
/// 命中时约 1.7 MB，不需要淘汰。
/// </summary>
public static class GameIconCache
{
    private const string AssetPrefix = "gameicons/";

    private static readonly ConcurrentDictionary<string, Task<byte[]?>> Cache = new();

    /// <summary>取图标 ImageSource（iconFile 为文件名，如 "y.png"）。缺文件时返回空流，不抛异常。</summary>
    public static ImageSource GetSource(string iconFile)
        => ImageSource.FromStream(async ct =>
        {
            var bytes = await LoadAsync(AssetPrefix + iconFile).WaitAsync(ct).ConfigureAwait(false);
            return bytes is null ? new MemoryStream(Array.Empty<byte>()) : new MemoryStream(bytes, writable: false);
        });

    /// <summary>取图标原始字节（可能为 null）；同一图标只读一次 asset。</summary>
    public static async Task<byte[]?> GetBytesAsync(string iconFile, CancellationToken ct = default)
    {
        var bytes = await LoadAsync(AssetPrefix + iconFile).WaitAsync(ct).ConfigureAwait(false);
        return bytes;
    }

    private static Task<byte[]?> LoadAsync(string assetPath)
        => Cache.GetOrAdd(assetPath, static p => ReadAssetAsync(p));

    private static async Task<byte[]?> ReadAssetAsync(string assetPath)
    {
        try
        {
            await using var src = await FileSystem.OpenAppPackageFileAsync(assetPath).ConfigureAwait(false);
            using var ms = new MemoryStream();
            await src.CopyToAsync(ms).ConfigureAwait(false);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 启动预热：把 gameicons 目录下的图标字节一次性读进内存（全部约 1.7 MB）。
    /// 首页首次绑定图标时就不再等 asset 解压，避免"先空白一会儿再一张张冒出"。
    /// 失败不影响功能，只是退回按需读取。
    /// </summary>
    public static async Task PrewarmAsync()
    {
        try
        {
            var names = ListIconFiles();
            if (names.Count == 0)
                return;

            await Task.WhenAll(names.Select(n => LoadAsync(AssetPrefix + n))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CrashLog.Write("GameIconCache.Prewarm", ex);
        }
    }

    /// <summary>列出 APK 内 gameicons 目录下的图片文件名（仅 Android 可枚举 asset 目录）。</summary>
    private static List<string> ListIconFiles()
    {
        var list = new List<string>();
#if ANDROID
        try
        {
            var assets = Microsoft.Maui.ApplicationModel.Platform.AppContext?.Assets;
            var entries = assets?.List("gameicons") ?? Array.Empty<string>();
            foreach (var name in entries)
            {
                var lower = name.ToLowerInvariant();
                if (lower.EndsWith(".png") || lower.EndsWith(".jpg") || lower.EndsWith(".jpeg"))
                    list.Add(name);
            }
        }
        catch
        {
            // 枚举失败就退回按需读取
        }
#endif
        return list;
    }
}
