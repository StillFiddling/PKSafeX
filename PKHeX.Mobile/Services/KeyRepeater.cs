using System;
using System.Threading;
using System.Threading.Tasks;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 手柄「按住连发」：按下时启动（先等 <c>delayMs</c>，之后每 <c>intervalMs</c> 调一次 step），
/// 松手 / 页面离开时 <see cref="Stop"/>。
///
/// 为什么页面自己要造重复：<c>MainActivity.DispatchKeyEvent</c> 把 <c>RepeatCount&gt;0</c> 的
/// 系统重复事件全吞了（①-03 为修按住 L1/R1 连翻页），所以任何页面都不能指望系统连发。
///
/// step 返回 false 表示「已经到头了」，重复器自行停止，不用页面再判断一次。
/// </summary>
public sealed class KeyRepeater
{
    private CancellationTokenSource? _cts;

    public bool IsRunning => _cts is not null;

    public void Start(int delayMs, int intervalMs, Func<bool> step)
    {
        Stop();

        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token);
                while (!token.IsCancellationRequested)
                {
                    bool go = false;
                    await MainThread.InvokeOnMainThreadAsync(() => go = step());
                    if (!go) break;                       // 到边界：自然停
                    await Task.Delay(intervalMs, token);
                }
            }
            catch (OperationCanceledException) { }
            catch { /* 页面已卸载之类的异常，忽略 */ }
            finally
            {
                if (ReferenceEquals(_cts, cts)) _cts = null;
                cts.Dispose();
            }
        });
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = null;
    }
}