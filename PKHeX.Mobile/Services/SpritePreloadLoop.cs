namespace PKHeX.Mobile.Services;

/// <summary>
/// 后台补图循环：先跑一次，仍有缺图就按 3 / 6 / 12 / 24 秒退避重试，
/// 用来在"断网进场 → 中途联网"时把 HOME 立绘补回来，不依赖任何网络状态权限。
/// 页面离开或切箱时调用 <see cref="Cancel"/> 立刻停。
/// </summary>
public sealed class SpritePreloadLoop
{
    // 首轮从 10 秒缩到 3 秒：恢复联网后能更快动起来；后续仍阶梯拉开，避免长时间空转。
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(6),
        TimeSpan.FromSeconds(12),
        TimeSpan.FromSeconds(24),
    ];

    private CancellationTokenSource? _cts;

    public void Start(
        Func<Task> fetch,
        Func<bool> stillRelevant,
        Func<bool> stillMissing,
        Action onUpdated)
    {
        Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = RunAsync(fetch, stillRelevant, stillMissing, onUpdated, cts.Token);
    }

    public void Cancel()
    {
        try { _cts?.Cancel(); } catch { /* 已释放 */ }
        _cts = null;
    }

    private static async Task RunAsync(
        Func<Task> fetch,
        Func<bool> stillRelevant,
        Func<bool> stillMissing,
        Action onUpdated,
        CancellationToken token)
    {
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                await fetch().ConfigureAwait(false);
                if (token.IsCancellationRequested || !stillRelevant())
                    return;

                // 重绘必须回 UI 线程（fetch 的续体在线程池上）
                MainThread.BeginInvokeOnMainThread(onUpdated);
                if (!stillMissing())
                    return;
                if (attempt >= Delays.Length)
                    return;

                await Task.Delay(Delays[attempt], token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 页面离开 / 切箱，正常退出
        }
        catch
        {
            // 补图失败不该影响页面，最多等下一轮
        }
    }

    /// <summary>
    /// 把"每补好一只就重绘"的高频回调合并成节流重绘（默认 200ms 一次）。
    /// 连续到达的调用最多延后一个小间隔，不会堆积；重绘统一回 UI 线程执行。
    /// </summary>
    public static Action Coalesce(Action repaint, int minIntervalMs = 200)
    {
        long lastTicks = 0;
        int scheduled = 0;

        return () =>
        {
            if (Interlocked.Exchange(ref scheduled, 1) != 0)
                return; // 已有一个在排队，合并掉

            long now = Environment.TickCount64;
            long wait = minIntervalMs - (now - Interlocked.Read(ref lastTicks));
            if (wait < 0) wait = 0;

            _ = Task.Delay((int)wait).ContinueWith(_ =>
            {
                Interlocked.Exchange(ref lastTicks, Environment.TickCount64);
                Interlocked.Exchange(ref scheduled, 0);
                MainThread.BeginInvokeOnMainThread(repaint);
            });
        };
    }
}
