using Android.App;
using Android.Content;

namespace PKHeX.Mobile.Services;

public static partial class BottomScreen
{
    /// <summary>本进程里已经启动的那个下屏 Activity（没有就是 null）。</summary>
    internal static BottomDisplayActivity? Activity { get; set; }

    public static partial bool IsOpenCore() => Activity is { IsFinishing: false, IsDestroyed: false };

    static partial void ShowCore()
    {
        // 布局阶段会反复调到这里，用 IsOpen 去重即可；拉起时机交给 MainActivity.OnCreate，
        // 放在主屏首帧之前：晚了会打断主屏的开场动画，主屏会一直停在启动图上。
        LaunchNow();
    }

    static void LaunchNow()
    {
        try
        {
            var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity;
            var display = SecondaryDisplayBridge.ResolveSecondaryDisplay();
            if (activity is null)
            {
                DiagLog.Add("[BOTTOM] no activity");
                return;
            }
            if (display is null)
            {
                DiagLog.Add("[BOTTOM] no secondary display");
                return;
            }

            if (IsOpenCore())
            {
                // 已经开着（布局会反复调到这里）：不重复拉起，只在换了显示器时重建
                if (Activity?.Display?.DisplayId == display.DisplayId) return;
                HideCore();
            }

            var intent = new Intent(activity, typeof(BottomDisplayActivity));
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.MultipleTask | ActivityFlags.NoAnimation);

            var options = ActivityOptions.MakeBasic();
            options.SetLaunchDisplayId(display.DisplayId);
            activity.StartActivity(intent, options.ToBundle());

            DiagLog.Add($"[BOTTOM] launch -> display {display.DisplayId}");
        }
        catch (Exception ex)
        {
            CrashLog.Write("BottomScreen.Show", ex);
            DiagLog.Add("[BOTTOM] launch failed: " + ex.Message);
        }
    }

    static partial void HideCore()
    {
        try
        {
            Activity?.Finish();
        }
        catch (Exception ex)
        {
            CrashLog.Write("BottomScreen.Hide", ex);
        }
        finally
        {
            Activity = null;
            // 下屏关了就不再是双屏：把上屏的「永不做输入法目标」标志清掉，恢复系统键盘
            try { MainActivity.Current?.ApplyImeTargetPolicy(); } catch { }
        }
    }

    /// <summary>
    /// 把下屏 Activity 提到前台，让它的窗口拿到窗口焦点（输入连接建立的前提）。
    /// SingleInstance：再次 StartActivity 不会重建实例，只走 onNewIntent 并把任务提到前台，
    /// 下屏页面内容原样保留。启动自己的 Activity 不需要任何额外权限。
    /// </summary>
    static partial void FocusWindowCore()
    {
        try
        {
            var main = MainActivity.Current;
            if (main is null || !IsOpenCore()) return;
            var display = SecondaryDisplayBridge.ResolveSecondaryDisplay();
            if (display is null) return;

            var intent = new Intent(main, typeof(BottomDisplayActivity));
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.MultipleTask | ActivityFlags.NoAnimation);
            var options = ActivityOptions.MakeBasic();
            options.SetLaunchDisplayId(display.DisplayId);
            main.StartActivity(intent, options.ToBundle());
            DiagLog.Add("[BOTTOM] focus request");
        }
        catch (Exception ex)
        {
            DiagLog.Add("[BOTTOM] focus failed: " + ex.Message);
        }
    }
}
