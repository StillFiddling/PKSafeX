#if ANDROID
using Android.App;
using Android.Content;
using Android.Hardware.Display;
using Android.Views;

namespace PKHeX.Mobile.Services;

public static partial class SecondaryDisplayBridge
{
    internal static Display? ResolveDisplay()
    {
        try
        {
            // CurrentActivity 在页面早于窗口/Activity 就绪时会为 null，这里退回 Application.Context：
            // DisplayManager 从应用 Context 拿到的显示列表和从 Activity 拿到的完全一样，
            // 少了这个兜底，页面第一次布局就会把「设备有副屏」误判成「没有」。
            var context = (Context?)Microsoft.Maui.ApplicationModel.Platform.CurrentActivity
                          ?? Android.App.Application.Context;
            if (context is null) return null;
            var dm = context.GetSystemService(Context.DisplayService) as DisplayManager;
            var all = dm?.GetDisplays();
            if (all is null || all.Length == 0) return null;
            // displayId 0 是主屏；其余（外接屏 / 系统辅助显示设备）都算副屏，取 id 最大的那块
            return all.Where(d => d.DisplayId != 0).OrderByDescending(d => d.DisplayId).FirstOrDefault();
        }
        catch (Exception ex)
        {
            CrashLog.Write("SecondaryDisplayBridge.Resolve", ex);
            return null;
        }
    }

    public static partial bool HasSecondaryCore() => ResolveDisplay() is not null;

    /// <summary>给下屏窗口（BottomScreen）用：取那块副屏对象，没有就 null。</summary>
    internal static Android.Views.Display? ResolveSecondaryDisplay() => ResolveDisplay();

    /// <summary>副屏真实像素 ÷ 副屏自己的密度 = 这块屏的 dp 尺寸（布局要用它给下屏定框）。</summary>
    public static partial bool TryGetSecondarySizeCore(out double widthDp, out double heightDp)
    {
        widthDp = heightDp = 0;
        try
        {
            var display = ResolveDisplay();
            if (display is null) return false;

            var size = new Android.Graphics.Point();
            display.GetRealSize(size);
            if (size.X <= 0 || size.Y <= 0) return false;

            var metrics = new Android.Util.DisplayMetrics();
#pragma warning disable CA1422 // GetRealMetrics 在 API31 标记过时，但仍是取副屏自身密度的可靠途径
            display.GetRealMetrics(metrics);
#pragma warning restore CA1422
            int dpi = (int)metrics.DensityDpi;
            double dens = dpi > 0 ? dpi : 160;
            widthDp  = size.X * 160.0 / dens;
            heightDp = size.Y * 160.0 / dens;
            return true;
        }
        catch (Exception ex)
        {
            CrashLog.Write("SecondaryDisplayBridge.Size", ex);
            return false;
        }
    }
}
#endif
