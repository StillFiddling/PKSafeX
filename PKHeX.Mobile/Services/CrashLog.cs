using System.Text;
using Microsoft.Maui.Storage;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 崩溃记录。任何未捕获异常都会写入应用私有目录下的 crash.log，
/// 下次启动时可在首页提示中看到，便于把真实原因反馈出来（无需连电脑抓 logcat）。
/// </summary>
public static class CrashLog
{
    private static bool _installed;
    private static readonly object _lock = new();

    public static string FilePath =>
        Path.Combine(FileSystem.AppDataDirectory, "crash.log");

    /// <summary>挂上全局异常钩子，只做一次。</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex) WriteCrash("Unhandled", ex);
                else WriteCrash("Unhandled", e.ExceptionObject?.ToString() ?? "unknown");
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                // 多半是 fire-and-forget 漏 catch，按业务异常记（照留档，但不弹「异常退出」）
                Write("UnobservedTask", e.Exception);
                e.SetObserved();
            };
        }
        catch
        {
            // 钩子挂不上也不能影响启动
        }
    }

    /// <summary>业务异常：只留档，不触发「上次退出不太正常」弹窗（写盘失败、取图失败等走这里）。</summary>
    public static void Write(string tag, Exception ex) => Write(tag, ex.ToString());

    public static void Write(string tag, string? detail) => Append("BIZ", tag, detail);

    /// <summary>真崩溃：未处理异常、启动装配失败。下次启动会弹提示并进诊断页。</summary>
    public static void WriteCrash(string tag, Exception ex) => WriteCrash(tag, ex.ToString());

    public static void WriteCrash(string tag, string? detail) => Append("CRASH", tag, detail);

    private static void Append(string kind, string tag, string? detail)
    {
        try
        {
            lock (_lock)
            {
                var sb = new StringBuilder();
                sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] [")
                  .Append(kind).Append("] ").AppendLine(tag);
                sb.AppendLine(detail ?? "(null)");
                sb.AppendLine(new string('-', 48));

                // 只保留最近若干条，避免无限增长
                var existing = File.Exists(FilePath) ? File.ReadAllText(FilePath) : string.Empty;
                var merged = sb.ToString() + existing;
                if (merged.Length > 64 * 1024)
                    merged = merged[..(64 * 1024)];

                File.WriteAllText(FilePath, merged, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 写日志失败不要再抛
        }
    }

    public static bool HasLog => SafeExists();

    /// <summary>
    /// 是否存在「真崩溃」记录：有 [CRASH] 才算；整份记录里既无 [CRASH] 也无 [BIZ]（升级前的旧格式）
    /// 按崩溃处理，清除一次后即干净。业务异常（[BIZ]）不算，避免一次写盘失败就弹「上次退出不太正常」。
    /// </summary>
    public static bool HasCrashRecord
    {
        get
        {
            try
            {
                var text = ReadText();
                if (string.IsNullOrEmpty(text)) return false;
                if (text.Contains("[CRASH]")) return true;
                if (text.Contains("[BIZ]")) return false;
                return true;
            }
            catch
            {
                return false;   // 读不到就当没有：宁可少弹一次，也不要误报
            }
        }
    }

    /// <summary>整份记录原文（上限 64KB），供「导出日志」带走。</summary>
    public static string ReadText()
    {
        try
        {
            if (!File.Exists(FilePath)) return string.Empty;
            return File.ReadAllText(FilePath);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>本次启动是否已把崩溃记录展示给用户（诊断页），避免首页再弹一次同一份。</summary>
    public static bool AlertedThisRun { get; set; }

    // ── 启动健康标记：上次启动是否走到了首页初始化完成 ──────────────────────

    private static string BootFlagPath =>
        Path.Combine(FileSystem.AppDataDirectory, "boot.flag");

    /// <summary>启动开始时打标记；若下次启动还看到它，说明上次启动中途死了。</summary>
    public static void MarkBootStarted()
    {
        try { File.WriteAllText(BootFlagPath, DateTime.Now.ToString("O"), new UTF8Encoding(false)); }
        catch { }
    }

    /// <summary>启动走到可用状态后清除标记。</summary>
    public static void MarkBootHealthy()
    {
        try { if (File.Exists(BootFlagPath)) File.Delete(BootFlagPath); }
        catch { }
    }

    public static bool LastBootUnhealthy()
    {
        try { return File.Exists(BootFlagPath); }
        catch { return false; }
    }

    public static string ReadLast(int maxChars = 900)
    {
        try
        {
            if (!File.Exists(FilePath)) return string.Empty;
            var text = File.ReadAllText(FilePath);
            return text.Length <= maxChars ? text : text[..maxChars] + "\n…";
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch { }
    }

    private static bool SafeExists()
    {
        try { return File.Exists(FilePath); }
        catch { return false; }
    }
}
