using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PKHeX.Mobile.Services;

/// <summary>
/// 软键盘输入探针（1.4.0：索尔双屏掌机「编辑器数值无法直接输入修改」专项）。
///
/// 目的：把「键盘弹出来了但数字进不去控件」这件事拆成四层证据，一次抓全，
/// 不再靠猜是哪一层断的：
///   1. 焦点   —— Entry 的 Focused / Unfocused 有没有按预期触发；
///   2. IME    —— 软键盘是否真的可见（WindowInsets.Type.Ime），
///                InputMethodManager 认的目标控件是不是这个 EditText；
///   3. 字符   —— Android 原生 EditText 的 TextWatcher 有没有被触发。
///                键盘在打字、这里一次都不触发 = commitText 根本没到控件；
///   4. 落值   —— MAUI 侧 Entry.TextChanged 与最终 Text，用来区分
///                「字符到了控件但没进 MAUI」和「进了 MAUI 又被覆写回去」。
///
/// 该探针不参与任何业务逻辑：不读存档、不改输入、不加 UI。
/// 日志立即追加落盘（崩溃也不丢），位置：
///   /sdcard/Download/PKSafeX/ime-probe.log            ← 主，用户可用文件管理器直接取走
///   /Android/data/com.pksafe.x/files/ime-probe.log     ← 兜底
///   Cache/ime-probe.log                                ← 再兜底
/// 单个文件超过 512KB 会先改名归档，不会无限长。
/// </summary>
public static class ImeProbe
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> Hooked = new(StringComparer.Ordinal);
    private static string? _path;
    private static bool _headerWritten;
    private static int _seq;

    /// <summary>给一个输入框挂探针。字段名只用于日志对照，重复挂载会被忽略。</summary>
    public static void Attach(Entry? entry, string field)
    {
        if (entry is null || string.IsNullOrEmpty(field)) return;
        if (!Hooked.Add(field)) return;

        entry.Focused += (_, _) =>
        {
            Log("FOCUS", field, Snapshot(entry));
            // 聚焦那一刻软键盘通常还没弹出来，imeVisible 必然是 0。
            // 再补两次延迟采样，才能真正回答「键盘到底弹起来了没有」。
            Delayed(field, entry, 450);
            Delayed(field, entry, 1300);
        };
        entry.Unfocused += (_, _) => Log("BLUR", field, Snapshot(entry));
        entry.TextChanged += (_, e) => Log("MAUI_TEXT", field,
            $"old='{e.OldTextValue}' new='{e.NewTextValue}' len={e.NewTextValue?.Length ?? 0} | {Snapshot(entry)}");

        // Handler 可能此时还没建好：等它出现再挂原生监听。
        entry.HandlerChanged += (_, _) => HookNative(entry, field);
        if (entry.Handler?.PlatformView is not null) HookNative(entry, field);
    }

    /// <summary>记一条探针日志；任何异常都吞掉，绝不因为探针影响业务。</summary>
    public static void Log(string evt, string field, string detail)
    {
        try
        {
            EnsureHeader();
            var line = $"{DateTime.Now:HH:mm:ss.fff} #{++_seq:0000} [{evt}] {field} | {detail}";
            Append(line + Environment.NewLine);
            System.Diagnostics.Debug.WriteLine("[IME] " + line);
        }
        catch { }
    }

    /// <summary>延迟采样一次现场：用来捕捉软键盘弹出之后的 imeVisible / immActive。</summary>
    private static void Delayed(string field, Entry entry, int ms)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ms);
                string snap = "";
                await MainThread.InvokeOnMainThreadAsync(() => snap = Snapshot(entry));
                Log($"FOCUS_+{ms}ms", field, snap);
            }
            catch { }
        });
    }

    private static void HookNative(Entry entry, string field)
    {
#if ANDROID
        try
        {
            if (entry.Handler?.PlatformView is not Android.Widget.EditText et) return;

            var tag = "imeprobe:" + field;
            if (et.Tag?.ToString() == tag) return;   // 已挂过，别重复
            et.Tag = tag;

            et.AddTextChangedListener(new NativeWatcher(field));
            Log("NATIVE_HOOK", field,
                $"inputType=0x{et.InputType:X} focusable={et.Focusable} focusableInTouchMode={et.FocusableInTouchMode} "
                + $"showSoftInputOnFocus={et.ShowSoftInputOnFocus} | {Snapshot(entry)}");
        }
        catch (Exception ex)
        {
            Log("NATIVE_HOOK_ERR", field, ex.GetType().Name + ": " + ex.Message);
        }
#else
        _ = field;
#endif
    }

    /// <summary>当前控件 + 环境的现场快照，每条日志都带，便于按时间线还原。</summary>
    private static string Snapshot(Entry entry)
    {
        var sb = new StringBuilder();
        sb.Append("text='").Append(entry.Text).Append('\'');
        sb.Append(" focus=").Append(entry.IsFocused ? 1 : 0);
        sb.Append(" enabled=").Append(entry.IsEnabled ? 1 : 0);
        sb.Append(" dual=").Append(SafeDual());
#if ANDROID
        sb.Append(' ').Append(AndroidState(entry));
#endif
        return sb.ToString();
    }

#if ANDROID
    private static string AndroidState(Entry entry)
    {
        try
        {
            var et = entry.Handler?.PlatformView as Android.Widget.EditText;
            var act = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity;

            var imm = act?.GetSystemService(Android.Content.Context.InputMethodService)
                      as Android.Views.InputMethods.InputMethodManager;

            int disp = -1;
            string softInputMode = "?";
            try
            {
                disp = (int)(act?.WindowManager?.DefaultDisplay?.DisplayId ?? -1);
                var mode = act?.Window?.Attributes?.SoftInputMode ?? 0;
                softInputMode = ((int)mode).ToString("X");
            }
            catch { }

            var imeVisible = 0;
#if ANDROID30_0_OR_GREATER
            try
            {
                var insets = act?.Window?.DecorView?.RootWindowInsets;
                if (insets is not null && OperatingSystem.IsAndroidVersionAtLeast(30))
                    imeVisible = insets.IsVisible(Android.Views.WindowInsets.Type.Ime()) ? 1 : 0;
            }
            catch { }
#endif
            // 绑定里无参 isActive() 被暴露成属性 IsActive，带 View 参数的那个没有绑定方法，
            // 只能走反射调 isActive(View)：这一项才是「IME 认的目标控件是不是这个框」的直接证据。
            var immActive = 0;
            try
            {
                if (et is not null && imm is not null)
                {
                    var mi = imm.GetType().GetMethod("isActive", [typeof(Android.Views.View)]);
                    if (mi?.Invoke(imm, [et]) is Java.Lang.Boolean b)
                        immActive = b.BooleanValue() ? 1 : 0;
                    else
                        immActive = (et.IsFocused && imm.IsActive) ? 1 : 0;
                }
            }
            catch { immActive = -1; }

            var accepting = imm?.IsAcceptingText == true ? 1 : 0;
            var inputType = et is null ? 0 : et.InputType;

            return $"disp={disp} imeVisible={imeVisible} immActive={immActive} accepting={accepting} "
                 + $"inputType=0x{inputType:X} et={((et is null) ? "null" : "确定")} "
                 + $"winMode={softInputMode} win={SafeWinSize(act)}";
        }
        catch (Exception ex)
        {
            return "state_err=" + ex.GetType().Name;
        }
    }

    private static string SafeWinSize(Android.App.Activity? act)
    {
        try
        {
            var d = act?.Resources?.DisplayMetrics;
            return d is null ? "?" : $"{d.WidthPixels}x{d.HeightPixels}";
        }
        catch { return "?"; }
    }

    /// <summary>原生 EditText 的文字变化监听：证明 IME 的字符到底有没有进来。</summary>
    private sealed class NativeWatcher : Java.Lang.Object, Android.Text.ITextWatcher
    {
        private readonly string _field;
        private int _n;

        public NativeWatcher(string field) => _field = field;

        public void AfterTextChanged(Android.Text.IEditable? s) { }

        public void BeforeTextChanged(Java.Lang.ICharSequence? s, int start, int count, int after) { }

        public void OnTextChanged(Java.Lang.ICharSequence? s, int start, int before, int count)
        {
            _n++;
            var et = s is null ? "null" : s.ToString();
            Log("NATIVE_TEXT", _field, $"n={_n} text='{et}' start={start} before={before} count={count}");
        }
    }
#endif

    private static string SafeDual()
    {
        try { return BottomScreen.IsRealDual ? "1" : "0"; }
        catch { return "?"; }
    }

    private static void EnsureHeader()
    {
        if (_headerWritten) return;
        _headerWritten = true;

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("================ PKSafeX IME PROBE ================");
        sb.AppendLine($"time     {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        try
        {
            sb.AppendLine($"device   {DeviceInfo.Manufacturer} {DeviceInfo.Model}  android={DeviceInfo.VersionString} api={DeviceInfo.Version.Major}");
        }
        catch { }
        try
        {
            sb.AppendLine($"app      {AppInfo.Current.VersionString} ({AppInfo.Current.BuildString})  dual={SafeDual()}");
        }
        catch { }
        try
        {
            var d = DeviceDisplay.Current.MainDisplayInfo;
            sb.AppendLine($"display  main={d.Width:0}x{d.Height:0} density={d.Density:0.##}");
        }
        catch { }
        sb.AppendLine("===================================================");
        Append(sb.ToString());
    }

    private static void Append(string text)
    {
        lock (Gate)
        {
            try { File.AppendAllText(ResolvePath(), text, Encoding.UTF8); }
            catch { }
        }
    }

    /// <summary>日志落地路径：优先外部 Download（用户好取），失败再逐级兜底。</summary>
    private static string ResolvePath()
    {
        if (_path is not null) return _path;

#if ANDROID
        try
        {
            var root = Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath;
            if (!string.IsNullOrEmpty(root))
            {
                var dir = Path.Combine(root, "Download", "PKSafeX");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "ime-probe.log");
                Rotate(file, dir);
                _path = file;
                return file;
            }
        }
        catch { }

        try
        {
            var ext = Android.App.Application.Context.GetExternalFilesDir(null)?.AbsolutePath;
            if (!string.IsNullOrEmpty(ext))
            {
                Directory.CreateDirectory(ext);
                var file = Path.Combine(ext, "ime-probe.log");
                Rotate(file, ext);
                _path = file;
                return file;
            }
        }
        catch { }
#endif

        try
        {
            var cache = Path.Combine(FileSystem.CacheDirectory, "ime-probe.log");
            Rotate(cache, FileSystem.CacheDirectory);
            _path = cache;
            return cache;
        }
        catch
        {
            _path = "ime-probe.log";
            return _path;
        }
    }

    private static void Rotate(string file, string dir)
    {
        try
        {
            if (!File.Exists(file)) return;
            if (new FileInfo(file).Length < 512 * 1024) return;
            var backup = Path.Combine(dir, $"ime-probe-{DateTime.Now:MMdd-HHmmss}.old.log");
            File.Move(file, backup, true);
        }
        catch { }
    }
}