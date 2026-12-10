using System.Diagnostics;

namespace PKHeX.Mobile.Services;

/// <summary>
/// P-06 E 打点用的扫描计时累加器（纯观测，不改任何行为）。
///
/// 只在 <c>ScanAllAsync</c> 期间处于激活状态：<c>VerifyCachedAsync</c>、
/// <c>ScanSingleAsync</c> 等增量路径也会调用 <c>ScanFileAsync</c>，
/// 若不设作用域，它们的耗时会被混进全量扫描的数字里，打点就失去意义。
///
/// 扫描本身是串行 await（一个目录读完再读下一个），因此不存在并发累加；
/// 仍加锁是为了防御未来并行化时读到撕裂数据。
/// </summary>
internal static class ScanTiming
{
    private static readonly object Gate = new();

    private static bool   _active;
    private static long   _startTicks;
    private static double _readMs;
    private static double _parseMs;
    private static int    _files;

    /// <summary>开始一轮全量扫描的计时（清零）。</summary>
    public static void Begin()
    {
        lock (Gate)
        {
            _active     = true;
            _startTicks = Stopwatch.GetTimestamp();
            _readMs     = 0;
            _parseMs    = 0;
            _files      = 0;
        }
    }

    /// <summary>结束本轮计时，返回累计值。</summary>
    public static (double ReadMs, double ParseMs, int Files, double TotalMs) End()
    {
        lock (Gate)
        {
            _active = false;
            double total = _startTicks == 0
                ? 0
                : Stopwatch.GetElapsedTime(_startTicks).TotalMilliseconds;
            return (_readMs, _parseMs, _files, total);
        }
    }

    /// <summary>累计「读文件字节」耗时。</summary>
    public static void AddRead(long sinceTicks)
    {
        if (!DiagLog.Enabled) return;
        double ms = Stopwatch.GetElapsedTime(sinceTicks).TotalMilliseconds;
        lock (Gate) { if (_active) _readMs += ms; }
    }

    /// <summary>累计「解析存档」耗时，并按每 10 个文件输出一条进度。</summary>
    public static void AddParse(long sinceTicks)
    {
        if (!DiagLog.Enabled) return;
        double ms = Stopwatch.GetElapsedTime(sinceTicks).TotalMilliseconds;
        int n;
        double elapsed;
        lock (Gate)
        {
            if (!_active) return;
            _parseMs += ms;
            _files++;
            n = _files;
            elapsed = _startTicks == 0 ? 0 : Stopwatch.GetElapsedTime(_startTicks).TotalMilliseconds;
        }
        if (n % 10 == 0)
            DiagLog.Add($"[SCAN] {n} 个文件 累计 {elapsed:F0}ms");
    }
}
