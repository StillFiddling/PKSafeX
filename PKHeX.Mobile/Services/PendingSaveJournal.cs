using System.Text.Json;
using PKHeX.Core;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 切后台的「待写回快照」日志。
///
/// 背景：箱内整理只改内存，正常离开页面会写盘；但玩家整理完直接按 Home / 上滑进后台时，
/// 页面不会走 OnDisappearing，紧接着被系统杀进程，这次整理就丢了。
///
/// 做法：OnStop 时若仍有未落盘的箱子整理，把「整份内存存档字节 + 基线指纹」落到 AppData，
/// 体积是一次 Write() 的大小（几 MB，OnStop 内几十毫秒）。
/// 回来（或重启后再次进入该存档的箱子页）时按指纹判定：
///   · 磁盘未变 → 静默写回快照，用户无感；
///   · 磁盘被游戏更新过 → 交给页面弹三选一，绝不静默覆盖游戏进度。
///
/// 注意：这里刻意存「整份存档」而不是「差了几个格子」——箱子移动是多格、可链式的改动，
/// 重放到磁盘新副本上容易换错格；整份存下来则零重放风险，代价只是磁盘多几 MB。
/// </summary>
public static class PendingSaveJournal
{
    public const int Version = 1;

    private const string MetaFileName     = "meta.json";
    private const string SnapshotFileName = "snapshot.bin";

    public static string Dir          => Path.Combine(FileSystem.AppDataDirectory, "pending-save");
    public static string MetaPath     => Path.Combine(Dir, MetaFileName);
    public static string SnapshotPath => Path.Combine(Dir, SnapshotFileName);

    /// <summary>由箱子页注册：有未落盘整理时返回快照，没有则返回 null。OnStop 时同步调用。</summary>
    public static Func<PendingSnapshot?>? CaptureProvider;

    /// <summary>
    /// 由箱子页注册：从后台回到前台时消费快照（写回 / 三选一）。
    /// 只有箱子页可见时才注册，所以首页、设置页回来不会被弹窗打扰。
    /// </summary>
    public static Func<Task>? ResumeHandler;

    /// <summary>Activity.OnResume 调用：回到前台时若还有未消费的快照，交给箱子页处理。</summary>
    public static void OnAppResumed()
    {
        var handler = ResumeHandler;
        if (handler is null) return;
        if (!TryReadMeta(out _)) return;

        // 放到主线程、让回前台后的布局先跑完一帧，避免弹窗压在页面初始化上
        Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread(async () =>
        {
            try { await handler(); }
            catch (Exception ex) { CrashLog.Write("PendingSaveJournal.Resume", ex); }
        });
    }

    public sealed record PendingSnapshot(
        string   Uri,
        string   FileName,
        string   Baseline,
        byte[]   Bytes,
        DateTime Time);

    public sealed class Meta
    {
        public int    Version      { get; set; }
        public string Uri          { get; set; } = "";
        public string FileName     { get; set; } = "";
        public string Baseline     { get; set; } = "";
        public long   TimeUtcTicks { get; set; }
        public int    Length       { get; set; }
    }

    /// <summary>切后台时调用（Activity.OnStop）。无整理、无 URI 或写失败都静默跳过。</summary>
    public static void Capture()
    {
        try
        {
            var snap = CaptureProvider?.Invoke();
            if (snap is null || string.IsNullOrEmpty(snap.Uri) || snap.Bytes.Length == 0) return;

            Directory.CreateDirectory(Dir);

            // 先写快照、后写 meta：meta 存在即代表快照可用，避免读到半截快照
            WriteAtomic(SnapshotPath, snap.Bytes);

            var meta = new Meta
            {
                Version      = Version,
                Uri          = snap.Uri,
                FileName     = snap.FileName,
                Baseline     = snap.Baseline,
                TimeUtcTicks = snap.Time.ToUniversalTime().Ticks,
                Length       = snap.Bytes.Length,
            };
            WriteAtomic(MetaPath, JsonSerializer.SerializeToUtf8Bytes(meta));

            DiagLog.Add($"[JOURNAL] captured {snap.FileName} {snap.Bytes.Length}B baseline={(snap.Baseline.Length > 8 ? snap.Baseline[..8] : "empty")}");
        }
        catch (Exception ex)
        {
            CrashLog.Write("PendingSaveJournal.Capture", ex);
        }
    }

    /// <summary>读取 meta；不存在、版本不符、字段缺失都返回 false。</summary>
    public static bool TryReadMeta(out Meta meta)
    {
        meta = new Meta();
        try
        {
            if (!File.Exists(MetaPath)) return false;
            var bytes = File.ReadAllBytes(MetaPath);
            var parsed = JsonSerializer.Deserialize<Meta>(bytes);
            if (parsed is null || parsed.Version != Version) return false;
            if (string.IsNullOrEmpty(parsed.Uri)) return false;
            if (parsed.Length <= 0) return false;
            // 超过 7 天没人回来处理：当作过期，释放这几 MB
            if (parsed.TimeUtcTicks > 0
                && DateTime.UtcNow.Ticks - parsed.TimeUtcTicks > TimeSpan.FromDays(7).Ticks)
            {
                Clear();
                return false;
            }
            meta = parsed;
            return true;
        }
        catch (Exception ex)
        {
            CrashLog.Write("PendingSaveJournal.TryReadMeta", ex);
            return false;
        }
    }

    /// <summary>读取快照字节；缺失或长度不符返回 null。</summary>
    public static byte[]? ReadSnapshot(Meta meta)
    {
        try
        {
            if (!File.Exists(SnapshotPath)) return null;
            var bytes = File.ReadAllBytes(SnapshotPath);
            if (bytes.Length != meta.Length) return null;
            return bytes;
        }
        catch (Exception ex)
        {
            CrashLog.Write("PendingSaveJournal.ReadSnapshot", ex);
            return null;
        }
    }

    /// <summary>清除快照与 meta（消费完成或判定无效时）。</summary>
    public static void Clear()
    {
        try
        {
            if (File.Exists(MetaPath))     File.Delete(MetaPath);
            if (File.Exists(SnapshotPath)) File.Delete(SnapshotPath);
            try { if (File.Exists(SnapshotPath + ".tmp")) File.Delete(SnapshotPath + ".tmp"); } catch { }
        }
        catch (Exception ex)
        {
            CrashLog.Write("PendingSaveJournal.Clear", ex);
        }
    }

    /// <summary>meta 里的快照时间（本地时间，给提示文案用）。</summary>
    public static DateTime TimeOf(Meta meta)
        => new DateTime(meta.TimeUtcTicks, DateTimeKind.Utc).ToLocalTime();

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }
}
