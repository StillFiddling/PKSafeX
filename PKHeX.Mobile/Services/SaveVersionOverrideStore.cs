using System.Text.Json;
using PKHeX.Core;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 首页长按手动选版本（1.4.0，初/二/三代）的持久化覆盖表。
/// 按存档 FileUri 绑定，只记录用户明确选择的 GameVersion；不写入存档字节，
/// 与 SaveIndexCache 解耦，避免缓存重建/后台重扫把手动结果冲掉。
/// </summary>
public static class SaveVersionOverrideStore
{
    private const string FileName = "save_version_overrides.json";

    private static readonly object Gate = new();
    private static Dictionary<string, GameVersion>? _cache;

    private static string FilePath => Path.Combine(FileSystem.AppDataDirectory, FileName);

    public static bool TryGet(string? fileUri, out GameVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(fileUri))
            return false;
        lock (Gate)
        {
            return LoadCore().TryGetValue(fileUri, out version);
        }
    }

    public static void Set(string fileUri, GameVersion version)
    {
        if (string.IsNullOrWhiteSpace(fileUri))
            return;
        lock (Gate)
        {
            var map = LoadCore();
            if (map.TryGetValue(fileUri, out var old) && old == version)
                return;
            map[fileUri] = version;
            PersistCore(map);
        }
    }

    public static bool Remove(string fileUri)
    {
        if (string.IsNullOrWhiteSpace(fileUri))
            return false;
        lock (Gate)
        {
            var map = LoadCore();
            if (!map.Remove(fileUri))
                return false;
            PersistCore(map);
            return true;
        }
    }

    private static Dictionary<string, GameVersion> LoadCore()
    {
        if (_cache is not null)
            return _cache;

        var map = new Dictionary<string, GameVersion>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (raw is not null)
                {
                    foreach (var (uri, value) in raw)
                    {
                        if (Enum.TryParse<GameVersion>(value, out var version))
                            map[uri] = version;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("SaveVersionOverrideStore.Load", ex);
        }

        _cache = map;
        return map;
    }

    private static void PersistCore(Dictionary<string, GameVersion> map)
    {
        try
        {
            var raw = map.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
            var json = JsonSerializer.Serialize(raw);
            var path = FilePath;
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            CrashLog.Write("SaveVersionOverrideStore.Save", ex);
        }
    }
}